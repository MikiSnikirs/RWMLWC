using System;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;

namespace RWMLWC.Client.Net;

/// <summary>
/// Steam Networking Sockets для мода: слушающий сокет хоста, подключение к другу по SteamID,
/// фоновый поток приёма. Обратные вызовы Steam игра обрабатывает сама каждый кадр
/// (<c>SteamManager.Update → SteamAPI.RunCallbacks</c>), поэтому события состояния приходят в главный поток.
/// </summary>
public static class SteamNet
{
    /// <summary>Виртуальный порт P2P мода.</summary>
    public const int VirtualPort = 0;

    private static readonly ConcurrentDictionary<uint, SteamConnection> Connections = new();
    private static Callback<SteamNetConnectionStatusChangedCallback_t>? _statusCallback;
    private static Thread? _pollThread;
    private static HSteamListenSocket _listenSocket = HSteamListenSocket.Invalid;
    private static readonly object Gate = new();
    // Регистрация соединения и обработка его состояний не должны разойтись: иначе событие «соединено»
    // может прийти раньше, чем соединение попадёт в словарь.
    private static readonly object RegisterGate = new();

    /// <summary>Новое входящее соединение принято (главный поток).</summary>
    public static event Action<SteamConnection>? Accepted;

    public static bool Available => Verse.Steam.SteamManager.Initialized;

    public static ulong MySteamId => SteamUser.GetSteamID().m_SteamID;

