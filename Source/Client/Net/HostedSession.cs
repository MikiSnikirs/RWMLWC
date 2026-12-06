using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RWMLWC.Net;
using LudeonTK;
using RimWorld;
using RWMLWC.Server;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Сессия сервера внутри игры хоста (T-019): отдельный консольный сервер не нужен.
/// <list type="bullet">
/// <item>QUIC слушает только 127.0.0.1 — через него к сессии подключается сама игра хоста (<c>LockstepClient</c>).</item>
/// <item>Друзья приходят через Steam: входящее Steam-соединение отдаётся сессии напрямую, без промежуточного QUIC.</item>
/// </list>
/// Сессия работает в своём фоновом цикле (<see cref="SessionHost"/>), с игрой общается только через соединения.
/// </summary>
public static class HostedSession
{
    private static SessionHost? _host;
    private static IReadOnlyList<IConnectionListener>? _listeners;
    private static CancellationTokenSource? _cts;
    private static readonly object LogGate = new();

    public static bool Running => _host != null;
    public static int Port { get; private set; }
    public static string Thumbprint { get; private set; } = "";
    public static Session? Session => _host?.Session;

    /// <summary>Пароль сессии из host.txt (пусто — без пароля).</summary>
    public static string Password { get; private set; } = "";

    /// <summary>Порт прямого подключения из host.txt; 0 — только Steam.</summary>
    public static int DirectPort { get; private set; }

    /// <summary>Код прямого подключения (адрес в локальной сети); пусто — прямое подключение выключено.</summary>
    public static string DirectCode { get; private set; } = "";

