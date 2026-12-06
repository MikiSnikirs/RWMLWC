using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Input;
using RWMLWC.Client.Maps;
using RWMLWC.Net;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Verse;
using Message = RWMLWC.Shared.Protocol.Message;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Клиент сессии (T-014): тики идут только до номера, разрешённого сервером.
///
/// Пока клиент подключается или находится в сессии, штатный цикл игры (TickManager.TickManagerUpdate)
/// отключён: раз в кадр читаем сообщения сервера и догоняем его разрешение TickUpTo.
/// Скорость и пауза — у сервера: нажатия игрока превращаются в SpeedRequest, а действует то,
/// что пришло в сообщении Tick (правило меньшей скорости считает сервер).
///
/// Команды игроков (T-020): SendCommand отправляет действие серверу; пришедшие в общем порядке
/// команды (CommandOrdered) исполняются между тиками — команда с Tick = T после тика T и до тика T+1.
///
/// Вход в идущую игру (T-045, первая версия): клиент без мира или с другим тиком просит снимок командой
/// RequestSnapshot. Команда стоит в общем порядке, поэтому все исполняют её в одной точке: клиент-хост
/// снимает снимок всей игры и рассылает его кусками, после чего снимок загружают все, включая хоста
/// (загруженная игра и непрерывная идут по-разному, см. docs/research/sim.md, 6д).
///
/// Нет: переподключения, реакции на рассинхронизацию (T-034), отдачи копии с сервера без хоста.
/// </summary>
public static class LockstepClient
{
    public enum State
    {
        Off,
        Connecting,
        WaitingWelcome,
        InSession,

        /// <summary>В сессии, но ждём куски снимка мира (вошли без мира либо идёт общая перезагрузка).</summary>
        WaitingSnapshot,

        /// <summary>Снимок получен, игра загружается.</summary>
        Loading,
    }

    /// <summary>Вид команды «нужен снимок мира»; исполняет её сам LockstepClient, не CommandBus.</summary>
    public const int RequestSnapshotKind = ProtocolIds.RequestWorldSnapshotKind;

    private const byte SnapshotFormat = 1;
    private const int SnapshotChunkPayload = 200_000;

    /// <summary>Не дольше стольких миллисекунд за кадр тратим на догон тиков.</summary>
    private const int FrameBudgetMs = 25;

    /// <summary>Раз в столько тиков отправляем серверу хеши карт.</summary>
    public const int HashInterval = 60;

    /// <summary>Как часто сообщать серверу свой тик (v9, TickAck) — чаще хешей: сервер держит часы рядом с медленным.</summary>
    public const int TickAckInterval = 10;

    private static State state = State.Off;
    private static Task<IConnection>? connecting;
    private static IConnection? connection;

    /// <summary>Соединение с сервером (отчёт об ошибке шлёт куски напрямую).</summary>
    internal static IConnection? Connection => connection;
    private static string playerName = "";
    private static int tickUpTo;
    private static byte serverSpeed;

    /// <summary>
    /// Скорость, которую видит симуляция (тики и команды). Меняется только в общем порядке сообщений сервера —
    /// на одном и том же тике у всех игроков, а не в момент прихода сообщения: через интернет сообщение о смене
    /// скорости или паузе приходит к игрокам на разных тиках (задержка), а моды читают скорость в тике
    /// (ReGrowth 2: число луж под дождём и вызовы Rand зависят от CurTimeSpeed) — состояния расходились.
    /// </summary>
    private static byte simSpeed;

    /// <summary>Скорость из последнего TickMessage в порядке прихода (255 — ещё не было).</summary>
    private static byte streamSpeed = 255;

    /// <summary>Вошли со своим миром без снимка: скорость симуляции — из первого TickMessage.</summary>
    private static bool simSpeedFromNextTick;

    /// <summary>Вид записи очереди «сменить скорость симуляции»: только внутри клиента, по сети не ходит.</summary>
    private const int LocalSpeedKind = int.MinValue + 7;

    private static int simulationDepth;

    /// <summary>Идёт симуляция сессии: тик или исполнение команд общего порядка.</summary>
    public static bool InSimulation => simulationDepth > 0;

    /// <summary>Скорость симуляции (см. <see cref="simSpeed"/>).</summary>
    public static TimeSpeed SimSpeed => (TimeSpeed)simSpeed;
    private static int sentSpeed = -1;
    private static bool applyingServerSpeed;
    private static int nextClientSeq = 1;
    private static uint sessionSeed;
    private static int expectedSnapshotId = -1;
    private static bool snapshotRequestSeen;
    private static readonly Dictionary<int, byte[]?[]> incomingSnapshots = new Dictionary<int, byte[]?[]>();
    private static bool gameLoadedPending;
    private static bool forcePauseActive;

    /// <summary>Вошли со своим миром на тике сервера: по первому составу сессии решить, оставить его или взять общий.</summary>
    private static bool joinWorldCheckPending;
    private static int speedBeforeForcePause;

    /// <summary>Для тестов с отдельным сервером: этот клиент отдаёт снимок (в обычной игре — тот, кто держит сессию).</summary>
    public static bool ForceSnapshotSender;

    private static bool IsSnapshotSender => ForceSnapshotSender || RWMLWC.Client.Net.HostedSession.Running;
    private static readonly Queue<CommandOrderedMessage> pendingCommands = new Queue<CommandOrderedMessage>();

    /// <summary>Сколько команд этот клиент отправил серверу.</summary>
    public static int CommandsSent => nextClientSeq - 1;

    /// <summary>Команды игрока (без служебных просьб о снимке), отправленные за сессию.</summary>
    public static int PlayerCommandsSent { get; private set; }
    private static readonly Stopwatch frameClock = new Stopwatch();
    private static readonly Stopwatch holdClock = new Stopwatch();
    private static int heldSpeed = -1;

    /// <summary>
    /// Для тестов: столько секунд после Welcome клиент не просит снять паузу. Сервер держит паузу,
    /// пока новый игрок не прислал SpeedRequest, поэтому за это время успевает войти второй клиент
    /// (вход в уже идущую сессию — T-045).
    /// </summary>
    public static int HoldSeconds;

    /// <summary>Тест двух машин: держать паузу, пока в сети не окажется столько игроков (0 — не ждать), но не дольше HoldSeconds.</summary>
    public static int HoldUntilPlayers;

    private static bool Holding => HoldSeconds > 0 && holdClock.IsRunning && holdClock.ElapsedMilliseconds < HoldSeconds * 1000L
        && (HoldUntilPlayers <= 0 || System.Linq.Enumerable.Count(RWMLWC.Client.SessionView.SessionUi.Players, p => p.Online) < HoldUntilPlayers);

    private static readonly AccessTools.FieldRef<TickManager, int> ticksThisFrameRef =
        AccessTools.FieldRefAccess<TickManager, int>("ticksThisFrame");

    private static readonly AccessTools.FieldRef<TickManager, TimeSpeed> curTimeSpeedRef =
        AccessTools.FieldRefAccess<TickManager, TimeSpeed>("curTimeSpeed");

    public static State CurrentState => state;

    /// <summary>Клиент владеет тиками: штатный цикл игры отключён.</summary>
    public static bool OwnsTicking => state != State.Off;

    /// <summary>Идёт тик из цикла сессии (RunTicks). Любой другой DoSingleTick в сессии — лишний (Sim/StrayTickGuard.cs).</summary>
    public static bool InRunTicks { get; private set; }

    /// <summary>Идёт сессия: сервер прислал Welcome.</summary>
    public static bool InSession => state == State.InSession;

    /// <summary>
    /// Мир сессии: в ней или загружаем её снимок (LoadedGame модов при загрузке снимка идёт ещё до InSession).
    /// </summary>
    public static bool SessionWorld => state == State.InSession || state == State.Loading || state == State.WaitingSnapshot;

    public static int PlayerId { get; private set; }

    public static int TickUpTo => tickUpTo;

    /// <summary>Начать подключение. Игра перестаёт тикать сама до конца сессии.</summary>
    public static void Connect(string host, int port, string certThumbprintSha256, string name)
    {
        if (state != State.Off)
        {
            TestAutomation.Note("lockstep: Connect ignored, state=" + state);
            return;
        }
        Connect(QuicTransport.ConnectAsync(host, port, certThumbprintSha256), $"{host}:{port}", name);
    }

    /// <summary>
    /// Начать сессию через готовое (или ещё устанавливаемое) соединение любого транспорта:
    /// QUIC, Steam (SteamNet.ConnectAsync), сессия в игре хоста. description — только для журнала.
    /// </summary>
    public static void Connect(Task<IConnection> connectingTask, string description, string name)
    {
        if (state != State.Off)
        {
            TestAutomation.Note("lockstep: Connect ignored, state=" + state);
            return;
        }
        playerName = name;
        LastReject = "";
        LastRejectReason = RejectReason.Other;
        sentSpeed = -1;
        heldSpeed = -1;
        streamSpeed = 255;
        simSpeedFromNextTick = false;
        simulationDepth = 0;
        holdClock.Reset();
        nextClientSeq = 1;
        pendingCommands.Clear();
        CommandBus.Reset();
        expectedSnapshotId = -1;
        snapshotRequestSeen = false;
        incomingSnapshots.Clear();
        gameLoadedPending = false;
        forcePauseActive = false;
        MapAccess.Reset();
        compose = null;
        SessionLongEvents.Reset();
        SplitColonies.ResetSessionCaches();
        RWMLWC.Client.Input.ClipboardSync.Reset();
        connecting = connectingTask;
        state = State.Connecting;
        TestAutomation.Note($"lockstep: connecting to {description} as '{name}'");
    }

    public static void Disconnect(string reason)
    {
        if (state == State.Off)
        {
            return;
        }
        TestAutomation.Note("lockstep: disconnect: " + reason);
        try
        {
            connection?.Close(reason);
        }
        catch (Exception)
        {
        }
        EndSession();
    }