    /// <summary>Подготовка: обработчик состояний, поток приёма, прогрев релея. Вызывать из главного потока.</summary>
    public static void Init()
    {
        lock (Gate)
        {
            if (_statusCallback != null) return;
            if (!Available) throw new InvalidOperationException("Steam не инициализирован");
            _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatusChanged);
            // Буфер отправки 4 МиБ вместо 512 КиБ: снимок карты уходит несколькими кусками по 256 КиБ.
            SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, 4 * 1024 * 1024);
            // Скорость отправки по умолчанию ограничена (~256 КиБ/с) — снимок карты шёл бы секундами.
            // Верхний предел поднят; реальную скорость всё равно подбирает управление перегрузкой Steam.
            SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, SendRateMinBytes);
            SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, 32 * 1024 * 1024);
            // Обрыв по тишине — 30 с вместо 10 (по умолчанию в Steam): 01.12 связь с хостом оборвалась
            // «Timeout; remote problem. Rx age server 14.0s» — хост молчал, пока загружал общий снимок.
            SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected, TimeoutConnectedMs);
            SteamNetworkingUtils.InitRelayNetworkAccess();
            Verse.Log.Message("[RWMLWC] Steam: прямые соединения (ICE) = " + IceSetting());
            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "RWMLWC Steam poll" };
            _pollThread.Start();
        }
    }

    /// <summary>Хост: начать принимать подключения друзей.</summary>
    public static void Listen()
    {
        Init();
        lock (Gate)
        {
            if (_listenSocket != HSteamListenSocket.Invalid) return;
            _listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(VirtualPort, 0, Array.Empty<SteamNetworkingConfigValue_t>());
            if (_listenSocket == HSteamListenSocket.Invalid)
                throw new InvalidOperationException("Steam: не удалось открыть слушающий сокет");
        }
    }

    public static void StopListening()
    {
        lock (Gate)
        {
            if (_listenSocket == HSteamListenSocket.Invalid) return;
            SteamNetworkingSockets.CloseListenSocket(_listenSocket);
            _listenSocket = HSteamListenSocket.Invalid;
        }
    }

    /// <summary>
    /// Ждёт, пока Steam получит доступ к сети релеев (без неё P2P-подключение к другу не устанавливается).
    /// Возвращает итоговое состояние для лога.
    /// </summary>
    public static async Task<string> WaitForRelayAsync(TimeSpan timeout)
    {
        Init();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ESteamNetworkingAvailability a = SteamNetworkingUtils.GetRelayNetworkStatus(out SteamRelayNetworkStatus_t st);
            if (a == ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current)
                return $"сеть релеев готова за {sw.ElapsedMilliseconds} мс";
            if (sw.Elapsed > timeout)
                return $"сеть релеев НЕ готова за {sw.ElapsedMilliseconds} мс: {a}, config {st.m_eAvailNetworkConfig}, relay {st.m_eAvailAnyRelay}, {st.m_debugMsg}";
            await Task.Delay(250).ConfigureAwait(false);
        }
    }

    /// <summary>Подключиться к хосту по SteamID64. Завершается, когда соединение установлено.</summary>
    public static async Task<SteamConnection> ConnectAsync(ulong hostSteamId, TimeSpan timeout, CancellationToken ct = default)
    {
        Init();
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(hostSteamId);
        SteamConnection connection;
        lock (RegisterGate)
        {
            HSteamNetConnection handle = SteamNetworkingSockets.ConnectP2P(ref identity, VirtualPort, 0, Array.Empty<SteamNetworkingConfigValue_t>());
            if (handle == HSteamNetConnection.Invalid)
                throw new InvalidOperationException("Steam: ConnectP2P вернул пустой дескриптор");
            connection = Register(handle, "steam:host"); // SteamID в имени не держим: имя попадает в журналы
        }
        try
        {
            await connection.Connected.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            connection.Close("не удалось подключиться");
            throw;
        }
        return connection;
    }

    /// <summary>
    /// Пара соединений внутри одного процесса через настоящий стек Steam (без сети) — для самопроверки.
    /// </summary>
    public static (SteamConnection a, SteamConnection b) CreateLoopbackPair()
    {
        Init();
        var id1 = new SteamNetworkingIdentity();
        var id2 = new SteamNetworkingIdentity();
        id1.SetLocalHost();
        id2.SetLocalHost();
        if (!SteamNetworkingSockets.CreateSocketPair(out HSteamNetConnection h1, out HSteamNetConnection h2, true, ref id1, ref id2))
            throw new InvalidOperationException("Steam: CreateSocketPair не удался");
        SteamConnection a = Register(h1, "steam-loop:a");
        SteamConnection b = Register(h2, "steam-loop:b");
        // Пара создаётся уже соединённой.
        a.OnState(ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected, "");
        b.OnState(ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected, "");
        return (a, b);
    }

    private static string IdentityHash(ulong steamId)
    {
        if (steamId == 0) return "0";
        byte[] h = System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(steamId));
        return BitConverter.ToString(h, 0, 4).Replace("-", "").ToLowerInvariant();
    }

    private static SteamConnection Register(HSteamNetConnection handle, string remote)
    {
        ApplyConnectionConfig(handle);
        var c = new SteamConnection(handle, remote);
        c.ConfigureLanes();
        Connections[handle.m_HSteamNetConnection] = c;
        WakePoll(); // поток опроса мог уснуть на 100 мс без соединений
        return c;
    }

    internal static void Forget(SteamConnection c) => Connections.TryRemove(c.Handle.m_HSteamNetConnection, out _);

    private static void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t e)
    {
        lock (RegisterGate) HandleStatus(e);
    }

    private static void HandleStatus(SteamNetConnectionStatusChangedCallback_t e)
    {
        try
        {
            ESteamNetworkingConnectionState state = e.m_info.m_eState;
            if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting
                && e.m_info.m_hListenSocket != HSteamListenSocket.Invalid
                && e.m_info.m_hListenSocket == _listenSocket
                && !Connections.ContainsKey(e.m_hConn.m_HSteamNetConnection))
            {
                // Входящее подключение к нашему слушающему сокету.
                EResult r = SteamNetworkingSockets.AcceptConnection(e.m_hConn);
                if (r != EResult.k_EResultOK)
                {
                    SteamNetworkingSockets.CloseConnection(e.m_hConn, 0, "accept failed", false);
                    return;
                }
                // Номер соединения и короткий хеш SteamID (сам SteamID в журналы не пишем): по хешу сервер узнаёт того же
                // игрока при переподключении и закрывает его оборванное соединение (Session.SameClientAddress).
                SteamConnection incoming = Register(e.m_hConn, "steam:friend-" + IdentityHash(e.m_info.m_identityRemote.GetSteamID().m_SteamID) + "#" + e.m_hConn.m_HSteamNetConnection);
                Accepted?.Invoke(incoming);
                return;
            }

            if (Connections.TryGetValue(e.m_hConn.m_HSteamNetConnection, out SteamConnection? c))
                c.OnState(state, e.m_info.m_szEndDebug);
        }
        catch (Exception ex)
        {
            Verse.Log.Error("[RWMLWC] Steam status callback: " + ex);
        }
    }

    private static readonly AutoResetEvent Wake = new(false);

    internal static void WakePoll() => Wake.Set();

    /// <summary>
    /// Нижний предел скорости отправки. Замер 14.11.2026 (пара соединений Steam на одной машине):
    /// Steam держит скорость на этом пределе и почти не разгоняется — при 256 КиБ/с 2 МиБ шли 5,2 с,
    /// при 4 МиБ/с — 0,33 с. Слишком высокий предел на слабом канале даст потери, поэтому 1 МиБ/с;
    /// значение уточняется на двух машинах (TST-016).
    /// </summary>
    public const int SendRateMinBytes = 1024 * 1024;

    /// <summary>Сколько соединение может молчать, прежде чем Steam его закроет, мс.</summary>
    public const int TimeoutConnectedMs = 30_000;

    /// <summary>Настройки скорости и буфера на конкретном соединении (глобальные на пару не действуют).</summary>
    internal static void ApplyConnectionConfig(HSteamNetConnection h)
    {
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, 4 * 1024 * 1024, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, SendRateMinBytes, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, 32 * 1024 * 1024, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected, TimeoutConnectedMs, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
    }

    /// <summary>Поставить скорость отправки соединения (нижний и верхний предел равны — так велит Valve).</summary>
    internal static void SetSendRate(HSteamNetConnection h, int bytesPerSecond)
    {
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, bytesPerSecond, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
        SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, bytesPerSecond, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Connection, (nint)h.m_HSteamNetConnection);
    }

    /// <summary>Только для проверок: имитация плохой сети внутри Steam (потери, задержка, разброс) — глобально.</summary>
    internal static void SetFakeNetwork(float lossPct, int lagMs, float jitterAvgMs)
    {
        SetGlobalFloat(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketLoss_Send, lossPct);
        SetGlobalFloat(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketLoss_Recv, lossPct);
        SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketLag_Send, lagMs);
        SetGlobalFloat(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketJitter_Send_Avg, jitterAvgMs);
    }

    /// <summary>Только для проверок: узкий канал (ведро токенов Steam на отправку всего процесса), байт/с; 0 — нет.</summary>
    internal static void SetFakeRateLimit(int bytesPerSecond)
    {
        SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakeRateLimit_Send_Rate, bytesPerSecond);
        SetGlobalInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakeRateLimit_Send_Burst, 32 * 1024);
    }

    private static void SetGlobalFloat(ESteamNetworkingConfigValue key, float value)
    {
        nint p = Marshal.AllocHGlobal(sizeof(float));
        try
        {
            Marshal.Copy(new[] { value }, 0, p, 1);
            if (!SteamNetworkingUtils.SetConfigValue(key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, 0, ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Float, p))
                Verse.Log.Warning($"[RWMLWC] Steam: не удалось задать {key} = {value}");
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>
    /// Маршрут соединения для журнала: подробный статус Steam без IP-адресов и SteamID (журнал уходит в отчёты об ошибке).
    /// </summary>
    internal static string RouteSummary(HSteamNetConnection h)
    {
        try
        {
            if (SteamNetworkingSockets.GetDetailedConnectionStatus(h, out string text, 4096) < 0) return "нет статуса";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\b\d{1,3}(\.\d{1,3}){3}(:\d+)?\b", "<ip>");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\[[0-9a-fA-F:]{6,}\](:\d+)?", "<ip>");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\d{15,20}", "<id>");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"steamid:\S+", "steamid:<id>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = text.Replace("\r", "").Replace("\n", " | ");
            int cut = text.IndexOf("Lifetime stats", StringComparison.Ordinal);
            return cut > 0 ? text.Substring(0, cut) : text;
        }
        catch (Exception e)
        {
            return "статус не прочитан: " + e.Message;
        }
    }

    /// <summary>Значение P2P_Transport_ICE_Enable (прямые соединения в обход релеев Valve) для журнала.</summary>
    internal static string IceSetting()
    {
        nint p = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            ulong size = sizeof(int);
            ESteamNetworkingGetConfigValueResult r = SteamNetworkingUtils.GetConfigValue(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable,
                ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, 0, out ESteamNetworkingConfigDataType _, p, ref size);
            int v = Marshal.ReadInt32(p);
            return $"{v} ({r}; -1 — как в настройках Steam игрока, 0 — только релеи, 2 — локальная сеть, 4 — интернет)";
        }
        catch (Exception e)
        {
            return "не прочитано: " + e.Message;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    private static void SetGlobalInt(ESteamNetworkingConfigValue key, int value) =>
        SetInt(key, value, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, 0);

    private static void SetInt(ESteamNetworkingConfigValue key, int value, ESteamNetworkingConfigScope scope, nint scopeObj)
    {
        nint p = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(p, value);
            if (!SteamNetworkingUtils.SetConfigValue(key, scope, scopeObj, ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, p))
                Verse.Log.Warning($"[RWMLWC] Steam: не удалось задать {key} = {value} ({scope})");
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>
    /// Игра закрывается (Steam выключается): поток опроса больше не зовёт Steam. Вылет 04.12 14:52 — поток опроса
    /// упал в SteamNetworkingSockets, когда игра уже закрывалась после ошибки.
    /// </summary>
    private static volatile bool _stopping;

    internal static void StopPolling()
    {
        _stopping = true;
        Wake.Set();
        Thread? t = _pollThread;
        if (t != null && t != Thread.CurrentThread) t.Join(500);
    }

    private static void PollLoop()
    {
        var scratch = new nint[64];
        while (!_stopping)
        {
            int total = 0;
            try
            {
                foreach (SteamConnection c in Connections.Values)
                {
                    total += c.Flush();
                    total += c.Poll(scratch);
                }
            }
            catch (Exception ex)
            {
                Verse.Log.Warning("[RWMLWC] Steam poll: " + ex.Message);
            }
            // Нет работы — ждём не дольше 1 мс или до новой отправки.
            // Без соединений — реже (поток живёт до конца игры).
            if (total == 0) Wake.WaitOne(Connections.IsEmpty ? 100 : 1);
        }
    }
}