    public static string SettingsPath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "host.txt");

    private const string SettingsTemplate =
        "# Настройки сессии в игре хоста (RWMLWC).\r\n" +
        "# Строки «ключ = значение»; строки с # — комментарии. Действуют при следующем открытии сессии.\r\n" +
        "\r\n" +
        "# Друзья всегда могут войти через Steam. Чтобы пускать и по коду подключения (без Steam, в локальной сети\r\n" +
        "# или через интернет с пробросом UDP-порта на роутере), укажите порт, например 47801. 0 — только Steam.\r\n" +
        "direct_port = 0\r\n" +
        "\r\n" +
        "# Сколько игроков одновременно.\r\n" +
        "max_players = 8\r\n" +
        "\r\n" +
        "# На сколько тиков часы сессии могут опережать самого медленного игрока (0 — без ограничения).\r\n" +
        "max_lead_ticks = 180\r\n" +
        "# То же в реальном времени, миллисекунд (0 — только max_lead_ticks): игроки видят одно и то же с разницей не больше этого.\r\n" +
        "max_lead_ms = 500\r\n" +
        "\r\n" +
        "# Пароль сессии. Пусто — без пароля (друзья через Steam и по коду вводят его в окне подключения).\r\n" +
        "password =\r\n" +
        "\r\n" +
        "# Тревога: крупная угроза на карте отошедшего игрока ставит игру на паузу на столько секунд.\r\n" +
        "alarm_seconds = 45\r\n";

    private static string LocalAddress()
    {
        try
        {
            foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    || ni.GetIPProperties().GatewayAddresses.Count == 0) continue; // без шлюза — виртуальные адаптеры
                foreach (System.Net.NetworkInformation.UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a.Address.ToString();
            }
        }
        catch (Exception)
        {
        }
        return "127.0.0.1";
    }

    /// <summary>Папка сервера в данных игры: сертификат, копии мира, лог.</summary>
    public static string DataDir => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "server");

    /// <summary>
    /// Запустить сессию. Вызывать из главного потока (слушающий Steam-сокет открывается здесь).
    /// <paramref name="port"/> 0 — любой свободный.
    /// </summary>
    private static bool _stopHooked;

    public static void Start(int startTick, int port = 0, bool steam = true, uint? seed = null)
    {
        if (Running) throw new InvalidOperationException("сессия уже запущена");
        if (!_stopHooked)
        {
            // Хост вышел из сессии любым путём (главное меню, загрузка другого сейва, приглашение Steam), а не только
            // «Остановить сессию»: сервер в его игре закрывается, иначе Steam продолжал звать друзей, а «Создать игру»
            // отвечала «сетевая игра уже идёт» до перезапуска.
            _stopHooked = true;
            RWMLWC.Client.Sim.LockstepClient.SessionStopping += () =>
            {
                if (Running)
                {
                    Stop();
                    SteamInvite.Clear();
                }
            };
        }
        Directory.CreateDirectory(DataDir);
        var cert = ServerCertificate.LoadOrCreate(Path.Combine(DataDir, "server.pfx"));
        // Настройки хоста — RWMLWC/host.txt (T-065). direct_port > 0 — принимать и прямые подключения по коду.
        SettingsFile settings = SettingsFile.LoadOrCreate(SettingsPath, SettingsTemplate, w => Write("ВНИМАНИЕ: " + w));
        int directPort = settings.GetInt("direct_port", 0, 0, 65535);
        int maxPlayers = settings.GetInt("max_players", 8, 1, 64);
        DirectPort = directPort;
        Password = settings.GetString("password") ?? "";
        IPEndPoint bind = directPort > 0 ? new IPEndPoint(IPAddress.Any, directPort) : new IPEndPoint(IPAddress.Loopback, port);
        // Синхронное ожидание допустимо: ListenAsync завершается сразу, сети не ждёт.
        _listeners = NetTransport.ListenAsync(bind, cert, Write).GetAwaiter().GetResult();
        Port = _listeners[0].LocalEndPoint.Port;
        Thumbprint = ServerCertificate.Thumbprint(cert);
        DirectCode = directPort > 0 ? ConnectionCode.Format(LocalAddress(), Port, Thumbprint) : "";

        var options = new SessionOptions
        {
            StartTick = startTick,
            SessionSeed = seed ?? (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue),
            Store = new SaveStore(DataDir),
            MaxPlayers = maxPlayers,
            Password = settings.GetString("password"),
            AlarmSeconds = settings.GetInt("alarm_seconds", 45, 5, 600),
            MaxLeadTicks = settings.GetInt("max_lead_ticks", 180, 0, 100000),
            MaxLeadMs = settings.GetInt("max_lead_ms", 500, 0, 60000),
            // Автосохранение — из личных настроек хоста (Параметры → Настройки модов → RWMLWC).
            AutosaveInterval = RwmlwcMod.Settings?.AutosaveInterval,
            AutosaveEveryTicks = RwmlwcMod.Settings?.AutosaveEveryTicks ?? 0,
        };
        Write("автосохранение: " + Session.AutosaveText(options.AutosaveInterval, options.AutosaveEveryTicks));
        _host = new SessionHost(new Session(options, Write));
        _cts = new CancellationTokenSource();
        _ = _host.RunAsync(_listeners, _cts.Token, Write);
        Write($"сессия запущена: тик {startTick}, seed {options.SessionSeed}, {string.Join(" и ", _listeners.Select(l => l.Kind))} {bind.Address}:{Port}");
        if (DirectCode.Length > 0) Write("прямое подключение (локальная сеть; через интернет — проброс порта " + Port + ", UDP и TCP): " + DirectCode);

        if (steam && SteamNet.Available)
        {
            SteamNet.Accepted += OnSteamAccepted;
            SteamNet.Listen();
            Write("Steam: принимаю друзей");
        }
    }

    /// <summary>Настройки автосохранения поменялись: если сессия открыта здесь — применить сразу.</summary>
    public static void ApplyAutosave()
    {
        if (!Running || _host == null || RwmlwcMod.Settings == null)
        {
            return;
        }
        TimeSpan? interval = RwmlwcMod.Settings.AutosaveInterval;
        int everyTicks = RwmlwcMod.Settings.AutosaveEveryTicks;
        _host.Post(s => s.SetAutosave(interval, everyTicks));
    }

    /// <summary>
    /// Открыть сессию в загруженной игре и войти в неё самому (кнопка меню и отладочное действие).
    /// Главный поток, игра загружена, сетевой игры ещё нет.
    /// </summary>
    public static void HostAndJoin()
    {
        if (Running || RWMLWC.Client.Sim.LockstepClient.CurrentState != RWMLWC.Client.Sim.LockstepClient.State.Off)
        {
            Messages.Message("RWMLWC: сетевая игра уже идёт", MessageTypeDefOf.RejectInput, false);
            return;
        }
        Start(Find.TickManager.TicksGame);
        RWMLWC.Client.Sim.LockstepClient.ConnectPassword = Password;
        DirectConnect.Start("127.0.0.1", Port, Thumbprint, SteamNet.Available ? Steamworks.SteamFriends.GetPersonaName() : "host");
        string id = SteamNet.Available ? SteamNet.MySteamId.ToString() : "(Steam недоступен)";
        if (SteamNet.Available)
        {
            UnityEngine.GUIUtility.systemCopyBuffer = id;
            SteamInvite.AdvertiseHost();
        }
        Messages.Message($"RWMLWC: сессия открыта. Друг может нажать «Присоединиться» в списке друзей Steam или ввести SteamID {id} (скопирован в буфер обмена)"
            + (DirectCode.Length > 0 ? ". Прямое подключение — код в окне «Игроки и чат»" : ""), MessageTypeDefOf.PositiveEvent, false);
    }

    private static bool _restartPending;

    /// <summary>
    /// Хост загрузил другой сейв во время сессии: старая сессия закрывается (друзья теряют связь и через несколько
    /// секунд переподключаются сами), новая открывается с загруженным миром со следующего кадра в игре.
    /// </summary>
    public static void RestartWithLoadedGame()
    {
        Write("хост загрузил другой сейв — сессия откроется заново с этим миром");
        Stop();
        _restartPending = true;
    }

    /// <summary>Раз в кадр в загруженной игре: открыть сессию заново после загрузки сейва хостом.</summary>
    internal static void Frame()
    {
        if (!_restartPending || Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting
            || RWMLWC.Client.Sim.LockstepClient.CurrentState != RWMLWC.Client.Sim.LockstepClient.State.Off) return;
        _restartPending = false;
        RWMLWC.Client.Sim.TestAutomation.Note("host: session reopened with the loaded save");
        HostAndJoin();
    }

    /// <summary>Выйти из сессии и закрыть её (хост).</summary>
    public static void StopAndLeave()
    {
        Reconnect.UserLeaving();
        RWMLWC.Client.Sim.LockstepClient.Disconnect("хост остановил сессию");
        Stop();
        SteamInvite.Clear();
    }

    private static void OnSteamAccepted(SteamConnection friend)
    {
        Write("Steam: подключился " + friend.Remote);
        _host?.Enqueue(friend);
    }

    public static void Stop()
    {
        if (!Running) return;
        SteamNet.Accepted -= OnSteamAccepted;
        SteamNet.StopListening();
        _cts?.Cancel();
        foreach (IConnectionListener l in _listeners ?? Array.Empty<IConnectionListener>())
            try { l.DisposeAsync().AsTask().Wait(2000); } catch { }
        _host = null;
        _listeners = null;
        Write("сессия остановлена");
    }

    private static void Write(string line)
    {
        Log.Message("[RWMLWC][host] " + line);
        try
        {
            lock (LogGate)
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(Path.Combine(DataDir, "session-log.txt"), $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
        }
        catch
        {
            // Лог в файл — удобство, не должен ронять сессию.
        }
    }
}

/// <summary>Отладочные действия (режим разработчика) для хостинга. Полноценный интерфейс — позже.</summary>
internal static class HostedSessionDebug
{
    [DebugAction("RWMLWC", "Host session here (Steam)", allowedGameStates = AllowedGameStates.Playing)]
    private static void HostHere() => HostedSession.HostAndJoin();

    [DebugAction("RWMLWC", "Stop hosted session", allowedGameStates = AllowedGameStates.Playing)]
    private static void StopHost() => HostedSession.StopAndLeave();
}