    /// <summary>Общая уборка конца сессии: и при выходе игрока, и когда сервер закрыл соединение.</summary>
    private static void EndSession()
    {
        connection = null;
        connecting = null;
        state = State.Off;
        compose = null;
        SessionLongEvents.Reset();
        try
        {
            SessionStopping?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] уборка после сессии упала: " + ex);
        }
    }

    /// <summary>Сессия закончилась у этого клиента (Multiplayer.dll: SessionLifecycle — вернуть личные настройки модов).</summary>
    public static event Action? SessionStopping;

    /// <summary>
    /// Раз в кадр, вместо штатного TickManagerUpdate. Возвращает true, если тиками управляет клиент.
    /// </summary>
    public static bool OnFrame(TickManager tickManager)
    {
        return Pump(tickManager);
    }

    /// <summary>Раз в кадр, пока игры нет или она загружается (главное меню, экран загрузки).</summary>
    public static void PumpWithoutGame()
    {
        if (state == State.Off)
        {
            return;
        }
        if (state == State.InSession && Current.Game == null)
        {
            Disconnect("игра закрыта"); // игрок вышел в главное меню
            return;
        }
        Pump(null);
    }

    /// <summary>Игра загружена (любая). Если это наш снимок — продолжим сессию со следующего кадра.</summary>
    public static void OnGameLoaded()
    {
        if (state == State.Loading)
        {
            gameLoadedPending = true;
        }
        else if (state != State.Off)
        {
            TestAutomation.Note("lockstep: another game was loaded during the session, state=" + state);
            if (RWMLWC.Client.Net.HostedSession.Running)
            {
                // Хост загрузил другой сейв: сессия открывается заново с этим миром, друзья переподключаются сами
                // и получают его (просьба 03.12 «когда первый игрок загружает сейв, второй загружался вместе с ним»).
                RWMLWC.Client.Net.Reconnect.UserLeaving();
                Disconnect("хост загрузил другой сейв");
                RWMLWC.Client.Net.HostedSession.RestartWithLoadedGame();
            }
            else
            {
                Disconnect("загружена другая игра");
            }
        }
    }

    private static bool Pump(TickManager? tickManager)
    {
        if (state == State.Off)
        {
            return false;
        }
        if (tickManager != null)
        {
            ticksThisFrameRef(tickManager) = 0;
        }

        if (state == State.Connecting)
        {
            Task<IConnection>? task = connecting;
            if (task == null || !task.IsCompleted)
            {
                return true;
            }
            connecting = null;
            if (task.IsFaulted || task.IsCanceled)
            {
                TestAutomation.Note("lockstep: connect FAILED: " + (task.Exception?.GetBaseException().Message ?? "cancelled"));
                state = State.Off;
                return false;
            }
            connection = task.Result;
            connection.Send(new HelloMessage
            {
                GameVersion = VersionControl.CurrentVersionStringWithRev,
                ModVersion = ModVersionString, // v26: сервер сверяет версию сборки
                PlayerName = playerName,
                ModListHash = ModListHash(),
                ModIds = ModIds(), // v10: сервер запоминает список сессии и отдаёт его при несовпадении
                ModConfigs = ModConfigSync.PackOwn(), // v11: настройки модов сверяются до входа
                AcceptConfigDiff = AcceptConfigDiffOnce,
                // Версия локальной копии сейва (контракт v2): мир и тик, на котором стоит игра.
                SaveWorldId = Current.Game != null ? unchecked((uint)Find.World.info.persistentRandomValue) : 0UL,
                SaveTick = tickManager != null ? tickManager.TicksGame : 0,
                Password = ConnectPassword, // v6, T-068
            });
            state = State.WaitingWelcome;
            TestAutomation.Note("lockstep: connected to " + connection.Remote + ", Hello sent");
            return true;
        }

        IConnection? conn = connection;
        if (conn == null)
        {
            state = State.Off;
            return false;
        }

        while (conn.TryReceive(out Message message))
        {
            Handle(tickManager, message);
            if (state == State.Off)
            {
                return false;
            }
        }

        if (!conn.IsOpen)
        {
            TestAutomation.Note("lockstep: connection closed: " + conn.CloseReason);
            LastCloseReason = conn.CloseReason ?? "";
            EndSession(); // как при выходе: SessionStopping вернёт личные настройки модов
            return false;
        }

        if (snapshotSentNote is { } sentNote)
        {
            snapshotSentNote = null;
            TestAutomation.Note(sentNote);
        }
        if (state == State.Loading && gameLoadedPending && tickManager != null)
        {
            FinishSnapshotLoad(tickManager);
        }
        ComposeTick();

        if (state == State.InSession && tickManager != null)
        {
            // Окно, которое в одиночной игре останавливает время (торговля, выбор в письме, меню),
            // в сессии просит паузу у сервера — для всех; закрылось — возвращаем прежнюю скорость.
            bool forcePaused = SessionForcePaused(tickManager);
            if (forcePaused && !forcePauseActive)
            {
                forcePauseActive = true;
                speedBeforeForcePause = sentSpeed;
                RequestSpeed(0);
                // Что поставило паузу у всех (жалоба 03.12: «открываю меню посадок — игра на паузе»).
                string why = ForcePauseReason();
                TestAutomation.Note("pause for everyone: " + why);
                Log.Message("[RWMLWC] пауза у всех: " + why);
            }
            else if (!forcePaused && forcePauseActive)
            {
                forcePauseActive = false;
                if (speedBeforeForcePause > 0)
                {
                    RequestSpeed(speedBeforeForcePause);
                }
            }
            TestAutomation.SessionFrame();
            ReplayPlayer.Frame(tickManager);
            HeavyModeFrame(tickManager);
            SpeedProbe.Frame();
            UiGapTest.Frame();
            UiGapTest2.Frame();
            GizmoScanTest.Frame();
            GizmoScanTest.ViewCheck();
            if (heldSpeed >= 0 && !Holding)
            {
                int speed = heldSpeed;
                heldSpeed = -1;
                TestAutomation.Note("lockstep: hold is over, requesting speed " + speed);
                RequestSpeed(speed);
            }
            RunTicks(tickManager);
        }
        return true;
    }

    private static void Handle(TickManager? tickManager, Message message)
    {
        ReplayRecorder.OnReceived(message); // запись отрезка для повтора (тики, команды, права, состав)
        switch (message)
        {
            case WelcomeMessage welcome:
                PlayerId = welcome.PlayerId;
                CmdHashReset();
                // Вошли: записанные настройки хоста больше не «только что записанные» (см. Dialog_SessionConfigs.OnReject).
                if (RWMLWC.Client.Net.JoinMemory.ConfigsWritten.Count > 0) RWMLWC.Client.Net.JoinMemory.ConfigsWritten = new HashSet<string>();
                MapAccess.NotePlayer(welcome.PlayerId);
                tickUpTo = welcome.ServerTick;
                sessionSeed = welcome.SessionSeed;
                if (tickManager == null || welcome.ServerTick != tickManager.TicksGame)
                {
                    // Мира нет или он на другом тике: просим снимок. Пока не пришлём SpeedRequest,
                    // сервер держит паузу для всех, так что мир за это время не уйдёт вперёд.
                    TestAutomation.Note($"lockstep: Welcome, playerId={welcome.PlayerId}, serverTick={welcome.ServerTick}, game={(tickManager != null ? tickManager.TicksGame.ToString() : "none")}: requesting world snapshot");
                    state = State.WaitingSnapshot;
                    snapshotRequestSeen = false;
                    expectedSnapshotId = -1;
                    connection?.Send(new CommandMessage
                    {
                        ClientSeq = nextClientSeq++,
                        MapId = ProtocolIds.WorldMapId,
                        Kind = RequestSnapshotKind,
                        Required = PermissionLevel.Observer,
                    });
                    break;
                }
                SimSession.Begin(welcome.SessionSeed);
                state = State.InSession;
                simSpeedFromNextTick = true;
                joinWorldCheckPending = true;
                holdClock.Restart();
                TestAutomation.Note($"lockstep: Welcome, playerId={welcome.PlayerId}, serverTick={welcome.ServerTick}, seed={welcome.SessionSeed}");
                // Новый игрок держит паузу, пока не пришлёт SpeedRequest: шлём, как только готовы тикать.
                RequestSpeed((int)tickManager.CurTimeSpeed);
                break;

            case RejectMessage reject:
                LastReject = reject.Detail; // B: окна подключения показывают причину (разрешение A 22:34)
                LastRejectReason = reject.Reason;
                TestAutomation.Note($"lockstep: REJECTED: {reject.Reason} {reject.Detail}");
                Disconnect("сервер отказал");
                // Моды не совпали, а сервер прислал свой список: предложить поставить его и перезапустить игру.
                if (reject.Reason == RejectReason.ModListMismatch && reject.ModIds.Count > 0)
                    Find.WindowStack.Add(new RWMLWC.Client.Net.Dialog_SessionModList(reject.ModIds));
                // Моды те же, настройки другие: предложить записать настройки хозяина (или войти без этого).
                if (reject.Reason == RejectReason.ModConfigMismatch && reject.ModConfigs.Length > 0)
                    RWMLWC.Client.Net.Dialog_SessionConfigs.OnReject(RWMLWC.Shared.ModConfigPack.Unpack(reject.ModConfigs));
                break;

            case TickMessage tick:
            {
                // Тики до прежнего TickUpTo сервер разрешил при прежней скорости, после него — при новой.
                // Смена скорости встаёт в общую очередь с командами на тик этой границы: у всех игроков
                // она применяется в одной и той же точке (после тика границы и команд, пришедших раньше неё).
                int boundary = tickUpTo;
                tickUpTo = tick.TickUpTo;
                serverSpeed = tick.Speed;
                if (simSpeedFromNextTick && tickManager != null && state == State.InSession)
                {
                    simSpeedFromNextTick = false;
                    streamSpeed = tick.Speed;
                    ApplySimSpeed(tickManager, tick.Speed);
                    break;
                }
                if (tick.Speed != streamSpeed)
                {
                    streamSpeed = tick.Speed;
                    bool queueLive = state == State.InSession || state == State.Loading || (state == State.WaitingSnapshot && snapshotRequestSeen);
                    if (queueLive)
                    {
                        pendingCommands.Enqueue(new CommandOrderedMessage
                        {
                            Seq = -1,
                            Tick = boundary,
                            Kind = LocalSpeedKind,
                            Payload = new[] { tick.Speed },
                        });
                    }
                }
                break;
            }

            case CommandOrderedMessage ordered:
                MapAccess.NotePlayer(ordered.PlayerId);
                if (state == State.WaitingSnapshot && !snapshotRequestSeen)
                {
                    // Вошли без мира. Всё, что стоит в общем порядке до нашей просьбы, уже будет внутри снимка.
                    if (ordered.Kind == RequestSnapshotKind && ordered.PlayerId == PlayerId)
                    {
                        snapshotRequestSeen = true;
                        // Скорость в этой точке общего порядка — та, что у остальных при исполнении этой просьбы.
                        if (streamSpeed != 255) simSpeed = streamSpeed;
                        expectedSnapshotId = SnapshotIdFor(ordered);
                        pendingCommands.Clear();
                        TryLoadExpectedSnapshot();
                    }
                    break;
                }
                pendingCommands.Enqueue(ordered);
                break;

            case SnapshotChunkMessage chunk:
                OnSnapshotChunk(chunk);
                break;

            case NoticeMessage notice:
                OnNotice(notice);
                break;

            case PermissionsMessage permissions:
                MapAccess.OnPermissions(permissions);
                break;

            case CommandRejectedMessage rejected:
                TestAutomation.Note($"lockstep: command #{rejected.ClientSeq} REJECTED on map {rejected.MapId}: need {rejected.Required}, have {rejected.Had}");
                Messages.Message("RWMLWC: нет прав на это действие на этой карте", MessageTypeDefOf.RejectInput, false);
                break;

            case PlayersMessage players:
                RWMLWC.Client.SessionView.SessionUi.Receive(message);
                if (joinWorldCheckPending)
                {
                    joinWorldCheckPending = false;
                    CheckJoinWorld(players);
                }
                break;

            default:
                // Сообщения не про симуляцию (чат, состав сессии) — интерфейсу сессии (T-025, зона B).
                RWMLWC.Client.SessionView.SessionUi.Receive(message);
                break;
        }
    }

    /// <summary>Отправить серверу служебное сообщение (заявка на карту, выдача прав). Вне сессии — ничего.</summary>
    public static void SendRaw(Message message)
    {
        if (state == State.InSession)
        {
            connection?.Send(message);
        }
    }

    /// <summary>Отправить команду игрока серверу. Исполнится у всех, когда вернётся в общем порядке.</summary>
    /// <summary>Отправлено команд по видам (CommandKinds) с запуска игры — для сводок тестов и поиска повторов.</summary>
    public static readonly Dictionary<int, int> SentByKind = new Dictionary<int, int>();

    public static int SendCommand(int mapId, int kind, PermissionLevel required, byte[] payload)
    {
        IConnection? conn = connection;
        if (state != State.InSession || conn == null)
        {
            return -1;
        }
        if (MapAccess.MyLevel(mapId) < required)
        {
            // Сервер такую команду отклонит; не шлём и говорим игроку сразу.
            if (Current.ProgramState == ProgramState.Playing)
            {
                Messages.Message("RWMLWC: на этой карте у вас права «" + MapAccess.LevelLabel(MapAccess.MyLevel(mapId)) + "», для этого действия нужны «" + MapAccess.LevelLabel(required) + "»", MessageTypeDefOf.RejectInput, false);
            }
            return -1;
        }
        int clientSeq = nextClientSeq++;
        PlayerCommandsSent++;
        SentByKind.TryGetValue(kind, out int n);
        SentByKind[kind] = ++n;
        if (n == 500)
        {
            // Игрок столько одинаковых команд руками не отдаёт: скорее всего, интерфейс мода шлёт их каждый кадр.
            Log.Warning($"[RWMLWC] команд вида {kind} отправлено уже {n} — похоже на повтор каждый кадр. Откуда:\n{Environment.StackTrace}");
        }
        conn.Send(new CommandMessage
        {
            ClientSeq = clientSeq,
            MapId = mapId,
            Kind = kind,
            Required = required,
            Payload = payload,
        });
        return clientSeq;
    }

    // Команда с Tick = T исполняется, когда тик T завершён (TicksGame == T), до тика T+1.
    // ---- v14: хеш команд общего порядка (как в OpenTTD сверяют входы рядом с состоянием) ----
    private static ulong cmdHash = Fnv64.Create().Value;
    private static int cmdCount;

    /// <summary>С начала мира у всех одинаково: при Welcome и после загрузки общего снимка.</summary>
    private static void CmdHashReset()
    {
        cmdHash = Fnv64.Create().Value;
        cmdCount = 0;
    }

    private static void CmdHashAdd(CommandOrderedMessage c)
    {
        Fnv64 h = Fnv64.Create();
        h.Add(unchecked((int)(cmdHash >> 32)));
        h.Add(unchecked((int)cmdHash));
        h.Add(unchecked((int)c.Seq));
        h.Add(c.Tick);
        h.Add(c.PlayerId);
        h.Add(c.Kind);
        h.Add(c.MapId);
        h.Add(c.Payload.Length);
        foreach (byte b in c.Payload) h.Add(b);
        cmdHash = h.Value;
        cmdCount++;
    }

    /// <summary>Хеш и число исполненных команд с начала мира (для отчёта).</summary>
    public static string CmdDigest => $"cmds={cmdHash:X16};cmdCount={cmdCount}";

    private static void ExecuteDueCommands(TickManager tickManager)
    {
        simulationDepth++;
        try
        {
            ExecuteDueCommandsCore(tickManager);
        }
        finally
        {
            simulationDepth--;
        }
    }

    private static int heavyArm = -1;
    private static int heavyNext = -1;

    /// <summary>Метка heavymode=N: просить общий снимок каждые N тиков (проверка «сохранить → загрузить», SaveLoadCheck).</summary>
    private static void HeavyModeFrame(TickManager tickManager)
    {
        if (heavyArm < 0)
        {
            heavyArm = 0;
            string arm = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
            if (System.IO.File.Exists(arm))
                foreach (string l in System.IO.File.ReadAllLines(arm))
                    if (l.StartsWith("heavymode=") && int.TryParse(l.Substring(10).Trim(), out int n) && n > 0) heavyArm = n;
        }
        if (heavyArm <= 0 || state != State.InSession || connection == null) return;
        if (heavyNext < 0) heavyNext = tickManager.TicksGame + heavyArm;
        if (tickManager.TicksGame < heavyNext) return;
        heavyNext = tickManager.TicksGame + heavyArm;
        TestAutomation.Note($"heavymode: asking for a common snapshot at tick {tickManager.TicksGame}");
        connection.Send(new CommandMessage
        {
            ClientSeq = nextClientSeq++,
            MapId = ProtocolIds.WorldMapId,
            Kind = RequestSnapshotKind,
            Required = PermissionLevel.Observer,
        });
    }

    /// <summary>
    /// v19: попросить всех взять мой мир (общий снимок от меня). Для правок вне симуляции, которые нельзя передать
    /// командой (редактор пешек). Вне сессии — ничего.
    /// </summary>
    public static void ShareMyWorld(string why)
    {
        if (state != State.InSession || connection == null) return;
        TestAutomation.Note("share world: " + why);
        Log.Message("[RWMLWC] мир раздаётся остальным игрокам: " + why);
        connection.Send(new CommandMessage
        {
            ClientSeq = nextClientSeq++,
            MapId = ProtocolIds.WorldMapId,
            Kind = ProtocolIds.ShareWorldKind,
            Required = PermissionLevel.Observer,
        });
    }

    private static void ExecuteDueCommandsCore(TickManager tickManager)
    {
        while (pendingCommands.Count > 0 && pendingCommands.Peek().Tick <= tickManager.TicksGame && state == State.InSession)
        {
            CommandOrderedMessage command = pendingCommands.Dequeue();
            CmdHashAdd(command);
            if (command.Kind == LocalSpeedKind)
            {
                ApplySimSpeed(tickManager, command.Payload.Length > 0 ? command.Payload[0] : (byte)0);
                continue;
            }
            if (command.Kind == RequestSnapshotKind)
            {
                // Раздельный счёт колоний (T-056): полного мира нет ни у кого — снимок собирается из частей
                // (SplitColonies). Лечебный снимок сервера (игрок 0) тоже собирается так.
                BeginSnapshotRound(command);
                continue; // состояние сменилось: цикл остановится, остальные команды — после загрузки
            }
            if (command.Kind == ProtocolIds.SaveWorldSnapshotKind)
            {
                SaveWorldForServer(command); // v4: автосохранение — отдающий шлёт мир серверу, остальные пропускают
                continue;
            }
            if (command.Kind == ProtocolIds.PlayerPresenceKind)
            {
                // v7 (T-032, T-072): «игрок в сети / не в сети» — состояние игры в сейве, у всех на одном тике.
                (int playerId, bool online)? presence = RWMLWC.Shared.Protocol.PlayerPresence.Decode(command.Payload);
                if (presence.HasValue)
                {
                    RWMLWC.Client.Maps.PlayerPresence.Component?.Apply(presence.Value.playerId, presence.Value.online);
                    SplitColonies.OnPresence(presence.Value.playerId, presence.Value.online);
                    ModConfigSync.OnPresence(presence.Value.playerId, presence.Value.online,
                        RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers() ?? System.Linq.Enumerable.Empty<int>());
                }
                continue;
            }
            if (command.Kind == ModConfigSync.Kind)
            {
                ModConfigSync.Execute(command.PlayerId, command.Payload);
                CommandBus.CountHandledOutside(command.PlayerId == PlayerId);
                continue; // состояния игры не меняет
            }
            if (command.Tick < tickManager.TicksGame)
            {
                // Сервер обещает прислать команду раньше разрешения на следующий тик; сюда попадать не должны.
                TestAutomation.Note($"lockstep: command #{command.Seq} is LATE: tick {command.Tick}, game {tickManager.TicksGame}");
            }
            CommandBus.Execute(command);
        }
    }

    // ---------- сообщения сервера игроку; расхождение ----------

    /// <summary>
    /// Код Notice «состояния игроков разошлись» (T-034). В NoticeCode его пока нет — предложение
    /// агенту B (КОНТРАКТ); число выбрано следующим свободным. Пока сервер его не шлёт, код не срабатывает.
    /// </summary>
    public const ushort NoticeDesync = 3;

    private static readonly Stopwatch resyncClock = new Stopwatch();

    /// <summary>Сколько раз этот клиент запускал общую перезагрузку из-за расхождения.</summary>
    public static int ResyncsStarted { get; private set; }

    /// <summary>Тик и реальное время (Time.realtimeSinceStartup) последнего расхождения; -1 — не было. Для панели RWMLWC.</summary>
    public static int LastDesyncTick { get; private set; } = -1;

    /// <summary>Тик проверки хешей из последнего уведомления о расхождении; -1 — нет.</summary>
    public static int DesyncHashTick { get; private set; } = -1;
    public static float LastDesyncAt { get; private set; } = -1f;

    private static void OnNotice(NoticeMessage notice)
    {
        TestAutomation.Note($"lockstep: notice {(ushort)notice.Code}: {notice.Text}");
        if (notice.Code == NoticeCode.Kicked)
        {
            RWMLWC.Client.Net.Reconnect.Kicked = true;
        }
        if (notice.Code == NoticeCode.SnapshotTakeOver)
        {
            TakeOverWorldSending(notice.Text);
            return;
        }
        if ((ushort)notice.Code != NoticeDesync)
        {
            if (Current.ProgramState == ProgramState.Playing)
            {
                Messages.Message("RWMLWC: " + notice.Text, MessageTypeDefOf.CautionInput, false);
            }
            return;
        }
        // Лечение расхождения (v4): общий снимок заказывает сам сервер, назначая отдающего; клиент только сообщает.
        if (state != State.InSession || (resyncClock.IsRunning && resyncClock.ElapsedMilliseconds < 10_000))
        {
            return;
        }
        resyncClock.Restart();
        ResyncsStarted++;
        LastDesyncTick = Find.TickManager?.TicksGame ?? 0;
        // Тик проверки, на котором сервер увидел разницу («карта 0 тик 406620: …»): отчёт кладёт разбивку пешек за него.
        System.Text.RegularExpressions.Match hashTick = System.Text.RegularExpressions.Regex.Match(notice.Text, @"тик (\d+)");
        DesyncHashTick = hashTick.Success && int.TryParse(hashTick.Groups[1].Value, out int ht) ? ht : -1;
        LastDesyncAt = UnityEngine.Time.realtimeSinceStartup;
        TestAutomation.Note("lockstep: desync reported, the server orders a common snapshot");
        ReplayRecorder.Save(notice.Text); // отрезок до расхождения — для повтора у себя (ReplayPlayer)
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("dropbase=1") && PlayerId == 2)
        {
            TestAutomation.Note("test: dropbase=1 — base snapshot forgotten");
            ClearBase(); // проверка: разница без основы → переподключение за целым миром
        }
        // Отчёт с разбором хеша до перезагрузки: по отчётам двух игроков видно, какая часть разошлась.
        RWMLWC.Client.SessionView.BugReport.OnDesync(Find.TickManager?.TicksGame ?? 0);
        RWMLWC.Client.World.CaravanSelfTest.OnDesyncNotice();
        RoomStateProbe.OnDesyncNotice();
        if (Current.ProgramState == ProgramState.Playing)
        {
            Messages.Message("RWMLWC: игра разошлась между игроками — перезагружаем общий снимок", MessageTypeDefOf.CautionInput, false);
        }
    }

    /// <summary>
    /// Вошедший игрок берёт мир тех, кто уже в игре (как в RimWorld Multiplayer: вошедший всегда загружает мир хоста).
    /// Свой сейв на том же тике — не тот же мир: моды при загрузке добавляют фракции и поселения со случайностью,
    /// которую засеянный Rand загрузки не покрывает (сборка 145 модов, t091–t092: 267 и 271 объект мира из одного
    /// файла). Раньше такой игрок оставался со своим миром, и первая же сверка хешей кончалась общей перезагрузкой.
    ///
    /// Свой мир оставляет первый в сессии и хозяин сессии из игры (его мир — источник). Остальные сразу просят общий
    /// снимок: все загружают один и тот же снимок, и сверка хешей начинается с одинаковых миров.
    /// </summary>
    private static void CheckJoinWorld(PlayersMessage players)
    {
        bool othersOnline = false;
        foreach (PlayerInfo p in players.Players)
        {
            if (p.PlayerId != PlayerId && p.Online)
            {
                othersOnline = true;
                break;
            }
        }
        if (!othersOnline || IsSnapshotSender)
        {
            TestAutomation.Note($"lockstep: joined with own world, keeping it (others online={othersOnline}, sender={IsSnapshotSender})");
            return;
        }
        TestAutomation.Note("lockstep: joined with own world while others play: requesting the common snapshot");
        RequestCommonSnapshot();
    }

    /// <summary>
    /// Попросить общий снимок: в общем порядке все клиенты с миром остановятся, отдающий снимет мир,
    /// и все загрузят его (то же, что при входе игрока и при лечении расхождения).
    /// </summary>
    public static void RequestCommonSnapshot()
    {
        connection?.Send(new CommandMessage
        {
            ClientSeq = nextClientSeq++,
            MapId = ProtocolIds.WorldMapId,
            Kind = RequestSnapshotKind,
            Required = PermissionLevel.Observer,
        });
    }

    // ---------- снимок мира: вход в идущую игру ----------

    // Снимок опознаётся номером команды-просьбы в общем порядке: так нельзя принять снимок, снятый раньше просьбы.
    private static int SnapshotIdFor(CommandOrderedMessage request) => unchecked((int)(request.Seq & 0x7FFFFFFF));

    // Все клиенты с миром приходят сюда в одной и той же точке общего порядка.
    private static void BeginSnapshotRound(CommandOrderedMessage request)
    {
        TickManager tickManager = Find.TickManager;
        RWMLWC.Client.Input.ClipboardSync.Reset(); // у всех в одной точке: у входящего буферы пусты
        expectedSnapshotId = SnapshotIdFor(request);
        snapshotRequestSeen = true;
        // Надпись для тех, кто перезагрузку не вызывал (SyncCurtain): кто входит — или лечение расхождения.
        curtainText = request.PlayerId > 0 && request.PlayerId != PlayerId
            ? $"{RWMLWC.Client.SessionView.SessionUi.NameOf(request.PlayerId)} подключается — синхронизация мира…"
            : "Синхронизация мира…";
        // На время перезагрузки просим паузу; после загрузки каждый вернёт скорость, что была в мире на момент снимка.
        RequestSpeed(0);
        state = State.WaitingSnapshot;
        HashRecorder.Instance?.SuspendForSnapshotReload();
        // Ради кого перезагрузка: входящий, гость, включивший режим (у всех одинаково — номер из команды).
        SplitColonies.RoundPlayer = request.PlayerId > 0 ? request.PlayerId : 0;
        if (!IAmWorldSender(request))
        {
            TestAutomation.Note($"lockstep: player {request.PlayerId} asked for a snapshot at tick {tickManager.TicksGame}; waiting for it");
            if (PerMapSim.Split && connection != null && SplitColonies.ShouldSendBundle())
            {
                SplitColonies.SendBundle(connection, SplitColonies.BundleId(expectedSnapshotId), tickManager.TicksGame);
            }
            TryLoadExpectedSnapshot(); // куски могли прийти раньше
            return;
        }
        if (connection == null)
        {
            return;
        }
        if (!PerMapSim.Split)
        {
            // v13: снимок сжимается и шлётся в фоне (разница с общей основой, если сервер её назвал); сами сразу грузимся.
            SaveLoadCheck.Before(tickManager.TicksGame); // проверка «сохранить → загрузить»: сравним после загрузки
            byte[] raw = GameSnapshot.TakeRaw(out GameSnapshot.Stats rawStats);
            int tick = tickManager.TicksGame;
            SendSnapshotInBackground(expectedSnapshotId, raw, tick, WorldSnapshotOrder.BaseSnapshotId(request.Payload),
                $"snapshot for player {request.PlayerId} at tick {tick}: save={rawStats.saveMs} ms, raw={raw.Length} bytes");
            SetBase(expectedSnapshotId, raw);
            state = State.Loading;
            gameLoadedPending = false;
            RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(true, curtainText, () => GameSnapshot.ApplyRaw(raw));
            return;
        }
        ClearBase();
        byte[] packed = GameSnapshot.Take(out GameSnapshot.Stats stats);
        {
            // Сборка: ждём сейвы владельцев в сети (Frame → ComposeTick), потом шлём и загружаем.
            compose = new Composition
            {
                snapshotId = expectedSnapshotId,
                bundleId = SplitColonies.BundleId(expectedSnapshotId),
                packed = packed,
                tick = tickManager.TicksGame,
                expected = SplitColonies.ExpectedBundles(SplitColonies.RoundPlayer),
                started = Stopwatch.StartNew(),
                autosave = false,
                label = $"snapshot for player {request.PlayerId}",
            };
            TestAutomation.Note($"split: composing snapshot {expectedSnapshotId} at tick {compose.tick}, waiting bundles from [{string.Join(",", compose.expected)}]");
            ComposeTick();
            return;
        }
    }

    /// <summary>
    /// Отдающий мир ушёл, сервер назначил нас (v11): мы стоим в той же точке общего порядка, что и при заказе снимка
    /// (ждём его, ничего не исполняя), поэтому снимаем свой мир, шлём его с тем же номером и загружаем сами, как отдающий.
    /// </summary>
    private static void TakeOverWorldSending(string text)
    {
        TickManager? tickManager = Find.TickManager;
        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id)
            || state != State.WaitingSnapshot || id != expectedSnapshotId || tickManager == null || connection == null
            || Current.ProgramState != ProgramState.Playing || PerMapSim.Split)
        {
            TestAutomation.Note($"lockstep: take over snapshot {text}: not possible here (state={state}, expected={expectedSnapshotId})");
            return;
        }
        byte[] raw = GameSnapshot.TakeRaw(out GameSnapshot.Stats stats);
        SendSnapshotInBackground(expectedSnapshotId, raw, tickManager.TicksGame, 0, $"took over snapshot {id} at tick {tickManager.TicksGame}: save={stats.saveMs} ms");
        Log.Message("[RWMLWC] игрок, отдававший мир, вышел — мир отдаём мы");
        SetBase(expectedSnapshotId, raw);
        state = State.Loading;
        gameLoadedPending = false;
        RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(true, curtainText, () => GameSnapshot.ApplyRaw(raw));
    }

    /// <summary>
    /// Отдаю ли мир по этой команде: v4 — номер в <c>Payload</c> (назначил сервер по пингу); без назначения
    /// (сервер v3) — прежнее правило: хост сессии в игре или ключ теста.
    /// </summary>
    private static bool IAmWorldSender(CommandOrderedMessage command)
    {
        int? assigned = WorldSnapshotOrder.Sender(command.Payload);
        return assigned.HasValue ? assigned.Value == PlayerId : IsSnapshotSender;
    }

    /// <summary>Куски мира на сервер (формат — байт <see cref="SnapshotFormat"/> и сжатый снимок). Возвращает число кусков.</summary>
    private static int SendWorldChunks(int snapshotId, byte[] packed, int tick)
    {
        byte[] data = new byte[packed.Length + 1];
        data[0] = SnapshotFormat;
        Buffer.BlockCopy(packed, 0, data, 1, packed.Length);
        return SendWorldData(snapshotId, data, tick);
    }

    // ---------- v13: основа и разница снимков ----------

    private const byte DeltaSnapshotFormat = 2;

    /// <summary>Последний общий снимок, загруженный этим клиентом (как у всех): основа для разницы.</summary>
    private static int baseSnapshotId;
    private static byte[]? baseRaw;
    private static ulong baseHash;

    private static void SetBase(int id, byte[] raw)
    {
        baseSnapshotId = id;
        baseRaw = raw;
        baseHash = SnapshotDelta.Hash(raw);
    }

    private static void ClearBase()
    {
        baseSnapshotId = 0;
        baseRaw = null;
        baseHash = 0;
    }

    /// <summary>Итог фоновой отправки — в журнал из главного потока (Pump).</summary>
    private static volatile string? snapshotSentNote;

    /// <summary>
    /// Сжать (Brotli 5) и отправить снимок в фоне: разницу с основой, если её назвал сервер и она есть у нас, иначе весь мир.
    /// Раньше сжатие (уровень 1) шло в кадре; разница в ~10 раз меньше полного снимка (мир сборки: ~0,5 МиБ против 5,6–6,3).
    /// </summary>
    private static void SendSnapshotInBackground(int id, byte[] raw, int tick, int wantBase, string label)
    {
        int haveBase = baseSnapshotId;
        byte[]? oldBase = baseRaw;
        ulong oldHash = baseHash;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                byte[] data;
                string kind;
                if (wantBase > 0 && wantBase == haveBase && oldBase != null)
                {
                    byte[] packedDelta = GameSnapshot.Pack(SnapshotDelta.Make(oldBase, raw), 5);
                    data = new byte[1 + 4 + 8 + 8 + packedDelta.Length];
                    data[0] = DeltaSnapshotFormat;
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), wantBase);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(5), oldHash);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(13), SnapshotDelta.Hash(raw));
                    Buffer.BlockCopy(packedDelta, 0, data, 21, packedDelta.Length);
                    kind = $"delta vs {wantBase}";
                }
                else
                {
                    byte[] packed = GameSnapshot.Pack(raw, 5);
                    data = new byte[packed.Length + 1];
                    data[0] = SnapshotFormat;
                    Buffer.BlockCopy(packed, 0, data, 1, packed.Length);
                    kind = wantBase > 0 ? $"full (base {wantBase} wanted, have {haveBase})" : "full";
                }
                long packMs = sw.ElapsedMilliseconds;
                int count = SendWorldData(id, data, tick);
                snapshotSentNote = $"lockstep: {label}, {kind}, {data.Length} bytes, pack={packMs} ms (background), {count} chunks sent";
            }
            catch (Exception ex)
            {
                snapshotSentNote = "lockstep: snapshot send FAILED: " + ex;
            }
        });
    }

    /// <summary>Снимок-разница: [2][int32 основа][uint64 хеш основы][uint64 хеш результата][Brotli разницы].</summary>
    private static void LoadDeltaSnapshot(byte[] data)
    {
        if (data.Length < 22)
        {
            Disconnect("снимок-разница повреждён");
            return;
        }
        int wantBase = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(1));
        ulong wantHash = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(5));
        ulong resultHash = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(13));
        if (PerMapSim.Split || baseRaw == null || baseSnapshotId != wantBase || baseHash != wantHash)
        {
            TestAutomation.Note($"lockstep: delta snapshot {expectedSnapshotId} needs base {wantBase}, have {baseSnapshotId} — reconnecting for the whole world");
            Disconnect("нет общего снимка для разницы — переподключение за целым миром");
            return;
        }
        byte[] packed = new byte[data.Length - 21];
        Buffer.BlockCopy(data, 21, packed, 0, packed.Length);
        var sw = Stopwatch.StartNew();
        byte[] raw;
        try
        {
            raw = SnapshotDelta.Apply(baseRaw, GameSnapshot.Unpack(packed));
        }
        catch (Exception ex)
        {
            TestAutomation.Note("lockstep: delta snapshot apply FAILED: " + ex.Message);
            Disconnect("снимок-разница не применился");
            return;
        }
        if (SnapshotDelta.Hash(raw) != resultHash)
        {
            TestAutomation.Note("lockstep: delta snapshot result hash mismatch");
            Disconnect("снимок-разница дал не тот мир");
            return;
        }
        TestAutomation.Note($"lockstep: snapshot {expectedSnapshotId} received as delta vs {wantBase}, {data.Length} bytes, rebuilt {raw.Length} bytes in {sw.ElapsedMilliseconds} ms; loading");
        SetBase(expectedSnapshotId, raw);
        state = State.Loading;
        gameLoadedPending = false;
        bool inGame = Current.Game != null && Current.ProgramState == ProgramState.Playing;
        RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(inGame, curtainText, () =>
        {
            try
            {
                GameSnapshot.ApplyRaw(raw);
            }
            catch (Exception ex)
            {
                TestAutomation.Note("lockstep: snapshot load FAILED: " + ex);
                Disconnect("снимок не загрузился");
            }
        });
    }

    private static int SendWorldData(int snapshotId, byte[] data, int tick)
    {
        IConnection? conn = connection;
        if (conn == null)
        {
            return 0;
        }
        int count = (data.Length + SnapshotChunkPayload - 1) / SnapshotChunkPayload;
        for (int i = 0; i < count; i++)
        {
            int offset = i * SnapshotChunkPayload;
            int length = Math.Min(SnapshotChunkPayload, data.Length - offset);
            byte[] part = new byte[length];
            Buffer.BlockCopy(data, offset, part, 0, length);
            conn.Send(new SnapshotChunkMessage
            {
                SnapshotId = snapshotId,
                MapId = ProtocolIds.WorldMapId,
                Tick = tick,
                ChunkIndex = i,
                ChunkCount = count,
                Data = part,
            });
        }
        return count;
    }

    // ---------- раздельный счёт колоний: сборка полного сейва (SplitColonies) ----------

    private sealed class Composition
    {
        public int snapshotId;
        public int bundleId;
        public byte[] packed = Array.Empty<byte>();
        public int tick;
        public HashSet<int> expected = new HashSet<int>();
        public Stopwatch started = new Stopwatch();
        public bool autosave;
        public string label = "";
    }

    private static Composition? compose;

    /// <summary>Сколько ждать сейвы владельцев. Дольше — снимок не собирается (неполный мир никому не уходит).</summary>
    private const int ComposeTimeoutMs = 90_000;

    private static void ComposeTick()
    {
        Composition? c = compose;
        if (c == null)
        {
            return;
        }
        Dictionary<int, byte[]> bundles = SplitColonies.BundlesFor(c.bundleId);
        bool all = c.expected.All(bundles.ContainsKey);
        if (!all && c.started.ElapsedMilliseconds < ComposeTimeoutMs)
        {
            return;
        }
        compose = null;
        SplitColonies.ForgetBundles(c.bundleId);
        if (!all)
        {
            string missing = string.Join(",", c.expected.Where(p => !bundles.ContainsKey(p)));
            TestAutomation.Note($"split: {c.label}: no bundle from [{missing}] in {ComposeTimeoutMs} ms — not composed");
            if (c.autosave)
            {
                return; // неполный мир на сервер не уходит; следующее автосохранение попробует снова
            }
            // Перезагрузка ждать не может: колонии молчащих берутся из последней копии (как у ушедшего владельца).
        }
        byte[] full;
        try
        {
            full = SplitColonies.Compose(c.packed, bundles, c.tick, out string report);
            TestAutomation.Note($"split: {c.label} composed at tick {c.tick} in {c.started.ElapsedMilliseconds} ms: {report}");
        }
        catch (Exception ex)
        {
            TestAutomation.Note($"split: {c.label} compose FAILED: {ex}");
            Log.Error("[RWMLWC] сборка общего снимка: " + ex);
            if (!c.autosave)
            {
                Disconnect("сборка общего снимка не удалась");
            }
            return;
        }
        int count = SendWorldChunks(c.snapshotId, full, c.tick);
        if (c.autosave)
        {
            TestAutomation.Note($"lockstep: {c.label} at tick {c.tick}: composed world, {count} chunks sent to the server");
            GameSnapshot.KeepAutosave(GameSnapshot.Unpack(full));
            return;
        }
        TestAutomation.Note($"lockstep: {c.label} at tick {c.tick}: composed world, {count} chunks sent; reloading it here too");
        state = State.Loading;
        gameLoadedPending = false;
        RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(true, curtainText, () => GameSnapshot.Apply(SplitColonies.StripForeignMaps(full)));
    }

    /// <summary>
    /// v4, автосохранение: сервер поставил в общий порядок «сохранить мир». Отдающий снимает мир и шлёт серверу;
    /// никто ничего не перезагружает, игра не останавливается.
    /// </summary>
    private static void SaveWorldForServer(CommandOrderedMessage command)
    {
        if (!IAmWorldSender(command))
        {
            if (PerMapSim.Split && connection != null && SplitColonies.ShouldSendBundle())
            {
                SplitColonies.SendBundle(connection, SplitColonies.BundleId(WorldSnapshotOrder.SnapshotId(command.Seq)), Find.TickManager.TicksGame);
            }
            return;
        }
        int tick = Find.TickManager.TicksGame;
        TestAutomation.Note($"lockstep: autosave #{command.Seq} at tick {tick}: taking world snapshot");
        byte[] packed = GameSnapshot.Take(out GameSnapshot.Stats stats);
        if (!PerMapSim.Split)
        {
            GameSnapshot.KeepAutosave(); // при раздельном счёте — собранный мир, когда соберётся (ComposeTick)
        }
        if (PerMapSim.Split)
        {
            compose = new Composition
            {
                snapshotId = WorldSnapshotOrder.SnapshotId(command.Seq),
                bundleId = SplitColonies.BundleId(WorldSnapshotOrder.SnapshotId(command.Seq)),
                packed = packed,
                tick = tick,
                expected = SplitColonies.ExpectedBundles(0),
                started = Stopwatch.StartNew(),
                autosave = true,
                label = $"autosave #{command.Seq}",
            };
            TestAutomation.Note($"split: composing autosave #{command.Seq} at tick {tick}, waiting bundles from [{string.Join(",", compose.expected)}]");
            ComposeTick();
            return;
        }
        TestAutomation.Note($"lockstep: autosave #{command.Seq}: snapshot taken, sending {packed.Length} bytes");
        int count = SendWorldChunks(WorldSnapshotOrder.SnapshotId(command.Seq), packed, tick);
        TestAutomation.Note($"lockstep: autosave #{command.Seq} at tick {tick}: {stats}, {count} chunks sent to the server");
    }

    // Куски копятся при любом состоянии: отстающий клиент может получить их раньше, чем дойдёт до просьбы в общем порядке.
    private static void OnSnapshotChunk(SnapshotChunkMessage chunk)
    {
        if (chunk.MapId == ProtocolIds.BugReportMapId)
        {
            RWMLWC.Client.SessionView.BugReport.OnForwardedChunk(chunk); // v14: отчёт другого игрока, переслал сервер
            return;
        }
        if (chunk.MapId <= SplitColonies.BundleMapBase)
        {
            SplitColonies.OnBundleChunk(chunk); // сейв владельца для сборки (раздельный счёт колоний)
            ComposeTick();
            return;
        }
        if (chunk.MapId != ProtocolIds.WorldMapId)
        {
            return; // пересылка одной карты — T-034
        }
        if (!incomingSnapshots.TryGetValue(chunk.SnapshotId, out byte[]?[]? parts) || parts.Length != chunk.ChunkCount)
        {
            parts = new byte[]?[chunk.ChunkCount];
            incomingSnapshots[chunk.SnapshotId] = parts;
        }
        parts[chunk.ChunkIndex] = chunk.Data;
        lastChunkClock.Restart();
        TryLoadExpectedSnapshot();
    }

    private static string curtainText = "Синхронизация мира…";

    private static readonly Stopwatch lastChunkClock = new Stopwatch();

    /// <summary>
    /// Ход загрузки мира, которого ждёт этот клиент: (получено кусков, всего кусков, получено байт); null — снимок не
    /// ждём. Всего 0 — передача ещё не началась (отдающий снимает мир).
    /// </summary>
    public static (int got, int total, long bytes)? SnapshotProgress
    {
        get
        {
            if (state != State.WaitingSnapshot) return null;
            if (expectedSnapshotId < 0 || !incomingSnapshots.TryGetValue(expectedSnapshotId, out byte[]?[]? parts)) return (0, 0, 0);
            int got = 0;
            long bytes = 0;
            foreach (byte[]? p in parts)
                if (p != null) { got++; bytes += p.Length; }
            return (got, parts.Length, bytes);
        }
    }

    /// <summary>Сколько секунд не приходило ни одного куска мира (для подсказки «передача остановилась»).</summary>
    public static double SecondsSinceChunk => lastChunkClock.IsRunning ? lastChunkClock.Elapsed.TotalSeconds : 0;

    /// <summary>Текст и доля для полосы загрузки мира; null — мир не загружается.</summary>
    public static (string text, float fraction)? SnapshotProgressLine()
    {
        if (state == State.Loading) return ("Мир получен, игра загружает его…", 1f);
        if (SnapshotProgress is not { } p) return null;
        if (p.total == 0) return ("Жду мир: игрок, который его отдаёт, сохраняет игру…", 0f);
        string line = $"Получение мира: {p.got} из {p.total} частей ({p.bytes / 1048576.0:0.0} МБ)";
        if (p.got < p.total && SecondsSinceChunk > 20) line += $" — нет данных {SecondsSinceChunk:0} с";
        return (line, p.got / (float)p.total);
    }

    private static void TryLoadExpectedSnapshot()
    {
        if (state != State.WaitingSnapshot || expectedSnapshotId < 0
            || !incomingSnapshots.TryGetValue(expectedSnapshotId, out byte[]?[]? parts))
        {
            return;
        }
        int total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            byte[]? part = parts[i];
            if (part == null)
            {
                return; // ещё не все куски
            }
            total += part.Length;
        }
        byte[] data = new byte[total];
        int offset = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            byte[] part = parts[i]!;
            Buffer.BlockCopy(part, 0, data, offset, part.Length);
            offset += part.Length;
        }
        incomingSnapshots.Clear();
        if (data.Length >= 2 && data[0] == DeltaSnapshotFormat)
        {
            LoadDeltaSnapshot(data);
            return;
        }
        if (data.Length < 2 || data[0] != SnapshotFormat)
        {
            TestAutomation.Note("lockstep: snapshot has unknown format " + (data.Length > 0 ? data[0].ToString() : "empty"));
            Disconnect("неизвестный формат снимка");
            return;
        }
        byte[] packed = new byte[data.Length - 1];
        Buffer.BlockCopy(data, 1, packed, 0, packed.Length);
        TestAutomation.Note($"lockstep: snapshot {expectedSnapshotId} received, {data.Length} bytes; loading");
        if (!PerMapSim.Split)
        {
            byte[] fullRaw = GameSnapshot.Unpack(packed);
            SetBase(expectedSnapshotId, fullRaw);
            state = State.Loading;
            gameLoadedPending = false;
            bool inGameFull = Current.Game != null && Current.ProgramState == ProgramState.Playing;
            RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(inGameFull, curtainText, () =>
            {
                try
                {
                    GameSnapshot.ApplyRaw(fullRaw);
                }
                catch (Exception ex)
                {
                    TestAutomation.Note("lockstep: snapshot load FAILED: " + ex);
                    Disconnect("снимок не загрузился");
                }
            });
            return;
        }
        ClearBase();
        state = State.Loading;
        gameLoadedPending = false;
        // Игрок, уже бывший в игре, видит застывший кадр; входящий из меню — обычный экран загрузки.
        bool inGame = Current.Game != null && Current.ProgramState == ProgramState.Playing;
        RWMLWC.Client.SessionView.SyncCurtain.BeforeReload(inGame, curtainText, () =>
        {
            try
            {
                GameSnapshot.Apply(SplitColonies.StripForeignMaps(packed));
            }
            catch (Exception ex)
            {
                TestAutomation.Note("lockstep: snapshot load FAILED: " + ex);
                Disconnect("снимок не загрузился");
            }
        });
    }

    // Первый кадр после загрузки снимка: все GameComponent.LoadedGame уже отработали.
    /// <summary>Повтор (ReplayPlayer): загрузить основу; состояние сессии поставит FinishSnapshotLoad из файла.</summary>
    internal static void BeginReplayLoad(IConnection conn, byte[] raw, int snapshotId, uint seed)
    {
        // Как в игре: снимок загружается, когда режим сессии уже включён (раздельный Rand карт, зерно сессии).
        sessionSeed = seed;
        SimSession.Begin(seed);
        connection = conn;
        state = State.Loading;
        gameLoadedPending = false;
        expectedSnapshotId = snapshotId;
        SetBase(snapshotId, raw);
        GameSnapshot.ApplyRaw(raw);
    }

    private static void FinishReplayLoad(TickManager tickManager, ReplayFile f)
    {
        gameLoadedPending = false;
        PlayerId = f.PlayerId;
        sessionSeed = f.SessionSeed;
        SimSession.Begin(sessionSeed);
        VirtualUi.Reset();
        pendingCommands.Clear();
        foreach (byte[] b in f.InitialQueue)
            if (ProtocolCodec.DecodeBody(b) is CommandOrderedMessage c) pendingCommands.Enqueue(c);
        tickUpTo = f.TickUpTo;
        streamSpeed = f.StreamSpeed;
        serverSpeed = f.StreamSpeed;
        simSpeedFromNextTick = false;
        snapshotRequestSeen = true;
        state = State.InSession;
        CmdHashReset();
        ApplySimSpeed(tickManager, f.SimSpeed);
        TestAutomation.Note($"replay: base loaded, tick {tickManager.TicksGame}, tickUpTo {tickUpTo}, queue {pendingCommands.Count}, speed {f.SimSpeed}/{f.StreamSpeed}");
        ReplayPlayer.Release();
    }

    private static void FinishSnapshotLoad(TickManager tickManager)
    {
        if (ReplayPlayer.File0 is { } replayFile)
        {
            FinishReplayLoad(tickManager, replayFile);
            return;
        }
        gameLoadedPending = false;
        RWMLWC.Client.SessionView.SyncCurtain.AfterReload();
        SimSession.Begin(sessionSeed);
        VirtualUi.Reset();
        state = State.InSession;
        holdClock.Restart();
        connection?.Send(new SnapshotAppliedMessage { SnapshotId = expectedSnapshotId, Tick = tickManager.TicksGame });
        TestAutomation.Note($"lockstep: snapshot loaded, tick {tickManager.TicksGame}, serverTick={tickUpTo}, perMapSim={PerMapSim.Enabled}");
        CmdHashReset();
        SaveLoadCheck.After(tickManager.TicksGame);
        LocalLetterDismiss.AfterSnapshotLoad();
        RWMLWC.Client.SessionView.BugReport.SendDeferred(); // отчёт о расхождении — после перезагрузки, не вместо снимка
        // Скорость — та, что была в мире на момент снимка; на паузе остаёмся на паузе, пока кто-то её не снимет.
        // Но паузу, которую держало окно (принудительная пауза: «Разделить караван», торговля…), загрузка не
        // наследует: окна старой игры больше нет, а пауза осталась бы у всех, пока кто-то не снимет её руками
        // (найдено владельцем в прогоне tstad7). Тогда просим скорость, что была до окна.
        sentSpeed = -1;
        int restore = (int)tickManager.CurTimeSpeed;
        if (forcePauseActive)
        {
            if (restore == 0 && speedBeforeForcePause > 0)
            {
                restore = speedBeforeForcePause;
            }
            forcePauseActive = false;
            TestAutomation.Note($"lockstep: window pause dropped after reload, speed {restore}");
        }
        RequestSpeed(restore);
        // Скорость симуляции — та, что была в общем порядке в точке снимка (у всех одна); дальнейшие смены уже
        // стоят в очереди за ней. Раньше бралась последняя пришедшая от сервера — у игроков она могла быть разной.
        ApplySimSpeed(tickManager, simSpeed);
        // Новый отрезок записи для повтора: основа — этот снимок, состояние клиента — как сейчас.
        if (baseRaw != null && !PerMapSim.Split)
            ReplayRecorder.Begin(new ReplayFile
            {
                PlayerId = PlayerId, SessionSeed = sessionSeed, BaseTick = tickManager.TicksGame, BaseSnapshotId = baseSnapshotId,
                TickUpTo = tickUpTo, StreamSpeed = streamSpeed, SimSpeed = simSpeed,
            }, baseRaw, pendingCommands);
        else
            ReplayRecorder.Stop();
    }

    /// <summary>Поставить скорость симуляции (и видимую скорость игры) мимо сеттера: он шлёт просьбу серверу.</summary>
    private static void ApplySimSpeed(TickManager tickManager, byte speed)
    {
        simSpeed = speed;
        if (curTimeSpeedRef(tickManager) == (TimeSpeed)speed)
        {
            return;
        }
        applyingServerSpeed = true;
        try
        {
            curTimeSpeedRef(tickManager) = (TimeSpeed)speed;
        }
        finally
        {
            applyingServerSpeed = false;
        }
    }

    // ---- ровный темп (как в RimWorld Multiplayer): тики по скорости игры, с небольшим запасом от разрешённых ----
    private static double paceBudget;
    private static int pacingArm = -1;

    /// <summary>Запас тиков до TickUpTo, мс игры: перекрывает неровную доставку сообщений сервера через интернет.</summary>
    private const double PaceBufferMs = 60;

    /// <summary>Отстали больше чем на столько мс игры (загрузка, рывок сети) — догоняем без темпа, как раньше.</summary>
    private const double CatchUpMs = 400;

    /// <summary>
    /// Сколько тиков выполнить в этом кадре. Раньше клиент выполнял все разрешённые сразу: при неровной доставке
    /// (замер: задержка 50 мс ± 40 мс) треть кадров была без тиков, а потом до 23 тиков за кадр — мир дёргался.
    /// Теперь тики идут со скоростью игры, а темп чуть ускоряется или замедляется, чтобы запас держался около
    /// PaceBufferMs. Пауза сервера, большое отставание и метка nopacing=1 — все разрешённые тики сразу.
    /// </summary>
    private static int TicksAllowedThisFrame(TickManager tickManager)
    {
        int backlog = tickUpTo - tickManager.TicksGame;
        double rate = 60.0 * FramePacingStats.Multiplier(simSpeed);
        if (pacingArm < 0) pacingArm = RWMLWC.Client.World.CaravanSelfTest.ArmKey("nopacing=1") ? 0 : 1;
        if (pacingArm == 0 || rate <= 0 || backlog > rate * CatchUpMs / 1000.0)
        {
            paceBudget = 0;
            return backlog;
        }
        double buffer = Math.Max(2.0, rate * PaceBufferMs / 1000.0);
        double k = Math.Max(0.5, Math.Min(2.0, 1.0 + 0.5 * (backlog - buffer) / buffer));
        paceBudget += UnityEngine.Time.unscaledDeltaTime * rate * k;
        int run = Math.Min(backlog, (int)paceBudget);
        paceBudget -= run;
        // Не копить долг: кадр без разрешённых тиков не даёт права на рывок потом.
        if (paceBudget > 1.0) paceBudget = 1.0;
        return run;
    }

    private static void RunTicks(TickManager tickManager)
    {
        // Команды, пришедшие, пока игра стоит на этом тике (в том числе на паузе).
        ExecuteDueCommands(tickManager);
        if (state != State.InSession || tickManager.TicksGame >= tickUpTo)
        {
            if (state == State.InSession) FramePacingStats.Frame(0, simSpeed, 0);
            return;
        }
        frameClock.Restart();
        int done = 0;
        int cap = TestAutomation.TicksPerFrameCap;
        int allowed = TicksAllowedThisFrame(tickManager);
        while (tickManager.TicksGame < tickUpTo && done < allowed && state == State.InSession && (cap == 0 || done < cap) && !SessionLongEvents.PendingFromSimulation)
        {
            InRunTicks = true;
            simulationDepth++;
            try
            {
                // Поле могли поменять в обход сеттера (моды) — тик идёт на скорости общего порядка.
                if (curTimeSpeedRef(tickManager) != (TimeSpeed)simSpeed)
                {
                    curTimeSpeedRef(tickManager) = (TimeSpeed)simSpeed;
                }
                tickManager.DoSingleTick();
            }
            finally
            {
                simulationDepth--;
                InRunTicks = false;
            }
            done++;
            if (tickManager.TicksGame % HashInterval == 0)
            {
                SendHashes(tickManager.TicksGame);
            }
            else if (tickManager.TicksGame % TickAckInterval == 0)
            {
                connection?.Send(new TickAckMessage { Tick = tickManager.TicksGame });
            }
            // Порядок у всех клиентов один: тик T, хеш тика T, команды тика T.
            ExecuteDueCommands(tickManager);
            // Команда или тик поставили долгое событие (генерация карты): оно выполнится в следующем кадре до любого
            // следующего тика — у всех клиентов в одной точке общего порядка (SessionLongEvents).
            if (SessionLongEvents.PendingFromSimulation)
            {
                break;
            }
            if (state != State.InSession || (cap == 0 && frameClock.ElapsedMilliseconds > FrameBudgetMs))
            {
                break;
            }
        }
        ticksThisFrameRef(tickManager) = done;
        FramePacingStats.Frame(done, simSpeed, tickUpTo - tickManager.TicksGame);
    }

    private static void SendHashes(int tick)
    {
        IConnection? conn = connection;
        if (conn == null)
        {
            return;
        }
        List<Map> maps = Find.Maps;
        for (int i = 0; i < maps.Count; i++)
        {
            if (PerMapSim.IsSleeping(maps[i]))
            {
                continue; // спящую карту считает другой игрок (T-056)
            }
            MapStateHash hash = MapStateHasher.Compute(maps[i]);
            MapHashMessage message = new MapHashMessage
            {
                MapId = maps[i].uniqueID,
                Tick = tick,
                Total = hash.total,
            };
            message.Parts.Add(new HashPart("things", hash.things));
            message.Parts.Add(new HashPart("pawns", hash.pawns));
            message.Parts.Add(new HashPart("rand", hash.rand));
            // v14: свойства вещей по отдельности (в общий хеш не входят) — сервер пишет, какие разошлись.
            message.Parts.Add(new HashPart("thingCount", (ulong)hash.thingCount));
            message.Parts.Add(new HashPart("thingIds", hash.thingIds));
            message.Parts.Add(new HashPart("thingDefs", hash.thingDefs));
            message.Parts.Add(new HashPart("thingPos", hash.thingPos));
            message.Parts.Add(new HashPart("thingStack", hash.thingStack));
            message.Parts.Add(new HashPart("thingHp", hash.thingHp));
            message.Parts.Add(new HashPart("pawnCount", (ulong)hash.pawnCount));
            // Только подсказка: резервирования в общий хеш не входят (ReservationDigest).
            message.Parts.Add(new HashPart("resv", ReservationDigest.Hash(maps[i])));
            // Таблицы — до отправки: повтор сравнивает хеш при отправке и сразу пишет таблицы расхождения.
            MapStateHasher.RecordThings(maps[i], tick); // таблица вещей этого Compute — для отчёта о расхождении
            MapStateHasher.RecordPawns(maps[i], tick); // для отчёта о расхождении — у всех на этом же тике
            conn.Send(message);
            ReplayRecorder.OnOwnHash(message);
        }
        // Уровень мира (T-073): карта, которая есть только у одного игрока, ни с чем выше не сравнится.
        var world = new MapHashMessage { MapId = ProtocolIds.WorldMapId, Tick = tick, Total = WorldStateHasher.Compute() };
        // v14: команды общего порядка — в общий хеш не входят; при расхождении видно, разошлись ли входы или симуляция.
        world.Parts.Add(new HashPart("cmds", cmdHash));
        world.Parts.Add(new HashPart("cmdCount", (ulong)cmdCount));
        conn.Send(world);
        ReplayRecorder.OnOwnHash(world);
    }

    /// <summary>Причина последнего отказа сервера (текст для игрока); пусто — отказа не было. Сбрасывается в <c>Connect</c>.</summary>
    public static string LastReject = "";

    /// <summary>Почему закрылось соединение в последний раз (для журнала переподключения).</summary>
    public static string LastCloseReason = "";

    /// <summary>Причина последнего отказа (NoWorld — окно подключения предлагает создать или загрузить мир).</summary>
    public static RejectReason LastRejectReason = RejectReason.Other;

    /// <summary>Пароль для следующего подключения (v6, T-068); задают окна подключения и хост сессии.</summary>
    public static string ConnectPassword = "";

    /// <summary>
    /// Окна, которые ставят игру на паузу только у самого игрока: меню по Esc, настройки, настройки модов, клавиши.
    /// В сессии они паузу у всех не просят — мир идёт дальше (как в RimWorld Multiplayer).
    /// </summary>
    private static bool IsLocalPauseWindow(Window w) =>
        w is MainTabWindow_Menu || w is Dialog_Options || w is Dialog_ModSettings || w is Dialog_KeyBindings
        || w is Dialog_InfoCard // карточка «i»: только просмотр (жалоба 03.12 «менюшка информации предмета ставит паузу»)
        || w is RWMLWC.Client.SessionView.ModWindow || LocalPauseModWindows.Contains(w.GetType().FullName ?? "");

    /// <summary>
    /// Окна модов, которые в одиночной игре ставят паузу, но в сессии ничего не держат: изменения из них уходят
    /// командами сразу. Dubs Performance Analyzer — только замеры. Nice Plants Menu — выбор растения для зоны
    /// (SetPlantDefToGrow синхронизируется), жалоба 03.12: «открываю окно посадок — игра на паузе у всех».
    /// </summary>
    private static readonly HashSet<string> LocalPauseModWindows = new HashSet<string>(StringComparer.Ordinal)
    {
        "Analyzer.Window_Analyzer",
        "NicePlantsMenu.Dialog_PlantBrowser",
        // 03.12, частые паузы у всех по журналам: окно «исследование завершено» (только показ), сохранение и загрузка
        // (сохраняется текущее состояние, загрузка другого сейва закрывает сессию), настройка заказа (поля уходят
        // командами — FieldWatch, Dialog_BillConfig.DoWindowContents).
        "TriumphantResearch.Window_ResearchComplete",
        "RimWorld.Dialog_SaveFileList_Save",
        "RimWorld.Dialog_SaveFileList_Load",
        "RimWorld.Dialog_BillConfig",
    };

    /// <summary>
    /// Как <c>TickManager.ForcePaused</c>, но окна только для себя (<see cref="IsLocalPauseWindow"/>) не считаются:
    /// раньше Esc у одного игрока ставил общую паузу.
    /// </summary>
    private static bool SessionForcePaused(TickManager tickManager) => tickManager.ForcePaused; // уже без окон «для себя» (Patch_TickManager_ForcePaused)

    /// <summary>
    /// Пауза по <c>TickManager.ForcePaused</c> в сессии: как в игре, но окна «для себя» (<see cref="IsLocalPauseWindow"/>)
    /// паузы не ставят — ни у открывшего (игра под меню идёт), ни у остальных.
    /// </summary>
    internal static bool ForcePausedInSession()
    {
        if (LongEventHandler.ForcePause || Find.TilePicker.Active || WorldComponent_GravshipController.CutsceneInProgress
            || (Find.GravshipController?.LandingAreaConfirmationInProgress ?? false) || MapGenerator.debugMode)
            return true;
        WindowStack? stack = Find.WindowStack;
        if (stack == null) return false;
        foreach (Window w in stack.Windows)
            if (w.forcePause && !IsLocalPauseWindow(w)) return true;
        return false;
    }

    /// <summary>Что сейчас держит паузу у всех (для журнала): окно, выбор тайла, посадка гравикорабля, загрузка.</summary>
    internal static string ForcePauseReason()
    {
        var parts = new List<string>();
        if (LongEventHandler.ForcePause) parts.Add("долгая операция (загрузка)");
        if (Find.TilePicker.Active) parts.Add("выбор тайла на карте мира (TilePicker)");
        if (WorldComponent_GravshipController.CutsceneInProgress) parts.Add("заставка гравикорабля");
        if (Find.GravshipController?.LandingAreaConfirmationInProgress ?? false) parts.Add("выбор места посадки гравикорабля");
        WindowStack? stack = Find.WindowStack;
        if (stack != null)
            foreach (Window w in stack.Windows)
                if (w.forcePause && !IsLocalPauseWindow(w)) parts.Add("окно " + w.GetType().FullName);
        return parts.Count > 0 ? string.Join(", ", parts) : "неизвестно";
    }

    /// <summary>Игрок выбрал «войти без обновления настроек»: следующие подключения не сверяют настройки модов.</summary>
    public static bool AcceptConfigDiffOnce;

    /// <summary>Отправить серверу сообщение не про симуляцию (чат и т. п., T-025). false — нет сессии.</summary>
    public static bool TrySend(Message message)
    {
        IConnection? conn = connection;
        if (state != State.InSession || conn == null)
        {
            return false;
        }
        conn.Send(message);
        return true;
    }

    /// <summary>
    /// Время туда-обратно до сервера в мс, свой замер (T-025); -1 — нет данных. Чтение не чаще раза в секунду
    /// отправляет новый <c>Ping</c> — ответ обрабатывает транспорт.
    /// </summary>
    public static int RoundTripMs
    {
        get
        {
            IConnection? conn = connection;
            if (conn == null)
            {
                return -1;
            }
            if (conn.RoundTripMs < 0 || pingClock.ElapsedMilliseconds >= 1000 || !pingClock.IsRunning)
            {
                pingClock.Restart();
                conn.SendPing();
            }
            return conn.RoundTripMs;
        }
    }

    private static readonly Stopwatch pingClock = new Stopwatch();

    /// <summary>Попросить у сервера скорость (0 — пауза, 1..4 — как TimeSpeed). Повторы не шлём.</summary>
    public static void RequestSpeed(int speed) => RequestSpeed(speed, false);

    /// <summary><paramref name="chosen"/> — игрок сам выбрал скорость или паузу: сервер ставит её всем (v12).</summary>
    public static void RequestSpeed(int speed, bool chosen)
    {
        if (state != State.InSession || connection == null)
        {
            return;
        }
        if (speed < 0)
        {
            speed = 0;
        }
        if (speed > 4)
        {
            speed = 4;
        }
        if (speed > 0 && Holding)
        {
            heldSpeed = speed;
            return;
        }
        heldSpeed = -1;
        if (speed == sentSpeed && !chosen)
        {
            return;
        }
        sentSpeed = speed;
        if (speed == 0)
        {
            // Кто просит паузу у всех (жалоба 03.12 «открыл карту мира — у второго пауза»): вызвавшие методы.
            System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(1, false);
            string by = string.Join(" < ", Enumerable.Range(0, Math.Min(4, st.FrameCount)).Select(i => st.GetFrame(i)?.GetMethod()).Where(m => m != null).Select(m => m!.DeclaringType?.Name + "." + m.Name));
            TestAutomation.Note($"speed: pause requested (chosen={chosen}) by {by}");
        }
        connection.Send(new SpeedRequestMessage { Speed = (byte)speed, Explicit = chosen });
    }

    /// <summary>Игрок нажал паузу: если сейчас пауза — просим прежнюю скорость, иначе паузу.</summary>
    public static void RequestTogglePause()
    {
        if (serverSpeed == 0)
        {
            RequestSpeed(sentSpeed > 0 ? sentSpeed : 1, true);
        }
        else
        {
            // Запоминать «прежнюю» не нужно: sentSpeed останется 0, а при снятии паузы попросим 1.
            RequestSpeed(0, true);
        }
    }

    /// <summary>Истина, пока клиент сам ставит скорость, пришедшую от сервера.</summary>
    public static bool ApplyingServerSpeed => applyingServerSpeed;

    /// <summary>
    /// Включённые моды в порядке загрузки: packageId из About.xml в нижнем регистре. Без приставки «_steam»,
    /// которую игра добавляет копии из Мастерской, когда тот же мод лежит и в папке Mods: у разных игроков
    /// один и тот же мод может стоять из разных мест.
    /// </summary>
    public static List<string> ModIds()
    {
        var ids = new List<string>();
        foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
            ids.Add((mod.PackageIdPlayerFacing ?? "").ToLowerInvariant());
        return ids;
    }

    // Сервер только сравнивает это число между игроками. Порядок модов важен для игры, поэтому
    // хеш считается по списку включённых модов в порядке загрузки.
    /// <summary>Версия сборки RWMLWC (Directory.Build.props), например «0.0.26».</summary>
    internal static string ModVersionString => typeof(LockstepClient).Assembly.GetName().Version?.ToString(3) ?? "";

    private static ulong ModListHash()
    {
        Fnv64 hash = Fnv64.Create();
        foreach (string id in ModIds())
        {
            for (int i = 0; i < id.Length; i++)
            {
                hash.Add((int)char.ToLowerInvariant(id[i]));
            }
            hash.Add(-1);
        }
        // Язык игры в хеш не входит: игроки с разными языками могут играть вместе. Тексты, которые
        // игра собирает из правил языка через Rand, изолированы от симуляции (TextRandIsolation).
        return hash.Value;
    }
}

/// <summary>Начало сессии: включить раздельную симуляцию и привести Rand к состоянию, общему для всех игроков.</summary>
public static class SimSession
{
    public static void Begin(uint sessionSeed)
    {
        PerMapSim.SessionSeed = sessionSeed;
        if (!PerMapSim.Enabled)
        {
            // Игра ещё не была в режиме сессии (обычный сейв): глобальный Rand симуляции — от зерна сессии.
            // Если режим уже включён (сейв сделан в сессии), состояния Rand берутся из сейва как есть.
            PerMapSim.SetEnabled(true);
            unchecked
            {
                MapRandContext.SetGlobalState((ulong)(sessionSeed * 0x85EBCA6Bu ^ 0x52574D4Cu));
            }
        }
        // Состояния Rand карт, которые ещё не тикали в сессии, создаются при первом тике карты
        // из SessionSeed и номера карты (MapSimState.InitialRandState).
    }
}

// Штатный цикл тиков: пока клиент подключается или в сессии, его заменяет LockstepClient.OnFrame.
[HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
internal static class Patch_TickManager_TickManagerUpdate
{
    private static bool Prefix(TickManager __instance)
    {
        return !LockstepClient.OnFrame(__instance);
    }
}

// В тике и в командах сессии скорость — общая (simSpeed), даже если мод подменяет её по своему интерфейсу
// (Vehicle Framework ставит паузу, пока у игрока открыт выбор точки посадки или удара).
[HarmonyPatch(typeof(TickManager), nameof(TickManager.CurTimeSpeed), MethodType.Getter)]
internal static class Patch_TickManager_CurTimeSpeed_Get
{
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(ref TimeSpeed __result)
    {
        if (LockstepClient.InSimulation)
        {
            __result = LockstepClient.SimSpeed;
        }
    }
}

// Игрок меняет скорость: в сессии это просьба серверу, а не локальное изменение.
[HarmonyPatch(typeof(TickManager), nameof(TickManager.CurTimeSpeed), MethodType.Setter)]
internal static class Patch_TickManager_CurTimeSpeed_Set
{
    private static bool Prefix(TimeSpeed value)
    {
        if (!LockstepClient.InSession || LockstepClient.ApplyingServerSpeed)
        {
            return true;
        }
        LockstepClient.RequestSpeed((int)value, true); // выбор игрока (кнопки, клавиши 1–4) — всем
        return false;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.TogglePaused))]
internal static class Patch_TickManager_TogglePaused
{
    private static bool Prefix()
    {
        if (!LockstepClient.InSession)
        {
            return true;
        }
        LockstepClient.RequestTogglePause();
        return false;
    }
}

// Пока игры нет или она загружается, штатный цикл тиков не вызывается; сообщения сервера читаем отсюда.
[HarmonyPatch(typeof(Root_Entry), nameof(Root_Entry.Update))]
internal static class Patch_Root_Entry_Update
{
    private static void Postfix()
    {
        TestAutomation.EntryFrame();
        ReplayPlayer.EntryFrame();
        LockstepClient.PumpWithoutGame();
        // «Создать игру», но загрузка сорвалась или игрок отказался в окне несовпадения модов: снова главное меню без
        // окон и без загрузки — флаг сбрасывается, иначе следующая обычная загрузка сама открыла бы сессию.
        if (RWMLWC.Client.Net.NetworkGameMenu.HostAfterLoad && !LongEventHandler.AnyEventNowOrWaiting && Find.WindowStack != null && Find.WindowStack.Count == 0)
        {
            RWMLWC.Client.Net.NetworkGameMenu.HostAfterLoad = false;
        }
    }
}

[HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
internal static class Patch_Root_Play_Update
{
    private static void Postfix()
    {
        if (Current.ProgramState != ProgramState.Playing)
        {
            LockstepClient.PumpWithoutGame();
        }
    }
}
