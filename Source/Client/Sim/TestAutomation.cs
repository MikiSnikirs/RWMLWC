using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Input;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Автоматизация тестовых прогонов (T-008): чтобы прогон не требовал действий человека в игре.
///
/// Управляется файлом-меткой HashRecorder.ArmFilePath, строки вида ключ=значение:
///   armed=0            — метка выключена (то же, что отсутствие файла);
///   save=Имя           — сразу после запуска игры загрузить этот сейв;
///   scenario=none|raid|twomaps|twomaps-freeze — что сделать в первом тике прогона;
///   scenarios=a,b,c    — очередь сценариев: прогоны идут подряд в одном запуске игры, сейв
///                        перезагружается между ними; пройденное число хранится в automation-progress.txt,
///                        когда очередь пройдена, метка считается выключенной;
///   ticks=10000        — длительность прогона;
///   trace=0|1          — писать ли трассировку Rand (большой файл);
///   traceframes=7      — глубина цепочки вызовов в трассировке (больше — видно, кто вызвал, но файл крупнее);
///   densefrom=0, denseto=300 — окно (в тиках от старта), где хеш пишется каждый тик и идёт трассировка;
///   perprocess=1       — между прогонами очереди перезапускать игру, а не перезагружать сейв;
///   snapat=2000        — тик от старта, на котором сценарии snap-save и snap-reload снимают снимок игры;
///   quit=1             — после прогона закрыть игру;
///   server=адрес:порт, thumbprint=отпечаток, name=имя — после загрузки сейва подключиться к серверу
///                        сессии; тики идут под управлением сервера, прогон только пишет хеши.
/// Файл без строк ключ=значение означает прежнее поведение: автостарт при загрузке, без сценария.
/// </summary>
public static class TestAutomation
{
    public sealed class Config
    {
        public bool armed;
        public string? save;
        public string scenario = "none";
        public List<string>? queue;
        public int queueIndex;
        public int ticks = HashRecorder.AutoRunTicks;
        public bool trace = true;
        public int traceFrames = 7;
        public int denseFrom;
        public int denseTo = HashRecorder.DenseTicks;
        public bool perProcess;
        public int snapAt = 2000;
        /// <summary>shotat=тик:имя+тик:имя — снимки экрана игрой на тиках от старта прогона (проверка «глазами»).</summary>
        public List<(int at, string name)> shots = new List<(int, string)>();
        /// <summary>openlend=тик — открыть окно аренды (T-053, проверка «глазами») для первого колониста карты 0.</summary>
        public int openLendAt = -1;
        public string? serverHost;
        public int serverPort;
        public string thumbprint = "";
        public string playerName = "player";
        public int holdSec;
        public bool issuer;
        public bool snapSender;
        public bool cameraWander;
        public bool desync;
        public int connectDelaySec;
        public bool quit;
        /// <summary>Потолок тиков за кадр в сессии (0 — без потолка): ключ tpf.</summary>
        public int ticksPerFrame;
        /// <summary>Ключ hostsession=1: после загрузки сейва открыть сессию в этой игре (приём друзей через Steam) и войти в неё.</summary>
        public bool hostSession;
        /// <summary>Ключ steamhost=auto: из главного меню войти через Steam к другу, который сейчас держит сессию RWMLWC.</summary>
        public bool steamAuto;
        /// <summary>Ключ bumpids=N (диагностика T-076): сдвиг счётчиков ID комнат/регионов у c2 при загрузке.</summary>
        public int bumpIds;
        /// <summary>Ключ breakwall=T (диагностика T-076): на T-м тике прогона все клиенты ломают одну стену (обрушение крыши).</summary>
        public int breakWallAt;
        /// <summary>Ключ uiprobe=1: зонд чтения комнат вне тика — только у c1 (имитация рисующего клиента).</summary>
        public bool uiProbe;
        public string? modWinFilter; // modwindows: только окна, имя/подпись которых содержит это (поиск виновника)
    }

    private static Config? activeConfig;

    /// <summary>
    /// Ровно столько тиков за кадр делает клиент в сессии, если сервер разрешил (0 — как обычно:
    /// сколько успеет за бюджет кадра). Нужен, чтобы воспроизвести зависимость симуляции от числа
    /// тиков на кадр: два клиента с разными tpf, при этом трассировка не меняет темп.
    /// </summary>
    public static int TicksPerFrameCap { get; private set; }
    private static string? pendingScenario;
    private static bool quitWhenDone;
    private static bool automationActive;
    // Шаги сценария, которые действуют как игрок: (тик, действие), по возрастанию тика.
    private static readonly Queue<(int tick, string name, Action act)> sessionSteps = new Queue<(int, string, Action)>();

    // Дополнительное условие шага (по имени): шаг ждёт, пока условие не выполнится, даже если его тик уже наступил.
    private static readonly Dictionary<string, Func<bool>> stepGates = new Dictionary<string, Func<bool>>();
    private static byte[]? snapshotToApply;
    private static bool snapshotDone;
    private static bool reloadPending;
    private static string? reloadSave;

    public static string ProgressPath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "automation-progress.txt");

    private static int ReadProgress()
    {
        try
        {
            string path = ProgressPath;
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out int value) && value >= 0)
            {
                return value;
            }
        }
        catch (Exception)
        {
        }
        return 0;
    }

    private static void WriteProgress(int value)
    {
        try
        {
            File.WriteAllText(ProgressPath, value.ToString());
        }
        catch (Exception ex)
        {
            Note("cannot write progress: " + ex.Message);
        }
    }

    /// <summary>Идёт автоматический прогон: игра сама снимает паузу и сама закроется.</summary>
    public static bool AutomationActive => automationActive;

    public static string LogPath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "automation-log.txt");

    public static Config Read()
    {
        string modCfgTamper = "";
        Config cfg = new Config();
        string path = HashRecorder.ArmFilePath;
        if (!File.Exists(path))
        {
            return cfg;
        }
        cfg.armed = true;
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }
            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string value = line.Substring(eq + 1).Trim();
            switch (key)
            {
                case "armed":
                    cfg.armed = value != "0";
                    break;
                case "save":
                    cfg.save = value.Length > 0 ? value : null;
                    break;
                case "scenario":
                    cfg.scenario = value.Length > 0 ? value.ToLowerInvariant() : "none";
                    break;
                case "scenarios":
                    cfg.queue = new List<string>();
                    foreach (string part in value.Split(','))
                    {
                        string name = part.Trim().ToLowerInvariant();
                        if (name.Length > 0)
                        {
                            cfg.queue.Add(name);
                        }
                    }
                    break;
                case "ticks":
                    if (int.TryParse(value, out int ticks) && ticks > 0)
                    {
                        cfg.ticks = ticks;
                    }
                    break;
                case "densefrom":
                    if (int.TryParse(value, out int from) && from >= 0)
                    {
                        cfg.denseFrom = from;
                    }
                    break;
                case "denseto":
                    if (int.TryParse(value, out int to) && to >= 0)
                    {
                        cfg.denseTo = to;
                    }
                    break;
                case "server":
                    {
                        int colon = value.LastIndexOf(':');
                        if (colon > 0 && int.TryParse(value.Substring(colon + 1), out int port))
                        {
                            cfg.serverHost = value.Substring(0, colon);
                            cfg.serverPort = port;
                        }
                    }
                    break;
                case "thumbprint":
                    cfg.thumbprint = value;
                    break;
                case "desync":
                    cfg.desync = value == "1";
                    break;
                case "camera":
                    cfg.cameraWander = value == "1";
                    break;
                case "snapsender":
                    cfg.snapSender = value == "1";
                    break;
                case "connectdelay":
                    if (int.TryParse(value, out int connectDelay) && connectDelay >= 0)
                    {
                        cfg.connectDelaySec = connectDelay;
                    }
                    break;
                case "issuer":
                    cfg.issuer = value == "1";
                    break;
                case "holdsec":
                    if (int.TryParse(value, out int holdSec) && holdSec >= 0)
                    {
                        cfg.holdSec = holdSec;
                    }
                    break;
                case "name":
                    if (value == "auto")
                    {
                        // Два экземпляра игры на одной машине читают один файл-метку: имя по номеру процесса.
                        cfg.playerName = "p" + Environment.ProcessId;
                    }
                    else if (value.Length > 0)
                    {
                        cfg.playerName = value;
                    }
                    break;
                case "snapat":
                    if (int.TryParse(value, out int snap) && snap > 0)
                    {
                        cfg.snapAt = snap;
                    }
                    break;
                case "perprocess":
                    cfg.perProcess = value == "1";
                    break;
                case "modsiteskind":
                    // modsites: settlements — только поселения фракций модов, по одному на фракцию (T-054).
                    modSitesSettlementsOnly = value == "settlements";
                    break;
                case "modsitesfrom":
                    // modsites settlements: начинать с фракции, чей defName не меньше этого (одна карта на прогон).
                    modSitesFrom = value;
                    break;
                case "watchhediff":
                    Patch_HediffSeverityWatch.Def = value.Length > 0 ? value : null;
                    break;
                case "ringstack":
                    if (int.TryParse(value, out int rs)) RandRing.StackThings.Add(rs);
                    break;
                case "randring":
                    // T-087: randring=0 — выключить кольцевой буфер Rand (замер его цены).
                    RandRing.Enabled = value != "0";
                    break;
                case "modsitesfight":
                    modSitesFight = value == "1";
                    break;
                case "modeventsonly":
                    // modevents: только эти события (через «|»), например модов с пометками в таблице совместимости.
                    modEventsOnly = new HashSet<string>(value.Split('|').Where(s => s.Length > 0));
                    break;
                case "modsitesmax":
                    if (int.TryParse(value, out int maxSites) && maxSites >= 1 && maxSites <= 20)
                    {
                        modSitesMax = maxSites;
                    }
                    break;
                case "traceframes":
                    if (int.TryParse(value, out int frames) && frames >= 1 && frames <= 64)
                    {
                        cfg.traceFrames = frames;
                    }
                    break;
                case "tracelong":
                    SessionLongEvents.TraceLong = value == "1";
                    break;
                case "bumpids":
                    if (int.TryParse(value, out int bump) && bump > 0)
                    {
                        cfg.bumpIds = bump;
                    }
                    break;
                case "roomdump":
                    RoomStateProbe.On = value == "1";
                    break;
                case "watchpawn":
                    PawnMoodWatch.PawnId = int.TryParse(value, out int wp) ? wp : -1;
                    break;
                case "modwinfilter":
                    cfg.modWinFilter = value.Length > 0 ? value : null;
                    break;
                case "uiprobe":
                    cfg.uiProbe = value == "1";
                    break;
                case "pauseonload":
                    // Проверка StrayTickGuard: настройка игрока, при которой игра сама делает тик после загрузки.
                    Prefs.PauseOnLoad = value == "1";
                    break;
                case "openlend":
                    if (int.TryParse(value, out int ol) && ol > 0)
                    {
                        cfg.openLendAt = ol;
                    }
                    break;
                case "shotat":
                    foreach (string part in value.Split('+'))
                    {
                        string[] kv = part.Split(':');
                        if (kv.Length == 2 && int.TryParse(kv[0], out int at) && at > 0)
                        {
                            cfg.shots.Add((at, kv[1].Trim()));
                        }
                    }
                    break;
                case "sleepforeign":
                    PerMapSim.SleepForeignTest = value == "1";
                    break;
                case "sleepremove":
                    PerMapSim.SleepRemoveTest = value == "1";
                    break;
                case "worldwrites":
                    WorldWriteProbe.Enabled = value == "1";
                    break;
                case "noeqregen":
                    RoomRecreationDeterminism.EqRegenDisabled = value == "1";
                    break;
                case "noroofiso":
                    RoofCountIsolation.Disabled = value == "1";
                    break;
                case "breakwall":
                    if (int.TryParse(value, out int bw) && bw > 0)
                    {
                        cfg.breakWallAt = bw;
                    }
                    break;
                case "trace":
                    cfg.trace = value != "0";
                    break;
                case "quit":
                    cfg.quit = value == "1";
                    break;
                case "hostsession":
                    cfg.hostSession = value == "1";
                    break;
                case "steamhost":
                    // auto — найти среди друзей Steam; число — SteamID64 хоста (B: только в локальной метке, в журнал не пишется).
                    cfg.steamAuto = value == "auto" || ulong.TryParse(value, out steamHostId);
                    if (value == "auto") steamHostId = 0;
                    break;
                case "modcfgtest":
                    // Синхронизация настроек модов: получатель (1 — любой, иначе с этим именем) перед сравнением портит свои файлы.
                    modCfgTamper = value;
                    break;
                case "craftpart":
                    int.TryParse(value, out craftPart);
                    break;
                case "craftparts":
                    if (int.TryParse(value, out int cps) && cps > 0)
                    {
                        craftParts = cps;
                    }
                    break;
                case "craftrecipes":
                    if (int.TryParse(value, out int crs) && crs > 0)
                    {
                        craftRecipesPerBench = crs;
                    }
                    break;
                case "crafters":
                    int.TryParse(value, out craftExtraPawns);
                    break;
                case "tpf":
                    if (int.TryParse(value, out int tpf) && tpf >= 0)
                    {
                        cfg.ticksPerFrame = tpf;
                    }
                    break;
            }
        }
        TicksPerFrameCap = cfg.armed ? cfg.ticksPerFrame : 0;
        // T-076: UI-зонд асимметричен — только c1 имитирует рисующий клиент. Настоящий баг:
        // комнаты из кадра читает только тот клиент, который рисует карту; у второго кэш иной.
        RoofCountIsolation.UiProbe = cfg.uiProbe && cfg.playerName == "c1";
        ModConfigSync.TestTamper = modCfgTamper == "1" || (modCfgTamper.Length > 0 && cfg.playerName == modCfgTamper);
        if (cfg.queue != null)
        {
            cfg.queueIndex = ReadProgress();
            if (cfg.queueIndex >= cfg.queue.Count)
            {
                cfg.armed = false; // очередь пройдена
            }
            else
            {
                cfg.scenario = cfg.queue[cfg.queueIndex];
            }
        }
        return cfg;
    }

    /// <summary>Строка в журнал автоматизации: агент читает его вместо лога игры.</summary>
    public static void Note(string text)
    {
        try
        {
            string path = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + "\n");
        }
        catch (Exception)
        {
            // Журнал вспомогательный; его сбой не должен ломать игру.
        }
    }

    private static string? ModWinFilter;

    public static void OnRunStarted(Config cfg, int startTick, string? hashFile)
    {
        ModWinFilter = cfg.modWinFilter;
        pendingScenario = cfg.scenario == "none" ? null : cfg.scenario;
        quitWhenDone = cfg.quit;
        automationActive = cfg.quit;
        if (cfg.quit)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
        }
        activeConfig = cfg;
        shotsStartTick = startTick;
        TickTimer.Reset();
        Note("regionids: run start " + DeterministicRegionIds.Digest());
        sessionSteps.Clear();
        stepGates.Clear();
        cameraHeld = false;
        RWMLWC.Client.Maps.RemoteCursors.FakeCursor = null;
        if (cfg.scenario == "access")
        {
            // T-033: c2 (issuer=0) занимает карту и выдаёт права; c1 (issuer=1) пробует действовать.
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 500, "access: designate without rights", () => AccessTry("designate, no rights", ScenarioDesignate)));
                sessionSteps.Enqueue((startTick + 2000, "access: designate with Build", () => AccessTry("designate, Build", ScenarioDesignate)));
                sessionSteps.Enqueue((startTick + 2100, "access: draft with Build", () => AccessTry("draft, Build", GizmoDraft)));
                // Отзыв действует сразу: c2 отзывает права на 3000-м тике, шаг ждёт, пока отзыв дойдёт до c1.
                sessionSteps.Enqueue((startTick + 3300, "access: designate after revoke", () => AccessTry("designate, revoked", ScenarioDesignate)));
                sessionSteps.Enqueue((startTick + 4000, "access: draft with Full until return", () => AccessTry("draft, Full until return, owner online", GizmoDraft)));
                // TST-042 (ключ managerleave=1): владелец ушёл — права «пока меня нет» действуют, приказ проходит.
                if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("managerleave=1"))
                {
                    stepGates["access: draft with Full until return, owner away"] = () =>
                    {
                        int owner = RWMLWC.Client.Maps.MapAccess.OwnerOf((Find.CurrentMap ?? Find.Maps[0]).uniqueID);
                        return owner != 0 && !RWMLWC.Client.SessionView.SessionUi.Players.Any(p => p.PlayerId == owner && p.Online);
                    };
                    sessionSteps.Enqueue((startTick + 4600, "access: draft with Full until return, owner away", () => AccessTry("draft, Full until return, owner away", GizmoDraft)));
                    sessionSteps.Enqueue((startTick + 5200, "access: drafted after owner left", () =>
                        Note("access: drafted now [" + string.Join(",", (Find.CurrentMap ?? Find.Maps[0]).mapPawns.FreeColonistsSpawned.Where(p => p.Drafted).Select(p => p.thingIDNumber)) + "]")));
                }
                stepGates["access: draft with Full until return"] = () =>
                    RWMLWC.Client.Maps.MapAccess.IsUntilReturn((Find.CurrentMap ?? Find.Maps[0]).uniqueID, LockstepClient.PlayerId);
                stepGates["access: designate after revoke"] = () =>
                    RWMLWC.Client.Maps.MapAccess.MyLevel((Find.CurrentMap ?? Find.Maps[0]).uniqueID) == RWMLWC.Shared.Protocol.PermissionLevel.None;
                // Права приходят вне общего порядка команд, а клиенты идут по тикам не вровень.
                // Поэтому шаг «с правами» ждёт не только своего тика, но и самих прав; выдача стоит
                // с запасом в 1000 тиков после попытки «без прав» (в прогоне агента B отстающий c1
                // получил права раньше, чем дошёл до своей первой попытки).
                // Попытка «без прав» имеет смысл, только когда карту уже занял c2: иначе карта свободна
                // и открыта всем (прогон A 14.11, 17:54 МСК — c1 дошёл до шага раньше, чем узнал о владельце).
                stepGates["access: designate without rights"] = () =>
                    RWMLWC.Client.Maps.MapAccess.OwnerOf((Find.CurrentMap ?? Find.Maps[0]).uniqueID) != 0;
                stepGates["access: designate with Build"] = () =>
                    RWMLWC.Client.Maps.MapAccess.MyLevel((Find.CurrentMap ?? Find.Maps[0]).uniqueID) >= RWMLWC.Shared.Protocol.PermissionLevel.Build;
            }
            else
            {
                sessionSteps.Enqueue((startTick + 300, "access: claim", AccessClaim));
                sessionSteps.Enqueue((startTick + 1500, "access: grant Build", AccessGrantBuild));
                sessionSteps.Enqueue((startTick + 3000, "access: revoke", AccessRevoke));
                // Управляющий (v7): полные права «пока меня нет»; пока владелец в сети, они не действуют.
                sessionSteps.Enqueue((startTick + 3500, "access: grant Full until return", () =>
                {
                    Map map = Find.CurrentMap ?? Find.Maps[0];
                    int other = LockstepClient.PlayerId == 1 ? 2 : 1;
                    RWMLWC.Client.Maps.MapAccess.Grant(map.uniqueID, other, RWMLWC.Shared.Protocol.PermissionLevel.Full, true);
                    Note($"access: granting Full until return to player {other}");
                }));
                sessionSteps.Enqueue((startTick + 3900, "access: show rights window", () =>
                {
                    Find.WindowStack.Add(new RWMLWC.Client.Maps.Dialog_MapAccess());
                }));
                sessionSteps.Enqueue((startTick + 4000, "access: screenshot", () => ScreenshotTaker.TakeNonSteamShot("access-look")));
                if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("managerleave=1"))
                {
                    sessionSteps.Enqueue((startTick + 4300, "access: owner leaves", () =>
                    {
                        Note("access: owner leaves the session (managerleave)");
                        LockstepClient.Disconnect("владелец ушёл (тест)");
                        Root.Shutdown();
                    }));
                }
            }
        }
        if (cfg.issuer && (cfg.scenario == "tabs" || cfg.scenario == "players"))
        {
            // T-023, ч. 2: в тестовом сейве нет верстака и склада — ставим их обычной разметкой (у места для крафта
            // время постройки 0, игра ставит его сразу). Шаги со счётом и складом ждут, пока они появятся у этого клиента.
            // Место для крафта ставится сразу, без чертежа, — игроку не из колонии это запрещено (T-052). Второй
            // игрок становится соавтором (colonychoice=join) командой уже после начала прогона: установка ждёт этого,
            // но не дольше 600 тиков (без соавторства шаги со счётом и складом не выполнятся).
            int tabsStart = startTick;
            stepGates["tabs: setup table and stockpile"] = () =>
                RWMLWC.Client.Maps.BlueprintApproval.IsApprover(Find.CurrentMap ?? Find.Maps[0], LockstepClient.PlayerId)
                || Find.TickManager.TicksGame >= tabsStart + 600;
            sessionSteps.Enqueue((startTick + 150, "tabs: setup table and stockpile", TabsSetup));
            stepGates["tabs: add bill"] = () => FirstWorkTable() != null;
            stepGates["tabs: storage filter"] = () => FirstStockpile() != null;
            sessionSteps.Enqueue((startTick + 300, "tabs: work priority", TabsWorkPriority));
            sessionSteps.Enqueue((startTick + 400, "tabs: schedule", TabsSchedule));
            sessionSteps.Enqueue((startTick + 500, "tabs: outfit policy", TabsOutfit));
            sessionSteps.Enqueue((startTick + 600, "tabs: allowed area", TabsArea));
            sessionSteps.Enqueue((startTick + 700, "tabs: research", TabsResearch));
            // T-089: до шагов, которые ждут верстак и склад.
            sessionSteps.Enqueue((startTick + 720, "tabs: auto slaughter", TabsAutoSlaughter));
            sessionSteps.Enqueue((startTick + 740, "tabs: rename zone", TabsRenameZone));
            sessionSteps.Enqueue((startTick + 800, "tabs: add bill", TabsAddBill));
            sessionSteps.Enqueue((startTick + 900, "tabs: suspend bill", TabsSuspendBill));
            sessionSteps.Enqueue((startTick + 1000, "tabs: medical care", TabsMedCare));
            sessionSteps.Enqueue((startTick + 1100, "tabs: storage filter", TabsStorageFilter));
            sessionSteps.Enqueue((startTick + 1200, "tabs: storage priority", TabsStoragePriority));
        }
        if (cfg.issuer && cfg.scenario == "mpapi")
        {
            // T-085: действие мода через мост Multiplayer API — YART ставит проект в очередь исследований.
            sessionSteps.Enqueue((startTick + 300, "mpapi: yart enqueue", MpApiYartEnqueue));
        }
        if (cfg.issuer && cfg.scenario == "modmech")
        {
            // T-084: кнопки построек модов. Нажатия ставятся в очередь после первой общей перезагрузки (загрузка со
            // сборкой ещё расходится на несколько объектов мира и лечится снимком около +200).
            sessionSteps.Enqueue((startTick + 600, "modmech: queue presses", () => ModMechQueuePresses(startTick + 600)));
        }
        if (cfg.scenario == "asfslot")
        {
            // Десинки 06.12: ползунок «сколько стопок» Adaptive Storage у одного игрока. Автор двигает его из интерфейса,
            // у обоих потом — лимит хранилища (хеши сверяет сессия как обычно).
            if (cfg.issuer) sessionSteps.Enqueue((startTick + 600, "asfslot: set limit", () => AsfSlotLimit(true)));
            sessionSteps.Enqueue((startTick + 800, "asfslot: check", () => AsfSlotLimit(false)));
        }
        if (cfg.issuer && cfg.scenario == "modwinclicks")
        {
            // T-054: нажатие внутри окна мода (Nice Plants Menu) только у автора, после первой общей перезагрузки.
            sessionSteps.Enqueue((startTick + 600, "modwin: plant browser", ModWinPlantBrowser));
            sessionSteps.Enqueue((startTick + 700, "modwin: eject", ModWinEject));
            sessionSteps.Enqueue((startTick + 800, "modwin: user bugs 03.12", ModWinUserBugs));
            // F9 у Miki (жалоба 03.12: «нажал F9 — десинк»): вкладка «История», все три страницы.
            sessionSteps.Enqueue((startTick + 860, "install: reinstall #1", () => ReinstallTwice(0)));
            sessionSteps.Enqueue((startTick + 940, "install: reinstall #2", () => ReinstallTwice(1)));
            sessionSteps.Enqueue((startTick + 850, "bill: ShouldDoNow from UI", () =>
            {
                RecipeDef? rd = DefDatabase<RecipeDef>.AllDefsListForReading.FirstOrDefault(r => r.ProducedThingDef != null);
                if (rd == null) { Note("bill: no recipe"); return; }
                Bill_Production b = new Bill_Production(rd) { paused = true }; // «навсегда»: игра в ShouldDoNow снимает паузу
                bool r = b.ShouldDoNow();
                Note($"bill: ShouldDoNow from UI = {r}, paused after {b.paused} (expected True)");
            }));
            sessionSteps.Enqueue((startTick + 900, "history: open graph", () => HistoryTab(0)));
            sessionSteps.Enqueue((startTick + 1000, "history: messages", () => HistoryTab(1)));
            sessionSteps.Enqueue((startTick + 1100, "history: statistics", () => HistoryTab(2)));
            sessionSteps.Enqueue((startTick + 1200, "history: close", () => HistoryTab(-1)));
        }
        if (cfg.scenario == "modwinclicks")
        {
            // Жалобы 03.12: «открыл карту мира — у второго пауза» — карта мира у автора, у второго смотрим perf;
            // «оружие после десинка в инвентаре» — снаряжение до и после общего снимка (у обоих). Очередь шагов — по порядку.
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 1000, "world: show", () =>
                {
                    MainButtonDef world = DefDatabase<MainButtonDef>.GetNamed("World");
                    world.Worker.Activate(); // как кнопка «Мир» внизу экрана
                    Note($"world: shown by button, selected={RimWorld.Planet.WorldRendererUtility.WorldSelected}, speed={Find.TickManager.CurTimeSpeed}, paused={Find.TickManager.Paused}, session pause={LockstepClient.ForcePausedInSession()}, frame={UnityEngine.Time.frameCount}, tick={Find.TickManager.TicksGame}, t={UnityEngine.Time.realtimeSinceStartup:F1}");
                }));
                for (int k = 1050; k <= 1950; k += 150)
                {
                    int kk = k;
                    sessionSteps.Enqueue((startTick + kk, "world: probe1", () => Note($"world: probe1 +{kk} frame={UnityEngine.Time.frameCount} t={UnityEngine.Time.realtimeSinceStartup:F1} players=[{string.Join(",", RWMLWC.Client.SessionView.SessionUi.Players.Select(p => p.PlayerId + ":behind" + p.BehindMs + (p.HoldsClock ? ":HOLDS" : "")))}]")));
                }
                sessionSteps.Enqueue((startTick + 2000, "world: hide", () => { Note($"world: before hide frame={UnityEngine.Time.frameCount}, tick={Find.TickManager.TicksGame}, t={UnityEngine.Time.realtimeSinceStartup:F1}"); CameraJumper.TryHideWorld(); Note($"world: hidden, session pause={LockstepClient.ForcePausedInSession()}"); }));
            }
            for (int k = 1100; k <= 1900; k += 200)
            {
                int kk = k;
                sessionSteps.Enqueue((startTick + kk, "world: probe", () => Note($"world: probe +{kk} frame={UnityEngine.Time.frameCount} t={UnityEngine.Time.realtimeSinceStartup:F1} players=[{string.Join(",", RWMLWC.Client.SessionView.SessionUi.Players.Select(p => p.PlayerId + ":behind" + p.BehindMs + (p.HoldsClock ? ":HOLDS" : "")))}] speed={Find.TickManager.CurTimeSpeed} paused={Find.TickManager.Paused} worldView={RimWorld.Planet.WorldRendererUtility.WorldSelected} force={LockstepClient.ForcePausedInSession()}")));
            }
            sessionSteps.Enqueue((startTick + 2050, "gear: before share", () => GearNote("before")));
            if (cfg.issuer) sessionSteps.Enqueue((startTick + 2100, "share world", () => LockstepClient.ShareMyWorld("тест: снаряжение после снимка")));
            sessionSteps.Enqueue((startTick + 2700, "gear: after share", () => GearNote("after")));
        }
        if (cfg.issuer && cfg.scenario == "modwinclicks")
        {
            // Жалоба 03.12: «кнопка Удалить не работает в областях и планировках».
            sessionSteps.Enqueue((startTick + 2720, "delete: create area and plan", () => DeleteTest(0)));
            sessionSteps.Enqueue((startTick + 2820, "delete: delete area and plan", () => DeleteTest(1)));
            sessionSteps.Enqueue((startTick + 2880, "delete: plan gizmo", () => DeleteTest(2)));
        }
        if (cfg.issuer && cfg.scenario == "modweapons")
        {
            // T-084, проход 2: кнопки модов на снаряжении тестовых колонистов — после каждой смены снаряжения.
            for (int r = 0; r < 18; r++)
            {
                int round = r;
                sessionSteps.Enqueue((startTick + 600 + 300 * r + 60, "modweapons: gizmos", () => ModWeaponsPressGizmos(round)));
            }
        }
        if (cfg.issuer && cfg.scenario == "modwindows")
        {
            // T-084: окна модов открываются только у автора; второй клиент их не открывает. Расхождение = окно меняет игру.
            sessionSteps.Enqueue((startTick + 600, "modwindows: queue", ModWindowsQueue));
        }
        if (cfg.issuer && cfg.scenario == "bugreport")
        {
            // Отчёт об ошибке (v8): собрать, сохранить у себя и отправить серверу — как кнопка в меню паузы.
            sessionSteps.Enqueue((startTick + 300, "bugreport: submit", () => RWMLWC.Client.SessionView.BugReport.Submit("Тестовый отчёт автопрогона: проверка отправки")));
        }
        if (cfg.desync && cfg.scenario == "desync")
        {
            // T-034: этот клиент нарочно портит своё состояние.
            sessionSteps.Enqueue((startTick + 600, "desync: break map rand", DesyncBreak));
        }
        if (cfg.scenario == "ui")
        {
            // T-024: интерфейс во время прогона не должен менять симуляцию. Без сессии, один процесс.
            sessionSteps.Enqueue((startTick + 200, "ui: select pawn", UiSelectPawn));
            sessionSteps.Enqueue((startTick + 500, "ui: tab Architect", () => UiTab("Architect")));
            sessionSteps.Enqueue((startTick + 800, "ui: tab Work", () => UiTab("Work")));
            sessionSteps.Enqueue((startTick + 1100, "ui: tab Research", () => UiTab("Research")));
            sessionSteps.Enqueue((startTick + 1400, "ui: tab Quests", () => UiTab("Quests")));
            sessionSteps.Enqueue((startTick + 1700, "ui: tab Factions", () => UiTab("Factions")));
            sessionSteps.Enqueue((startTick + 2000, "ui: info card", UiInfoCard));
            sessionSteps.Enqueue((startTick + 2300, "ui: select item", UiSelectItem));
            sessionSteps.Enqueue((startTick + 2600, "ui: close all", UiCloseAll));
        }
        if (cfg.issuer && cfg.scenario == "players")
        {
            // «Как играют люди»: после вкладок (станок, счёт, работы, расписание, зоны, исследования, склад) —
            // призыв, ход, атака, отзыв, приказ через меню, обозначения, счёт «повторять всегда», принять задание.
            sessionSteps.Enqueue((startTick + 1300, "players: draft", GizmoDraft));
            sessionSteps.Enqueue((startTick + 1400, "players: move", RightClickMove));
            sessionSteps.Enqueue((startTick + 1500, "players: attack", GizmoAttack));
            sessionSteps.Enqueue((startTick + 1700, "players: undraft", GizmoDraft));
            sessionSteps.Enqueue((startTick + 1800, "players: item order", RightClickItem));
            sessionSteps.Enqueue((startTick + 1850, "players: menu option", GizmoMenuOption));
            sessionSteps.Enqueue((startTick + 1900, "players: designate", ScenarioDesignate));
            sessionSteps.Enqueue((startTick + 2000, "players: bill forever", PlayersBillForever));
            sessionSteps.Enqueue((startTick + 2060, "players: bill store", PlayersBillStore));
            sessionSteps.Enqueue((startTick + 2120, "players: bill paste", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                IBillGiver? giver = map.listerThings.AllThings.OfType<IBillGiver>().FirstOrDefault(g => g.BillStack.Bills.OfType<Bill_Production>().Any());
                Bill_Production? src = giver?.BillStack.Bills.OfType<Bill_Production>().FirstOrDefault();
                if (giver == null || src == null) { Note("players: bill paste: no bill"); return; }
                // Как «Копировать» + «Вставить» вкладки счетов.
                Bill copy = src.Clone();
                copy.InitializeAfterClone();
                int before = LockstepClient.CommandsSent;
                giver.BillStack.AddBill(copy);
                Note($"players: bill paste of {src.recipe.defName} ({src.repeatMode.defName}, {src.GetStoreMode().defName}): sent={LockstepClient.CommandsSent - before}");
            }));
            sessionSteps.Enqueue((startTick + 2250, "players: accept quest", PlayersAcceptQuest));
        }
        if (cfg.issuer && cfg.scenario == "vehicles")
        {
            // Vehicle Framework: посадка через меню, призыв машины, одиночный и групповой приказ ехать.
            sessionSteps.Enqueue((startTick + 250, "vehicles: board click", VehiclesBoard));
            sessionSteps.Enqueue((startTick + 550, "vehicles: board choose", () => Note($"vehicles: board: menu first option sent={VirtualUi.TestChooseFirstOption(Find.CurrentMap ?? Find.Maps[0])}")));
            sessionSteps.Enqueue((startTick + 1300, "vehicles: draft", VehiclesDraft));
            sessionSteps.Enqueue((startTick + 1450, "vehicles: drive", VehiclesDrive));        }
        if (cfg.scenario == "crafting")
        {
            // Крафт: заказы на всех поставленных станках ставит автор (как игрок — AddBill уходит командой), пачками.
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 150, "crafting: queue bills", () => CraftQueueBills(Find.TickManager.TicksGame + 10)));
            }
            for (int at = 1500; at < cfg.ticks; at += 1500)
            {
                int when = at;
                sessionSteps.Enqueue((startTick + at, "crafting: state", () => CraftState($"+{when}", false)));
            }
            sessionSteps.Enqueue((startTick + cfg.ticks - 100, "crafting: final", () => CraftState("final", true)));
        }
        if (cfg.issuer && cfg.scenario == "vehiclecaravan")
        {
            // VF: караван с машиной (окно «Сформировать караван», рассадка, «Отправить») и посадка группы пешек
            // в машину через меню (FloatMenuMulti). В Multiplayer оба расходились.
            sessionSteps.Enqueue((startTick + 200, "vehiclecaravan: group board", VcGroupBoard));
            sessionSteps.Enqueue((startTick + 600, "vehiclecaravan: group board choose", () => Note($"vehiclecaravan: group board choose sent={VirtualUi.TestChooseFirstOption(Find.CurrentMap ?? Find.Maps[0])}")));
            sessionSteps.Enqueue((startTick + 1200, "vehiclecaravan: open form", VcOpenForm));
            sessionSteps.Enqueue((startTick + 1350, "vehiclecaravan: send", VcSend));
            sessionSteps.Enqueue((startTick + 1500, "vehiclecaravan: confirm", VcConfirm));
        }
        if (cfg.scenario == "vehiclecaravan")
        {
            sessionSteps.Enqueue((startTick + 900, "vehiclecaravan: state 1", () => VcState("after group board")));
            sessionSteps.Enqueue((startTick + 1300, "vehiclecaravan: watch on", () => { vcWatch = true; Note("vehiclecaravan: watch: per-frame UI state watch on"); }));
            sessionSteps.Enqueue((startTick + 2400, "vehiclecaravan: state 2", () => VcState("after send")));
            sessionSteps.Enqueue((startTick + 3800, "vehiclecaravan: state 3", () => VcState("tick +3800")));
            sessionSteps.Enqueue((startTick + 5500, "vehiclecaravan: state 4", () => VcState("tick +5500")));
            sessionSteps.Enqueue((startTick + 7700, "vehiclecaravan: state 5", () => VcState("tick +7700")));
        }
        if (cfg.scenario == "vehiclechaos")
        {
            // Машины всех аддонов VF и случайные приказы у ОБОИХ клиентов (не у одного автора): расписание —
            // своё у каждого, по локальному генератору (в симуляцию не попадает, команды идут через сервер).
            VehicleChaosSchedule(startTick, cfg.ticks);
        }
        if (cfg.issuer && cfg.scenario == "rightclick")
        {
            sessionSteps.Enqueue((startTick + 300, "rightclick: draft", GizmoDraft));
            sessionSteps.Enqueue((startTick + 400, "rightclick: move", RightClickMove));
            sessionSteps.Enqueue((startTick + 600, "rightclick: undraft", GizmoDraft));
            sessionSteps.Enqueue((startTick + 700, "rightclick: item", RightClickItem));
            sessionSteps.Enqueue((startTick + 800, "rightclick: menu option", GizmoMenuOption));
        }
        if (cfg.issuer && cfg.scenario == "designate")
        {
            sessionSteps.Enqueue((startTick + 300, "designate", ScenarioDesignate));
        }
        if (cfg.scenario == "color")
        {
            // Опыт по сообщению владельца: расхождение при выборе цвета игрока. Оба открывают окно выбора и выбирают цвет посреди игры.
            int index = cfg.issuer ? 1 : 3;
            sessionSteps.Enqueue((startTick + 300, "color: open window", () => Find.WindowStack.Add(new RWMLWC.Client.SessionView.Dialog_ChooseColor())));
            sessionSteps.Enqueue((startTick + (cfg.issuer ? 400 : 450), "color: choose", () =>
            {
                RWMLWC.Client.SessionView.SessionUi.ChooseColor(RWMLWC.Client.Maps.Squads.Palette[index]);
                Find.WindowStack.TryRemove(typeof(RWMLWC.Client.SessionView.Dialog_ChooseColor));
                Note($"color: chose {RWMLWC.Client.Maps.Squads.Palette[index]:X6} at tick {Find.TickManager.TicksGame}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "settle")
        {
            // T-073: путь игрока целиком, командами: караван → маршрут на подходящую соседнюю клетку → основать поселение.
            sessionSteps.Enqueue((startTick + 300, "settle: form caravan", SettleFormCaravan));
            stepGates["settle: route"] = () => PlayerCaravan() != null;
            sessionSteps.Enqueue((startTick + 600, "settle: route", SettleRoute));
            stepGates["settle: settle"] = () => PlayerCaravan() is RimWorld.Planet.Caravan c && settleTarget.Valid && c.Tile == settleTarget && !c.pather.Moving;
            sessionSteps.Enqueue((startTick + 900, "settle: settle", () =>
            {
                RimWorld.Planet.Caravan c = PlayerCaravan()!;
                RimWorld.Planet.SettleInEmptyTileUtility.Settle(c);
                Note($"settle: settle pressed at tile {c.Tile.tileId}");
            }));
        }
        if (cfg.scenario == "mechmode")
        {
            // Режим группы механоидов через меню кнопки группы (MechanitorControlGroupGizmo.GetWorkModeOptions), c1 выбирает.
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 300, "mechmode: set", MechModeSet));
            }
            sessionSteps.Enqueue((startTick + (cfg.issuer ? 900 : 950), "mechmode: check", MechModeCheck));
        }
        if (cfg.scenario == "celoadout")
        {
            // Комплект снаряжения CE из вкладки «Назначения» (CombatExtended.PawnColumnWorker_Loadout.SetLoadout —
            // синхронный метод CE через Multiplayer API, комплект передаётся [SyncWorker] CE). c1 выбирает, оба записывают.
            // Второй комплект — у обоих одинаково (метка и номер заданы), не командой: в колонии из теста он один.
            sessionSteps.Enqueue((startTick + (cfg.issuer ? 100 : 120), "celoadout: add", () =>
            {
                Type? manager = HarmonyLib.AccessTools.TypeByName("CombatExtended.LoadoutManager");
                Type? loadoutType = HarmonyLib.AccessTools.TypeByName("CombatExtended.Loadout");
                if (manager == null || loadoutType == null) return;
                object l = Activator.CreateInstance(loadoutType, "rwmlwc test", 7777)!;
                HarmonyLib.AccessTools.Method(manager, "AddLoadout").Invoke(null, new[] { l });
                Note("celoadout: added test loadout 7777");
            }));
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 300, "celoadout: set", CeLoadoutSet));
                sessionSteps.Enqueue((startTick + 400, "celoadout: fields", CeLoadoutFields));
            }
            sessionSteps.Enqueue((startTick + (cfg.issuer ? 900 : 950), "celoadout: check", CeLoadoutCheck));
        }
        if (cfg.scenario == "cursors")
        {
            // TST-050: c1 «водит» курсором (точки рядом с центром карты), c2 видит его в цвете c1 с именем.
            if (cfg.issuer)
            {
                sessionSteps.Enqueue((startTick + 200, "cursors: point A", () => CursorAt(3f, 3f)));
                sessionSteps.Enqueue((startTick + 500, "cursors: point B", () => CursorAt(-4f, 2f)));
            }
            else
            {
                sessionSteps.Enqueue((startTick + 700, "cursors: look at remote cursor", CursorLook));
                sessionSteps.Enqueue((startTick + 800, "cursors: report and screenshot", () =>
                {
                    Note($"cursors: seen {string.Join(", ", RWMLWC.Client.SessionView.SessionUi.Cursors.Select(c => $"player {c.Key} map {c.Value.MapId} at {c.Value.X:0.#},{c.Value.Z:0.#} color {RWMLWC.Client.SessionView.SessionUi.ColorOf(c.Key):X6}"))}; drawn last frame {RWMLWC.Client.Maps.RemoteCursors.DrawnLastFrame}, labels {RWMLWC.Client.Maps.RemoteCursors.LabelsLastFrame}");
                    ScreenshotTaker.TakeNonSteamShot("cursors-look");
                }));
            }
        }
        if (cfg.scenario == "blueprints")
        {
            // TST-052 (T-052): роль — по правам, а не по номеру клиента (номера игроков раздаются по порядку
            // подключения). Владелец колонии — хост; второй игрок ставит стены — это предложения, колонисты их не
            // строят; он же пробует утвердить сам — отказ при исполнении; владелец утверждает часть, одну
            // отклоняет — утверждённые строятся.
            Map BpMap() => Find.CurrentMap ?? Find.Maps[0];
            bool OwnerKnown() => BpMap().Parent is RimWorld.Planet.Settlement st && (RWMLWC.Client.World.Colonies.Component?.OwnerOf(st) ?? 0) != 0;
            bool IAmOwner() => RWMLWC.Client.Maps.BlueprintApproval.IsApprover(BpMap(), LockstepClient.PlayerId);
            int Pending() => RWMLWC.Client.Maps.BlueprintApprovalComponent.Component?.Count ?? 0;
            // Стартовые вещи сейва запрещены — без дерева стены не из чего строить: владелец снимает запрет разметкой.
            stepGates["blueprints: unforbid start items"] = OwnerKnown;
            sessionSteps.Enqueue((startTick + 200, "blueprints: unforbid start items", () =>
            {
                if (!IAmOwner()) return;
                Designator_Unforbid unforbid = new Designator_Unforbid();
                List<IntVec3> cells = BpMap().listerThings.AllThings.Where(t => t.Spawned && t.IsForbidden(Faction.OfPlayer)).Select(t => t.Position).Distinct().OrderBy(c => c.x).ThenBy(c => c.z).ToList();
                unforbid.DesignateMultiCell(cells);
                Note($"blueprints: unforbid {cells.Count} cells");
            }));
            stepGates["blueprints: propose walls"] = OwnerKnown;
            sessionSteps.Enqueue((startTick + 500, "blueprints: propose walls", () => { if (!IAmOwner()) BlueprintsPropose(BpMap()); }));
            stepGates["blueprints: approve own proposal"] = () => Pending() > 0;
            sessionSteps.Enqueue((startTick + 900, "blueprints: approve own proposal", () => { if (!IAmOwner()) BlueprintsDecide(BpMap(), 1, true); }));
            // Глазами (TST-052): выделить первый неутверждённый чертёж, камера на него — кнопки «Утвердить»/«Отклонить»
            // и строка в описании видны внизу; снимок игрой (папка Screenshots данных клиента).
            sessionSteps.Enqueue((startTick + 2700, "blueprints: select pending", () =>
            {
                Blueprint? bp = BpMap().listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).OfType<Blueprint>()
                    .Where(RWMLWC.Client.Maps.BlueprintApproval.IsPending).OrderBy(b => b.thingIDNumber).FirstOrDefault();
                if (bp != null)
                {
                    SelectOnly(bp);
                    Find.CameraDriver.SetRootPosAndSize(bp.Position.ToVector3Shifted(), 18f);
                    Note($"blueprints: selected {bp.thingIDNumber} for the screenshot, owner view={IAmOwner()}");
                }
            }));
            sessionSteps.Enqueue((startTick + 2800, "blueprints: screenshot", () =>
            {
                ScreenshotTaker.TakeNonSteamShot(IAmOwner() ? "blueprints-owner" : "blueprints-author");
                Note("blueprints: screenshot saved to " + GenFilePaths.ScreenshotFolderPath);
            }));
            sessionSteps.Enqueue((startTick + 2900, "blueprints: state before approval", () => BlueprintsState(BpMap())));
            sessionSteps.Enqueue((startTick + 3000, "blueprints: approve", () => { if (IAmOwner()) BlueprintsDecide(BpMap(), 6, true); }));
            sessionSteps.Enqueue((startTick + 3100, "blueprints: reject", () => { if (IAmOwner()) BlueprintsDecide(BpMap(), 1, false); }));
            sessionSteps.Enqueue((startTick + 9000, "blueprints: state after approval", () => BlueprintsState(BpMap())));
        }
        if (cfg.issuer && cfg.scenario == "dryad")
        {
            sessionSteps.Enqueue((startTick + 300, "dryad: change caste", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, dryadTreeId) is ThingWithComps tree) || tree.TryGetComp<CompTreeConnection>() is not CompTreeConnection comp) { Note("dryad: no tree"); return; }
                Dialog_ChangeDryadCaste dlg = new Dialog_ChangeDryadCaste(tree);
                Find.WindowStack.Add(dlg);
                GauranlenTreeModeDef? other = DefDatabase<GauranlenTreeModeDef>.AllDefsListForReading.OrderBy(d => d.defName).FirstOrDefault(d => d != comp.desiredMode);
                int before = LockstepClient.CommandsSent;
                comp.desiredMode = other; // как обратный вызов подтверждения окна
                dlg.Close(doCloseSound: false);
                Note($"dryad: chose {other?.defName}, sent={LockstepClient.CommandsSent - before}, local {comp.desiredMode?.defName}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "anomaly")
        {
            // Вкладки сущности (issues Multiplayer #447, #466): режим содержания, «биоферрит», «изучать».
            sessionSteps.Enqueue((startTick + 300, "anomaly: entity tab", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, platformId) is Building_HoldingPlatform plat) || plat.HeldPawn?.TryGetComp<CompHoldingPlatformTarget>() is not CompHoldingPlatformTarget t) { Note("anomaly: no held entity"); return; }
                SelectOnly(plat);
                int before = LockstepClient.CommandsSent;
                FieldWatch.RunAsDrawn(HarmonyLib.AccessTools.Method(typeof(ITab_Entity), "FillTab"), null!, () => { t.containmentMode = EntityContainmentMode.Study; t.extractBioferrite = true; });
                Note($"anomaly: containment sent={LockstepClient.CommandsSent - before}, local {t.containmentMode} bio {t.extractBioferrite}");
                CompStudiable? st = plat.HeldPawn.TryGetComp<CompStudiable>();
                if (st != null)
                {
                    before = LockstepClient.CommandsSent;
                    FieldWatch.RunAsDrawnArgs(HarmonyLib.AccessTools.Method(typeof(ITab_StudyNotes), "DrawTitle"), null, new object[] { default(UnityEngine.Rect) }, () => st.studyEnabled = !st.studyEnabled);
                    Note($"anomaly: study sent={LockstepClient.CommandsSent - before}, local {st.studyEnabled}");
                }
            }));
        }
        if (cfg.issuer && cfg.scenario == "fishing")
        {
            sessionSteps.Enqueue((startTick + 300, "fishing: zone tab", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Zone_Fishing? z = map.zoneManager.AllZones.OfType<Zone_Fishing>().FirstOrDefault();
                if (z == null) { Note("fishing: no zone"); return; }
                SelectOnly(z);
                int before = LockstepClient.CommandsSent;
                FieldWatch.RunAsDrawn(HarmonyLib.AccessTools.Method(typeof(ITab_Fishing), "FillTab"), null!, () => { z.repeatMode = FishRepeatMode.RepeatCount; z.repeatCount = 7; z.pauseWhenSatisfied = true; });
                Note($"fishing: tab sent={LockstepClient.CommandsSent - before}, local {z.repeatMode} x{z.repeatCount}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "clipjoin")
        {
            // Поздний вход с буфером (issue Multiplayer #255): c1 копирует настройки склада A, c2 выходит и
            // возвращается без сейва; c1 то копирует снова, то вставляет в склады B1…Bn (каждый раз в новый).
            sessionSteps.Enqueue((startTick + 300, "clipjoin: copy", () => ClipStep(true, 0)));
            clipSawAlone = false;
            sessionSteps.Enqueue((startTick + 600, "clipjoin: wait for rejoin", ClipWatch));
        }
        if (cfg.issuer && cfg.scenario == "sliders")
        {
            // Ползунки на кнопках (issue Multiplayer #798): уровень топлива, «автозаправка», целевой пси-фокус.
            sessionSteps.Enqueue((startTick + 300, "sliders: drag fuel + toggle", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, sliderThingId) is ThingWithComps b) || b.TryGetComp<CompRefuelable>() is not CompRefuelable comp) { Note("sliders: no refuelable"); return; }
                System.Reflection.MethodBase draw = HarmonyLib.AccessTools.Method(typeof(Gizmo_Slider), nameof(Gizmo_Slider.GizmoOnGUI));
                System.Reflection.MethodBase drawFuel = HarmonyLib.AccessTools.DeclaredMethod(typeof(Gizmo_SetFuelLevel), nameof(Gizmo_SetFuelLevel.GizmoOnGUI));
                System.Reflection.FieldInfo dragging = HarmonyLib.AccessTools.Field(typeof(Gizmo_SetFuelLevel), "draggingBar");
                Gizmo_SetFuelLevel gizmo = new Gizmo_SetFuelLevel(comp);
                float cap = comp.Props.fuelCapacity;
                int before = LockstepClient.CommandsSent;
                dragging.SetValue(null, true);
                FieldWatch.RunAsDrawn(draw, gizmo, () => comp.TargetFuelLevel = cap * 0.3f);
                FieldWatch.RunAsDrawn(draw, gizmo, () => comp.TargetFuelLevel = cap * 0.3f); // тот же кадр ещё раз — не отправлять повторно
                int dragSentN = LockstepClient.CommandsSent - before;
                dragging.SetValue(null, false);
                before = LockstepClient.CommandsSent;
                FieldWatch.RunAsDrawn(draw, gizmo, () => comp.TargetFuelLevel = cap * 0.9f); // не тянут — кнопка лишь повторила значение
                int idleSentN = LockstepClient.CommandsSent - before;
                before = LockstepClient.CommandsSent;
                FieldWatch.RunAsDrawn(drawFuel, gizmo, () => comp.allowAutoRefuel = !comp.allowAutoRefuel);
                int toggleSentN = LockstepClient.CommandsSent - before;
                Note($"sliders: fuel drag sent={dragSentN}, idle sent={idleSentN}, toggle sent={toggleSentN}, local target {comp.TargetFuelLevel:F1}, auto {comp.allowAutoRefuel}");
                Pawn p = map.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                if (p.psychicEntropy != null)
                {
                    System.Reflection.MethodBase drawPsy = HarmonyLib.AccessTools.DeclaredMethod(typeof(PsychicEntropyGizmo), nameof(PsychicEntropyGizmo.GizmoOnGUI));
                    PsychicEntropyGizmo pg = new PsychicEntropyGizmo(p.psychicEntropy);
                    before = LockstepClient.CommandsSent;
                    FieldWatch.RunAsDrawn(drawPsy, pg, () => { p.psychicEntropy.SetPsyfocusTarget(0.2f); p.psychicEntropy.limitEntropyAmount = !p.psychicEntropy.limitEntropyAmount; });
                    Note($"sliders: psyfocus sent={LockstepClient.CommandsSent - before}, local {p.psychicEntropy.TargetPsyfocus:F2}");
                }
            }));
        }
        if (cfg.issuer && cfg.scenario == "sliders")
        {
            // Вкладка содержимого капсулы (issue Multiplayer #221): выбросить часть стопки.
            sessionSteps.Enqueue((startTick + 500, "sliders: timetable paste + colors", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                List<Pawn> cols = map.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).ToList();
                PawnColumnWorker_CopyPasteTimetable worker = new PawnColumnWorker_CopyPasteTimetable();
                HarmonyLib.AccessTools.Method(typeof(PawnColumnWorker_CopyPasteTimetable), "CopyFrom").Invoke(worker, new object[] { cols[0] });
                int before = LockstepClient.CommandsSent;
                HarmonyLib.AccessTools.Method(typeof(PawnColumnWorker_CopyPasteTimetable), "PasteTo").Invoke(worker, new object[] { cols[1] });
                Note($"sliders: timetable paste sent={LockstepClient.CommandsSent - before}, local hour0 {cols[1].timetable.GetAssignment(0).defName}");
                if (ValueCodec.FindThing(map, lampId) is ThingWithComps lamp && lamp.GetComp<CompGlower>() is CompGlower glower)
                {
                    Dialog_GlowerColorPicker gd = new Dialog_GlowerColorPicker(glower, new List<CompGlower>(), Widgets.ColorComponents.All, Widgets.ColorComponents.All);
                    before = LockstepClient.CommandsSent;
                    HarmonyLib.AccessTools.Method(typeof(Dialog_GlowerColorPicker), "SaveColor").Invoke(gd, new object[] { new UnityEngine.Color(1f, 0.2f, 0.2f, 1f) });
                    Note($"sliders: glower color sent={LockstepClient.CommandsSent - before}, local {glower.GlowColor}");
                }
                Area_Allowed? area = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderBy(a => a.ID).FirstOrDefault();
                if (area != null)
                {
                    Dialog_AllowedAreaColorPicker ad = new Dialog_AllowedAreaColorPicker(area);
                    before = LockstepClient.CommandsSent;
                    HarmonyLib.AccessTools.Method(typeof(Dialog_AllowedAreaColorPicker), "SaveColor").Invoke(ad, new object[] { new UnityEngine.Color(0.1f, 0.9f, 0.1f, 1f) });
                    Note($"sliders: area color sent={LockstepClient.CommandsSent - before}, local {area.Color}");
                }
            }));
            sessionSteps.Enqueue((startTick + 700, "sliders: tab checkboxes", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (ValueCodec.FindThing(map, turbineId) is ThingWithComps wt && wt.TryGetComp<CompAutoCut>() is CompAutoCut ac)
                {
                    System.Reflection.MethodBase m = HarmonyLib.AccessTools.Method(typeof(ITab_WindTurbineAutoCut), "DrawAutoCutOptions");
                    int before = LockstepClient.CommandsSent;
                    FieldWatch.RunAsDrawnArgs(m, null, new object[] { 0f, 0f, ac }, () => ac.autoCut = !ac.autoCut);
                    Note($"sliders: turbine autocut sent={LockstepClient.CommandsSent - before}, local {ac.autoCut}");
                }
                if (ValueCodec.FindThing(map, geneBankId) is ThingWithComps gb && gb.TryGetComp<CompGenepackContainer>() is CompGenepackContainer gc)
                {
                    SelectOnly(gb);
                    System.Reflection.MethodBase m = HarmonyLib.AccessTools.Method(typeof(ITab_ContentsGenepackHolder), "DoItemsLists");
                    int before = LockstepClient.CommandsSent;
                    FieldWatch.RunAsDrawn(m, InspectTabManager.GetSharedInstance(typeof(ITab_ContentsGenepackHolder)), () => gc.autoLoad = !gc.autoLoad);
                    Note($"sliders: genebank autoload sent={LockstepClient.CommandsSent - before}, local {gc.autoLoad}");
                }
            }));
            sessionSteps.Enqueue((startTick + 600, "sliders: drug policy entry", () =>
            {
                DrugPolicy pol = Current.Game.drugPolicyDatabase.AllPolicies.OrderBy(p => p.id).First();
                DrugPolicyEntry e = pol[0];
                System.Reflection.MethodBase row = HarmonyLib.AccessTools.Method(typeof(Dialog_ManageDrugPolicies), "DoEntryRow");
                int before = LockstepClient.CommandsSent;
                // Как DoEntryRow: флажок «по расписанию» и «раз в N дней».
                RunEntryRow(row, e, () => { e.allowScheduled = !e.allowScheduled; e.daysFrequency = 3f; });
                Note($"sliders: drug entry {e.drug?.defName} sent={LockstepClient.CommandsSent - before}, local sched {e.allowScheduled}, days {e.daysFrequency}");
            }));
            sessionSteps.Enqueue((startTick + 400, "sliders: drop from pod", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, podId) is ThingWithComps pod) || pod.TryGetComp<CompTransporter>() is not CompTransporter tr) { Note("sliders: no pod"); return; }
                Thing? steel = tr.innerContainer.FirstOrDefault(x => x.def == ThingDefOf.Steel);
                if (steel == null) { Note("sliders: no steel in pod"); return; }
                SelectOnly(pod);
                ITab_ContentsTransporter tab = (ITab_ContentsTransporter)InspectTabManager.GetSharedInstance(typeof(ITab_ContentsTransporter));
                int before = LockstepClient.CommandsSent;
                HarmonyLib.AccessTools.Method(typeof(ITab_ContentsTransporter), "OnDropThing").Invoke(tab, new object[] { steel, 20 });
                Note($"sliders: pod drop sent={LockstepClient.CommandsSent - before}, local in pod {tr.innerContainer.TotalStackCountOfDef(ThingDefOf.Steel)}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "rename")
        {
            sessionSteps.Enqueue((startTick + 300, "rename: pawn", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Pawn p = map.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                int before = LockstepClient.CommandsSent;
                // Как кнопка «Принять» окна Dialog_NamePawn.
                p.Name = new NameTriple("Тест", "Тестик", "Тестов");
                if (p.story != null) p.story.Title = "испытатель";
                Note($"rename: sent={LockstepClient.CommandsSent - before}, local name {p.Name.ToStringFull}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "gear")
        {
            sessionSteps.Enqueue((startTick + 300, "gear: drop + eat", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Pawn p = map.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                SelectOnly(p);
                ITab_Pawn_Gear tab = (ITab_Pawn_Gear)InspectTabManager.GetSharedInstance(typeof(ITab_Pawn_Gear));
                Thing? steel = p.inventory.innerContainer.FirstOrDefault(x => x.def == ThingDefOf.Steel);
                Thing? meal = p.inventory.innerContainer.FirstOrDefault(x => x.def == ThingDefOf.MealSimple);
                Apparel? ap = p.apparel.WornApparel.OrderBy(a => a.thingIDNumber).FirstOrDefault();
                int before = LockstepClient.CommandsSent;
                HarmonyLib.AccessTools.Method(typeof(ITab_Pawn_Gear), "InterfaceDrop").Invoke(tab, new object[] { steel! });
                if (ap != null) HarmonyLib.AccessTools.Method(typeof(ITab_Pawn_Gear), "InterfaceDrop").Invoke(tab, new object[] { ap });
                FoodUtility.IngestFromInventoryNow(p, meal!);
                p.outfits.forcedHandler.Reset(); // как кнопка «снять принудительное» вкладки «Назначения»
                Note($"gear: drop steel, drop {ap?.def.defName}, eat meal: sent={LockstepClient.CommandsSent - before}, local inv {p.inventory.innerContainer.Count}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "beds")
        {
            sessionSteps.Enqueue((startTick + 300, "beds: assign", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                List<Pawn> cols = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
                if (bedIds.Count < 2 || cols.Count < 2) { Note("beds: not enough"); return; }
                Building_Bed b0 = (Building_Bed)ValueCodec.FindThing(map, bedIds[0])!;
                Building_Bed b1 = (Building_Bed)ValueCodec.FindThing(map, bedIds[1])!;
                int before = LockstepClient.CommandsSent;
                // Как кнопки окна «Назначить владельца».
                b0.CompAssignableToPawn.TryAssignPawn(cols[0]);
                b1.CompAssignableToPawn.TryAssignPawn(cols[1]);
                Note($"beds: assign {cols[0].LabelShort}->{b0.thingIDNumber}, {cols[1].LabelShort}->{b1.thingIDNumber}: sent={LockstepClient.CommandsSent - before}, local owners {b0.OwnersForReading.Count}");
            }));
            sessionSteps.Enqueue((startTick + 450, "beds: unassign", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Building_Bed b1 = (Building_Bed)ValueCodec.FindThing(map, bedIds[1])!;
                Pawn? owner = b1.OwnersForReading.FirstOrDefault();
                if (owner == null) { Note("beds: no owner to unassign"); return; }
                b1.CompAssignableToPawn.TryUnassignPawn(owner);
                Note($"beds: unassign {owner.LabelShort} from {b1.thingIDNumber}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "prisoner")
        {
            sessionSteps.Enqueue((startTick + 300, "prisoner: modes", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, prisonerId) is Pawn pr) || !(ValueCodec.FindThing(map, slaveId) is Pawn sl)) { Note("prisoner: none"); return; }
                int before = LockstepClient.CommandsSent;
                // Как переключатели вкладки пленника.
                pr.guest.SetExclusiveInteraction(PrisonerInteractionModeDefOf.AttemptRecruit);
                PrisonerInteractionModeDef? nonEx = DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading.FirstOrDefault(d => !d.isNonExclusiveInteraction == false);
                if (nonEx != null) pr.guest.ToggleNonExclusiveInteraction(nonEx, true);
                // Как переключатель вкладки раба (поле пишется прямо из отрисовки DoSlaveTab).
                SelectOnly(sl);
                SlaveInteractionModeDef? other = DefDatabase<SlaveInteractionModeDef>.AllDefsListForReading.FirstOrDefault(d => d != sl.guest.slaveInteractionMode);
                FieldWatch.RunWatched(sl.guest, () => sl.guest.slaveInteractionMode = other);
                Note($"prisoner: recruit + {nonEx?.defName}, slave -> {other?.defName}: sent={LockstepClient.CommandsSent - before}, local {pr.guest.ExclusiveInteractionMode?.defName}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "genes")
        {
            sessionSteps.Enqueue((startTick + 400, "genes: start xenogerm", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, genesAsmId) is Building_GeneAssembler asm)) { Note("genes: no assembler"); return; }
                List<Genepack> packs = asm.GetGenepacks(includePowered: true, includeUnpowered: true);
                int before = LockstepClient.CommandsSent;
                asm.Start(packs, 0, "Тестовый ксенотип", DefDatabase<XenotypeIconDef>.AllDefsListForReading.FirstOrDefault()!); // как кнопка окна «Создать ксенозародыш»
                Note($"genes: start with {packs.Count} packs, sent={LockstepClient.CommandsSent - before}, local working={asm.Working}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "growth")
        {
            sessionSteps.Enqueue((startTick + 300, "growth: open + choose", () =>
            {
                ChoiceLetter_GrowthMoment? letter = Find.LetterStack.LettersListForReading.OfType<ChoiceLetter_GrowthMoment>().FirstOrDefault();
                if (letter == null) { Note("growth: no letter"); return; }
                letter.OpenLetter(); // варианты (случайно, у каждого свои) и окно
                SkillDef? skill = letter.passionChoices?.FirstOrDefault();
                Trait? trait = letter.traitChoices?.FirstOrDefault();
                int before = LockstepClient.CommandsSent;
                // Как кнопка «OK» окна.
                letter.MakeChoices(skill != null ? new List<SkillDef> { skill } : new List<SkillDef>(), trait!);
                Find.WindowStack.TryRemove(typeof(Dialog_GrowthMomentChoices), doCloseSound: false);
                Find.LetterStack.RemoveLetter(letter);
                Note($"growth: chose {skill?.defName} + {trait?.def.defName}/{trait?.Degree}, sent={LockstepClient.CommandsSent - before}, letters now {Find.LetterStack.LettersListForReading.Count}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "surgery")
        {
            // Вкладка «Здоровье»: операции без части тела и с частью тела — как выбор в меню «Добавить счёт».
            sessionSteps.Enqueue((startTick + 300, "surgery: add bills", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Pawn? p = map.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).FirstOrDefault();
                RecipeDef? an = DefDatabase<RecipeDef>.GetNamedSilentFail("Anesthetize");
                RecipeDef? rem = DefDatabase<RecipeDef>.GetNamedSilentFail("RemoveBodyPart");
                if (p == null || an == null || rem == null) { Note("surgery: nothing"); return; }
                BodyPartRecord leg = p.RaceProps.body.AllParts.First(x => x.def.defName == "Leg");
                int before = LockstepClient.CommandsSent;
                HealthCardUtility.CreateSurgeryBill(p, an, null);
                HealthCardUtility.CreateSurgeryBill(p, rem, leg);
                Note($"surgery: 2 bills for {p.LabelShort}, sent={LockstepClient.CommandsSent - before}, local bills {p.BillStack.Count}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "turret")
        {
            sessionSteps.Enqueue((startTick + 400, "turret: order attack", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                if (!(ValueCodec.FindThing(map, turretId) is Building_Turret t)) { Note("turret: none"); return; }
                Thing? prey = ValueCodec.FindThing(map, turretPreyId);
                if (prey == null) { Note("turret: no prey"); return; }
                SelectOnly(t);
                int before = LockstepClient.CommandsSent;
                t.OrderAttack(new LocalTargetInfo(prey)); // как прицел игры после щелчка «Атаковать» (Targeter.OrderVerbForceTarget)
                Note($"turret: order attack {prey.LabelShort} {prey.thingIDNumber} at {prey.Position}: sent={LockstepClient.CommandsSent - before}, local forced {((Building_TurretGun)t).ForcedTarget}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "areas")
        {
            // Окно «Области»: новая, копия (клетки), инвертировать, удалить — как кнопки окна.
            sessionSteps.Enqueue((startTick + 300, "areas: new + copy", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                map.areaManager.TryMakeNewAllowed(out Area_Allowed _);
                Area src = map.areaManager.Home;
                if (map.areaManager.TryMakeNewAllowed(out Area_Allowed copy))
                {
                    foreach (IntVec3 c in src.ActiveCells) copy[c] = true;
                }
                Note($"areas: new + copy of home ({src.TrueCount} cells) pressed");
            }));
            sessionSteps.Enqueue((startTick + 450, "areas: invert + delete", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                List<Area_Allowed> allowed = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderBy(a => a.ID).ToList();
                allowed[allowed.Count - 1].Invert();
                allowed[0].Delete();
                Note($"areas: invert {allowed[allowed.Count - 1].ID}, delete {allowed[0].ID} pressed");
            }));
            sessionSteps.Enqueue((startTick + 600, "areas: copy big", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Area src = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderByDescending(a => a.TrueCount).First();
                // Как кнопка «Копировать» строки, но клетки — не все: шахматный узор, чтобы проверить отрезки.
                if (map.areaManager.TryMakeNewAllowed(out Area_Allowed copy))
                {
                    foreach (IntVec3 c in src.ActiveCells) if ((c.x + c.z) % 3 == 0) copy[c] = true;
                }
                Note($"areas: copy of {src.ID} pressed");
            }));
        }
        if (cfg.issuer && cfg.scenario == "policies")
        {
            // Окно политик одежды: «Новая», «Копировать», «По умолчанию», «Удалить» — как кнопки окна.
            sessionSteps.Enqueue((startTick + 300, "policies: open + new", () =>
            {
                Dialog_ManageApparelPolicies d = new Dialog_ManageApparelPolicies(Current.Game.outfitDatabase.DefaultOutfit());
                Find.WindowStack.Add(d);
                HarmonyLib.Traverse t = HarmonyLib.Traverse.Create(d);
                t.Property("SelectedPolicy").SetValue(t.Method("CreateNewPolicy").GetValue());
                Note("policies: new pressed");
            }));
            sessionSteps.Enqueue((startTick + 400, "policies: copy", () =>
            {
                Window? d = Find.WindowStack.Windows.FirstOrDefault(w => w is Dialog_ManageApparelPolicies);
                ApparelPolicy src = Current.Game.outfitDatabase.AllOutfits.OrderBy(p => p.id).Last(p => p.id >= 0);
                if (d == null) { Note("policies: no window"); return; }
                HarmonyLib.Traverse t = HarmonyLib.Traverse.Create(d);
                Policy val = t.Method("CreateNewPolicy").GetValue<Policy>();
                val.CopyFrom(src);
                t.Property("SelectedPolicy").SetValue(val);
                Note($"policies: copy of {src.id} pressed");
            }));
            sessionSteps.Enqueue((startTick + 500, "policies: default + delete", () =>
            {
                Window? d = Find.WindowStack.Windows.FirstOrDefault(w => w is Dialog_ManageApparelPolicies);
                if (d == null) { Note("policies: no window"); return; }
                List<ApparelPolicy> all = Current.Game.outfitDatabase.AllOutfits.OrderBy(p => p.id).ToList();
                HarmonyLib.Traverse t = HarmonyLib.Traverse.Create(d);
                t.Method("SetDefaultPolicy", new[] { typeof(ApparelPolicy) }).GetValue(all[all.Count - 1]);
                AcceptanceReport rep = t.Method("TryDeletePolicy", new[] { typeof(ApparelPolicy) }).GetValue<AcceptanceReport>(all[1]);
                Note($"policies: default {all[all.Count - 1].id}, delete {all[1].id} accepted={rep.Accepted}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "naming")
        {
            // Итог окна — как кнопка «Готово» (оба имени).
            sessionSteps.Enqueue((startTick + 400, "naming: confirm", () =>
            {
                int before = LockstepClient.CommandsSent;
                NamePlayerFactionDialogUtility.Named("Тест Фракция");
                if (Find.Maps[0].Parent is Settlement st)
                {
                    NamePlayerSettlementDialogUtility.Named(st, "Тест Поселение");
                }
                Find.WindowStack.TryRemove(typeof(Dialog_NamePlayerFactionAndSettlement), doCloseSound: false);
                Note($"naming: confirmed, sent={LockstepClient.CommandsSent - before}");
            }));
        }
        if (cfg.issuer && cfg.scenario == "psyritual")
        {
            // Пси-ритуал Anomaly (провокация пустоты) — как игрок: окно у места ритуала, «Начать» (PsychicRitualSync, операция 58).
            sessionSteps.Enqueue((startTick + 500, "psyritual: open window", PsyRitualOpenWindow));
            sessionSteps.Enqueue((startTick + 600, "psyritual: press begin", PsyRitualPressBegin));
        }
        if (cfg.issuer && cfg.scenario == "ritual")
        {
            // Ритуал взлёта гравикорабля (Odyssey) — как игрок: окно ритуала у пульта, кнопка «Начать» (RitualSync, операция 57).
            sessionSteps.Enqueue((startTick + 300, "ritual: build ship", () => RWMLWC.Client.Input.WorldCommands.SendTestOp(RWMLWC.Client.Input.WorldCommands.TestGravshipOp, 0, 0)));
            sessionSteps.Enqueue((startTick + 700, "ritual: open window", RitualOpenWindow));
            sessionSteps.Enqueue((startTick + 800, "ritual: press begin", RitualPressBegin));
            foreach (int dt in new[] { 1200, 2000, 3000, 4500 })
            {
                sessionSteps.Enqueue((startTick + dt, "ritual: state", () => Note("ritual: lords " + string.Join(", ", Find.Maps[0].lordManager.lords.Select(l => $"{l.LordJob?.GetType().Name}:{l.ownedPawns.Count}:{l.CurLordToil?.GetType().Name}")) + $"; letters {Find.LetterStack.LettersListForReading.Count}: " + string.Join(" | ", Find.LetterStack.LettersListForReading.Select(x => x.Label.ToString())))));
            }
        }
        if (cfg.issuer && cfg.scenario == "gravship")
        {
            // TST-081: c1 командами строит маленький корабль и взлетает с ним на соседнюю клетку мира.
            sessionSteps.Enqueue((startTick + 300, "gravship: build", () => RWMLWC.Client.Input.WorldCommands.SendTestOp(RWMLWC.Client.Input.WorldCommands.TestGravshipOp, 0, 0)));
            sessionSteps.Enqueue((startTick + 900, "gravship: launch", () => RWMLWC.Client.Input.WorldCommands.SendTestOp(RWMLWC.Client.Input.WorldCommands.TestGravshipOp, 1, 0)));
            // gravabort=1: прибытие к другой колонии — нажать «отменить посадку» (как кнопка и окно подтверждения).
            if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("gravabort=1"))
            {
                stepGates["gravship: abort landing"] = () => HarmonyLib.Traverse.Create(Find.GravshipController).Field("landingMap").GetValue<Map>() != null;
                sessionSteps.Enqueue((startTick + 1200, "gravship: abort landing", () => HarmonyLib.Traverse.Create(Find.GravshipController).Method("AbortLanding").GetValue()));
            }
            // gravland=1: прибытие к другой колонии — поставить маркер инструментом переноса у центра карты.
            if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("gravland=1"))
            {
                stepGates["gravship: place marker"] = () => HarmonyLib.Traverse.Create(Find.GravshipController).Field("landingMap").GetValue<Map>() != null;
                sessionSteps.Enqueue((startTick + (RWMLWC.Client.World.CaravanSelfTest.ArmKey("gravfixed=1") ? 3000 : 1200), "gravship: place marker", () =>
                {
                    Map landing = HarmonyLib.Traverse.Create(Find.GravshipController).Field("landingMap").GetValue<Map>();
                    Designator_MoveGravship d = Find.GravshipController.MoveDesignator();
                    IntVec3 spot = landing.Center + new IntVec3(0, 0, 30);
                    Note($"gravship: placing marker near {spot} on map {landing.uniqueID}, valid={d.CanDesignateCell(spot).Accepted}");
                    d.DesignateSingleCell(spot);
                }));
            }
            // Этап 2: после прибытия на новой карте стоит маркер посадки — нажать «подтвердить посадку», как кнопка.
            stepGates["gravship: confirm landing"] = () => Find.Maps.Any(m => m.listerThings.ThingsOfDef(ThingDefOf.GravshipLandingMarker).Any());
            sessionSteps.Enqueue((startTick + (RWMLWC.Client.World.CaravanSelfTest.ArmKey("gravfixed=1") ? 3100 : 1500), "gravship: confirm landing", () =>
            {
                GravshipLandingMarker marker = Find.Maps.SelectMany(m => m.listerThings.ThingsOfDef(ThingDefOf.GravshipLandingMarker)).OfType<GravshipLandingMarker>().First();
                marker.BeginLanding(Find.GravshipController);
            }));
            sessionSteps.Enqueue((startTick + 4000, "gravship: state", () =>
                Note($"gravship: state — maps {Find.Maps.Count}, engines {Find.Maps.Sum(m => m.listerThings.ThingsOfDef(ThingDefOf.GravEngine).Count)}, in flight {(Current.Game.Gravship != null)}")));
        }
        if (cfg.scenario == "coauthor")
        {
            // TST-075: соавтор (colonychoice=join) получает полный доступ к карте колонии сам, когда хозяин её занял.
            Map CoMap() => Find.Maps[0];
            RimWorld.Planet.Settlement? CoColony() => CoMap().Parent as RimWorld.Planet.Settlement;
            bool IsColonyOwner() => CoColony() != null && RWMLWC.Client.World.Colonies.Component?.OwnerOf(CoColony()!) == LockstepClient.PlayerId;
            stepGates["coauthor: owner claims the map"] = () => CoColony() != null && (RWMLWC.Client.World.Colonies.Component?.MembersOf(CoColony()!).Any() ?? false);
            sessionSteps.Enqueue((startTick + 500, "coauthor: owner claims the map", () =>
            {
                if (IsColonyOwner())
                {
                    RWMLWC.Client.Maps.MapAccess.Claim(CoMap());
                    Note("coauthor: colony owner claims map " + CoMap().uniqueID);
                }
            }));
            sessionSteps.Enqueue((startTick + 2500, "coauthor: state", () =>
                Note($"coauthor: player {LockstepClient.PlayerId}, colony owner={IsColonyOwner()}, map owner {RWMLWC.Client.Maps.MapAccess.OwnerOf(CoMap().uniqueID)}, my level {RWMLWC.Client.Maps.MapAccess.MyLevel(CoMap().uniqueID)}, members [{string.Join(",", RWMLWC.Client.World.Colonies.Component?.MembersOf(CoColony()!) ?? Enumerable.Empty<int>())}]")));
        }
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("playertrade=1"))
        {
            // TST-036, этап 3 (вместе с caravantest/exchangetest): гость предлагает 10 стали за 5 штук вещи с карты хозяина,
            // хозяин принимает. Роли — по состоянию игры, не по номеру клиента.
            Pawn? MyGuest() => Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned)
                .Where(p => RWMLWC.Client.Maps.GuestsComponent.Component?.GuestPlayer(p) == LockstepClient.PlayerId).OrderBy(p => p.thingIDNumber).FirstOrDefault();
            if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("tradeclaim=1"))
            {
                // Хозяин колонии занимает её карту («Карты и права»): у гостя прав нет.
                sessionSteps.Enqueue((startTick + 2000, "trade: owner claims map", () =>
                {
                    Map? own = Find.Maps.FirstOrDefault(mm => mm.Parent is RimWorld.Planet.Settlement st && RWMLWC.Client.World.Colonies.Component?.OwnerOf(st) == LockstepClient.PlayerId && mm.uniqueID != 0);
                    if (own != null) { RWMLWC.Client.Maps.MapAccess.Claim(own); Note("trade: owner claims map " + own.uniqueID); }
                }));
            }
            stepGates["trade: give guest steel"] = () => MyGuest() != null || (RWMLWC.Client.World.PlayerTrade.Component?.offers.Count ?? 0) > 0 || Find.TickManager.TicksGame > startTick + 40000;
            sessionSteps.Enqueue((startTick + 3000, "trade: give guest steel", () =>
            {
                Pawn? g = MyGuest();
                if (g != null) RWMLWC.Client.Input.WorldCommands.SendOp(RWMLWC.Client.World.PlayerTrade.OpTestGive, w => { w.WriteInt32(g.MapHeld.uniqueID); w.WriteInt32(10); });
            }));
            stepGates["trade: propose"] = () => MyGuest() == null || MyGuest()!.inventory.innerContainer.Any(t => t.def == ThingDefOf.Steel && t.stackCount >= 10);
            sessionSteps.Enqueue((startTick + 3100, "trade: propose", () =>
            {
                Pawn? g = MyGuest();
                if (g == null) return;
                Thing steel = g.inventory.innerContainer.First(t => t.def == ThingDefOf.Steel && t.stackCount >= 10);
                Thing? want = g.MapHeld.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
                    .Where(t => t.Spawned && t.def.category == ThingCategory.Item && t.stackCount >= 5 && t.def != ThingDefOf.Steel).OrderBy(t => t.thingIDNumber).FirstOrDefault();
                if (want == null) { Note("trade: nothing to ask for on the host map"); return; }
                Note($"trade: proposing 10 steel ({steel.thingIDNumber}) for 5 {want.def.defName} ({want.thingIDNumber}, stack {want.stackCount})");
                RWMLWC.Client.World.PlayerTrade.SendPropose(g, new[] { (steel, 10) }, new[] { (want, 5) });
            }));
            stepGates["trade: look"] = () => (RWMLWC.Client.World.PlayerTrade.Component?.offers.Count ?? 0) > 0;
            sessionSteps.Enqueue((startTick + 3150, "trade: look", () =>
            {
                var o = RWMLWC.Client.World.PlayerTrade.Component!.offers[0];
                Map? m = Find.Maps.FirstOrDefault(x => x.uniqueID == o.mapId);
                Pawn? g = MyGuest();
                // Как игрок: нажатие кнопки на гостевой пешке (LocalCommand_Action — на месте, без команды и прав).
                Pawn? guestPawn = g ?? m?.mapPawns.AllPawnsSpawned.FirstOrDefault(p => (RWMLWC.Client.Maps.GuestsComponent.Component?.GuestPlayer(p) ?? 0) != 0);
                string label = g != null ? "Предложить обмен" : "Сделки";
                Gizmo? button = guestPawn?.GetGizmos().FirstOrDefault(x => x is Command_Action a && a.defaultLabel == label);
                button?.ProcessInput(new UnityEngine.Event());
                Note($"trade: pressed '{label}' (found {button != null}), my level on map {m?.uniqueID}: {(m != null ? RWMLWC.Client.Maps.MapAccess.MyLevel(m.uniqueID).ToString() : "-")}, windows: offers={Find.WindowStack.IsOpen<RWMLWC.Client.World.Dialog_TradeOffers>()}, trade={Find.WindowStack.IsOpen<RWMLWC.Client.World.Dialog_PlayerTrade>()}");
            }));
            sessionSteps.Enqueue((startTick + 3180, "trade: screenshot", () =>
            {
                ScreenshotTaker.TakeNonSteamShot("trade-look");
                Note("trade: screenshot saved to " + GenFilePaths.ScreenshotFolderPath);
            }));
            stepGates["trade: accept"] = () => (RWMLWC.Client.World.PlayerTrade.Component?.offers.Count ?? 0) > 0;
            sessionSteps.Enqueue((startTick + 3200, "trade: accept", () =>
            {
                var o = RWMLWC.Client.World.PlayerTrade.Component!.offers[0];
                Map? m = Find.Maps.FirstOrDefault(x => x.uniqueID == o.mapId);
                if (m != null && RWMLWC.Client.World.PlayerTrade.MayAccept(m, LockstepClient.PlayerId)) RWMLWC.Client.World.PlayerTrade.SendAccept(o.id);
            }));
            stepGates["trade: state"] = () => (RWMLWC.Client.World.PlayerTrade.Component?.offers.Count ?? 0) == 0;
            sessionSteps.Enqueue((startTick + 4500, "trade: state", () =>
            {
                Pawn? g = Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned).Where(p => (RWMLWC.Client.Maps.GuestsComponent.Component?.GuestPlayer(p) ?? 0) != 0).OrderBy(p => p.thingIDNumber).FirstOrDefault();
                Note($"trade: state — offers [{RWMLWC.Client.World.PlayerTrade.Component?.Digest()}], guest {g?.thingIDNumber} inventory [{string.Join(",", g?.inventory.innerContainer.Select(t => t.def.defName + "x" + t.stackCount) ?? Enumerable.Empty<string>())}]");
            }));
        }
        if (cfg.issuer && cfg.scenario == "squads")
        {
            // TST-060, ч. 1: c1 создаёт два отряда, назначает участников и пешек, переводит пешку,
            // затем просит общий снимок: после загрузки отряды должны остаться теми же у обоих.
            sessionSteps.Enqueue((startTick + 300, "squads: create", () => SquadsStep(map => { RWMLWC.Client.Maps.Squads.Create(map, "Альфа"); RWMLWC.Client.Maps.Squads.Create(map, "Бета"); })));
            sessionSteps.Enqueue((startTick + 400, "squads: members", () => SquadsStep(map =>
            {
                int me = LockstepClient.PlayerId;
                int other = RWMLWC.Client.SessionView.SessionUi.Players.Select(p => p.PlayerId).Where(id => id != me).DefaultIfEmpty(0).Min();
                RWMLWC.Client.Maps.Squads.SetMember(map, 1, me, true);
                RWMLWC.Client.Maps.Squads.SetMember(map, 2, other, true);
                Note($"squads: members sent, me={me} other={other}");
            })));
            sessionSteps.Enqueue((startTick + 500, "squads: assign", () => SquadsStep(map =>
            {
                List<Pawn> colonists = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
                RWMLWC.Client.Maps.Squads.AssignPawns(map, 1, colonists.Take(1));
                RWMLWC.Client.Maps.Squads.AssignPawns(map, 2, colonists.Skip(1).Take(1));
            })));
            sessionSteps.Enqueue((startTick + 700, "squads: move first pawn to squad 2", () => SquadsStep(map =>
                RWMLWC.Client.Maps.Squads.AssignPawns(map, 2, map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Take(1)))));
            sessionSteps.Enqueue((startTick + 900, "squads: digest before reload", () => SquadsStep(map => { })));
            sessionSteps.Enqueue((startTick + 950, "absence: autopilot for map", () => SquadsStep(map => RWMLWC.Client.Maps.AbsenceModes.Set(map, RWMLWC.Client.Maps.AbsenceMode.Autopilot))));
            sessionSteps.Enqueue((startTick + 1000, "squads: common snapshot", () => { Note("squads: requesting a common snapshot"); LockstepClient.RequestCommonSnapshot(); }));
            // TST-060, ч. 2 (T-061): после снимка у c1 — отряд «Альфа» без пешек, пешки первого и второго
            // колонистов в «Бете» (участник c2), третий колонист общий.
            // Шаги ждут, пока у c1 исполнятся его же команды об отрядах (команды отстающего клиента
            // встают в общий порядок позже, чем он их отдал).
            stepGates["squads: draft foreign via UI"] = () =>
            {
                Map m = Find.CurrentMap ?? Find.Maps[0];
                Pawn? first = m.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
                RWMLWC.Client.Maps.Squad? squad = first == null ? null : RWMLWC.Client.Maps.Squads.Component?.SquadOf(first.thingIDNumber);
                return squad != null && squad.id == 2 && !squad.players.Contains(LockstepClient.PlayerId);
            };
            sessionSteps.Enqueue((startTick + 1300, "squads: draft foreign via UI", () => SquadDraft(0, false)));
            sessionSteps.Enqueue((startTick + 1400, "squads: draft foreign bypassing UI", () => SquadDraft(0, true)));
            sessionSteps.Enqueue((startTick + 1500, "squads: draft foreign without selection bypassing UI", () => SquadDraft(0, true, select: false)));
            sessionSteps.Enqueue((startTick + 1600, "squads: draft common pawn", () => SquadDraft(2, false)));
            sessionSteps.Enqueue((startTick + 1800, "squads: work of foreign bypassing UI", SquadForeignWork));
            // T-062: имя и цвет своего отряда меняются, чужого — нет (c1 — участник «Альфы», не «Беты»).
            sessionSteps.Enqueue((startTick + 2000, "squads: rename and recolor own", () => SquadsStep(map =>
            {
                RWMLWC.Client.Maps.Squads.Rename(map, 1, "Орлы");
                RWMLWC.Client.Maps.Squads.SetColor(map, 1, RWMLWC.Client.Maps.Squads.Palette[2]);
            })));
            sessionSteps.Enqueue((startTick + 2100, "squads: rename and recolor foreign", () => SquadsStep(map =>
            {
                RWMLWC.Client.Maps.Squads.Rename(map, 2, "Чужие");
                RWMLWC.Client.Maps.Squads.SetColor(map, 2, RWMLWC.Client.Maps.Squads.Palette[3]);
            })));
            // Для проверки глазами: окно «Отряды» открыто, камера на пешке «Беты» (кольца цвета), она выделена.
            sessionSteps.Enqueue((startTick + 2300, "squads: show window", () => SquadsStep(map =>
            {
                Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
                if (pawn != null)
                {
                    SelectOnly(pawn);
                    // Пешка левее центра экрана: окно справа её не закроет, кольца видны.
                    Find.CameraDriver.SetRootPosAndSize(pawn.Position.ToVector3Shifted() + new UnityEngine.Vector3(10f, 0f, 0f), 14f);
                    List<Gizmo> gizmos = pawn.GetGizmos().ToList();
                    Note($"squads: {pawn.LabelShort} gizmos: commands {gizmos.Count(g => g is Command)}, disabled {gizmos.Count(g => g is Command && g.Disabled)}"
                        + $", draft disabled={gizmos.OfType<Command_Toggle>().FirstOrDefault(t => t.hotKey == KeyBindingDefOf.Command_ColonistDraft)?.Disabled}");
                }
                RWMLWC.Client.Maps.Dialog_Squads window = new RWMLWC.Client.Maps.Dialog_Squads();
                Find.WindowStack.Add(window);
                window.windowRect.x = Verse.UI.screenWidth - window.windowRect.width - 8f;
            })));
            // Снимок окна игрой самой (внешний захват экрана окно Vulkan без фокуса не видит): папка Screenshots данных c1.
            sessionSteps.Enqueue((startTick + 2400, "squads: screenshot", () =>
            {
                ScreenshotTaker.TakeNonSteamShot("squads-look");
                Note("squads: screenshot saved to " + GenFilePaths.ScreenshotFolderPath);
            }));
        }
        if (cfg.issuer && cfg.scenario == "gizmo")
        {
            sessionSteps.Enqueue((startTick + 300, "gizmo: draft", GizmoDraft));
            sessionSteps.Enqueue((startTick + 400, "gizmo: forbid", GizmoForbid));
            sessionSteps.Enqueue((startTick + 500, "gizmo: attack", GizmoAttack));
            sessionSteps.Enqueue((startTick + 600, "gizmo: plant menu", GizmoPlantMenu));
            sessionSteps.Enqueue((startTick + 700, "gizmo: menu option", GizmoMenuOption));
        }
        RandTracer.MaxFrames = cfg.traceFrames;
        snapshotDone = false;
        snapshotToApply = null;
        Note($"run started: #{cfg.queueIndex}, tick={startTick}, scenario={cfg.scenario}, ticks={cfg.ticks}, trace={cfg.trace}, quit={cfg.quit}, file={Path.GetFileName(hashFile)}");
    }

    /// <summary>Сейв загружен при включённой метке. Если задан сервер — подключаемся до первого тика.</summary>
    public static void OnGameLoaded(Config cfg)
    {
        if (cfg.quit)
        {
            // Автоматический прогон: снимать паузу с самого начала (в сессии это просьба серверу).
            automationActive = true;
        }
        if (cfg.hostSession && LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            // Совместный тест двух машин: сессия в игре хоста, друг входит через Steam. SteamID и ник Steam в журнал
            // автопрогона не пишем (он попадает в публичный репозиторий): имя игрока — из метки.
            RWMLWC.Client.Net.HostedSession.Start(Find.TickManager.TicksGame, seed: 7);
            RWMLWC.Client.Net.SteamInvite.AdvertiseHost();
            LockstepClient.HoldSeconds = cfg.holdSec;
            LockstepClient.HoldUntilPlayers = 2; // ждём друга (не дольше holdsec), затем оба начинают с одного тика
            LockstepClient.ForceSnapshotSender = true;
            LockstepClient.ConnectPassword = RWMLWC.Client.Net.HostedSession.Password;
            LockstepClient.Connect("127.0.0.1", RWMLWC.Client.Net.HostedSession.Port, RWMLWC.Client.Net.HostedSession.Thumbprint, cfg.playerName);
            Note($"hostsession: open at tick {Find.TickManager.TicksGame}, steam={RWMLWC.Client.Net.SteamNet.Available}, hold {cfg.holdSec} s");
            return;
        }
        if (cfg.serverHost != null && LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            LockstepClient.HoldSeconds = cfg.holdSec;
            LockstepClient.ForceSnapshotSender = cfg.snapSender;
            LockstepClient.Connect(cfg.serverHost, cfg.serverPort, cfg.thumbprint, cfg.playerName);
        }
    }

    /// <summary>Вызывается в первом тике прогона, уже в контексте симуляции (после MapRandContext.BeginTick).</summary>
    public static void ApplyScenarioIfPending()
    {
        string? scenario = pendingScenario;
        if (scenario == null)
        {
            return;
        }
        pendingScenario = null;
        // Сценарий меняет мир у каждого клиента сам (не командой). Мир с уже применённым сценарием мог прийти
        // снимком от другого игрока (вход берёт мир тех, кто в игре) — тогда второй раз не применяем.
        TestScenarioState? state = Current.Game?.GetComponent<TestScenarioState>();
        if (state != null && state.applied.Contains(scenario))
        {
            Note($"scenario {scenario}: already applied in this world (came with the snapshot), skipped");
            return;
        }
        state?.applied.Add(scenario);
        try
        {
            switch (scenario)
            {
                case "modmech":
                    ModMechSpawn();
                    break;
                case "modwinclicks":
                case "asfslot":
                    ModWinSpawn();
                    break;
                case "players":
                    playersStart = Find.TickManager.TicksGame;
                    break;
                case "vehicles":
                    VehiclesSpawn();
                    break;
                case "vehiclechaos":
                    VehiclesSpawn(8, perMod: true, crew: true);
                    break;
                case "vehiclecaravan":
                    VehiclesSpawn(2, perMod: false, crew: false);
                    break;
                case "crafting":
                    CraftSpawn();
                    break;
                case "ritual":
                    ritualStart = Find.TickManager.TicksGame;
                    break;
                case "policies":
                case "areas":
                case "surgery":
                case "rename":
                    break;
                case "anomaly":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef? pd = DefDatabase<ThingDef>.GetNamedSilentFail("HoldingPlatform");
                        if (pd == null || PawnKindDefOf.Fingerspike == null) { Note("anomaly: no Anomaly"); break; }
                        IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(5, 0, 5), m0, 15f, x => GenAdj.OccupiedRect(x, Rot4.North, pd.size).Cells.All(cc => cc.InBounds(m0) && cc.Standable(m0) && cc.GetEdifice(m0) == null && cc.GetFirstItem(m0) == null && cc.GetPlant(m0) == null));
                        Thing plat = GenSpawn.Spawn(ThingMaker.MakeThing(pd, pd.MadeFromStuff ? GenStuff.DefaultStuffFor(pd) : null), c, m0);
                        plat.SetFaction(Faction.OfPlayer);
                        Pawn ent = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Fingerspike, Faction.OfEntities));
                        CompEntityHolder holder = plat.TryGetComp<CompEntityHolder>();
                        holder.Container.TryAdd(ent);
                        ent.TryGetComp<CompHoldingPlatformTarget>()?.Notify_HeldOnPlatform(holder.Container);
                        platformId = plat.thingIDNumber;
                        Pawn hostile = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Sightstealer, Faction.OfEntities));
                        IntVec3 hc = CellFinder.StandableCellNear(m0.Center + new IntVec3(-12, 0, -12), m0, 20f);
                        GenSpawn.Spawn(hostile, hc, m0);
                        hostileEntityId = hostile.thingIDNumber;
                        Note($"anomaly: platform {plat.thingIDNumber} at {c}, held {(plat as Building_HoldingPlatform)?.HeldPawn?.LabelShort}, hostile {hostile.LabelShort} {hostile.thingIDNumber} at {hc}");
                        break;
                    }
                case "fishing":
                    {
                        Map m0 = Find.Maps[0];
                        List<IntVec3> water = m0.AllCells.Where(x => x.GetTerrain(m0).IsWater && x.GetWaterBodyType(m0) != WaterBodyType.None).ToList();
                        if (water.Count < 10)
                        {
                            IntVec3 wc = m0.Center + new IntVec3(10, 0, -10);
                            foreach (IntVec3 x in CellRect.CenteredOn(wc, 4).Cells)
                            {
                                if (x.InBounds(m0) && x.GetEdifice(m0) == null) { x.GetPlant(m0)?.Destroy(); m0.terrainGrid.SetTerrain(x, TerrainDefOf.WaterShallow); }
                            }
                            water = m0.AllCells.Where(x => x.GetTerrain(m0).IsWater && x.GetWaterBodyType(m0) != WaterBodyType.None).ToList();
                        }
                        Zone_Fishing z = new Zone_Fishing(m0.zoneManager);
                        m0.zoneManager.RegisterZone(z);
                        foreach (IntVec3 x in water.OrderBy(x => x.DistanceToSquared(m0.Center)).ThenBy(x => x.x).ThenBy(x => x.z).Take(25))
                        {
                            z.AddCell(x);
                        }
                        foreach (Pawn p in m0.mapPawns.FreeColonistsSpawned)
                        {
                            if (WorkTypeDefOf.Fishing != null && !p.WorkTypeIsDisabled(WorkTypeDefOf.Fishing)) p.workSettings?.SetPriority(WorkTypeDefOf.Fishing, 1);
                        }
                        Note($"fishing: water {water.Count}, zone cells {z.CellCount}, fish pop at first {(z.CellCount > 0 ? m0.waterBodyTracker.FishPopulationAt(z.Cells[0]) : -1f):F0}");
                        break;
                    }
                case "clipjoin":
                    {
                        Map m0 = Find.Maps[0];
                        clipZoneIds.Clear();
                        for (int k = 0; k < 15; k++)
                        {
                            IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(-14 + (k % 5) * 6, 0, 8 + (k / 5) * 4), m0, 6f, x => x.GetZone(m0) == null && x.GetEdifice(m0) == null);
                            Zone_Stockpile zs = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, m0.zoneManager);
                            m0.zoneManager.RegisterZone(zs);
                            zs.AddCell(c);
                            if (k == 0) zs.settings.filter.SetDisallowAll(); // A: ничего не разрешено — отличается от остальных
                            clipZoneIds.Add(zs.ID);
                        }
                        Note($"clipjoin: zones {string.Join(",", clipZoneIds)}");
                        break;
                    }
                case "sliders":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef? td = DefDatabase<ThingDef>.GetNamedSilentFail("PodLauncher"); // уровень топлива настраивается (Core)
                        if (td == null) { Note("sliders: no refuelable def"); break; }
                        IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(6, 0, -6), m0, 12f, x => GenAdj.OccupiedRect(x, Rot4.North, td.size).Cells.All(cc => cc.InBounds(m0) && cc.Standable(m0) && cc.GetEdifice(m0) == null && cc.GetFirstItem(m0) == null && cc.GetPlant(m0) == null));
                        Thing b = GenSpawn.Spawn(ThingMaker.MakeThing(td, td.MadeFromStuff ? GenStuff.DefaultStuffFor(td) : null), c, m0);
                        b.SetFaction(Faction.OfPlayer);
                        sliderThingId = b.thingIDNumber;
                        CompRefuelable? rc = b.TryGetComp<CompRefuelable>();
                        Note($"sliders: {td.defName} {b.thingIDNumber} at {c}, target {rc?.TargetFuelLevel:F1}, auto {rc?.allowAutoRefuel}");
                        ThingDef? podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
                        if (podDef != null)
                        {
                            IntVec3 pc = CellFinder.StandableCellNear(m0.Center + new IntVec3(-6, 0, -6), m0, 12f, x => x.GetEdifice(m0) == null && x.GetFirstItem(m0) == null && x.GetPlant(m0) == null);
                            Thing pod = GenSpawn.Spawn(ThingMaker.MakeThing(podDef), pc, m0);
                            pod.SetFaction(Faction.OfPlayer);
                            Thing steel = ThingMaker.MakeThing(ThingDefOf.Steel);
                            steel.stackCount = 50;
                            pod.TryGetComp<CompTransporter>()?.innerContainer.TryAdd(steel);
                            podId = pod.thingIDNumber;
                            Note($"sliders: pod {pod.thingIDNumber} at {pc}, steel {pod.TryGetComp<CompTransporter>()?.innerContainer.TotalStackCountOfDef(ThingDefOf.Steel)}");
                        }
                        ThingDef? lampDef = DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
                        if (lampDef != null)
                        {
                            IntVec3 lc = CellFinder.StandableCellNear(m0.Center + new IntVec3(-6, 0, 6), m0, 12f, x => x.GetEdifice(m0) == null && x.GetFirstItem(m0) == null && x.GetPlant(m0) == null);
                            Thing lamp = GenSpawn.Spawn(ThingMaker.MakeThing(lampDef, lampDef.MadeFromStuff ? GenStuff.DefaultStuffFor(lampDef) : null), lc, m0);
                            lamp.SetFaction(Faction.OfPlayer);
                            lampId = lamp.thingIDNumber;
                        }
                        foreach ((string defName, bool turbine) in new[] { ("WindTurbine", true), ("GeneBank", false) })
                        {
                            ThingDef? bd = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                            if (bd == null) continue;
                            IntVec3 bc = CellFinder.StandableCellNear(m0.Center + new IntVec3(turbine ? 12 : -12, 0, 0), m0, 15f, x => GenAdj.OccupiedRect(x, Rot4.North, bd.size).Cells.All(cc => cc.InBounds(m0) && cc.Standable(m0) && cc.GetEdifice(m0) == null && cc.GetFirstItem(m0) == null && cc.GetPlant(m0) == null));
                            Thing bt = GenSpawn.Spawn(ThingMaker.MakeThing(bd, bd.MadeFromStuff ? GenStuff.DefaultStuffFor(bd) : null), bc, m0);
                            bt.SetFaction(Faction.OfPlayer);
                            if (turbine) turbineId = bt.thingIDNumber; else geneBankId = bt.thingIDNumber;
                        }
                        // Расписание первого колониста отличается от второго (до сессии, у обоих одинаково).
                        Pawn tp = m0.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                        for (int h = 0; h < 6; h++) tp.timetable?.SetAssignment(h, TimeAssignmentDefOf.Joy);
                        if (!m0.areaManager.AllAreas.OfType<Area_Allowed>().Any()) m0.areaManager.TryMakeNewAllowed(out Area_Allowed _);
                        break;
                    }
                case "dryad":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef? td = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_TreeGauranlen");
                        if (td == null) { Note("dryad: no Ideology"); break; }
                        IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(8, 0, 8), m0, 10f, x => x.GetPlant(m0) == null && x.GetEdifice(m0) == null && x.GetFirstItem(m0) == null && td.CanEverPlantAt(x, m0));
                        Plant tree = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(td), c, m0);
                        tree.Growth = 1f;
                        Pawn p = m0.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                        tree.TryGetComp<CompTreeConnection>()?.ConnectToPawn(p, 1f);
                        dryadTreeId = tree.thingIDNumber;
                        Note($"dryad: tree {tree.thingIDNumber} at {c}, connected {p.LabelShort}, mode {tree.TryGetComp<CompTreeConnection>()?.desiredMode?.defName}");
                        break;
                    }
                case "gear":
                    {
                        Map m0 = Find.Maps[0];
                        Pawn p = m0.mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
                        Thing meal = ThingMaker.MakeThing(ThingDefOf.MealSimple);
                        meal.stackCount = 2;
                        p.inventory.innerContainer.TryAdd(meal);
                        Thing rock = ThingMaker.MakeThing(ThingDefOf.Steel);
                        rock.stackCount = 10;
                        p.inventory.innerContainer.TryAdd(rock);
                        Apparel? forcedAp = p.apparel.WornApparel.OrderBy(a => a.thingIDNumber).LastOrDefault();
                        if (forcedAp != null) p.outfits.forcedHandler.SetForced(forcedAp, true);
                        Note($"gear: {p.LabelShort} got meal {meal.thingIDNumber}, steel {rock.thingIDNumber}; apparel {p.apparel.WornApparelCount}, forced {forcedAp?.def.defName}");
                        break;
                    }
                case "beds":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef bedDef = ThingDefOf.Bed;
                        for (int i = 0; i < 2; i++)
                        {
                            IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(-8 + i * 3, 0, -8), m0, 10f, x => GenConstruct.CanPlaceBlueprintAt(bedDef, x, Rot4.North, m0).Accepted);
                            Thing bed = ThingMaker.MakeThing(bedDef, GenStuff.DefaultStuffFor(bedDef));
                            bed.SetFaction(Faction.OfPlayer);
                            GenSpawn.Spawn(bed, c, m0, Rot4.North);
                            bedIds.Add(bed.thingIDNumber);
                        }
                        Note($"beds: {string.Join(",", bedIds)}");
                        break;
                    }
                case "prisoner":
                    {
                        Map m0 = Find.Maps[0];
                        Faction? enemy = Find.FactionManager.AllFactions.Where(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && !f.Hidden).OrderBy(f => f.loadID).FirstOrDefault();
                        Pawn pr = PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, enemy);
                        GenSpawn.Spawn(pr, CellFinder.StandableCellNear(m0.Center, m0, 8f), m0);
                        pr.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
                        Pawn sl = PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, enemy);
                        GenSpawn.Spawn(sl, CellFinder.StandableCellNear(m0.Center, m0, 8f), m0);
                        sl.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
                        prisonerId = pr.thingIDNumber;
                        slaveId = sl.thingIDNumber;
                        Note($"prisoner: prisoner {pr.thingIDNumber}, slave {sl.thingIDNumber}");
                        break;
                    }
                case "genes":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef? asmDef = DefDatabase<ThingDef>.GetNamedSilentFail("GeneAssembler");
                        ThingDef? bankDef = DefDatabase<ThingDef>.GetNamedSilentFail("GeneBank");
                        if (asmDef == null || bankDef == null) { Note("genes: no Biotech"); break; }
                        IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(0, 0, -8), m0, 10f, x => GenConstruct.CanPlaceBlueprintAt(asmDef, x, Rot4.North, m0).Accepted);
                        Thing asm = GenSpawn.Spawn(ThingMaker.MakeThing(asmDef), c, m0);
                        asm.SetFaction(Faction.OfPlayer);
                        Thing bank = GenSpawn.Spawn(ThingMaker.MakeThing(bankDef), c + new IntVec3(4, 0, 0), m0);
                        bank.SetFaction(Faction.OfPlayer);
                        Genepack pack = (Genepack)ThingMaker.MakeThing(ThingDefOf.Genepack);
                        pack.Initialize(new List<GeneDef> { DefDatabase<GeneDef>.AllDefsListForReading.Where(g => g.biostatArc == 0 && g.biostatCpx > 0).OrderBy(g => g.defName).First() });
                        bank.TryGetComp<CompGenepackContainer>()?.innerContainer.TryAdd(pack);
                        genesAsmId = asm.thingIDNumber;
                        Note($"genes: assembler {asm.thingIDNumber} at {c}, bank {bank.thingIDNumber}, pack {pack.thingIDNumber} ({pack.GeneSet.GenesListForReading.FirstOrDefault()?.defName})");
                        break;
                    }
                case "growth":
                    {
                        // Ребёнок 10 лет и письмо «момент роста» — у всех в тике (как день рождения в игре).
                        Map m0 = Find.Maps[0];
                        Pawn child = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, fixedBiologicalAge: 10f, fixedChronologicalAge: 10f, developmentalStages: DevelopmentalStage.Child));
                        GenSpawn.Spawn(child, CellFinder.StandableCellNear(m0.Center, m0, 8f), m0);
                        ChoiceLetter_GrowthMoment letter = (ChoiceLetter_GrowthMoment)LetterMaker.MakeLetter(DefDatabase<LetterDef>.GetNamed("ChildBirthday"));
                        letter.ConfigureGrowthLetter(child, 3, 3, 1, new List<string>(), child.Name);
                        letter.Label = "Момент роста";
                        Find.LetterStack.ReceiveLetter(letter);
                        growthChildId = child.thingIDNumber;
                        Note($"growth: child {child.thingIDNumber}, letter {letter.ID}");
                        break;
                    }
                case "turret":
                    {
                        Map m0 = Find.Maps[0];
                        ThingDef? td = DefDatabase<ThingDef>.GetNamedSilentFail("Turret_MiniTurret");
                        if (td != null)
                        {
                            Thing t = ThingMaker.MakeThing(td, GenStuff.DefaultStuffFor(td));
                            t.SetFaction(Faction.OfPlayer);
                            IntVec3 c = CellFinder.StandableCellNear(m0.Center + new IntVec3(-6, 0, 6), m0, 10f, x => x.GetEdifice(m0) == null && x.GetFirstItem(m0) == null);
                            GenSpawn.Spawn(t, c, m0);
                            turretId = t.thingIDNumber;
                            Pawn prey = PawnGenerator.GeneratePawn(PawnKindDefOf.Thrumbo.race.defName == "Thrumbo" ? DefDatabase<PawnKindDef>.GetNamed("Muffalo") : PawnKindDefOf.Thrumbo, null);
                            GenSpawn.Spawn(prey, CellFinder.StandableCellNear(c + new IntVec3(6, 0, 0), m0, 4f), m0);
                            turretPreyId = prey.thingIDNumber;
                            Note($"turret: spawned {turretId} at {c}, prey {turretPreyId}");
                        }
                        break;
                    }
                case "psyritual":
                    PsyRitualSpawnSpot();
                    break;
                case "naming":
                    {
                        // Как игра: окно имени фракции и поселения открывается у всех.
                        Settlement? st = Find.Maps[0].Parent as Settlement;
                        if (st != null)
                        {
                            Find.WindowStack.Add(new Dialog_NamePlayerFactionAndSettlement(st));
                        }
                        Note($"naming: dialog opened here={(st != null)}");
                        break;
                    }
                case "uncorpse":
                    {
                        // issue Multiplayer #959: неестественный труп Anomaly (у всех в тике, затем он «преследует» колониста).
                        IncidentDef? d = DefDatabase<IncidentDef>.GetNamedSilentFail("UnnaturalCorpseArrival");
                        Map m0 = Find.Maps[0];
                        if (d == null)
                        {
                            Note("uncorpse: no UnnaturalCorpseArrival");
                            break;
                        }
                        IncidentParms p = StorytellerUtility.DefaultParmsNow(d.category, m0);
                        bool ok = d.Worker.TryExecute(p);
                        Note($"uncorpse: UnnaturalCorpseArrival executed={ok}, corpses on map {m0.listerThings.AllThings.Count(t => t is UnnaturalCorpse)}");
                        break;
                    }
                case "modwindows":
                    ModMechSpawn();
                    break;
                case "modweapons":
                    ModWeaponsStart();
                    break;
                case "modraces":
                    ModWeaponsStart();
                    modRacesMode = true;
                    break;
                case "modevents":
                    modEventsStart = Find.TickManager.TicksGame;
                    break;
                case "visitors":
                    visitorsStart = Find.TickManager.TicksGame;
                    break;
                case "modsites":
                    modSitesStart = Find.TickManager.TicksGame;
                    break;
                case "modabilities":
                    ModWeaponsStart();
                    modAbilitiesMode = true;
                    break;
                case "modpsycasts":
                    ModWeaponsStart();
                    modAbilitiesMode = true;
                    modPsyMode = true;
                    break;
                case "raid":
                    ScenarioRaid();
                    break;
                case "twomaps":
                    ScenarioSecondMap(false);
                    break;
                case "twomaps-freeze":
                    ScenarioSecondMap(true);
                    break;
                case "darkness":
                    ScenarioDarkness();
                    break;
                case "absence-raid":
                    ScenarioAbsenceRaid();
                    break;
                case "blueprints":
                case "gravship":
                case "coauthor":
                    break; // шаги — в OnRunStarted
                case "absence-points":
                    ScenarioAbsencePoints();
                    break;
                case "settle-adjacent":
                    ScenarioSettle(adjacent: true);
                    break;
                case "settle-valid":
                    ScenarioSettle(adjacent: false);
                    break;
                case "ui":
                case "access":
                case "tabs":
                case "mpapi":
                case "bugreport":
                case "desync":
                case "designate":
                case "gizmo":
                case "rightclick":
                case "squads":
                case "settle":
                case "cursors":
                case "celoadout":
                case "mechmode":
                case "color":
                    break; // срабатывают позже, из кадра (SessionFrame): приказы идут как ввод игрока
                case "snap-save":
                case "snap-reload":
                    break; // срабатывают позже, на тике snapat (BeforeTickDuringRun)
                default:
                    Note("unknown scenario: " + scenario);
                    break;
            }
        }
        catch (Exception ex)
        {
            Note("scenario '" + scenario + "' FAILED: " + ex);
            Log.Error("[RWMLWC] сценарий " + scenario + " упал: " + ex);
        }
    }

    // Камера этого клиента «гуляет»: раз в 150 тиков прыгает в случайное место карты и меняет приближение.
    // У двух экземпляров игры на одной машине камеры иначе одинаковы, и зависимость симуляции
    // от камеры (docs/research/sim.md, 6з) такой тест не поймал бы.
    private static readonly System.Random cameraRandom = new System.Random();
    private static int nextCameraJumpTick;
    private static int cameraJumps;

    private static void WanderCamera()
    {
        Config? cfg = activeConfig;
        if (cfg == null || !cfg.cameraWander || cameraHeld || Current.Game == null || Find.CurrentMap == null)
        {
            return;
        }
        int tick = Find.TickManager.TicksGame;
        if (tick < nextCameraJumpTick)
        {
            return;
        }
        nextCameraJumpTick = tick + 150;
        Map map = Find.CurrentMap;
        IntVec3 cell = new IntVec3(cameraRandom.Next(5, map.Size.x - 5), 0, cameraRandom.Next(5, map.Size.z - 5));
        float size = 11f + (float)cameraRandom.NextDouble() * 49f;
        Find.CameraDriver.SetRootPosAndSize(cell.ToVector3Shifted(), size);
        cameraJumps++;
    }

    /// <summary>Раз в кадр в сессии, между тиками: сценарии, которые действуют как игрок.</summary>
    private static int shotsStartTick = -1;

    // Снимки экрана по ключу shotat (папка Screenshots данных клиента). Камера — как есть у этого клиента.
    private static void TakeScheduledShots()
    {
        Config? cfg = activeConfig;
        if (cfg == null || (cfg.shots.Count == 0 && cfg.openLendAt < 0) || Current.Game == null || shotsStartTick < 0)
        {
            return;
        }
        int elapsed = Find.TickManager.TicksGame - shotsStartTick;
        if (cfg.openLendAt > 0 && elapsed >= cfg.openLendAt)
        {
            cfg.openLendAt = -1;
            Pawn? pawn = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            if (pawn != null)
            {
                Find.WindowStack.Add(new RWMLWC.Client.World.Dialog_Lend(pawn));
                Note("lend window opened for " + pawn.LabelShort);
            }
        }
        for (int i = cfg.shots.Count - 1; i >= 0; i--)
        {
            if (elapsed >= cfg.shots[i].at)
            {
                string name = cfg.shots[i].name;
                cfg.shots.RemoveAt(i);
                ScreenshotTaker.TakeNonSteamShot(name);
                Note($"screenshot '{name}' at tick {Find.TickManager.TicksGame} saved to {GenFilePaths.ScreenshotFolderPath}");
            }
        }
    }

    private static bool autopilotSet;
    private static int questFireStep;
    private static ChoiceLetter? lateLetter;
    private static DiaOption? lateOption;

    public static void SessionFrame()
    {
        WanderCamera();
        // TST-041 (ключ autopilotself=1): каждый игрок ставит своей колонии режим «автопилот» (командой, как в окне).
        if (!autopilotSet && Current.Game != null && RWMLWC.Client.World.CaravanSelfTest.ArmKey("autopilotself=1"))
        {
            Map? mine = Find.Maps.FirstOrDefault(m => m.Parent is RimWorld.Planet.Settlement st && RWMLWC.Client.World.Colonies.Component?.OwnerOf(st) == LockstepClient.PlayerId);
            if (mine != null)
            {
                autopilotSet = true;
                if (RWMLWC.Client.Maps.AbsenceModes.Get(mine) != RWMLWC.Client.Maps.AbsenceMode.Autopilot)
                {
                    RWMLWC.Client.Maps.AbsenceModes.Set(mine, RWMLWC.Client.Maps.AbsenceMode.Autopilot);
                    Note($"autopilot: player {LockstepClient.PlayerId} sets Autopilot for map {mine.uniqueID}");
                }
            }
        }
        TakeScheduledShots();
        // T-056, 11.4в (ключ questfire=1): задания в режиме заглушки — мировое и для своей колонии, как от рассказчика.
        // Принять первое письмо «присоединиться» (как человек: открыть письмо, нажать первый вариант) — один игрок.
        if (Current.Game != null && shotsStartTick >= 0 && questFireStep == 2 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("questfire=1")
            && Find.TickManager.TicksGame - shotsStartTick >= 16000 && LockstepClient.PlayerId == RWMLWC.Client.Sim.QuestSync.ReporterOfWorldPublic())
        {
            ChoiceLetter? letter = Find.LetterStack.LettersListForReading.OfType<ChoiceLetter>().FirstOrDefault(l => l.GetType().Name.Contains("AcceptJoiner"));
            if (letter != null)
            {
                questFireStep = 3;
                letter.OpenLetter();
                Dialog_NodeTree? w = Find.WindowStack.Windows.OfType<Dialog_NodeTree>().LastOrDefault();
                DiaNode? node = w == null ? null : HarmonyLib.Traverse.Create(w).Field("curNode").GetValue<DiaNode>();
                DiaOption? first = node?.options.FirstOrDefault();
                if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("questlate=1"))
                {
                    // Ключ questlate=1: окно письма открыто, нажатие — только после истечения предложения.
                    lateLetter = letter;
                    lateOption = first;
                    Note($"questlate: letter {letter.ID} '{letter.Label}' opened, waiting for expiry (quest {letter.quest?.id})");
                }
                else
                {
                    Note($"questfire: accepting letter {letter.ID} '{letter.Label}' (options {node?.options.Count ?? 0})");
                    if (first != null) HarmonyLib.Traverse.Create(first).Method("Activate").GetValue();
                }
            }
        }
        if (lateLetter != null && Current.Game != null && RWMLWC.Client.Input.LetterChoices.Expired(lateLetter))
        {
            bool open = Find.WindowStack.Windows.OfType<Dialog_NodeTree>().Any();
            Note($"questlate: quest {lateLetter.quest?.id} {lateLetter.quest?.State} at tick {Find.TickManager.TicksGame}, letter window open={open}; clicking the stale option");
            if (lateOption != null) HarmonyLib.Traverse.Create(lateOption).Method("Activate").GetValue();
            lateLetter = null;
            lateOption = null;
        }
        if (ritualPickArmed && Current.Game != null && Find.TilePicker.Active)
        {
            ritualPickArmed = false;
            RitualPickTile();
        }
        if (Current.Game != null && shotsStartTick >= 0 && questFireStep < 2 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("questfire=1"))
        {
            int el = Find.TickManager.TicksGame - shotsStartTick;
            if (questFireStep == 0 && el >= 6000)
            {
                questFireStep = 1;
                IncidentDef? d = DefDatabase<IncidentDef>.GetNamedSilentFail("GiveQuest_Random");
                if (d != null)
                {
                    IncidentParms p = StorytellerUtility.DefaultParmsNow(d.category, Find.World);
                    Find.Storyteller.TryFire(new FiringIncident(d, null, p));
                    Note("questfire: world GiveQuest_Random fired locally");
                }
            }
            else if (questFireStep == 1 && el >= 12000)
            {
                questFireStep = 2;
                IncidentDef? d = DefDatabase<IncidentDef>.GetNamedSilentFail("WandererJoin");
                Map? mine = Find.Maps.FirstOrDefault(m => m.Parent is RimWorld.Planet.Settlement st && RWMLWC.Client.World.Colonies.Component?.OwnerOf(st) == LockstepClient.PlayerId);
                if (d != null && mine != null)
                {
                    IncidentParms p = StorytellerUtility.DefaultParmsNow(d.category, mine);
                    Find.Storyteller.TryFire(new FiringIncident(d, null, p));
                    Note($"questfire: map WandererJoin fired locally for map {mine.uniqueID}");
                }
            }
        }
        PerMapSim.UpdateSleepForeign();
        SleepRemoveStep();
        VisitStep();
        VcWatchFrame();
        if (sessionSteps.Count == 0 || Current.Game == null || Find.TickManager.TicksGame < sessionSteps.Peek().tick)
        {
            return;
        }
        if (stepGates.TryGetValue(sessionSteps.Peek().name, out Func<bool>? gate) && !gate())
        {
            // Шаги вкладок, чьё условие (станок, склад) так и не выполнилось за 600 тиков, — пропуск, а не стоп всей
            // очереди (со сборкой модов место для крафта не появилось и встали все шаги players — t104f).
            (int due, string waiting, Action _) = sessionSteps.Peek();
            if (waiting.StartsWith("tabs: ", StringComparison.Ordinal) && Find.TickManager.TicksGame > due + 600)
            {
                sessionSteps.Dequeue();
                Note($"step '{waiting}' SKIPPED: condition not met by tick {Find.TickManager.TicksGame}");
            }
            return;
        }
        (int _, string name, Action act) = sessionSteps.Dequeue();
        try
        {
            act();
        }
        catch (Exception ex)
        {
            Note("step '" + name + "' FAILED: " + ex);
            Log.Error("[RWMLWC] шаг сценария " + name + " упал: " + ex);
        }
    }

    private static bool sleepRemoveRequested;

    // T-056 (11.4б шаг 1, ключ sleepremove=1): когда у обеих колоний есть карты, просим общий снимок.
    // Каждый клиент загружает его без карт чужих колоний (PerMapSim.StripForeignMaps) — заглушка без карты.
    private static void SleepRemoveStep()
    {
        bool realMode = RWMLWC.Client.World.CaravanSelfTest.ArmKey("splitmode=1");
        if (!(PerMapSim.Split || realMode) || sleepRemoveRequested || Current.Game == null || LockstepClient.PlayerId <= 0)
        {
            return;
        }
        RWMLWC.Client.World.ColoniesComponent? colonies = RWMLWC.Client.World.Colonies.Component;
        if (colonies == null)
        {
            return;
        }
        bool mine = false, foreign = false;
        int firstOwner = 0, firstSettlement = int.MaxValue;
        foreach (Map m in Find.Maps)
        {
            if (m.Parent is RimWorld.Planet.Settlement st)
            {
                int owner = colonies.OwnerOf(st);
                if (owner == LockstepClient.PlayerId)
                {
                    mine = true;
                }
                else if (owner != 0)
                {
                    foreign = true;
                }
                if (owner != 0 && st.ID < firstSettlement)
                {
                    firstSettlement = st.ID;
                    firstOwner = owner;
                }
            }
        }
        // Просит только один клиент — владелец колонии с наименьшим номером поселения (у всех одинаково).
        // Иначе каждая просьба — отдельный общий снимок: второй придёт, когда у отдающего уже нет чужих карт,
        // и остальные загрузят сейв без своих колоний (sr1: снимок #6 стёр карту c1).
        if (mine && foreign && firstOwner == LockstepClient.PlayerId)
        {
            sleepRemoveRequested = true;
            if (realMode)
            {
                // Настоящий режим (T-056): включение командой, как из меню; перезагрузку просит исполнивший.
                Note("splitmode: both colony maps present, turning split colonies on");
                SplitColonies.SendMode(true);
            }
            else
            {
                Note("sleepremove: both colony maps present, requesting common snapshot");
                LockstepClient.RequestCommonSnapshot();
            }
        }
    }

    private static int visitStep;
    private static int visitOrderStep;
    private static int visitOrderAt;
    private static int visitAt = -1;

    // T-057 (ключ visittest=1): игрок 2 приходит в гости в колонию игрока 1, через 12000 тиков уходит.
    // Ожидание: сервер сравнивает хеши этой карты у владельца и гостя (молчит), после ухода у гостя карты снова нет.
    private static bool visitGranted;
    private static int visitDraftCheckAt = -1;

    private static void VisitStep()
    {
        if (!RWMLWC.Client.World.CaravanSelfTest.ArmKey("visittest=1") || !PerMapSim.Split || Current.Game == null
            || LockstepClient.CurrentState != LockstepClient.State.InSession)
        {
            return;
        }
        bool orders = RWMLWC.Client.World.CaravanSelfTest.ArmKey("visitorder=1");
        if (LockstepClient.PlayerId == 1)
        {
            // Владелец: увидел гостя (игрок 2) в своей колонии — выдаёт ему права «стройка» на её карте (visitorder=1).
            RWMLWC.Client.World.ColoniesComponent? cc = RWMLWC.Client.World.Colonies.Component;
            RimWorld.Planet.Settlement? mine = cc == null ? null
                : Find.WorldObjects.Settlements.Where(st => cc.OwnerOf(st) == 1 && st.HasMap).OrderBy(st => st.ID).FirstOrDefault();
            if (orders && !visitGranted && mine != null && (SplitColonies.Component?.Visits(mine.ID, 2) ?? false)
                && Find.TickManager.TicksGame >= visitDraftCheckAt)
            {
                if (visitDraftCheckAt < 0)
                {
                    // Карта колонии на сервере чья-то, только если владелец её «занял» (окно «Карты и права»);
                    // иначе она открыта всем. Занимаем, гость пробует без прав, через 2500 тиков — права.
                    visitDraftCheckAt = Find.TickManager.TicksGame + 2500;
                    Note($"visitorder: owner claims map {mine.Map.uniqueID} at tick {Find.TickManager.TicksGame}");
                    RWMLWC.Client.Maps.MapAccess.Claim(mine.Map);
                    return;
                }
                visitGranted = true;
                Note($"visitorder: owner grants Full to player 2 on map {mine.Map.uniqueID} at tick {Find.TickManager.TicksGame}");
                RWMLWC.Client.Maps.MapAccess.Grant(mine.Map.uniqueID, 2, RWMLWC.Shared.Protocol.PermissionLevel.Full);
            }
            if (mine != null && orders && visitGranted && Find.TickManager.TicksGame % 1000 == 0)
            {
                Note($"visitorder: owner sees drafted [{string.Join(",", mine.Map.mapPawns.FreeColonistsSpawned.Where(p => p.Drafted).Select(p => p.thingIDNumber))}] at tick {Find.TickManager.TicksGame}");
            }
            return;
        }
        if (LockstepClient.PlayerId != 2)
        {
            return;
        }
        RWMLWC.Client.World.ColoniesComponent? colonies = RWMLWC.Client.World.Colonies.Component;
        RimWorld.Planet.Settlement? target = colonies == null ? null
            : Find.WorldObjects.Settlements.Where(st => colonies.OwnerOf(st) == 1).OrderBy(st => st.ID).FirstOrDefault();
        if (target == null)
        {
            return;
        }
        int now = Find.TickManager.TicksGame;
        bool visiting = SplitColonies.Component?.Visits(target.ID, 2) ?? false;
        if (visitStep == 0)
        {
            if (visitAt < 0)
            {
                visitAt = now + 6000;
            }
            if (now >= visitAt && !target.HasMap)
            {
                visitStep = 1;
                Note($"visittest: visiting colony {target.LabelCap} (settlement {target.ID}) at tick {now}");
                SplitColonies.SendVisit(target, true);
            }
        }
        else if (visitStep == 1 && visiting && target.HasMap)
        {
            visitStep = 2;
            visitAt = now + 12000;
            Note($"visittest: guest holds the map of {target.LabelCap} (map {target.Map.uniqueID}) at tick {now}; maps here [{string.Join(",", Find.Maps.Select(m => m.uniqueID))}]");
            if (orders)
            {
                visitOrderStep = 1;
                visitOrderAt = now + 1000;
            }
        }
        else if (visitStep == 2 && orders && visitOrderStep > 0 && visitOrderStep < 4 && target.HasMap && now >= visitOrderAt)
        {
            // Гость отдаёт приказ на чужой карте: «призвать» первого колониста владельца — без прав и с правами.
            Current.Game.CurrentMap = target.Map;
            int mapId = target.Map.uniqueID;
            if (visitOrderStep == 1 && RWMLWC.Client.Maps.MapAccess.OwnerOf(mapId) == 1)
            {
                visitOrderStep = 2;
                AccessTry("guest draft, no rights", GizmoDraft);
            }
            else if (visitOrderStep == 2 && RWMLWC.Client.Maps.MapAccess.MyLevel(mapId) >= RWMLWC.Shared.Protocol.PermissionLevel.Full)
            {
                visitOrderStep = 3;
                visitOrderAt = now + 1500;
                AccessTry("guest draft, Full", GizmoDraft);
            }
            else if (visitOrderStep == 3)
            {
                visitOrderStep = 4;
                Note($"visitorder: guest sees drafted [{string.Join(",", target.Map.mapPawns.FreeColonistsSpawned.Where(p => p.Drafted).Select(p => p.thingIDNumber))}] at tick {now}");
            }
        }
        else if (visitStep == 2 && now >= visitAt)
        {
            visitStep = 3;
            Note($"visittest: leaving colony {target.LabelCap} at tick {now}");
            SplitColonies.SendVisit(target, false);
        }
        else if (visitStep == 3 && !visiting && !target.HasMap)
        {
            visitStep = 4;
            Note($"visittest: left, map gone here at tick {now}; maps here [{string.Join(",", Find.Maps.Select(m => m.uniqueID))}]");
        }
        else if (visitStep == 4 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("splitleave=1"))
        {
            // Ключ splitleave=1: после визита игрок 2 выпадает из сессии (как при вылете). У игрока 1 его колония
            // должна появиться из последней копии (SplitColonies.OnPresence → сборка с копией и стазисом).
            if (visitAt < now)
            {
                visitAt = now + 6000;
            }
            visitStep = 5;
        }
        else if (visitStep == 5 && now >= visitAt)
        {
            visitStep = 6;
            Note($"splitleave: player 2 drops out at tick {now}");
            LockstepClient.Disconnect("игрок вылетел (тест splitleave)");
            Root.Shutdown();
        }
    }

    // --- сценарий ui (T-024): окна и выделение во время прогона ---

    private static void UiSelectPawn()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (pawn != null)
        {
            SelectOnly(pawn);
        }
        Note("ui: selected " + (pawn != null ? pawn.LabelShort : "nobody"));
    }

    private static void UiTab(string defName)
    {
        MainButtonDef? tab = DefDatabase<MainButtonDef>.GetNamedSilentFail(defName);
        if (tab == null)
        {
            Note("ui: no tab " + defName);
            return;
        }
        Find.MainTabsRoot.SetCurrentTab(tab, false);
        Note("ui: opened tab " + defName);
    }

    private static void UiInfoCard()
    {
        Find.MainTabsRoot.EscapeCurrentTab(false);
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (pawn != null)
        {
            // Карточка ставит игру на паузу (forcePause): прогон без людей тогда стоит, пока её не закроют.
            // Для проверки «интерфейс не меняет игру» пауза не нужна — открываем без неё.
            Dialog_InfoCard card = new Dialog_InfoCard(pawn);
            card.forcePause = false;
            Find.WindowStack.Add(card);
        }
        Note("ui: info card " + (pawn != null ? pawn.LabelShort : "nobody"));
    }

    private static void UiSelectItem()
    {
        Find.WindowStack.TryRemove(typeof(Dialog_InfoCard), false);
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Thing? item = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
            .Where(t => t.Spawned && !t.Fogged()).OrderBy(t => t.thingIDNumber).FirstOrDefault();
        if (item != null)
        {
            SelectOnly(item);
        }
        Note("ui: selected item " + (item != null ? item.LabelShort : "none"));
    }

    private static void UiCloseAll()
    {
        Find.MainTabsRoot.EscapeCurrentTab(false);
        Find.Selector.ClearSelection();
        Note("ui: closed");
    }

    // --- сценарий tabs (T-023): те же вызовы, что делают вкладки «Работа», «Расписание», «Назначения» ---

    private static Pawn? FirstColonist()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        return map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
    }

    private static void TabsWorkPriority()
    {
        Pawn? pawn = FirstColonist();
        if (pawn == null || pawn.workSettings == null || !pawn.workSettings.EverWork)
        {
            Note("tabs: work: no colonist");
            return;
        }
        WorkTypeDef? work = DefDatabase<WorkTypeDef>.AllDefsListForReading.OrderBy(w => w.defName).FirstOrDefault(w => !pawn.WorkTypeIsDisabled(w));
        if (work == null)
        {
            Note("tabs: work: no work type");
            return;
        }
        int before = pawn.workSettings.GetPriority(work);
        int after = before == 0 ? 3 : 0;
        int sentBefore = LockstepClient.CommandsSent;
        pawn.workSettings.SetPriority(work, after);
        Note($"tabs: work {work.defName} of {pawn.LabelShort}: {before} -> {after}, sent={LockstepClient.CommandsSent - sentBefore}, value now={pawn.workSettings.GetPriority(work)}");
    }

    private static void TabsSchedule()
    {
        Pawn? pawn = FirstColonist();
        if (pawn == null || pawn.timetable == null)
        {
            Note("tabs: schedule: no colonist");
            return;
        }
        TimeAssignmentDef before = pawn.timetable.GetAssignment(5);
        TimeAssignmentDef after = before == TimeAssignmentDefOf.Work ? TimeAssignmentDefOf.Joy : TimeAssignmentDefOf.Work;
        int sentBefore = LockstepClient.CommandsSent;
        pawn.timetable.SetAssignment(5, after);
        Note($"tabs: schedule hour 5 of {pawn.LabelShort}: {before.defName} -> {after.defName}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static void TabsOutfit()
    {
        Pawn? pawn = FirstColonist();
        if (pawn == null || pawn.outfits == null)
        {
            Note("tabs: outfit: no colonist");
            return;
        }
        ApparelPolicy? other = Current.Game.outfitDatabase.AllOutfits.OrderBy(o => o.id).FirstOrDefault(o => o != pawn.outfits.CurrentApparelPolicy);
        if (other == null)
        {
            Note("tabs: outfit: only one policy");
            return;
        }
        int sentBefore = LockstepClient.CommandsSent;
        pawn.outfits.CurrentApparelPolicy = other;
        Note($"tabs: outfit of {pawn.LabelShort} -> policy {other.id}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static void TabsArea()
    {
        Pawn? pawn = FirstColonist();
        if (pawn == null || pawn.playerSettings == null)
        {
            Note("tabs: area: no colonist");
            return;
        }
        Area? area = pawn.Map.areaManager.AllAreas.Where(a => a is Area_Allowed).OrderBy(a => a.ID).FirstOrDefault();
        Area? target = pawn.playerSettings.AreaRestrictionInPawnCurrentMap == area ? null : area;
        int sentBefore = LockstepClient.CommandsSent;
        pawn.playerSettings.AreaRestrictionInPawnCurrentMap = target;
        Note($"tabs: allowed area of {pawn.LabelShort} -> {(target != null ? target.ID.ToString() : "none")}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static void TabsResearch()
    {
        ResearchProjectDef? current = Find.ResearchManager.GetProject();
        ResearchProjectDef? other = DefDatabase<ResearchProjectDef>.AllDefsListForReading.OrderBy(p => p.defName)
            .FirstOrDefault(p => p != current && p.CanStartNow);
        if (other == null)
        {
            Note("tabs: research: nothing to start");
            return;
        }
        int sentBefore = LockstepClient.CommandsSent;
        Find.ResearchManager.SetCurrentProject(other);
        Note($"tabs: research {(current != null ? current.defName : "-")} -> {other.defName}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static Building_WorkTable? FirstWorkTable()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        return map.listerBuildings.AllBuildingsColonistOfClass<Building_WorkTable>()
            .Where(t => t.def.AllRecipes.Any(r => r.AvailableNow)).OrderBy(t => t.thingIDNumber).FirstOrDefault();
    }

    private static void TabsSetup()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        ThingDef? spotDef = DefDatabase<ThingDef>.GetNamedSilentFail("CraftingSpot");
        IntVec3 center = map.Center + new IntVec3(-12, 0, -12);
        string spotAt = "none";
        if (spotDef != null)
        {
            Designator_Build spot = new Designator_Build(spotDef);
            foreach (IntVec3 c in GenRadial.RadialCellsAround(center, 10f, true))
            {
                if (c.InBounds(map) && spot.CanDesignateCell(c).Accepted)
                {
                    spot.DesignateSingleCell(c);
                    spotAt = c.ToString();
                    break;
                }
            }
        }
        List<IntVec3> zoneCells = new List<IntVec3>();
        Designator_ZoneAddStockpile_Resources stockpile = new Designator_ZoneAddStockpile_Resources();
        foreach (IntVec3 c in CellRect.CenteredOn(center + new IntVec3(6, 0, 0), 2))
        {
            if (c.InBounds(map) && stockpile.CanDesignateCell(c).Accepted)
            {
                zoneCells.Add(c);
            }
        }
        if (zoneCells.Count > 0)
        {
            stockpile.DesignateMultiCell(zoneCells);
        }
        Note($"tabs: setup: crafting spot at {spotAt}, stockpile {zoneCells.Count} cells; sent={LockstepClient.PlayerCommandsSent}");
    }

    private static void TabsAddBill()
    {
        Building_WorkTable? table = FirstWorkTable();
        if (table == null)
        {
            Note("tabs: add bill: no work table in this save");
            return;
        }
        RecipeDef recipe = table.def.AllRecipes.First(r => r.AvailableNow);
        int sentBefore = LockstepClient.CommandsSent;
        // Как вкладка «Счета»: сначала создаётся счёт, потом добавляется.
        table.billStack.AddBill(recipe.MakeNewBill());
        Note($"tabs: add bill {recipe.defName} to {table.LabelShort} (id {table.thingIDNumber}), bills before={table.billStack.Count}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static void TabsSuspendBill()
    {
        Building_WorkTable? table = FirstWorkTable();
        if (table == null || table.billStack.Count == 0)
        {
            Note("tabs: suspend bill: no bill");
            return;
        }
        Bill bill = table.billStack[table.billStack.Count - 1];
        int sentBefore = LockstepClient.CommandsSent;
        // Как строка счёта в списке: запись прямо в поле, под наблюдением FieldWatch.
        FieldWatch.RunWatched(bill, () => bill.suspended = !bill.suspended);
        Note($"tabs: suspend bill {bill.recipe.defName} on {table.LabelShort}, sent={LockstepClient.CommandsSent - sentBefore}, value now={bill.suspended}");
    }

    private static void TabsMedCare()
    {
        Pawn? pawn = FirstColonist();
        if (pawn == null || pawn.playerSettings == null)
        {
            Note("tabs: medical care: no colonist");
            return;
        }
        MedicalCareCategory before = pawn.playerSettings.medCare;
        MedicalCareCategory after = before == MedicalCareCategory.Best ? MedicalCareCategory.NoMeds : MedicalCareCategory.Best;
        int sentBefore = LockstepClient.CommandsSent;
        FieldWatch.RunWatched(pawn.playerSettings, () => pawn.playerSettings.medCare = after);
        Note($"tabs: medical care of {pawn.LabelShort}: {before} -> {after}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    private static Zone_Stockpile? FirstStockpile()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        return map.zoneManager.AllZones.OfType<Zone_Stockpile>().OrderBy(z => z.ID).FirstOrDefault();
    }

    private static void TabsStorageFilter()
    {
        Zone_Stockpile? zone = FirstStockpile();
        if (zone == null)
        {
            Note("tabs: storage filter: no stockpile in this save");
            return;
        }
        bool before = zone.settings.filter.Allows(ThingDefOf.WoodLog);
        int sentBefore = LockstepClient.CommandsSent;
        zone.settings.filter.SetAllow(ThingDefOf.WoodLog, !before);
        Note($"tabs: storage filter of zone {zone.ID}: wood {before} -> {!before}, sent={LockstepClient.CommandsSent - sentBefore}, value now={zone.settings.filter.Allows(ThingDefOf.WoodLog)}");
    }

    private static void TabsStoragePriority()
    {
        Zone_Stockpile? zone = FirstStockpile();
        if (zone == null)
        {
            Note("tabs: storage priority: no stockpile in this save");
            return;
        }
        StoragePriority before = zone.settings.Priority;
        StoragePriority after = before == StoragePriority.Critical ? StoragePriority.Low : StoragePriority.Critical;
        int sentBefore = LockstepClient.CommandsSent;
        zone.settings.Priority = after;
        Note($"tabs: storage priority of zone {zone.ID}: {before} -> {after}, sent={LockstepClient.CommandsSent - sentBefore}");
    }

    // T-089: строка окна автозабоя — запись в поле под наблюдением FieldWatch, как это делает DoAnimalRow.
    private static void TabsAutoSlaughter()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        AutoSlaughterConfig? config = map.autoSlaughterManager?.configs?.OrderBy(c => c.animal.defName).FirstOrDefault();
        if (config == null)
        {
            Note("tabs: auto slaughter: no configs");
            return;
        }
        int before = config.maxTotal;
        int after = before == 3 ? 5 : 3;
        int sentBefore = LockstepClient.CommandsSent;
        FieldWatch.RunWatched(config, () =>
        {
            config.maxTotal = after;
            config.allowSlaughterPregnant = !config.allowSlaughterPregnant;
            map.autoSlaughterManager.Notify_ConfigChanged();
        });
        Note($"tabs: auto slaughter {config.animal.defName}: maxTotal {before} -> {after}, sent={LockstepClient.CommandsSent - sentBefore}, value now={config.maxTotal}");
    }

    // T-089: переименование зоны — запись RenamableLabel, как окно Dialog_RenameZone.
    private static void TabsRenameZone()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Zone? zone = map.zoneManager.AllZones.OrderBy(z => z.ID).FirstOrDefault();
        if (zone == null)
        {
            Note("tabs: rename zone: no zone");
            return;
        }
        string before = zone.RenamableLabel;
        int sentBefore = LockstepClient.CommandsSent;
        zone.RenamableLabel = "Тест " + zone.ID;
        Note($"tabs: rename zone {zone.ID}: '{before}' -> 'Тест {zone.ID}', sent={LockstepClient.CommandsSent - sentBefore}, value now='{zone.RenamableLabel}'");
    }

    // --- сценарий mpapi (T-085): вызов мода через мост Multiplayer API ---

    private static System.Type? YartCompat => HarmonyLib.AccessTools.TypeByName("YART.Compat.MultiplayerCompat");

    private static void MpApiYartEnqueue()
    {
        System.Reflection.MethodInfo? enqueue = YartCompat == null ? null : HarmonyLib.AccessTools.Method(YartCompat, "Cmd_Enqueue");
        if (enqueue == null)
        {
            Note("mpapi: YART not loaded");
            return;
        }
        ResearchProjectDef? def = DefDatabase<ResearchProjectDef>.AllDefsListForReading
            .Where(d => !d.IsFinished && d.CanStartNow).OrderBy(d => d.defName).FirstOrDefault();
        if (def == null)
        {
            Note("mpapi: no available research project");
            return;
        }
        int before = RWMLWC.Client.Input.MpApi.MpSync.Sent;
        enqueue.Invoke(null, new object[] { def, false });
        Note($"mpapi: yart enqueue {def.defName}, sent={RWMLWC.Client.Input.MpApi.MpSync.Sent - before}, queue now={YartQueueDigest()}");
    }

    /// <summary>Очередь YART: проекты с позицией в очереди (по имени), или «-», если YART нет.</summary>
    private static string YartQueueDigest()
    {
        System.Type? manager = HarmonyLib.AccessTools.TypeByName("YART.Data.ResearchQueueManager");
        object? instance = manager == null ? null : HarmonyLib.AccessTools.Property(manager, "Instance")?.GetValue(null);
        System.Reflection.MethodInfo? position = manager == null ? null : HarmonyLib.AccessTools.Method(manager, "GetQueuePosition");
        if (instance == null || position == null)
        {
            return "-";
        }
        List<string> queued = new List<string>();
        foreach (ResearchProjectDef d in DefDatabase<ResearchProjectDef>.AllDefsListForReading.OrderBy(d => d.defName))
        {
            int pos = (int)position.Invoke(instance, new object[] { d })!;
            if (pos >= 0)
            {
                queued.Add(d.defName + "@" + pos);
            }
        }
        return "[" + string.Join(",", queued) + "]";
    }

    // --- сценарий modmech (T-084): постройки модов и их кнопки ---

    private static readonly List<int> modMechThings = new List<int>();

    /// <summary>Мод, которому принадлежит определение или код (по сборке).</summary>
    private static string ModOf(Def def) => def.modContentPack?.Name ?? "?";

    private static string ModOfAssembly(System.Reflection.Assembly asm)
    {
        foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
        {
            if (mod.assemblies.loadedAssemblies.Contains(asm))
            {
                return mod.Name;
            }
        }
        return asm.GetName().Name ?? "?";
    }

    /// <summary>У всех клиентов в тике: по 3 постройки каждого мода — одинаково (порядок по именам, клетки от центра).</summary>
    // --- сценарий psyritual ---

    private static int psySpotId = -1;

    private static void PsyRitualSpawnSpot()
    {
        Map map = Find.Maps[0];
        ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail("PsychicRitualSpot");
        if (def == null)
        {
            Note("psyritual: no PsychicRitualSpot (Anomaly off?)");
            return;
        }
        IntVec3 cell = CellFinder.StandableCellNear(map.Center + new IntVec3(6, 0, 6), map, 10f, c => c.GetEdifice(map) == null && c.GetFirstItem(map) == null);
        Thing spot = ThingMaker.MakeThing(def);
        spot.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(spot, cell, map);
        psySpotId = spot.thingIDNumber;
        Note($"psyritual: spot {psySpotId} at {cell}");
    }

    private static void PsyRitualOpenWindow()
    {
        Map map = Find.Maps[0];
        Thing? spot = psySpotId >= 0 ? ValueCodec.FindThing(map, psySpotId) : null;
        PsychicRitualDef? def = DefDatabase<PsychicRitualDef>.GetNamedSilentFail("VoidProvocation");
        if (spot == null || def == null)
        {
            Note($"psyritual: open: spot={(spot != null)}, def={(def != null)}");
            return;
        }
        Verse.AI.Group.PsychicRitualCandidatePool pool = def.FindCandidatePool();
        Verse.AI.Group.PsychicRitualRoleAssignments a = def.BuildRoleAssignments(new TargetInfo(spot));
        a.TryAssignAnyUnassigned(pool.AllCandidatePawns.OrderBy(p => p.thingIDNumber).ToList());
        Find.WindowStack.Add(new Dialog_BeginPsychicRitual(def, pool, a, map));
        Note($"psyritual: window open for '{def.defName}', assigned {a.AssignedPawnCount}");
    }

    private static void PsyRitualPressBegin()
    {
        Window? w = Find.WindowStack.Windows.FirstOrDefault(x => x is Dialog_BeginPsychicRitual);
        if (w == null)
        {
            Note("psyritual: press: no window");
            return;
        }
        int before = LockstepClient.CommandsSent;
        HarmonyLib.AccessTools.Method(w.GetType(), "Start")!.Invoke(w, null);
        Note($"psyritual: press begin: sent={LockstepClient.CommandsSent - before}, window open={Find.WindowStack.IsOpen(w)}");
    }

    // --- сценарий ritual ---

    private static void RitualOpenWindow()
    {
        Map map = Find.Maps[0];
        Thing? console = map.listerThings.AllThings.Where(t => t.def.defName == "PilotConsole").OrderBy(t => t.thingIDNumber).FirstOrDefault();
        Precept_Ritual? ritual = Find.IdeoManager.IdeosListForReading.SelectMany(i => i.PreceptsListForReading).OfType<Precept_Ritual>()
            .Where(p => p.def.defName == "GravshipLaunch").OrderBy(p => p.Id).FirstOrDefault();
        if (console == null || ritual == null)
        {
            Note($"ritual: open: console={(console != null)}, ritual={(ritual != null)}");
            return;
        }
        ritual.ShowRitualBeginWindow(new TargetInfo(console));
        Window? w = Find.WindowStack.Windows.FirstOrDefault(x => x is Dialog_BeginRitual);
        Note($"ritual: open '{ritual.def.defName}' (precept {ritual.Id}) at console {console.thingIDNumber}: window={w?.GetType().Name ?? "none"}");
    }

    private static bool ritualPickArmed;
    private static int turretId = -1;
    private static int growthChildId = -1;
    private static int genesAsmId = -1;
    private static int dryadTreeId = -1;
    private static int sliderThingId = -1;
    private static int podId = -1;
    private static int lampId = -1;
    private static int platformId = -1;
    private static int hostileEntityId = -1;
    private static readonly List<int> clipZoneIds = new List<int>();

    private static bool clipSawAlone;

    // clipjoin: ждать, пока второй игрок выйдет и вернётся; после возврата — вставить, скопировать, вставить.
    private static void ClipWatch()
    {
        int online = RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count() ?? 0;
        int now = Find.TickManager.TicksGame;
        if (online == 1)
        {
            clipSawAlone = true;
        }
        if (clipSawAlone && online >= 2)
        {
            Note($"clipjoin: rejoin seen at tick {now}");
            sessionSteps.Enqueue((now + 600, "clipjoin: paste after rejoin", () => ClipStep(false, 0)));
            sessionSteps.Enqueue((now + 900, "clipjoin: copy after rejoin", () => ClipStep(true, 0)));
            sessionSteps.Enqueue((now + 1200, "clipjoin: paste after copy", () => ClipStep(false, 1)));
            return;
        }
        sessionSteps.Enqueue((now + 250, "clipjoin: wait for rejoin", ClipWatch));
    }

    // clipjoin: копировать настройки склада A или вставить в склад B(k+1) — нажатием кнопки, командой.
    private static void ClipStep(bool copy, int k)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int id = copy ? (clipZoneIds.Count > 0 ? clipZoneIds[0] : -1) : (k + 1 < clipZoneIds.Count ? clipZoneIds[k + 1] : -1);
        if (!(map.zoneManager.AllZones.FirstOrDefault(z => z.ID == id) is Zone_Stockpile zone)) { Note($"clipjoin: zone {id} not found"); return; }
        SelectOnly(zone);
        string label = (copy ? "CommandCopyZoneSettingsLabel" : "CommandPasteZoneSettingsLabel").Translate();
        bool sent = GizmoCommands.SendClick(map, zone, g => g is Command_Action a && a.defaultLabel == label);
        Note($"clipjoin: {(copy ? "copy from" : "paste into")} zone {id}: sent={sent}, clipboard {StorageSettingsClipboard.HasCopiedSettings}, online {RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count()}");
    }
    private static int turbineId = -1;
    private static int geneBankId = -1;

    // Как метод отрисовки строки политики препаратов (args[1] — строка).
    private static void RunEntryRow(System.Reflection.MethodBase row, DrugPolicyEntry e, Action body) =>
        FieldWatch.RunAsDrawnArgs(row, null, new object[] { default(UnityEngine.Rect), e, 0 }, body);
    private static int prisonerId = -1;
    private static readonly List<int> bedIds = new List<int>();
    private static int slaveId = -1;
    private static int turretPreyId = -1;
    private static int ritualStart = -1;

    /// <summary>Только у автора: выбор клетки после ритуала — соседняя свободная клетка мира (как щелчок и «Далее»).</summary>
    private static void RitualPickTile()
    {
        Map map = Find.Maps[0];
        List<RimWorld.Planet.PlanetTile> near = new List<RimWorld.Planet.PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(map.Tile, near);
        RimWorld.Planet.PlanetTile tile = near.Where(t => !Find.WorldObjects.AnyWorldObjectAt(t) && TileFinder.IsValidTileForNewSettlement(t, null, forGravship: true)).OrderBy(t => t.tileId).FirstOrDefault();
        System.Action<RimWorld.Planet.PlanetTile>? chosen = HarmonyLib.Traverse.Create(Find.TilePicker).Field("tileChosen").GetValue<System.Action<RimWorld.Planet.PlanetTile>>();
        int before = LockstepClient.CommandsSent;
        Find.TilePicker.StopTargeting();
        chosen?.Invoke(tile);
        Note($"ritual: tile picker at tick {Find.TickManager.TicksGame}: chose {tile}, sent={LockstepClient.CommandsSent - before}");
    }

    private static void RitualPressBegin()
    {
        ritualPickArmed = true;
        Window? w = Find.WindowStack.Windows.FirstOrDefault(x => x is Dialog_BeginRitual);
        if (w == null)
        {
            Note("ritual: press: no ritual window");
            return;
        }
        int before = LockstepClient.CommandsSent;
        HarmonyLib.AccessTools.Method(w.GetType(), "Start")!.Invoke(w, null);
        Note($"ritual: press begin in {w.GetType().Name}: sent={LockstepClient.CommandsSent - before}, window open={Find.WindowStack.IsOpen(w)}");
    }

    // --- сценарий vehicles: Vehicle Framework ---

    private static readonly List<int> vehicleIds = new List<int>();

    private static List<Pawn> Vehicles(Map map) => vehicleIds.Select(id => ValueCodec.FindThing(map, id) as Pawn).Where(p => p != null && p.Spawned).Select(p => p!).ToList();

    /// <summary>
    /// У всех в тике: наземные машины (VehicleDef с типом Land, по defName) с полным баком. perMod — сначала по одной
    /// из каждого мода (аддоны VF), затем остальные.
    /// </summary>
    private static void VehiclesSpawn(int count = 2, bool perMod = false, bool crew = false)
    {
        Map map = Find.Maps[0];
        System.Type? vdefType = HarmonyLib.AccessTools.TypeByName("Vehicles.VehicleDef");
        System.Type? spawner = HarmonyLib.AccessTools.TypeByName("Vehicles.VehicleSpawner");
        if (vdefType == null || spawner == null)
        {
            Note("vehicles: Vehicle Framework not loaded");
            return;
        }
        System.Reflection.FieldInfo? typeField = HarmonyLib.AccessTools.Field(vdefType, "vehicleType");
        List<ThingDef> defs = DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => vdefType.IsInstanceOfType(d) && (typeField == null || typeField.GetValue(d)?.ToString() == "Land") && !d.defName.Contains("Blueprint"))
            .OrderBy(d => d.defName).ToList();
        System.Reflection.MethodInfo? gen = HarmonyLib.AccessTools.Method(spawner, "GenerateVehicle", new[] { vdefType, typeof(Faction) });
        IntVec3 center = map.Center + new IntVec3(8, 0, -8);
        if (perMod)
        {
            List<ThingDef> firsts = defs.GroupBy(d => d.modContentPack?.PackageId ?? "").Select(g => g.First()).ToList();
            defs = firsts.Concat(defs.Except(firsts)).ToList();
        }
        foreach (ThingDef def in defs.Take(count))
        {
            try
            {
                Pawn vehicle = (Pawn)gen!.Invoke(null, new object[] { def, Faction.OfPlayer })!;
                IntVec3 cell = CellFinder.RandomClosewalkCellNear(center + new IntVec3((vehicleIds.Count % 4) * 7, 0, (vehicleIds.Count / 4) * -8), map, 4);
                GenSpawn.Spawn(vehicle, cell, map);
                foreach (ThingComp comp in vehicle.AllComps)
                {
                    System.Reflection.MethodInfo? refuel = HarmonyLib.AccessTools.Method(comp.GetType(), "Refuel", new[] { typeof(float) });
                    refuel?.Invoke(comp, new object[] { 10000f });
                }
                vehicleIds.Add(vehicle.thingIDNumber);
                string crewNote = crew ? VehicleCrew(vehicle) : "";
                Note($"vehicles: spawned {def.defName} ({def.modContentPack?.Name}) id {vehicle.thingIDNumber} at {cell}{crewNote}");
            }
            catch (Exception ex)
            {
                Note($"vehicles: spawn {def.defName} FAILED: {ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
            }
        }
        if (defs.Count == 0)
        {
            Note("vehicles: no land vehicle defs");
        }
    }

    /// <summary>
    /// У всех в тике: новые колонисты садятся в машину (VehiclePawn.TryAddPawn), пока её нельзя призвать (CanDraft),
    /// не больше 4 — иначе машину без экипажа нельзя призвать и случайные приказы ничего не делают.
    /// </summary>
    private static string VehicleCrew(Pawn vehicle)
    {
        System.Reflection.MethodInfo? add = HarmonyLib.AccessTools.Method(vehicle.GetType(), "TryAddPawn", new[] { typeof(Pawn) });
        System.Reflection.MethodInfo? canDraft = HarmonyLib.AccessTools.Method(vehicle.GetType(), "CanDraft", System.Type.EmptyTypes);
        if (add == null || canDraft == null)
        {
            return ", crew: no VF API";
        }
        bool Ready() => ((AcceptanceReport)canDraft.Invoke(vehicle, null)!).Accepted;
        int added = 0;
        while (added < 4 && !Ready())
        {
            Pawn p = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            if (!(bool)add.Invoke(vehicle, new object[] { p })!)
            {
                p.Destroy();
                break;
            }
            added++;
        }
        return $", crew {added}, canDraft={Ready()}";
    }

    /// <summary>Только у автора: колонист призван, правый щелчок по машине, в меню — пункт с именем машины (посадка).</summary>
    private static void VehiclesBoard()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> vs = Vehicles(map);
        Pawn? colonist = map.mapPawns.FreeColonistsSpawned.Where(p => !vehicleIds.Contains(p.thingIDNumber)).OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (vs.Count == 0 || colonist == null)
        {
            Note("vehicles: board: nothing to board");
            return;
        }
        SelectOnly(colonist);
        if (!colonist.Drafted)
        {
            GizmoCommands.SendClick(map, colonist, g => g is Command_Toggle t && t.hotKey == KeyBindingDefOf.Command_ColonistDraft);
        }
        List<FloatMenuOption> options = FloatMenuMakerMap.GetOptions(new List<Pawn> { colonist }, vs[0].DrawPos, out FloatMenuContext _);
        Note($"vehicles: board: options for {colonist.LabelShort} at {vs[0].LabelShort}: [{string.Join(" | ", options.Select(o => o.Label))}]");
        // VF: «Board as driver [1]» / «Board as gunner» / «Board as passenger» (переводы — по ключу VF_BoardVehicleRole…); берём первый — водитель.
        FloatMenuOption? board = options.FirstOrDefault(o => !o.Disabled && !o.isGoto);
        if (board == null)
        {
            Note("vehicles: board: no board option");
            return;
        }
        // Как игрок: правый щелчок по машине (команда) — у всех открывается меню; выбор строки — следующий шаг.
        MapClickCommands.Send(map, vs[0].DrawPos);
        Note($"vehicles: board: right click on {vs[0].LabelShort} sent (first option '{board.Label}')");
    }

    /// <summary>Только у автора: призвать первую машину её кнопкой призыва.</summary>
    private static void VehiclesDraft()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> vs = Vehicles(map);
        if (vs.Count == 0)
        {
            Note("vehicles: draft: no vehicle");
            return;
        }
        SelectOnly(vs[0]);
        List<string> labels = vs[0].GetGizmos().OfType<Command>().Select(c => c.defaultLabel ?? c.GetType().Name).ToList();
        bool sent = GizmoCommands.SendClick(map, vs[0], g => g is Command_Toggle t && t.hotKey == KeyBindingDefOf.Command_ColonistDraft);
        Note($"vehicles: draft {vs[0].LabelShort}: sent={sent}; gizmos [{string.Join(", ", labels)}]");
    }

    /// <summary>Только у автора: правый щелчок в 12 клетках — машина едет (меню VF «Идти сюда»).</summary>
    private static void VehiclesDrive()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> vs = Vehicles(map);
        if (vs.Count == 0)
        {
            Note("vehicles: drive: no vehicle");
            return;
        }
        SelectOnly(vs[0]);
        IntVec3 cell = CellFinder.StandableCellNear(vs[0].Position + new IntVec3(12, 0, 6), map, 6f);
        // Как игрок: правый щелчок открывает у автора расстановку VF, отпускание кнопки — ConfirmOrientation.
        int before = LockstepClient.CommandsSent;
        List<FloatMenuOption> options = FloatMenuMakerMap.GetOptions(new List<Pawn> { vs[0] }, cell.ToVector3Shifted(), out FloatMenuContext _);
        FloatMenuOption? go = FloatMenuMakerMap.GetAutoTakeOption(options);
        string confirmed = ConfirmVehicleOrientation(go);
        Note($"vehicles: drive {vs[0].LabelShort} from {vs[0].Position} to {cell}, drafted={vs[0].Drafted}, option={go?.Label ?? "-"}, {confirmed}, sent={LockstepClient.CommandsSent - before}");
    }

    /// <summary>Только у автора: обе машины выделены, правый щелчок — групповой приказ (у VF свой PawnGotoAction).</summary>
    private static void VehiclesGroupDrive()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> vs = Vehicles(map);
        if (vs.Count < 2)
        {
            Note("vehicles: group drive: need two vehicles");
            return;
        }
        Find.Selector.ClearSelection();
        foreach (Pawn v in vs)
        {
            if (!v.Drafted)
            {
                SelectOnly(v);
                GizmoCommands.SendClick(map, v, g => g is Command_Toggle t && t.hotKey == KeyBindingDefOf.Command_ColonistDraft);
            }
        }
        Find.Selector.ClearSelection();
        foreach (Pawn v in vs)
        {
            Find.Selector.Select(v, playSound: false, forceDesignatorDeselect: false);
        }
        IntVec3 cell = CellFinder.StandableCellNear(vs[0].Position + new IntVec3(-10, 0, 10), map, 6f);
        int before = LockstepClient.CommandsSent;
        List<FloatMenuOption> options = FloatMenuMakerMap.GetOptions(vs, cell.ToVector3Shifted(), out FloatMenuContext _);
        FloatMenuOption? go = options.FirstOrDefault(o => o.isGoto && !o.Disabled);
        string confirmed = ConfirmVehicleOrientation(go);
        Note($"vehicles: group drive to {cell}: options [{string.Join(" | ", options.Select(o => o.Label))}], {confirmed}, sent={LockstepClient.CommandsSent - before}");
    }

    // --- сценарий crafting: все станки, заказы на их рецепты, быстрая работа ---

    private static int craftPart;
    private static int craftParts = 1;
    private static int craftRecipesPerBench = 3;
    private static int craftExtraPawns = 25;
    private static readonly List<(int bench, string recipe)> craftBills = new List<(int, string)>();

    /// <summary>
    /// У всех в тике: станки (Building_WorkTable) всех модов — часть craftpart из craftparts, по craftrecipes рецептов
    /// на станок, к каждому рецепту — ингредиенты рядом. Работа рецептов — 40, без навыков и исследований;
    /// неограниченная энергия, топливо до полного; craftExtraPawns колонистов со всеми работами.
    /// </summary>
    private static void CraftSpawn()
    {
        Map map = Find.Maps[0];
        craftBills.Clear();
        DebugSettings.unlimitedPower = true;
        foreach (RecipeDef r in DefDatabase<RecipeDef>.AllDefsListForReading)
        {
            HarmonyLib.Traverse t = HarmonyLib.Traverse.Create(r);
            t.Field("workAmount").SetValue(40f);
            t.Field("skillRequirements").SetValue(null);
            t.Field("researchPrerequisite").SetValue(null);
            t.Field("researchPrerequisites").SetValue(null);
        }
        List<ThingDef> benches = DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.thingClass != null && typeof(Building_WorkTable).IsAssignableFrom(d.thingClass) && d.building != null
                && !d.IsBlueprint && !d.IsFrame && d.size.x <= 5 && d.size.z <= 5 && d.AllRecipes.Count > 0)
            .OrderBy(d => d.modContentPack?.PackageId ?? "").ThenBy(d => d.defName)
            .Where((d, i) => i % craftParts == craftPart).ToList();
        CellRect area = CellRect.CenteredOn(map.Center, 70).ClipInsideMap(map);
        List<IntVec3> cells = area.Cells.OrderBy(c => c.z).ThenBy(c => c.x).ToList();
        int cursor = 0, spawned = 0, noRecipe = 0;
        foreach (ThingDef def in benches)
        {
            List<(RecipeDef r, List<(ThingDef d, int n)> ing)> recipes = def.AllRecipes.OrderBy(r => r.defName)
                .Select(r => (r, ing: CraftIngredients(r)!)).Where(x => x.ing != null).Take(craftRecipesPerBench).ToList();
            if (recipes.Count == 0)
            {
                noRecipe++;
                Note($"crafting: {def.defName} ({ModOf(def)}): no recipe with resolvable ingredients");
                continue;
            }
            for (; cursor < cells.Count; cursor++)
            {
                IntVec3 c = cells[cursor];
                CellRect rect = GenAdj.OccupiedRect(c, Rot4.North, def.size).ExpandedBy(2);
                if (!rect.InBounds(map) || rect.Cells.Any(x => !x.Standable(map) || x.Fogged(map) || x.GetEdifice(map) != null || x.GetFirstPawn(map) != null))
                {
                    continue;
                }
                try
                {
                    Thing bench = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                    bench.SetFactionDirect(Faction.OfPlayer);
                    GenSpawn.Spawn(bench, c, map, Rot4.North, WipeMode.Vanish);
                    CompRefuelable? fuel = bench.TryGetComp<CompRefuelable>();
                    fuel?.Refuel(fuel.GetFuelCountToFullyRefuel());
                    // unlimitedPower питает только подключённое к сети; станок без провода включаем сами (t111a: 172 заказа ждали энергию).
                    CompPowerTrader? power = bench.TryGetComp<CompPowerTrader>();
                    if (power != null)
                    {
                        power.PowerOn = true;
                    }
                    IntVec3 drop = bench.def.hasInteractionCell ? bench.InteractionCell : c;
                    foreach (var (r, ing) in recipes)
                    {
                        foreach (var (d, n) in ing)
                        {
                            int left = n;
                            while (left > 0)
                            {
                                Thing item = ThingMaker.MakeThing(d, d.MadeFromStuff ? GenStuff.DefaultStuffFor(d) : null);
                                item.stackCount = Math.Min(left, Math.Max(1, d.stackLimit));
                                left -= item.stackCount;
                                GenPlace.TryPlaceThing(item, drop, map, ThingPlaceMode.Near);
                            }
                        }
                        craftBills.Add((bench.thingIDNumber, r.defName));
                    }
                    spawned++;
                }
                catch (Exception ex)
                {
                    Note($"crafting: spawn {def.defName} ({ModOf(def)}) FAILED: {ex.GetType().Name}: {ex.Message}");
                }
                cursor += def.size.x + 3;
                break;
            }
        }
        HashSet<WorkTypeDef> craftWorkTypes = new HashSet<WorkTypeDef>(DefDatabase<WorkGiverDef>.AllDefsListForReading
            .Where(w => w.fixedBillGiverDefs != null && w.fixedBillGiverDefs.Count > 0 && w.workType != null).Select(w => w.workType));
        for (int i = 0; i < craftExtraPawns; i++)
        {
            Pawn p = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            GenSpawn.Spawn(p, CellFinder.RandomClosewalkCellNear(map.Center, map, 8), map);
        }
        foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
        {
            p.workSettings?.EnableAndInitialize();
            // Только работы за станками (t111b: со всеми работами за 6000 тиков до 183 заказов очередь не дошла).
            foreach (WorkTypeDef w in DefDatabase<WorkTypeDef>.AllDefsListForReading)
            {
                if (!p.WorkTypeIsDisabled(w))
                {
                    p.workSettings!.SetPriority(w, craftWorkTypes.Contains(w) ? 1 : 0);
                }
            }
        }
        Note($"crafting: part {craftPart}/{craftParts}: benches {benches.Count}, spawned {spawned}, without recipes {noRecipe}, bills planned {craftBills.Count}, colonists {map.mapPawns.FreeColonistsSpawnedCount}");
    }

    /// <summary>Для каждого ингредиента — первое (по defName) разрешённое предметное описание и сколько нужно; null — не собрать.</summary>
    private static List<(ThingDef d, int n)>? CraftIngredients(RecipeDef r)
    {
        if (r.IsSurgery || r.ingredients == null)
        {
            return null;
        }
        List<(ThingDef, int)> list = new List<(ThingDef, int)>();
        foreach (IngredientCount ing in r.ingredients)
        {
            ThingDef? d = ing.filter.AllowedThingDefs
                .Where(x => x.category == ThingCategory.Item && !x.IsCorpse && x.EverHaulable && !x.isUnfinishedThing && x != ThingDefOf.MinifiedThing
                    && (r.fixedIngredientFilter == null || r.fixedIngredientFilter.Allows(x))
                    && (r.defaultIngredientFilter == null || r.defaultIngredientFilter.Allows(x)))
                .OrderBy(x => x.defName).FirstOrDefault();
            if (d == null)
            {
                return null;
            }
            list.Add((d, Math.Max(1, ing.CountRequiredOfFor(d, r))));
        }
        return list;
    }

    /// <summary>Только у автора: заказ на каждый рецепт (AddBill — команда), по 10 каждые 20 тиков.</summary>
    private static void CraftQueueBills(int from)
    {
        int at = from;
        for (int i = 0; i < craftBills.Count; i += 10)
        {
            int start = i;
            sessionSteps.Enqueue((at, "crafting: add bills", () =>
            {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                int before = LockstepClient.CommandsSent, added = 0;
                foreach (var (benchId, recipeName) in craftBills.Skip(start).Take(10))
                {
                    RecipeDef? r = DefDatabase<RecipeDef>.GetNamedSilentFail(recipeName);
                    if (ValueCodec.FindThing(map, benchId) is IBillGiver giver && r != null)
                    {
                        giver.BillStack.AddBill(r.MakeNewBill());
                        added++;
                    }
                }
                Note($"crafting: bills {start}..{start + added - 1} added, sent={LockstepClient.CommandsSent - before}");
            }));
            at += 20;
        }
        // Очередь шагов идёт по порядку: новые шаги — на свои места по тику (отчёты уже стоят в очереди дальше).
        List<(int tick, string name, Action act)> all = sessionSteps.ToList();
        sessionSteps.Clear();
        foreach (var s in all.Select((s, i) => (s, i)).OrderBy(x => x.s.tick).ThenBy(x => x.i).Select(x => x.s))
        {
            sessionSteps.Enqueue(s);
        }
        Note($"crafting: queued {craftBills.Count} bills from tick {from}");
    }

    /// <summary>У всех: сколько заказов выполнено (повторов не осталось), по модам станков; в конце — станки без выполненных.</summary>
    private static void CraftState(string when, bool final)
    {
        Map map = Find.Maps[0];
        List<(Thing bench, Bill_Production bill)> bills = craftBills.Select(b => ValueCodec.FindThing(map, b.bench)).Where(t => t is IBillGiver)
            .Distinct().SelectMany(t => ((IBillGiver)t!).BillStack.Bills.OfType<Bill_Production>().Select(b => (t!, b))).ToList();
        int done = bills.Count(x => x.bill.repeatMode == BillRepeatModeDefOf.RepeatCount && x.bill.repeatCount == 0);
        Note($"crafting: state {when}: bills {bills.Count}, done {done}");
        if (final)
        {
            foreach (var g in bills.GroupBy(x => ModOf(x.bench.def)).OrderBy(g => g.Key))
            {
                int d = g.Count(x => x.bill.repeatCount == 0);
                Note($"crafting: mod {g.Key}: bills {g.Count()}, done {d}" + (d < g.Count() ? " — not done: " + string.Join(", ", g.Where(x => x.bill.repeatCount != 0).Select(x => x.bench.def.defName + "/" + x.bill.recipe.defName).Take(12)) : ""));
            }
            Dictionary<string, int> reasons = new Dictionary<string, int>();
            foreach (var (bench, bill) in bills.Where(x => x.bill.repeatCount != 0))
            {
                string why = CraftWhyNot(map, bench, bill);
                reasons[why.Split(':')[0]] = reasons.TryGetValue(why.Split(':')[0], out int n) ? n + 1 : 1;
                Note($"crafting: why {bench.def.defName}/{bill.recipe.defName}: {why}");
            }
            Note($"crafting: why summary: {string.Join("; ", reasons.OrderByDescending(kv => kv.Value).Select(kv => kv.Key + "=" + kv.Value))}");
        }
    }

    /// <summary>
    /// Почему заказ не выполнен — только по чтению состояния, без поиска работы (он трогает резервы и Rand).
    /// Первое слово — вид причины для сводки.
    /// </summary>
    private static string CraftWhyNot(Map map, Thing bench, Bill_Production bill)
    {
        if (bill.suspended)
        {
            return "suspended";
        }
        if (map.mapPawns.FreeColonistsSpawned.Any(p => p.CurJob != null && p.CurJob.bill == bill))
        {
            return "working: a colonist is on it now";
        }
        if (bench is Building_WorkTable wt && !wt.CurrentlyUsableForBills())
        {
            CompRefuelable? fuel = bench.TryGetComp<CompRefuelable>();
            CompPowerTrader? power = bench.TryGetComp<CompPowerTrader>();
            return $"unusable: fuel={(fuel == null ? "-" : fuel.HasFuel.ToString())}, power={(power == null ? "-" : power.PowerOn.ToString())}, afterFueling={wt.UsableForBillsAfterFueling()}";
        }
        if (!bill.recipe.AvailableNow)
        {
            return "recipe-unavailable: AvailableNow=false";
        }
        List<WorkGiverDef> givers = DefDatabase<WorkGiverDef>.AllDefsListForReading.Where(w => w.fixedBillGiverDefs != null && w.fixedBillGiverDefs.Contains(bench.def)).ToList();
        if (givers.Count == 0)
        {
            return "no-workgiver: no WorkGiverDef lists this bench";
        }
        List<Pawn> workers = map.mapPawns.FreeColonistsSpawned.Where(p => givers.Any(w => p.workSettings != null && p.workSettings.WorkIsActive(w.workType) && !p.WorkTypeIsDisabled(w.workType))).ToList();
        if (workers.Count == 0)
        {
            return $"no-worker: work {string.Join(",", givers.Select(w => w.workType.defName).Distinct())} disabled for all";
        }
        if (bill.recipe.workSkill != null && workers.All(p => !bill.recipe.PawnSatisfiesSkillRequirements(p)))
        {
            return "skill: nobody satisfies skill requirements";
        }
        int nextSearch = HarmonyLib.Traverse.Create(bill).Field("nextTickToSearchForIngredients").GetValue<int>();
        if (nextSearch > 0)
        {
            return $"ingredients: search failed (next search tick {nextSearch}), filter: {string.Join(",", bill.recipe.ingredients.Select(i => i.filter.Summary))}";
        }
        if (map.reservationManager.IsReservedByAnyoneOf(bench, Faction.OfPlayer))
        {
            return "bench-reserved: busy with another bill";
        }
        return "not-reached: never searched (no time or never picked)";
    }

    // --- сценарий vehiclecaravan: караван с машиной и посадка группы ---

    private static Dialog_FormCaravan? vcDialog;

    /// <summary>Только у автора: три свободных колониста выделены, меню группы VF на первой машине.</summary>
    private static void VcGroupBoard()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> vs = Vehicles(map);
        List<Pawn> group = map.mapPawns.FreeColonistsSpawned.Where(p => !vehicleIds.Contains(p.thingIDNumber)).OrderBy(p => p.thingIDNumber).Take(3).ToList();
        if (vs.Count == 0 || group.Count < 2)
        {
            Note("vehiclecaravan: group board: nothing to board");
            return;
        }
        Find.Selector.ClearSelection();
        foreach (Pawn p in group)
        {
            Find.Selector.Select(p, playSound: false, forceDesignatorDeselect: false);
        }
        System.Reflection.MethodInfo? m = HarmonyLib.AccessTools.Method(vs[0].GetType(), "MultiplePawnFloatMenuOptions");
        int before = LockstepClient.CommandsSent;
        m?.Invoke(vs[0], new object[] { group });
        Note($"vehiclecaravan: group board [{string.Join(",", group.Select(p => p.LabelShort))}] -> {vs[0].LabelShort}: menu via VF, sent={LockstepClient.CommandsSent - before}");
    }

    // Слежение за тем, что видит игрок, каждый кадр: панель колонистов, строка каравана, состояние пешек.
    // «Мигание» — значение вернулось к прежнему за несколько кадров.
    private static bool vcWatch;
    private static readonly Dictionary<string, (string val, int frame, int tick, string prev, int prevFrame)> vcSeen = new Dictionary<string, (string, int, int, string, int)>();
    private static readonly Dictionary<string, int> vcChanges = new Dictionary<string, int>();
    private static readonly Dictionary<string, int> vcFlicker = new Dictionary<string, int>();
    private static int vcLogged;
    private static int vcSummaryFrame;

    private static void VcWatchFrame()
    {
        if (!vcWatch || Current.Game == null)
        {
            return;
        }
        int frame = UnityEngine.Time.frameCount;
        int tick = Find.TickManager.TicksGame;
        try
        {
            VcWatchValue("bar", string.Join(",", Find.ColonistBar.Entries.Select(e => (e.pawn?.LabelShort ?? "-") + "/" + e.group + (e.pawn != null && e.pawn.Downed ? "/down" : ""))), frame, tick);
            foreach (RimWorld.Planet.Caravan c in Find.WorldObjects.Caravans.Where(c => c.IsPlayerControlled))
            {
                VcWatchValue($"car{c.ID}:insp", (c.GetInspectString() ?? "").Replace('\n', '|'), frame, tick);
                VcWatchValue($"car{c.ID}:move", $"moving={c.pather.Moving},paused={c.pather.Paused},rest={c.NightResting},immob={c.ImmobilizedByMass},pawns={c.PawnsListForReading.Count}", frame, tick);
                foreach (Pawn p in c.PawnsListForReading)
                {
                    VcWatchValue($"car{c.ID}:{p.LabelShort}", $"down={p.Downed},mental={p.MentalStateDef?.defName ?? "-"},job={p.CurJobDef?.defName ?? "-"},sleep={(p.needs?.rest != null && !p.Awake())},inCar={p.IsCaravanMember()},hp={p.health.summaryHealth.SummaryHealthPercent:F2}", frame, tick);
                }
            }
        }
        catch (Exception e)
        {
            if (vcLogged++ < 200) Note($"vehiclecaravan: watch error {e.GetType().Name}: {e.Message}");
        }
        if (frame - vcSummaryFrame >= 1200)
        {
            vcSummaryFrame = frame;
            Note($"vehiclecaravan: watch summary tick {tick}: changes [{string.Join("; ", vcChanges.Select(kv => kv.Key + "=" + kv.Value))}], flicker [{string.Join("; ", vcFlicker.Select(kv => kv.Key + "=" + kv.Value))}]");
        }
    }

    private static void VcWatchValue(string key, string val, int frame, int tick)
    {
        if (!vcSeen.TryGetValue(key, out var s))
        {
            vcSeen[key] = (val, frame, tick, "", -1000);
            if (vcLogged++ < 300) Note($"vehiclecaravan: watch {key} first (tick {tick}): {val}");
            return;
        }
        if (s.val == val)
        {
            return;
        }
        vcChanges[key] = vcChanges.TryGetValue(key, out int n) ? n + 1 : 1;
        bool flick = val == s.prev && frame - s.prevFrame <= 120;
        if (flick)
        {
            vcFlicker[key] = vcFlicker.TryGetValue(key, out int f) ? f + 1 : 1;
        }
        if (vcLogged++ < 300) Note($"vehiclecaravan: watch {key} {(flick ? "FLICKER " : "")}frame +{frame - s.frame} tick {tick} (was tick {s.tick}{(tick == s.tick ? ", same tick" : "")}): {s.val} -> {val}");
        vcSeen[key] = (val, frame, tick, s.val, s.frame);
    }

    /// <summary>У всех: кто в машинах, лорд формирования, машины на карте.</summary>
    private static void VcState(string when)
    {
        Map? map = Find.Maps.Count > 0 ? Find.Maps[0] : null;
        List<string> parts = new List<string>();
        foreach (int id in vehicleIds)
        {
            Thing? t = map == null ? null : ValueCodec.FindThing(map, id);
            Pawn? v = t as Pawn ?? ValueCodec.FindPawnAnywhere(id);
            if (v == null)
            {
                parts.Add($"{id}:gone");
                continue;
            }
            object? all = HarmonyLib.AccessTools.Property(v.GetType(), "AllPawnsAboard")?.GetValue(v);
            int n = all is System.Collections.ICollection c ? c.Count : -1;
            parts.Add($"{v.LabelShort}:aboard={n},spawned={v.Spawned},lord={Verse.AI.Group.LordUtility.GetLord(v)?.LordJob?.GetType().Name ?? "-"},caravan={v.GetCaravan()?.ID.ToString() ?? "-"}");
        }
        int caravans = Find.WorldObjects.Caravans.Count(c => c.IsPlayerControlled);
        Note($"vehiclecaravan: state {when}: {string.Join("; ", parts)}; player caravans {caravans}");
    }

    /// <summary>Только у автора: окно «Сформировать караван» (как кнопка игрока), в нём — машина и два колониста.</summary>
    private static void VcOpenForm()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        vcDialog = new Dialog_FormCaravan(map);
        Find.WindowStack.Add(vcDialog);
        List<Pawn> vs = Vehicles(map);
        int picked = 0;
        foreach (TransferableOneWay t in vcDialog.transferables)
        {
            if (t.AnyThing is Pawn p && (vs.Count > 0 && p == vs[0] || (!vehicleIds.Contains(p.thingIDNumber) && p.IsColonist && picked < 2 && !p.Downed)))
            {
                t.AdjustTo(1);
                if (p != vs[0])
                {
                    picked++;
                }
            }
        }
        // Рассадка, как в окне VF «Назначить места»: первый колонист — первое место (водитель), второй — последнее.
        string seats = "no seats";
        System.Type? helper = HarmonyLib.AccessTools.TypeByName("Vehicles.CaravanHelper");
        System.Type? seatType = HarmonyLib.AccessTools.TypeByName("Vehicles.AssignedSeat");
        object? seatsObj = helper == null ? null : HarmonyLib.AccessTools.Field(helper, "assignedSeats")?.GetValue(null);
        if (seatsObj != null && seatType != null && vs.Count > 0)
        {
            System.Collections.IList handlers = (System.Collections.IList)HarmonyLib.AccessTools.Property(vs[0].GetType(), "Handlers").GetValue(vs[0])!;
            List<Pawn> chosen = vcDialog.transferables.Where(t => t.CountToTransfer > 0 && t.AnyThing is Pawn p && p != vs[0]).Select(t => (Pawn)t.AnyThing).ToList();
            System.Reflection.MethodInfo set = HarmonyLib.AccessTools.Method(seatsObj.GetType(), "SetAssignment");
            for (int i = 0; i < chosen.Count && handlers.Count > 0; i++)
            {
                object handler = handlers[i == 0 ? 0 : handlers.Count - 1]!;
                set.Invoke(seatsObj, new[] { Activator.CreateInstance(seatType, chosen[i], handler) });
            }
            seats = $"seats {chosen.Count} in {handlers.Count} handlers";
        }
        // Маршрут: VF для каравана с машинами требует его до «Отправить» (как кнопка «Маршрут» и щелчок по карте мира).
        string route = "no route";
        List<PlanetTile> neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(map.Tile, neighbors);
        PlanetTile? dest = neighbors.Where(t => !Find.World.Impassable(t) && !Find.WorldObjects.AnyWorldObjectAt(t)).OrderBy(t => t.tileId).Cast<PlanetTile?>().FirstOrDefault();
        if (dest != null)
        {
            vcDialog.Notify_ChoseRoute(dest.Value);
            route = "route to " + dest.Value;
        }
        Note($"vehiclecaravan: form dialog open, vehicle {(vs.Count > 0 ? vs[0].LabelShort : "-")} + {picked} colonists, transferables {vcDialog.transferables.Count}, {seats}, {route}");
    }

    /// <summary>Только у автора: «Отправить» (Dialog_FormCaravan.TrySend — у VF его префикс).</summary>
    private static void VcSend()
    {
        if (vcDialog == null)
        {
            Note("vehiclecaravan: send: no dialog");
            return;
        }
        int before = LockstepClient.CommandsSent;
        System.Reflection.MethodInfo? send = HarmonyLib.AccessTools.Method(typeof(Dialog_FormCaravan), "TrySend");
        send?.Invoke(vcDialog, null);
        System.Type? formationType = HarmonyLib.AccessTools.TypeByName("Vehicles.World.CaravanFormation");
        object? formation = formationType == null ? null : HarmonyLib.AccessTools.Field(formationType, "formation")?.GetValue(null);
        var live = HarmonyLib.AccessTools.Field(typeof(Messages), "liveMessages")?.GetValue(null) as System.Collections.IEnumerable;
        string msgs = live == null ? "?" : string.Join(" | ", live.Cast<object>().Select(m => HarmonyLib.AccessTools.Field(m.GetType(), "text")?.GetValue(m)?.ToString() ?? "").Reverse().Take(3));
        Note($"vehiclecaravan: send pressed, sent={LockstepClient.CommandsSent - before}, formation={(formation != null)}, dialog open={Find.WindowStack.IsOpen(vcDialog)}, windows [{string.Join(", ", Find.WindowStack.Windows.Select(w => w.GetType().Name))}], messages [{msgs}]");
    }

    /// <summary>Только у автора: подтверждение (предупреждение о еде и т.п.), если окно есть.</summary>
    private static void VcConfirm()
    {
        Dialog_MessageBox? box = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().FirstOrDefault();
        if (box == null)
        {
            Note("vehiclecaravan: confirm: no message box");
            return;
        }
        int before = LockstepClient.CommandsSent;
        box.buttonAAction?.Invoke();
        box.Close();
        Note($"vehiclecaravan: confirmed '{box.text.ToString().Split('\n')[0]}', sent={LockstepClient.CommandsSent - before}");
    }

    // --- сценарий vehiclechaos: случайные приказы машинам от обоих игроков ---

    private static System.Random? chaosRng;

    /// <summary>
    /// Расписание случайных действий этого клиента: каждые 25–125 тиков одно из — призвать/отпустить машину, ехать
    /// в случайную клетку (одна или группа), посадить колониста (правый щелчок, затем первый пункт меню), кнопка
    /// машины (двигатель, высадка), прыжок камеры к машине. Зерно — локальное, пишется в журнал.
    /// </summary>
    private static void VehicleChaosSchedule(int startTick, int runTicks)
    {
        int seed = Environment.TickCount ^ System.Diagnostics.Process.GetCurrentProcess().Id;
        chaosRng = new System.Random(seed);
        Note($"vehiclechaos: local seed {seed}");
        List<(int tick, string name, Action act)> plan = new List<(int, string, Action)>();
        int t = startTick + 200 + chaosRng.Next(0, 120);
        int end = startTick + Math.Max(600, runTicks - 300);
        while (t < end)
        {
            int kind = chaosRng.Next(0, 100);
            if (kind < 12)
            {
                plan.Add((t, "vehiclechaos: draft", ChaosDraft));
            }
            else if (kind < 50)
            {
                plan.Add((t, "vehiclechaos: drive", () => ChaosDrive(false)));
            }
            else if (kind < 62)
            {
                plan.Add((t, "vehiclechaos: group drive", () => ChaosDrive(true)));
            }
            else if (kind < 70)
            {
                plan.Add((t, "vehiclechaos: board click", ChaosBoard));
                plan.Add((t + 90 + chaosRng.Next(0, 60), "vehiclechaos: board choose", () => Note($"vehiclechaos: board choose sent={VirtualUi.TestChooseFirstOption(Find.CurrentMap ?? Find.Maps[0])}")));
            }
            else if (kind < 85)
            {
                plan.Add((t, "vehiclechaos: gizmo", ChaosGizmo));
            }
            else
            {
                plan.Add((t, "vehiclechaos: camera", ChaosCamera));
            }
            t += 25 + chaosRng.Next(0, 100);
        }
        foreach (var step in plan.OrderBy(p => p.tick))
        {
            sessionSteps.Enqueue(step);
        }
        Note($"vehiclechaos: planned {plan.Count} actions until tick {end}");
    }

    private static Pawn? ChaosVehicle(Map map, Func<Pawn, bool>? where = null)
    {
        List<Pawn> vs = Vehicles(map).Where(v => where == null || where(v)).ToList();
        return vs.Count == 0 ? null : vs[chaosRng!.Next(vs.Count)];
    }

    private static void ChaosDraft()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? v = ChaosVehicle(map);
        if (v == null)
        {
            Note("vehiclechaos: draft: no vehicle");
            return;
        }
        SelectOnly(v);
        bool sent = GizmoCommands.SendClick(map, v, g => g is Command_Toggle tg && tg.hotKey == KeyBindingDefOf.Command_ColonistDraft);
        Note($"vehiclechaos: draft toggle {v.LabelShort} (was {v.Drafted}) sent={sent}");
    }

    private static void ChaosDrive(bool group)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        List<Pawn> drafted = Vehicles(map).Where(v => v.Drafted).ToList();
        if (drafted.Count == 0)
        {
            ChaosDraft();
            return;
        }
        List<Pawn> pick = group
            ? drafted.OrderBy(_ => chaosRng!.Next()).Take(Math.Min(drafted.Count, 2 + chaosRng!.Next(0, 2))).ToList()
            : new List<Pawn> { drafted[chaosRng!.Next(drafted.Count)] };
        Find.Selector.ClearSelection();
        foreach (Pawn v in pick)
        {
            Find.Selector.Select(v, playSound: false, forceDesignatorDeselect: false);
        }
        IntVec3 target = pick[0].Position + new IntVec3(chaosRng.Next(-25, 26), 0, chaosRng.Next(-25, 26));
        target = target.ClampInsideMap(map);
        IntVec3 cell = CellFinder.StandableCellNear(target, map, 8f);
        if (!cell.IsValid)
        {
            Note($"vehiclechaos: drive: no standable cell near {target}");
            return;
        }
        int before = LockstepClient.CommandsSent;
        string confirmed;
        if (group && pick.Count > 1)
        {
            // Как у игрока: при выделении нескольких машин правый щелчок VF перехватывает сам (патч
            // MultiselectGotoDraggingBlocked) и сразу начинает расстановку всех выделенных. Пункт меню из
            // GetSingleOption для группы VF не использует: его список очищается до выбора (падение в Init).
            confirmed = StartGroupOrientation(pick, cell);
        }
        else
        {
            List<FloatMenuOption> options = FloatMenuMakerMap.GetOptions(pick, cell.ToVector3Shifted(), out FloatMenuContext _);
            confirmed = ConfirmVehicleOrientation(FloatMenuMakerMap.GetAutoTakeOption(options));
        }
        Note($"vehiclechaos: drive [{string.Join(",", pick.Select(p => p.LabelShort))}] to {cell}: {confirmed}, sent={LockstepClient.CommandsSent - before}; rotations now [{string.Join(",", Vehicles(map).Select(v => v.LabelShort + ":" + v.Rotation.ToStringHuman()))}]");
    }

    private static void ChaosBoard()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? v = ChaosVehicle(map);
        List<Pawn> colonists = map.mapPawns.FreeColonistsSpawned.Where(p => !vehicleIds.Contains(p.thingIDNumber)).ToList();
        if (v == null || colonists.Count == 0)
        {
            Note("vehiclechaos: board: nothing to board");
            return;
        }
        Pawn c = colonists[chaosRng!.Next(colonists.Count)];
        SelectOnly(c);
        if (!c.Drafted)
        {
            GizmoCommands.SendClick(map, c, g => g is Command_Toggle tg && tg.hotKey == KeyBindingDefOf.Command_ColonistDraft);
        }
        MapClickCommands.Send(map, v.DrawPos);
        Note($"vehiclechaos: board: {c.LabelShort} right click on {v.LabelShort}");
    }

    private static void ChaosGizmo()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? v = ChaosVehicle(map);
        if (v == null)
        {
            Note("vehiclechaos: gizmo: no vehicle");
            return;
        }
        SelectOnly(v);
        // Только кнопки без окон: двигатель, высадка всех/одного. Окна (груз, цели турели) — не здесь.
        string[] safe = { "engine", "unload", "двигател", "высад" };
        List<Command> cmds = v.GetGizmos().OfType<Command>()
            .Where(cmd => !(cmd is Command_Toggle tg && tg.hotKey == KeyBindingDefOf.Command_ColonistDraft))
            .Where(cmd => cmd.defaultLabel != null && safe.Any(s => cmd.defaultLabel.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0))
            .ToList();
        if (cmds.Count == 0)
        {
            Note($"vehiclechaos: gizmo: {v.LabelShort} has no safe gizmo");
            return;
        }
        Command pick = cmds[chaosRng!.Next(cmds.Count)];
        bool sent = GizmoCommands.SendClick(map, v, g => g == pick);
        Note($"vehiclechaos: gizmo {v.LabelShort} '{pick.defaultLabel}' sent={sent}");
    }

    private static void ChaosCamera()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? v = ChaosVehicle(map);
        if (v != null)
        {
            CameraJumper.TryJump(v);
            Note($"vehiclechaos: camera to {v.LabelShort}");
        }
    }

    /// <summary>Расстановка группы машин (VehicleOrientationController.StartOrienting(List)) и подтверждение, как у игрока.</summary>
    private static string StartGroupOrientation(List<Pawn> vehicles, IntVec3 cell)
    {
        System.Type? ctrl = HarmonyLib.AccessTools.TypeByName("Vehicles.VehicleOrientationController");
        System.Type? vp = HarmonyLib.AccessTools.TypeByName("Vehicles.VehiclePawn");
        if (ctrl == null || vp == null)
        {
            return "no VF types";
        }
        System.Type listType = typeof(List<>).MakeGenericType(vp);
        System.Reflection.MethodInfo? start = HarmonyLib.AccessTools.Method(ctrl, "StartOrienting", new[] { listType, typeof(IntVec3), typeof(IntVec3) });
        if (start == null)
        {
            return "no StartOrienting(List)";
        }
        System.Collections.IList list = (System.Collections.IList)Activator.CreateInstance(listType)!;
        foreach (Pawn v in vehicles)
        {
            list.Add(v);
        }
        start.Invoke(null, new object[] { list, cell, cell });
        object? inst = HarmonyLib.AccessTools.Property(ctrl, "Instance")?.GetValue(null) ?? HarmonyLib.AccessTools.Field(ctrl, "instance")?.GetValue(null);
        System.Reflection.MethodInfo? confirm = HarmonyLib.AccessTools.Method(ctrl, "ConfirmOrientation");
        if (inst == null || confirm == null)
        {
            return "no orientation controller";
        }
        confirm.Invoke(inst, null);
        return "group orientation confirmed";
    }

    /// <summary>Выбрать пункт «ехать» (открывает расстановку VF) и сразу подтвердить её, как отпускание правой кнопки.</summary>
    private static string ConfirmVehicleOrientation(FloatMenuOption? go)
    {
        if (go == null)
        {
            return "no goto option";
        }
        go.Chosen(true, null);
        System.Type? ctrl = HarmonyLib.AccessTools.TypeByName("Vehicles.VehicleOrientationController");
        object? inst = ctrl == null ? null : HarmonyLib.AccessTools.Property(ctrl, "Instance")?.GetValue(null) ?? HarmonyLib.AccessTools.Field(ctrl, "instance")?.GetValue(null);
        System.Reflection.MethodInfo? confirm = ctrl == null ? null : HarmonyLib.AccessTools.Method(ctrl, "ConfirmOrientation");
        if (inst == null || confirm == null)
        {
            return "no orientation controller";
        }
        confirm.Invoke(inst, null);
        return "orientation confirmed";
    }

    // --- сценарий players: действия игроков ---

    private static int playersStart = -1;
    private static int playersQuestId = -1;

    /// <summary>У всех в тике: предложение задания (как от рассказчика), чтобы автор принял его во вкладке заданий.</summary>
    private static void PlayersMakeQuest()
    {
        Map map = Find.Maps[0];
        // Задание, которое ждёт согласия (без autoAccept): игровые корни по имени, до первого «NotYetAccepted».
        foreach (QuestScriptDef q in DefDatabase<QuestScriptDef>.AllDefsListForReading
            .Where(d => d.IsRootAny && !d.autoAccept && d.modContentPack != null && d.modContentPack.IsOfficialMod).OrderBy(d => d.defName).Take(12))
        {
            try
            {
                RimWorld.QuestGen.Slate slate = new RimWorld.QuestGen.Slate();
                slate.Set("points", StorytellerUtility.DefaultThreatPointsNow(map));
                if (!q.CanRun(slate, map))
                {
                    continue;
                }
                Quest quest = QuestUtility.GenerateQuestAndMakeAvailable(q, slate);
                Note($"players: quest {q.defName} offered: id {quest?.id}, state {quest?.State}");
                if (quest != null && quest.State == QuestState.NotYetAccepted)
                {
                    playersQuestId = quest.id;
                    return;
                }
            }
            catch (Exception ex)
            {
                Note($"players: quest {q.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Note("players: no quest waiting for acceptance");
    }

    /// <summary>Только у автора: «Принять» во вкладке заданий — тот же метод окна, что вызывает кнопка.</summary>
    private static void PlayersAcceptQuest()
    {
        Quest? quest = Find.QuestManager.QuestsListForReading.FirstOrDefault(q => q.id == playersQuestId);
        if (quest == null)
        {
            Note("players: accept quest: no quest");
            return;
        }
        MainTabWindow_Quests? tab = MainButtonDefOf.Quests.TabWindow as MainTabWindow_Quests;
        System.Reflection.MethodInfo? accept = HarmonyLib.AccessTools.Method(typeof(MainTabWindow_Quests), "AcceptQuestByInterface");
        System.Reflection.FieldInfo? selected = HarmonyLib.AccessTools.Field(typeof(MainTabWindow_Quests), "selected");
        if (tab == null || accept == null || selected == null)
        {
            Note("players: accept quest: quests tab not found");
            return;
        }
        selected.SetValue(tab, quest);
        int before = LockstepClient.CommandsSent;
        accept.Invoke(tab, new object?[] { null, quest.RequiresAccepter });
        Note($"players: accept quest {quest.id} ({quest.root?.defName}), requiresAccepter={quest.RequiresAccepter}, sent={LockstepClient.CommandsSent - before}, local state now {quest.State}");
    }

    /// <summary>Только у автора: у последнего счёта станка «повторять всегда» (как в окне счёта).</summary>
    private static void PlayersBillStore()
    {
                Map map = Find.CurrentMap ?? Find.Maps[0];
                Bill_Production? bill = map.listerBuildings.allBuildingsColonist.OfType<IBillGiver>().SelectMany(g => g.BillStack.Bills).OfType<Bill_Production>().FirstOrDefault()
                    ?? map.listerThings.AllThings.OfType<IBillGiver>().SelectMany(g => g.BillStack.Bills).OfType<Bill_Production>().FirstOrDefault();
                Zone_Stockpile? zone = map.zoneManager.AllZones.OfType<Zone_Stockpile>().OrderBy(z => z.ID).FirstOrDefault();
                if (bill == null || zone == null)
                {
                    Note($"players: bill store: bill={(bill != null)}, zone={(zone != null)}");
                    return;
                }
                int before = LockstepClient.CommandsSent;
                bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, zone.slotGroup);
                Note($"players: bill store -> zone {zone.ID}, sent={LockstepClient.CommandsSent - before}, local now {bill.GetStoreMode().defName}");
            }

    private static void PlayersBillForever()
    {
        Building_WorkTable? table = FirstWorkTable();
        if (table == null || table.billStack.Count == 0 || table.billStack[table.billStack.Count - 1] is not Bill_Production bill)
        {
            Note("players: bill forever: no bill");
            return;
        }
        int before = LockstepClient.CommandsSent;
        FieldWatch.RunWatched(bill, () => bill.repeatMode = BillRepeatModeDefOf.Forever);
        Note($"players: bill {bill.recipe.defName} repeat {bill.repeatMode.defName}, sent={LockstepClient.CommandsSent - before}");
    }

    // --- сценарий modwinclicks (T-054): нажатие внутри окна мода ---

    private static int modWinBasinId = -1;

    /// <summary>У всех клиентов в тике: гидропонная грядка около центра карты.</summary>
    private static void ModWinSpawn()
    {
        Map map = Find.Maps[0];
        ThingDef def = ThingDefOf.HydroponicsBasin;
        foreach (IntVec3 c in CellRect.CenteredOn(map.Center, 30).ClipInsideMap(map).Cells.OrderBy(c => c.z).ThenBy(c => c.x))
        {
            CellRect rect = GenAdj.OccupiedRect(c, Rot4.North, def.size).ExpandedBy(1);
            if (!rect.InBounds(map) || rect.Cells.Any(x => !x.Standable(map) || x.Fogged(map) || x.GetEdifice(map) != null || x.GetFirstPawn(map) != null))
            {
                continue;
            }
            Thing basin = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
            basin.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(basin, c, map, Rot4.North);
            modWinBasinId = basin.thingIDNumber;
            Note($"modwin: basin {modWinBasinId} at {c}, plant={(basin as IPlantToGrowSettable)?.GetPlantDefToGrow()?.defName}");
            break;
        }
        ModWinSpawnStorage(map);
    }

    private static int modWinItemId = -1;

    /// <summary>Хранилище Adaptive Storage (первое по defName) и стопка в нём — для кнопки «выбросить» во вкладке.</summary>
    private static void ModWinSpawnStorage(Map map)
    {
        System.Type? storageClass = HarmonyLib.AccessTools.TypeByName("AdaptiveStorage.ThingClass");
        ThingDef[] items = { ThingDefOf.Steel, ThingDefOf.WoodLog, ThingDefOf.Silver, ThingDefOf.MedicineIndustrial, ThingDefOf.MealSimple };
        // Первое по defName хранилище, чьи настройки по умолчанию принимают хоть один тестовый предмет.
        ThingDef? def = storageClass == null ? null : DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.thingClass != null && storageClass.IsAssignableFrom(d.thingClass) && d.BuildableByPlayer && d.size.x <= 2 && d.size.z <= 2
                && items.Any(i => (d.building?.defaultStorageSettings?.filter ?? d.building?.fixedStorageSettings?.filter)?.Allows(i) == true))
            .OrderBy(d => d.defName).FirstOrDefault();
        if (def == null)
        {
            Note("modwin: no Adaptive Storage building");
            return;
        }
        foreach (IntVec3 c in CellRect.CenteredOn(map.Center + new IntVec3(6, 0, 0), 30).ClipInsideMap(map).Cells.OrderBy(c => c.z).ThenBy(c => c.x))
        {
            CellRect rect = GenAdj.OccupiedRect(c, Rot4.North, def.size).ExpandedBy(1);
            if (!rect.InBounds(map) || rect.Cells.Any(x => !x.Standable(map) || x.Fogged(map) || x.GetEdifice(map) != null || x.GetFirstPawn(map) != null || x.GetFirstItem(map) != null))
            {
                continue;
            }
            Thing storage = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
            storage.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(storage, c, map, Rot4.North);
            StorageSettings? settings = (storage as IStoreSettingsParent)?.GetStoreSettings();
            ThingDef? itemDef = items.FirstOrDefault(i => settings == null || settings.filter.Allows(i));
            if (itemDef == null)
            {
                Note($"modwin: storage {def.defName} accepts none of the test items");
                return;
            }
            Thing item = ThingMaker.MakeThing(itemDef);
            item.stackCount = Math.Min(50, itemDef.stackLimit);
            GenSpawn.Spawn(item, c, map);
            modWinItemId = item.thingIDNumber;
            Note($"modwin: storage {def.defName} ({def.modContentPack?.Name}) {storage.thingIDNumber} at {c}, item {itemDef.defName} x{item.stackCount} id {modWinItemId}, stored by {StoreUtility.StoringThing(item)?.def.defName ?? "-"}");
            return;
        }
        Note("modwin: no place for storage");
    }

    /// <summary>Только у автора: «выбросить 5» во вкладке содержимого Adaptive Storage (ContentsITab.EjectThing).</summary>
    private static void ModWinEject()
    {
        Map map = Find.Maps[0];
        Thing? item = ValueCodec.FindThing(map, modWinItemId);
        System.Reflection.MethodInfo? eject = HarmonyLib.AccessTools.Method("AdaptiveStorage.ContentsITab:EjectThing");
        if (item == null || eject == null)
        {
            Note($"modwin: eject skipped (item {(item == null ? "gone" : "ok")}, method {(eject == null ? "missing" : "ok")})");
            return;
        }
        eject.Invoke(null, new object[] { item, 5, IntVec3.Zero });
        Note($"modwin: eject 5 of {item.def.defName}, local now x{item.stackCount}");
    }

    /// <summary>Сценарий asfslot: автор ставит лимит стопок хранилища 1 (как ползунок вкладки), все — пишут лимит.</summary>
    private static void AsfSlotLimit(bool set)
    {
        Map map = Find.Maps[0];
        Thing? item = ValueCodec.FindThing(map, modWinItemId);
        Thing? storage = item == null ? null : StoreUtility.StoringThing(item);
        System.Reflection.PropertyInfo? prop = storage?.GetType().GetProperty("CurrentSlotLimit");
        if (storage == null || prop == null)
        {
            Note($"asfslot: no storage (item {(item == null ? "gone" : "ok")})");
            return;
        }
        if (set)
        {
            int before = (int)prop.GetValue(storage)!;
            prop.SetValue(storage, 1);
            Note($"asfslot: set limit 1 on {storage.def.defName} {storage.thingIDNumber}, was {before}, local now {prop.GetValue(storage)}, sent={LockstepClient.CommandsSent}");
            return;
        }
        Note($"asfslot: limit of {storage.def.defName} {storage.thingIDNumber} = {prop.GetValue(storage)}");
    }

    /// <summary>Только у автора, в интерфейсе: «выбрать растение» в окне Nice Plants Menu (статический метод окна).</summary>
    private static int userBugsPawnId = -1;

    private static List<IntVec3> DeleteCells(Map map, int dz)
    {
        var list = new List<IntVec3>();
        for (int x = 0; x < 4; x++) for (int z = 0; z < 2; z++) list.Add(map.Center + new IntVec3(-30 + x, 0, -30 + dz + z));
        return list;
    }

    private static void DeleteTest(int phase)
    {
        Map map = Find.Maps[0];
        try
        {
            if (phase == 0)
            {
                bool made = map.areaManager.TryMakeNewAllowed(out Area_Allowed area); // окно «Области»: «Новая»
                Designator_Plan_Add? des = DefDatabase<DesignationCategoryDef>.AllDefsListForReading.SelectMany(c => c.AllResolvedDesignators).OfType<Designator_Plan_Add>().FirstOrDefault();
                IntVec3 c0 = map.Center + new IntVec3(-20, 0, -20);
                var cells = new List<IntVec3>();
                for (int x = 0; x < 3; x++) for (int z = 0; z < 3; z++) cells.Add(c0 + new IntVec3(x, 0, z));
                Find.Selector.ClearSelection();
                if (des != null) des.DesignateMultiCell(cells);
                // Кисти: расширить разрешённую область «Область 1», зона склада.
                Area_Allowed? first = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderBy(a => a.ID).FirstOrDefault();
                Designator_AreaAllowed.selectedArea = first;
                new Designator_AreaAllowedExpand().DesignateMultiCell(DeleteCells(map, 10));
                new Designator_ZoneAddStockpile_Resources().DesignateMultiCell(DeleteCells(map, 30));
                Note($"delete: area made={made}, plan designator={(des != null)}, plans {map.planManager.AllPlans.Count}, allowed area {first?.ID}");
                return;
            }
            if (phase == 1)
            {
                Area_Allowed? first = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderBy(a => a.ID).FirstOrDefault();
                Designator_AreaAllowed.selectedArea = first;
                new Designator_AreaAllowedClear().DesignateMultiCell(DeleteCells(map, 10).Take(4));
                new Designator_Plan_Remove().DesignateMultiCell(new[] { map.Center + new IntVec3(-20, 0, -20), map.Center + new IntVec3(-19, 0, -20) });
                new Designator_ZoneDelete().DesignateMultiCell(DeleteCells(map, 30));
                Area_Allowed? last = map.areaManager.AllAreas.OfType<Area_Allowed>().OrderByDescending(a => a.ID).FirstOrDefault();
                last?.Delete(); // кнопка «Удалить» окна «Области»
                Note($"delete: brushes sent, area {last?.ID} delete sent");
                return;
            }
            Plan? plan = map.planManager.AllPlans.FirstOrDefault(p => p.Cells.Contains(map.Center + new IntVec3(-18, 0, -18)));
            bool sent = false;
            if (plan != null)
            {
                Find.Selector.ClearSelection();
                Find.Selector.Select(plan);
                string label = "CommandDeletePlanLabel".Translate();
                sent = GizmoCommands.SendClick(map, plan, g => (g as Command)?.defaultLabel == label);
            }
            Note($"delete: plan {(plan != null ? ValueCodec.PlanId(plan).ToString() : "none")} delete sent={sent}");
        }
        catch (Exception ex) { Note("delete: FAILED " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static void GearNote(string when)
    {
        Map map = Find.Maps[0];
        string s = string.Join(" | ", map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Select(p =>
            p.thingIDNumber + ":" + (p.equipment?.Primary?.def.defName ?? "-") + "/inv[" + string.Join(",", p.inventory?.innerContainer.Where(t => t.def.IsWeapon).Select(t => t.def.defName) ?? Enumerable.Empty<string>()) + "]"));
        Note($"gear: {when} tick {Find.TickManager.TicksGame}: {s}");
    }

    // Расхождения 03.12 (стул, обогреватель): повторный перенос одной вещи — как игрок: нажатие «Переустановить»
    // (убирает прежние чертежи переноса) и постановка чертежа в другой клетке.
    private static void ReinstallTwice(int round)
    {
        Map map = Find.Maps[0];
        if (ValueCodec.FindThing(map, modWinBasinId) is not Building b) { Note("install: basin is gone"); return; }
        try
        {
            Find.Selector.ClearSelection();
            Find.Selector.Select(b);
            InstallBlueprintUtility.CancelBlueprintsFor(b); // как Designator_Install.ProcessInput
            Designator_Install des = new Designator_Install();
            IntVec3 c = b.Position + new IntVec3(round == 0 ? 6 : -6, 0, 3);
            AcceptanceReport ok = des.CanDesignateCell(c);
            if (ok.Accepted) des.DesignateSingleCell(c);
            int n = map.listerThings.AllThings.Count(t => t is Blueprint_Install bi && bi.ThingToInstall == b);
            Note($"install: round {round} at {c} accepted={ok.Accepted} {ok.Reason}, local install blueprints {n}");
        }
        catch (Exception ex) { Note("install: FAILED " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static void HistoryTab(int page)
    {
        try
        {
            if (page < 0)
            {
                Find.MainTabsRoot.EscapeCurrentTab(false);
                Note($"history: closed, session pause={LockstepClient.ForcePausedInSession()}");
                return;
            }
            if (Find.MainTabsRoot.OpenTab != DefDatabase<MainButtonDef>.GetNamed("History"))
            {
                Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("History"), false);
            }
            System.Reflection.FieldInfo? cur = HarmonyLib.AccessTools.Field(typeof(MainTabWindow_History), "curTab");
            if (cur != null) cur.SetValue(null, System.Enum.ToObject(cur.FieldType, page));
            Note($"history: page {page} ({cur?.GetValue(null)}), open {Find.MainTabsRoot.OpenTab?.defName}, session pause={LockstepClient.ForcePausedInSession()}");
        }
        catch (Exception ex) { Note("history: FAILED " + ex.GetType().Name + ": " + ex.Message); }
    }

    // Жалобы 03.12: порог пси-фокуса через поле Multiplayer (как панель VPE), «лечиться самому» кнопкой RimHUD,
    // карточка «i» без общей паузы.
    private static void ModWinUserBugs()
    {
        Pawn? p = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).FirstOrDefault();
        if (p == null) { Note("userbugs: no colonist"); return; }
        userBugsPawnId = p.thingIDNumber;
        try
        {
            if (HarmonyLib.AccessTools.Field("Multiplayer.Client.SyncFields:SyncPsychicEntropyTargetFocus")?.GetValue(null) is Multiplayer.API.ISyncField focus && p.psychicEntropy != null)
            {
                long before = LockstepClient.CommandsSent;
                Multiplayer.API.MP.WatchBegin();
                focus.Watch(p);
                p.psychicEntropy.SetPsyfocusTarget(0.35f);
                Multiplayer.API.MP.WatchEnd();
                Note($"userbugs: psyfocus sent={LockstepClient.CommandsSent - before}, local {p.psychicEntropy.TargetPsyfocus:F2}");
            }
            else Note("userbugs: no psyfocus sync field");
        }
        catch (Exception ex) { Note("userbugs: psyfocus FAILED: " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            System.Reflection.MethodInfo? selfTend = HarmonyLib.AccessTools.Method("RimHUD.Integration.Multiplayer.Mod_Multiplayer:SetSelfTend");
            if (selfTend != null)
            {
                long before = LockstepClient.CommandsSent;
                bool was = p.playerSettings.selfTend;
                selfTend.Invoke(null, new object[] { p, !was });
                Note($"userbugs: rimhud selftend {was} -> {!was} sent={LockstepClient.CommandsSent - before}, local {p.playerSettings.selfTend}, registered {RWMLWC.Client.Compat.RimHudSync.Registered}");
            }
            else Note("userbugs: RimHUD not loaded");
        }
        catch (Exception ex) { Note("userbugs: rimhud FAILED: " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            Dialog_InfoCard card = new Dialog_InfoCard(p);
            Find.WindowStack.Add(card);
            Note($"userbugs: info card open, forcePause={card.forcePause}, session pause={LockstepClient.ForcePausedInSession()}");
            card.Close(false);
        }
        catch (Exception ex) { Note("userbugs: info card FAILED: " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static void ModWinPlantBrowser()
    {
        Map map = Find.Maps[0];
        if (ValueCodec.FindThing(map, modWinBasinId) is not IPlantToGrowSettable basin)
        {
            Note("modwin: basin is gone");
            return;
        }
        System.Reflection.MethodInfo? set = HarmonyLib.AccessTools.Method("NicePlantsMenu.Dialog_PlantBrowser:SetPlantDefToGrow");
        if (set == null)
        {
            Note("modwin: Nice Plants Menu not loaded");
            return;
        }
        // Само окно (жалоба 03.12: пауза у всех, пока оно открыто): открыть, записать, держит ли оно паузу сессии, закрыть.
        try
        {
            Find.Selector.ClearSelection();
            Find.Selector.Select(basin);
            if (System.Activator.CreateInstance(HarmonyLib.AccessTools.TypeByName("NicePlantsMenu.Dialog_PlantBrowser")) is Window browser)
            {
                Find.WindowStack.Add(browser);
                Note($"modwin: plant browser window open, forcePause={browser.forcePause}, session pause={LockstepClient.ForcePausedInSession()}");
                browser.Close(false);
            }
        }
        catch (Exception ex)
        {
            Note("modwin: plant browser window FAILED: " + ex.GetType().Name + ": " + ex.Message);
        }
        ThingDef? current = basin.GetPlantDefToGrow();
        ThingDef? plant = DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.plant != null && d != current && d.plant.sowTags != null && d.plant.sowTags.Contains("Hydroponic"))
            .OrderBy(d => d.modContentPack == null || d.modContentPack.IsOfficialMod ? 1 : 0).ThenBy(d => d.defName).FirstOrDefault();
        if (plant == null)
        {
            Note("modwin: no hydroponic plant");
            return;
        }
        set.Invoke(null, new object[] { new List<IPlantToGrowSettable> { basin }, plant });
        Note($"modwin: plant browser {current?.defName} -> {plant.defName} ({plant.modContentPack?.Name}), local now {basin.GetPlantDefToGrow()?.defName}");
    }

    private static void ModMechSpawn()
    {
        Map map = Find.Maps[0];
        modMechThings.Clear();
        List<ThingDef> defs = DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.category == ThingCategory.Building && d.designationCategory != null && d.BuildableByPlayer
                && d.modContentPack != null && !d.modContentPack.IsOfficialMod && d.size.x <= 3 && d.size.z <= 3
                && !d.IsBlueprint && !d.IsFrame && d.thingClass != null)
            .OrderBy(d => d.modContentPack!.PackageId).ThenBy(d => d.defName).ToList();
        Dictionary<string, int> perMod = new Dictionary<string, int>();
        List<ThingDef> chosen = new List<ThingDef>();
        foreach (ThingDef def in defs)
        {
            string mod = def.modContentPack!.PackageId;
            perMod.TryGetValue(mod, out int n);
            if (n >= 3)
            {
                continue;
            }
            perMod[mod] = n + 1;
            chosen.Add(def);
        }
        CellRect area = CellRect.CenteredOn(map.Center, 40).ClipInsideMap(map);
        List<IntVec3> cells = area.Cells.OrderBy(c => c.z).ThenBy(c => c.x).ToList();
        int cursor = 0;
        int spawned = 0;
        foreach (ThingDef def in chosen)
        {
            for (; cursor < cells.Count; cursor++)
            {
                IntVec3 c = cells[cursor];
                CellRect rect = GenAdj.OccupiedRect(c, Rot4.North, def.size).ExpandedBy(1);
                if (!rect.InBounds(map) || rect.Cells.Any(x => !x.Standable(map) || x.Fogged(map) || x.GetEdifice(map) != null || x.GetFirstPawn(map) != null))
                {
                    continue;
                }
                try
                {
                    ThingDef? stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                    Thing thing = ThingMaker.MakeThing(def, stuff);
                    thing.SetFactionDirect(Faction.OfPlayer);
                    GenSpawn.Spawn(thing, c, map, Rot4.North, WipeMode.Vanish);
                    modMechThings.Add(thing.thingIDNumber);
                    spawned++;
                }
                catch (Exception ex)
                {
                    Note($"modmech: spawn {def.defName} ({ModOf(def)}) FAILED: {ex.GetType().Name}: {ex.Message}");
                }
                cursor += def.size.x + 2;
                break;
            }
        }
        Note($"modmech: spawned {spawned} of {chosen.Count} buildings from {perMod.Count} mods at tick {Find.TickManager.TicksGame}");
    }

    /// <summary>Автор: кнопки модов на поставленных постройках — по одной каждые 15 тиков.</summary>
    private static void ModMechQueuePresses(int from)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int at = Find.TickManager.TicksGame + 30;
        int queued = 0;
        foreach (int id in modMechThings)
        {
            Thing? thing = ValueCodec.FindThing(map, id);
            if (thing == null)
            {
                Note($"modmech: thing {id} is gone");
                continue;
            }
            List<Gizmo> gizmos;
            try
            {
                gizmos = thing.GetGizmos().ToList();
            }
            catch (Exception ex)
            {
                Note($"modmech: GetGizmos of {thing.def.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            foreach (Gizmo g in gizmos)
            {
                Delegate? act = g is Command_Toggle t ? t.toggleAction : g is Command_Action a ? a.action : null;
                if (act == null || g.Disabled || act.Method.DeclaringType?.Assembly == typeof(Thing).Assembly)
                {
                    continue; // только код модов, только простые кнопки
                }
                string label = (g as Command)?.defaultLabel ?? g.GetType().Name;
                Type type = g.GetType();
                string mod = ModOfAssembly(act.Method.DeclaringType!.Assembly);
                int thingId = id;
                string defName = thing.def.defName;
                sessionSteps.Enqueue((at, "modmech: press", () =>
                {
                    Thing? owner = ValueCodec.FindThing(map, thingId);
                    if (owner == null)
                    {
                        return;
                    }
                    SelectOnly(owner);
                    bool sent = GizmoCommands.SendClick(map, owner, x => x.GetType() == type && ((x as Command)?.defaultLabel ?? x.GetType().Name) == label);
                    Note($"modmech: press [{mod}] {defName} '{label}' tick={Find.TickManager.TicksGame} sent={sent}");
                }));
                at += 15;
                queued++;
                if (queued >= 250)
                {
                    break;
                }
            }
        }
        Note($"modmech: queued {queued} presses from tick {Find.TickManager.TicksGame}");
    }

    // --- сценарий modweapons (T-084, проход 2): оружие, одежда и бой модов ---

    private static readonly List<int> modWeaponPawns = new List<int>();
    private static List<ThingDef> modWeapons = new List<ThingDef>();
    private static List<ThingDef> modApparel = new List<ThingDef>();
    private static int modWeaponsStart = -1;

    private static List<ThingDef> PerMod(IEnumerable<ThingDef> defs, int perMod)
    {
        Dictionary<string, int> count = new Dictionary<string, int>();
        List<ThingDef> result = new List<ThingDef>();
        foreach (ThingDef d in defs.OrderBy(d => d.modContentPack!.PackageId).ThenBy(d => d.defName))
        {
            string mod = d.modContentPack!.PackageId;
            count.TryGetValue(mod, out int n);
            if (n < perMod)
            {
                count[mod] = n + 1;
                result.Add(d);
            }
        }
        return result;
    }

    /// <summary>У всех клиентов в тике: 10 тестовых колонистов в центре карты, списки оружия и одежды модов.</summary>
    private static void ModWeaponsStart()
    {
        Map map = Find.Maps[0];
        modWeaponsStart = Find.TickManager.TicksGame;
        modWeaponPawns.Clear();
        modWeapons = PerMod(DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.IsWeapon && d.category == ThingCategory.Item
            && d.equipmentType == EquipmentType.Primary && d.modContentPack != null && !d.modContentPack.IsOfficialMod
            && d.thingClass != null && !d.destroyOnDrop && d.graphicData != null), 3);
        modApparel = PerMod(DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.IsApparel && d.modContentPack != null
            && !d.modContentPack.IsOfficialMod && d.apparel != null && d.graphicData != null), 2);
        Note($"modweapons: start at tick {modWeaponsStart}: {modWeapons.Count} weapons ({modWeapons.Select(d => d.modContentPack!.PackageId).Distinct().Count()} mods), {modApparel.Count} apparel, pawns spawn at +300 (after the first common reload)");
    }

    /// <summary>Тестовые колонисты — 10 самых новых колонистов карты (одинаково у всех клиентов, в том числе после перезагрузки).</summary>
    private static List<Pawn> ModWeaponPawns(Map map) =>
        map.mapPawns.FreeColonistsSpawned.OrderByDescending(p => p.thingIDNumber).Take(10).OrderBy(p => p.thingIDNumber).ToList();

    /// <summary>Каждый тик у всех клиентов (в контексте симуляции): раз в 300 тиков — новое снаряжение, призыв, враги.</summary>
    public static void SimTick()
    {
        if (playersStart >= 0 && Find.TickManager.TicksGame == playersStart + 2100)
        {
            PlayersMakeQuest();
        }
        if (ritualStart >= 0 && Find.TickManager.TicksGame == ritualStart + 2500)
        {
            // Как итог ритуала взлёта (RitualOutcomeEffectWorker_GravshipLaunch.Apply): у всех в тике — выбор клетки.
            Thing? console = Find.Maps[0].listerThings.AllThings.Where(t => t.def.defName == "PilotConsole").OrderBy(t => t.thingIDNumber).FirstOrDefault();
            CompPilotConsole? comp = console?.TryGetComp<CompPilotConsole>();
            if (comp != null)
            {
                comp.engine.launchInfo ??= new LaunchInfo { quality = 1f };
                comp.StartChoosingDestination_NewTemp();
                Note($"ritual: outcome-like choose destination at tick {Find.TickManager.TicksGame}, picker active here {Find.TilePicker.Active}");
            }
        }
        if (modSitesStart >= 0)
        {
            try
            {
                ModSitesTick();
            }
            catch (Exception ex)
            {
                Note($"modsites: tick FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (visitorsStart >= 0)
        {
            try
            {
                VisitorsTick();
            }
            catch (Exception ex)
            {
                Note($"visitors: tick FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (modEventsStart >= 0)
        {
            try
            {
                ModEventsTick();
            }
            catch (Exception ex)
            {
                Note($"modevents: tick FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (modWeaponsStart < 0 || Find.Maps.Count == 0)
        {
            return;
        }
        int elapsed = Find.TickManager.TicksGame - modWeaponsStart;
        if (elapsed == 300)
        {
            Map m0 = Find.Maps[0];
            // modraces: по колонисту каждой людской расы из модов (Humanoid Alien Races и др.), до 10.
            List<PawnKindDef> kinds = new List<PawnKindDef>();
            if (modRacesMode)
            {
                foreach (ThingDef race in DefDatabase<ThingDef>.AllDefsListForReading
                    .Where(d => d.race != null && d.race.Humanlike && d.modContentPack != null && !d.modContentPack.IsOfficialMod).OrderBy(d => d.defName))
                {
                    PawnKindDef? kind = DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.race == race).OrderBy(k => k.defName).FirstOrDefault();
                    if (kind != null && kinds.Count < 10)
                    {
                        kinds.Add(kind);
                    }
                }
                Note($"modraces: {kinds.Count} races: {string.Join(",", kinds.Select(k => k.race.defName))}");
            }
            for (int i = 0; i < 10; i++)
            {
                PawnKindDef pk = modRacesMode && kinds.Count > 0 ? kinds[i % kinds.Count] : PawnKindDefOf.Colonist;
                Pawn pawn;
                try
                {
                    pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(pk, Faction.OfPlayer, forceGenerateNewPawn: true, mustBeCapableOfViolence: true));
                }
                catch (Exception ex)
                {
                    Note($"modraces: {pk.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
                    pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true, mustBeCapableOfViolence: true));
                }
                GenSpawn.Spawn(pawn, CellFinder.StandableCellNear(m0.Center + new IntVec3(i * 2 - 10, 0, -8), m0, 6), m0);
            }
            Note($"modweapons: 10 test pawns spawned at tick {Find.TickManager.TicksGame}");
            return;
        }
        int interval = modPsyMode ? 150 : 300;
        int rounds = modPsyMode ? 30 : 18;
        if (elapsed < 600 || (elapsed - 600) % interval != 0)
        {
            return;
        }
        int round = (elapsed - 600) / interval;
        if (round >= rounds)
        {
            return;
        }
        if (modAbilitiesMode)
        {
            ModAbilitiesRound(Find.Maps[0], round);
            return;
        }
        Map map = Find.Maps[0];
        List<string> given = new List<string>();
        List<Pawn> testPawns = ModWeaponPawns(map);
        for (int i = 0; i < testPawns.Count; i++)
        {
            Pawn pawn = testPawns[i];
            int k = round * 10 + i;
            try
            {
                if (modWeapons.Count > 0)
                {
                    ThingDef def = modWeapons[k % modWeapons.Count];
                    pawn.equipment.DestroyAllEquipment();
                    ThingWithComps weapon = (ThingWithComps)ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                    pawn.equipment.AddEquipment(weapon);
                    given.Add(def.defName);
                }
                if (modApparel.Count > 0)
                {
                    ThingDef ad = modApparel[k % modApparel.Count];
                    if (ad.apparel.PawnCanWear(pawn))
                    {
                        Apparel ap = (Apparel)ThingMaker.MakeThing(ad, ad.MadeFromStuff ? GenStuff.DefaultStuffFor(ad) : null);
                        pawn.apparel.Wear(ap, dropReplacedApparel: false);
                    }
                }
                if (pawn.drafter != null && !pawn.Drafted)
                {
                    pawn.drafter.Drafted = true;
                }
                if (pawn.health.summaryHealth.SummaryHealthPercent < 0.5f)
                {
                    HealthUtility.HealNonPermanentInjuriesAndRestoreLegs(pawn);
                }
            }
            catch (Exception ex)
            {
                Note($"modweapons: round {round} pawn {i} FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        // Враги рядом: 4 бойца первой враждебной людской фракции.
        Faction? enemy = Find.FactionManager.AllFactionsListForReading
            .Where(f => !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && !f.defeated && f.def.basicMemberKind != null)
            .OrderBy(f => f.loadID).FirstOrDefault();
        if (enemy != null)
        {
            for (int j = 0; j < 4; j++)
            {
                try
                {
                    Pawn foe = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemy.def.basicMemberKind, enemy, forceGenerateNewPawn: true));
                    GenSpawn.Spawn(foe, CellFinder.StandableCellNear(map.Center + new IntVec3(j * 3 - 5, 0, 14), map, 6), map);
                }
                catch (Exception ex)
                {
                    Note($"modweapons: enemy FAILED: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        Note($"modweapons: round {round} at tick {Find.TickManager.TicksGame}: {string.Join(",", given)}");
    }

    /// <summary>Автор: кнопки модов на тестовых колонистах (снаряжение, одежда, способности).</summary>
    private static void ModWeaponsPressGizmos(int round)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int pressed = 0;
        foreach (Pawn pawn in ModWeaponPawns(map))
        {
            List<Gizmo> gizmos;
            try
            {
                SelectOnly(pawn);
                gizmos = pawn.GetGizmos().ToList();
            }
            catch (Exception ex)
            {
                Note($"modweapons: GetGizmos FAILED: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            foreach (Gizmo g in gizmos)
            {
                Delegate? act = g is Command_Toggle t ? t.toggleAction : g is Command_Action a ? a.action : null;
                if (act == null || g.Disabled || act.Method.DeclaringType?.Assembly == typeof(Thing).Assembly
                    || act.Method.DeclaringType?.Assembly == typeof(TestAutomation).Assembly)
                {
                    continue;
                }
                string label = (g as Command)?.defaultLabel ?? g.GetType().Name;
                Type type = g.GetType();
                string mod = ModOfAssembly(act.Method.DeclaringType!.Assembly);
                bool sent = GizmoCommands.SendClick(map, pawn, x => x.GetType() == type && ((x as Command)?.defaultLabel ?? x.GetType().Name) == label);
                Note($"modmech: press [{mod}] {pawn.equipment?.Primary?.def.defName ?? "pawn"} '{label}' tick={Find.TickManager.TicksGame} sent={sent}");
                pressed++;
            }
        }
        Note($"modweapons: round {round}: pressed {pressed} gizmos");
    }

    // --- сценарий modabilities (T-084, проход 3): способности модов (игры и VEF), пси-силы ---

    private static bool modAbilitiesMode;
    private static bool modRacesMode;
    private static bool modPsyMode;
    private static List<Def>? modAbilities;

    private static List<Def> ModAbilityDefs()
    {
        if (modAbilities != null)
        {
            return modAbilities;
        }
        List<Def> list = new List<Def>();
        if (!modPsyMode)
        {
    list.AddRange(DefDatabase<AbilityDef>.AllDefsListForReading.Where(d => d.modContentPack != null && !d.modContentPack.IsOfficialMod));
        }
        System.Type? vefDef = HarmonyLib.AccessTools.TypeByName("VEF.Abilities.AbilityDef");
        if (vefDef != null)
        {
            System.Type db = typeof(DefDatabase<>).MakeGenericType(vefDef);
            if (HarmonyLib.AccessTools.Property(db, "AllDefsListForReading")?.GetValue(null) is System.Collections.IEnumerable all)
            {
                foreach (Def d in all)
                {
                    if (d.modContentPack != null && !d.modContentPack.IsOfficialMod)
                    {
                        list.Add(d);
                    }
                }
            }
        }
        // До 4 на мод, порядок по моду и имени — одинаково у всех.
        Dictionary<string, int> count = new Dictionary<string, int>();
        modAbilities = new List<Def>();
        foreach (Def d in list.OrderBy(d => d.modContentPack!.PackageId).ThenBy(d => d.defName))
        {
            count.TryGetValue(d.modContentPack!.PackageId, out int n);
            if (modPsyMode || n < 4)
            {
                count[d.modContentPack.PackageId] = n + 1;
                modAbilities.Add(d);
            }
        }
        Note($"modabilities: {modAbilities.Count} abilities from {count.Count} mods ({list.Count} in total)");
        return modAbilities;
    }

    /// <summary>В тике у всех клиентов: каждому тестовому колонисту следующая способность модов — выдать и применить.</summary>
    private static void ModAbilitiesRound(Map map, int round)
    {
        List<Def> defs = ModAbilityDefs();
        List<Pawn> testPawns = ModWeaponPawns(map);
        Faction? enemyFaction = Find.FactionManager.AllFactionsListForReading
            .Where(f => !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && !f.defeated && f.def.basicMemberKind != null)
            .OrderBy(f => f.loadID).FirstOrDefault();
        if (enemyFaction != null && (!modPsyMode || round % 3 == 0))
        {
            for (int j = 0; j < 4; j++)
            {
                try
                {
                    Pawn foe = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemyFaction.def.basicMemberKind, enemyFaction, forceGenerateNewPawn: true));
                    GenSpawn.Spawn(foe, CellFinder.StandableCellNear(map.Center + new IntVec3(j * 3 - 5, 0, 10), map, 6), map);
                }
                catch (Exception ex)
                {
                    Note($"modabilities: enemy FAILED: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        List<string> done = new List<string>();
        System.Type? vefComp = HarmonyLib.AccessTools.TypeByName("VEF.Abilities.CompAbilities");
        for (int i = 0; i < testPawns.Count && defs.Count > 0; i++)
        {
            Pawn pawn = testPawns[i];
            Def def = defs[(round * 10 + i) % defs.Count];
            try
            {
                if (round == 0 && modPsyMode && pawn.equipment.Primary == null && DefDatabase<ThingDef>.GetNamedSilentFail("Gun_AssaultRifle") is ThingDef rifle)
                {
                    pawn.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(rifle));
                    pawn.drafter.Drafted = true;
                }
                if (round == 0 && pawn.GetPsylinkLevel() < 6)
                {
                    pawn.ChangePsylinkLevel(6 - pawn.GetPsylinkLevel(), false);
                }
                pawn.psychicEntropy?.OffsetPsyfocusDirectly(1f);
                if (pawn.health.summaryHealth.SummaryHealthPercent < 0.5f)
                {
                    HealthUtility.HealNonPermanentInjuriesAndRestoreLegs(pawn);
                }
                Pawn? foe = map.mapPawns.AllPawnsSpawned.Where(p => p.HostileTo(pawn) && !p.Downed && !p.Dead)
                    .OrderBy(p => p.Position.DistanceToSquared(pawn.Position)).ThenBy(p => p.thingIDNumber).FirstOrDefault();
                List<LocalTargetInfo> targets = new List<LocalTargetInfo>();
                if (foe != null)
                {
                    targets.Add(foe);
                    targets.Add(foe.Position);
                }
                targets.Add(pawn);
                targets.Add(pawn.Position + IntVec3.North * 2);
                string result = "no target";
                if (def is AbilityDef ad)
                {
                    pawn.abilities.GainAbility(ad);
                    Ability ability = pawn.abilities.GetAbility(ad);
                    ability.ResetCooldown();
                    foreach (LocalTargetInfo t in targets)
                    {
                        if (ability.CanApplyOn(t) && ability.verb.ValidateTarget(t, false))
                        {
                            ability.QueueCastingJob(t, t);
                            result = "cast on " + (t.HasThing ? "pawn" : "cell");
                            break;
                        }
                    }
                }
                else if (vefComp != null && pawn.AllComps.FirstOrDefault(c => vefComp.IsInstanceOfType(c)) is ThingComp comp)
                {
                    HarmonyLib.AccessTools.Method(vefComp, "GiveAbility").Invoke(comp, new object[] { def });
                    System.Collections.IList learned = (System.Collections.IList)HarmonyLib.AccessTools.Property(vefComp, "LearnedAbilities").GetValue(comp)!;
                    object? ability = null;
                    foreach (object a in learned)
                    {
                        if (HarmonyLib.AccessTools.Field(a.GetType(), "def")?.GetValue(a) == def)
                        {
                            ability = a;
                        }
                    }
                    if (ability != null)
                    {
                        System.Reflection.MethodInfo canHit = HarmonyLib.AccessTools.Method(ability.GetType(), "CanHitTarget", new[] { typeof(LocalTargetInfo) });
                        System.Reflection.MethodInfo cast = HarmonyLib.AccessTools.Method(ability.GetType(), "CreateCastJob", new[] { typeof(LocalTargetInfo) });
                        foreach (LocalTargetInfo t in targets)
                        {
                            if ((bool)canHit.Invoke(ability, new object[] { t })!)
                            {
                                cast.Invoke(ability, new object[] { t });
                                result = "vef cast on " + (t.HasThing ? "pawn" : "cell");
                                break;
                            }
                        }
                    }
                    else
                    {
                        result = "vef not learned";
                    }
                }
                else
                {
                    result = "no CompAbilities";
                }
                done.Add($"{def.defName}:{result}");
            }
            catch (Exception ex)
            {
                Exception e = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                done.Add($"{def.defName}:FAILED {e.GetType().Name}");
                Note($"modabilities: {def.defName} ({def.modContentPack?.Name}) FAILED: {e.GetType().Name}: {e.Message}");
            }
        }
        Note($"modabilities: round {round} at tick {Find.TickManager.TicksGame}: {string.Join(", ", done)}");
    }

    // --- сценарий modwindows (T-084): вкладки и окна модов открываются у одного игрока ---

    private static void ModWindowsQueue()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int at = Find.TickManager.TicksGame + 30;
        int queued = 0;
        List<(object owner, Type tab, string label)> tabs = new List<(object, Type, string)>();
        // Постройки модов на карте (запросом: номера, запомненные до общей перезагрузки, у автора могут быть чужими).
        foreach (Building thing in map.listerBuildings.allBuildingsColonist
            .Where(b => b.def.modContentPack != null && !b.def.modContentPack.IsOfficialMod).OrderBy(b => b.thingIDNumber))
        {
            if (thing.def.inspectorTabsResolved == null)
            {
                continue;
            }
            foreach (InspectTabBase tab in thing.def.inspectorTabsResolved)
            {
                tabs.Add((thing, tab.GetType(), thing.def.defName));
            }
        }
        Pawn? colonist = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (colonist?.def.inspectorTabsResolved != null)
        {
            foreach (InspectTabBase tab in colonist.def.inspectorTabsResolved)
            {
                if (tab.GetType().Assembly != typeof(Thing).Assembly)
                {
                    tabs.Add((colonist, tab.GetType(), "colonist"));
                }
            }
        }
        foreach ((object owner, Type tab, string label) in tabs.Where(x => ModWinFilter == null || (x.tab.FullName + " " + x.label).Contains(ModWinFilter)).Take(220))
        {
            object o = owner;
            Type t = tab;
            string l = label;
            sessionSteps.Enqueue((at, "modwindows: tab", () =>
            {
                try
                {
                    SelectOnly(o);
                    Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Inspect, false);
                    if (MainButtonDefOf.Inspect.TabWindow is IInspectPane pane)
                    {
                        pane.OpenTabType = t;
                    }
                    Note($"modwindows: tab {t.Name} of {l} ({ModOfAssembly(t.Assembly)}) tick={Find.TickManager.TicksGame}");
                }
                catch (Exception ex)
                {
                    Note($"modwindows: tab {t.Name} of {l} FAILED: {ex.GetType().Name}: {ex.Message}");
                }
            }));
            at += 15;
            queued++;
        }
        foreach (MainButtonDef button in DefDatabase<MainButtonDef>.AllDefsListForReading
            .Where(b => b.modContentPack != null && !b.modContentPack.IsOfficialMod && b.tabWindowClass != null)
            .Where(b => ModWinFilter == null || (b.defName + " " + b.tabWindowClass.FullName).Contains(ModWinFilter.Replace("ctor:", ""))).OrderBy(b => b.defName))
        {
            MainButtonDef b = button;
            sessionSteps.Enqueue((at, "modwindows: main", () =>
            {
                try
                {
                    Find.Selector.ClearSelection();
                    if (ModWinFilter != null && ModWinFilter.StartsWith("ctor:"))
                    {
                        object? w = b.TabWindow; // только создать окно (конструктор), не показывать
                        Note($"modwindows: created {w?.GetType().Name} only");
                    }
                    else
                    Find.MainTabsRoot.SetCurrentTab(b, false);
                    Note($"modwindows: main tab {b.defName} ({b.modContentPack?.Name}) tick={Find.TickManager.TicksGame}");
                }
                catch (Exception ex)
                {
                    Note($"modwindows: main tab {b.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
                }
            }));
            at += 30;
            queued++;
        }
        sessionSteps.Enqueue((at, "modwindows: close", () =>
        {
            Find.MainTabsRoot.EscapeCurrentTab(false);
            Find.Selector.ClearSelection();
            Note($"modwindows: closed at tick {Find.TickManager.TicksGame}");
        }));
        Note($"modwindows: queued {queued} windows ({tabs.Count} tabs) from tick {Find.TickManager.TicksGame}");
    }

    // --- сценарий modevents (T-084): события и задания модов в тике у всех клиентов ---

    private static int modEventsStart = -1;

    // --- сценарий visitors: десинки 09.12 — группы гостей/торговцев/путников, разный подбор одежды у копий ---
    private static int visitorsStart = -1;
    private static readonly string[] VisitorIncidents = { "VisitorGroup", "TraderCaravanArrival", "TravelerGroup" };

    /// <summary>У всех в тике: каждые 400 тиков одно событие прихода группы на карту 0 (как рассказчик), 12 раз.</summary>
    private static void VisitorsTick()
    {
        int elapsed = Find.TickManager.TicksGame - visitorsStart;
        if (elapsed < 300 || (elapsed - 300) % 400 != 0 || Find.Maps.Count == 0)
        {
            return;
        }
        int round = (elapsed - 300) / 400;
        if (round >= 12)
        {
            return;
        }
        IncidentDef? def = DefDatabase<IncidentDef>.GetNamedSilentFail(VisitorIncidents[round % VisitorIncidents.Length]);
        Map map = Find.Maps[0];
        if (def == null)
        {
            Note($"visitors: round {round}: no incident");
            return;
        }
        IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, map);
        parms.forced = true;
        int pawnsBefore = map.mapPawns.AllPawnsSpawnedCount;
        string trace = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", $"visit-trace-r{round}.txt");
        bool traced = RWMLWC.Client.World.CaravanSelfTest.ArmKey("visittrace=1"); // стеки всех вызовов Rand в тике события
        if (traced)
        {
            RandTracer.MaxFrames = 16;
            RandTracer.StartNow(trace);
        }
        bool ok;
        try
        {
            ok = def.Worker.TryExecute(parms);
        }
        finally
        {
            if (traced) RandTracer.Stop();
        }
        Note($"visitors: round {round} {def.defName} at tick {Find.TickManager.TicksGame}: executed={ok}, pawns {pawnsBefore} -> {map.mapPawns.AllPawnsSpawnedCount}, next thing id {Find.UniqueIDsManager.GetType().GetField("nextThingID", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(Find.UniqueIDsManager)}");
    }
    private static HashSet<string>? modEventsOnly;
    private static List<IncidentDef>? modIncidents;
    private static List<QuestScriptDef>? modQuests;

    /// <summary>Рабочий класс события создаётся при первом обращении; у части модов конструктор падает.</summary>
    private static bool HasWorker(IncidentDef d)
    {
        try
        {
            return d.Worker != null;
        }
        catch (Exception ex)
        {
            Exception e = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            Note($"modevents: incident {d.defName} ({d.modContentPack?.Name}) worker FAILED: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    private static void ModEventsTick()
    {
        int elapsed = Find.TickManager.TicksGame - modEventsStart;
        if (elapsed < 600 || (elapsed - 600) % 100 != 0 || Find.Maps.Count == 0)
        {
            return;
        }
        int round = (elapsed - 600) / 100;
        modIncidents ??= DefDatabase<IncidentDef>.AllDefsListForReading
            .Where(d => d.modContentPack != null && !d.modContentPack.IsOfficialMod && (modEventsOnly == null || modEventsOnly.Contains(d.defName)) && HasWorker(d))
            .OrderBy(d => d.modContentPack!.PackageId).ThenBy(d => d.defName).ToList();
        modQuests ??= DefDatabase<QuestScriptDef>.AllDefsListForReading
            .Where(d => modEventsOnly == null && d.modContentPack != null && !d.modContentPack.IsOfficialMod && d.root != null && !d.isRootSpecial)
            .OrderBy(d => d.modContentPack!.PackageId).ThenBy(d => d.defName).ToList();
        if (round == 0)
        {
            Note($"modevents: {modIncidents.Count} incidents, {modQuests.Count} quests from mods");
            // Условия модов напрямую (событие могло отказаться: CanFireNow) — у всех в тике.
            foreach (string name in modEventsOnly ?? new HashSet<string>())
            {
                GameConditionDef? gc = DefDatabase<GameConditionDef>.GetNamedSilentFail(name);
                if (gc == null)
                {
                    continue;
                }
                try
                {
                    Find.World.gameConditionManager.RegisterCondition(GameConditionMaker.MakeCondition(gc, 60000));
                    Note($"modevents: condition {gc.defName} ({gc.modContentPack?.Name}) started");
                }
                catch (Exception ex)
                {
                    Note($"modevents: condition {gc.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        Map map = Find.Maps[0];
        List<string> done = new List<string>();
        for (int k = 0; k < 3; k++)
        {
            int idx = round * 3 + k;
            if (idx >= modIncidents.Count)
            {
                break;
            }
            IncidentDef def = modIncidents[idx];
            try
            {
                IIncidentTarget target = def.TargetAllowed(map) ? map : (IIncidentTarget)Find.World;
                IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, target);
                parms.forced = true;
                bool can = def.Worker.CanFireNow(parms);
                bool ok = can && def.Worker.TryExecute(parms);
                done.Add($"{def.defName}:{(ok ? "fired" : can ? "refused" : "cannot")}");
            }
            catch (Exception ex)
            {
                done.Add($"{def.defName}:FAILED");
                Note($"modevents: incident {def.defName} ({def.modContentPack?.Name}) FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (round < modQuests.Count)
        {
            QuestScriptDef q = modQuests[round];
            try
            {
                Quest quest = QuestUtility.GenerateQuestAndMakeAvailable(q, StorytellerUtility.DefaultThreatPointsNow(map));
                done.Add($"quest {q.defName}:{(quest != null ? "made" : "null")}");
            }
            catch (Exception ex)
            {
                done.Add($"quest {q.defName}:FAILED");
                Note($"modevents: quest {q.defName} ({q.modContentPack?.Name}) FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (done.Count > 0)
        {
            Note($"modevents: round {round} at tick {Find.TickManager.TicksGame}: {string.Join(", ", done)}");
        }
    }

    // --- сценарий modsites (T-084): карты мест и поселений модов генерируются у всех клиентов в тике ---

    private static int modSitesStart = -1;
    private static bool modSitesSettlementsOnly;
    private static readonly HashSet<int> modSitesFactions = new HashSet<int>();
    private static bool modSitesDoneNoted;
    private static int modSitesMax = 6;

    /// <summary>Следующая по defName фракция мода, которой ещё нет в мире: фракция и поселение около колонии.</summary>
    private static Settlement? ModSitesMakeSettlement()
    {
        FactionDef? def = DefDatabase<FactionDef>.AllDefsListForReading
            .Where(f => f.modContentPack != null && !f.modContentPack.IsOfficialMod && !f.isPlayer && !f.hidden
                && f.humanlikeFaction && f.settlementGenerationWeight > 0f && f.pawnGroupMakers != null
                && Find.FactionManager.FirstFactionOfDef(f) == null && !modSitesTried.Contains(f.defName)
                && string.CompareOrdinal(f.defName, modSitesFrom) >= 0)
            .OrderBy(f => f.defName).FirstOrDefault();
        if (def == null)
        {
            return null;
        }
        modSitesTried.Add(def.defName);
        try
        {
            Faction faction = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(def));
            Find.FactionManager.Add(faction);
            Map home = Find.Maps.First(m => m.IsPlayerHome);
            PlanetTile tile = TileFinder.RandomSettlementTileFor(faction, false, t => Find.WorldGrid.ApproxDistanceInTiles(t, home.Tile) < 12f);
            if (!tile.Valid)
            {
                Note($"modsites: no tile for {def.defName}");
                return null;
            }
            Settlement s = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
            s.SetFaction(faction);
            s.Tile = tile;
            s.Name = SettlementNameGenerator.GenerateSettlementName(s);
            Find.WorldObjects.Add(s);
            Note($"modsites: made faction {def.defName} ({def.modContentPack.Name}) and settlement #{s.ID} at tile {tile}");
            return s;
        }
        catch (Exception ex)
        {
            Note($"modsites: make {def.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static readonly HashSet<string> modSitesTried = new HashSet<string>();
    private static bool modSitesFight;
    // По номерам, а не ссылкам: после общей перезагрузки объекты карты и фракции новые (t101b — «map is gone»).
    private static int modSitesFightMapId = -1;
    private static int modSitesFightFactionId = -1;
    private static int modSitesFightStart = -1;

    /// <summary>
    /// modsitesfight=1: у всех в тике — фракция поселения враждебна, у края карты высаживается отряд из 6 колонистов с
    /// автоматами, призванных; защитники базы сами начинают бой. Раз в 300 тиков — кто жив с каждой стороны.
    /// </summary>
    private static void ModSitesStartFight(Map map, Faction enemy)
    {
        try
        {
            enemy.SetRelationDirect(Faction.OfPlayer, FactionRelationKind.Hostile, false);
            ThingDef? gun = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_AssaultRifle");
            // Высадка в 10–18 клетках от защитников (у края карты бой не начинался — t101a; в 15–25 часто тоже — t101d/j/l).
            List<Pawn> defenders = map.mapPawns.SpawnedPawnsInFaction(enemy).Where(p => !p.Dead && !p.Downed).OrderBy(p => p.thingIDNumber).ToList();
            IntVec3 center = defenders.Count > 0 ? defenders[0].Position : map.Center;
            if (!CellFinder.TryFindRandomCellNear(center, map, 18, c => c.Standable(map) && !c.Fogged(map) && !c.Roofed(map) && c.DistanceTo(center) >= 10f
                    && map.reachability.CanReach(c, center, Verse.AI.PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)), out IntVec3 edge)
                && !CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(map), map, 0f, out edge))
            {
                Note("modsites: fight — no landing cell");
                return;
            }
            int made = 0;
            for (int i = 0; i < 6; i++)
            {
                Pawn p = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                IntVec3 cell = CellFinder.RandomClosewalkCellNear(edge, map, 4);
                GenSpawn.Spawn(p, cell, map);
                if (gun != null && p.equipment != null)
                {
                    p.equipment.DestroyAllEquipment();
                    p.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(gun));
                }
                if (p.drafter != null)
                {
                    p.drafter.Drafted = true;
                }
                // Приказ атаковать ближайшего защитника (в тике у всех одинаково).
                Pawn? target = defenders.OrderBy(d => d.Position.DistanceToSquared(cell)).ThenBy(d => d.thingIDNumber).FirstOrDefault();
                if (target != null)
                {
                    Verse.AI.Job job = Verse.JobMaker.MakeJob(RimWorld.JobDefOf.AttackStatic, target);
                    job.playerForced = true;
                    p.jobs.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder);
                }
                made++;
            }
            modSitesFightMapId = map.uniqueID;
            modSitesFightFactionId = enemy.loadID;
            modSitesFightStart = Find.TickManager.TicksGame;
            Note($"modsites: fight — {made} colonists at {edge} on map {map.uniqueID}, enemy {enemy.def.defName} hostile={enemy.HostileTo(Faction.OfPlayer)}, enemies {map.mapPawns.SpawnedPawnsInFaction(enemy).Count}");
        }
        catch (Exception ex)
        {
            Note($"modsites: fight FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void ModSitesFightReport()
    {
        if (modSitesFightMapId < 0 || modSitesFightStart < 0 || (Find.TickManager.TicksGame - modSitesFightStart) % 300 != 0 || Find.TickManager.TicksGame == modSitesFightStart)
        {
            return;
        }
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == modSitesFightMapId);
        if (map == null)
        {
            Note("modsites: fight — map is gone");
            modSitesFightMapId = -1;
            return;
        }
        Faction? modSitesFightFaction = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f.loadID == modSitesFightFactionId);
        int ours = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count(p => !p.Dead && !p.Downed);
        int oursDown = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count(p => p.Downed);
        int theirs = modSitesFightFaction == null ? 0 : map.mapPawns.SpawnedPawnsInFaction(modSitesFightFaction).Count(p => !p.Dead && !p.Downed);
        int theirsDown = modSitesFightFaction == null ? 0 : map.mapPawns.SpawnedPawnsInFaction(modSitesFightFaction).Count(p => p.Downed);
        Note($"modsites: fight +{Find.TickManager.TicksGame - modSitesFightStart}: ours up {ours} down {oursDown}, enemy up {theirs} down {theirsDown}, corpses {map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).Count}");
    }
    private static string modSitesFrom = "";

    private static void ModSitesTick()
    {
        ModSitesFightReport();
        int elapsed = Find.TickManager.TicksGame - modSitesStart;
        if (elapsed < 300 || (elapsed - 300) % 600 != 0)
        {
            return;
        }
        int step = (elapsed - 300) / 600;
        // Места и поселения модов без карты: сначала места (Site), потом поселения фракций модов; порядок по номеру.
        List<MapParent> candidates = Find.WorldObjects.AllWorldObjects.OfType<MapParent>()
            .Where(o => !o.HasMap && o.def.modContentPack != null && !o.def.modContentPack.IsOfficialMod
                || !o.HasMap && o is RimWorld.Planet.Settlement st && st.Faction != null && !st.Faction.IsPlayer
                    && st.Faction.def.modContentPack != null && !st.Faction.def.modContentPack.IsOfficialMod)
            .OrderBy(o => o is RimWorld.Planet.Settlement ? 1 : 0).ThenBy(o => o.ID).ToList();
        if (modSitesSettlementsOnly)
        {
            // По одному поселению на фракцию мода (с наименьшим номером), фракции — по loadID.
            // Фракции, у которых карта уже сделана, пропускаются; номер шага — всегда первый из оставшихся.
            candidates = candidates.OfType<RimWorld.Planet.Settlement>().Where(s => !modSitesFactions.Contains(s.Faction.loadID))
                .GroupBy(s => s.Faction.loadID).OrderBy(g => g.Key)
                .Select(g => (MapParent)g.OrderBy(s => s.ID).First()).ToList();
            step = modSitesFactions.Count;
            if (step < modSitesMax && candidates.Count == 0)
            {
                // В мире сейва фракций модов нет (мир создан без модов): создать фракцию мода и её поселение в тике.
                Settlement? made = ModSitesMakeSettlement();
                if (made != null)
                {
                    candidates.Add(made);
                }
            }
            if (step < modSitesMax && candidates.Count > 0)
            {
                modSitesFactions.Add(candidates[0].Faction.loadID);
                candidates = candidates.Take(1).ToList();
            }
        }
        if (step >= modSitesMax || candidates.Count == 0)
        {
            if (!modSitesDoneNoted)
            {
                modSitesDoneNoted = true;
                Note($"modsites: done, maps now {Find.Maps.Count}");
            }
            return;
        }
        MapParent parent = modSitesSettlementsOnly ? candidates[0] : candidates[Math.Min(step, candidates.Count - 1)];
        string what = $"{parent.def.defName} #{parent.ID} ({(parent.Faction?.def.modContentPack?.Name ?? parent.def.modContentPack?.Name ?? "?")}) tile {parent.Tile}";
        try
        {
            Map map = GetOrGenerateMapUtility.GetOrGenerateMap(parent.Tile, null);
            Note($"modsites: step {step} generated map {map.uniqueID} for {what}: things {map.listerThings.AllThings.Count}, pawns {map.mapPawns.AllPawnsCount} at tick {Find.TickManager.TicksGame}");
            if (modSitesFight && parent.Faction != null)
            {
                ModSitesStartFight(map, parent.Faction);
            }
        }
        catch (Exception ex)
        {
            Note($"modsites: step {step} {what} FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string SettingsDigest(Map map)
    {
        Fnv64 hash = Fnv64.Create();
        foreach (Zone_Stockpile zone in map.zoneManager.AllZones.OfType<Zone_Stockpile>().OrderBy(z => z.ID))
        {
            hash.Add(zone.ID);
            hash.Add((int)zone.settings.Priority);
            hash.Add(zone.settings.filter.Allows(ThingDefOf.WoodLog));
        }
        ResearchProjectDef? project = Find.ResearchManager.GetProject();
        hash.Add(project != null ? (int)project.shortHash : -1);
        foreach (Building_WorkTable table in map.listerBuildings.AllBuildingsColonistOfClass<Building_WorkTable>().OrderBy(t => t.thingIDNumber))
        {
            hash.Add(table.thingIDNumber);
            foreach (Bill bill in table.billStack.Bills)
            {
                hash.Add((int)bill.recipe.shortHash);
                hash.Add(bill.suspended);
            }
        }
        foreach (Pawn pawn in map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber))
        {
            hash.Add(pawn.thingIDNumber);
            if (pawn.workSettings != null && pawn.workSettings.EverWork)
            {
                foreach (WorkTypeDef work in DefDatabase<WorkTypeDef>.AllDefsListForReading.OrderBy(w => w.defName))
                {
                    hash.Add(pawn.workSettings.GetPriority(work));
                }
            }
            if (pawn.timetable != null)
            {
                for (int hour = 0; hour < 24; hour++)
                {
                    hash.Add((int)pawn.timetable.GetAssignment(hour).shortHash);
                }
            }
            hash.Add(pawn.outfits?.CurrentApparelPolicy?.id ?? -1);
            hash.Add(pawn.playerSettings?.AreaRestrictionInPawnCurrentMap?.ID ?? -1);
            hash.Add(pawn.playerSettings != null ? (int)pawn.playerSettings.medCare : -1);
        }
        // T-089: автозабой и имена зон.
        if (map.autoSlaughterManager?.configs != null)
        {
            foreach (AutoSlaughterConfig config in map.autoSlaughterManager.configs.OrderBy(c => c.animal.defName))
            {
                hash.Add(config.maxTotal);
                hash.Add(config.allowSlaughterPregnant);
            }
        }
        foreach (Zone zone in map.zoneManager.AllZones.OrderBy(z => z.ID))
        {
            foreach (char ch in zone.RenamableLabel ?? "")
            {
                hash.Add((int)ch);
            }
        }
        return hash.Value.ToString("X16");
    }

    // --- сценарий access (T-033): владелец карты и права ---

    private static void AccessClaim()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        RWMLWC.Client.Maps.MapAccess.Claim(map);
        Note($"access: player {LockstepClient.PlayerId} claims map {map.uniqueID}");
    }

    private static void AccessGrantBuild()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int other = LockstepClient.PlayerId == 1 ? 2 : 1;
        RWMLWC.Client.Maps.MapAccess.Grant(map.uniqueID, other, RWMLWC.Shared.Protocol.PermissionLevel.Build);
        Note($"access: owner of map {map.uniqueID} is {RWMLWC.Client.Maps.MapAccess.OwnerOf(map.uniqueID)}; granting Build to player {other}");
    }

    private static void AccessRevoke()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int other = LockstepClient.PlayerId == 1 ? 2 : 1;
        RWMLWC.Client.Maps.MapAccess.Grant(map.uniqueID, other, RWMLWC.Shared.Protocol.PermissionLevel.None);
        Note($"access: revoking rights of player {other} on map {map.uniqueID}");
    }

    private static void AccessTry(string what, Action act)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        int sentBefore = LockstepClient.CommandsSent;
        Note($"access: try '{what}': my level on map {map.uniqueID} is {RWMLWC.Client.Maps.MapAccess.MyLevel(map.uniqueID)}, owner {RWMLWC.Client.Maps.MapAccess.OwnerOf(map.uniqueID)}");
        act();
        Note($"access: try '{what}': commands sent={LockstepClient.CommandsSent - sentBefore}");
    }

    // --- сценарий desync (T-034): искусственное расхождение ---

    private static void DesyncBreak()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        MapSimState? sim = MapSimState.For(map);
        MapStateHash before = MapStateHasher.Compute(map);

        // Порча в двух независимых местах, оба входят в хеш карты:
        //  1) счётчик Rand карты сдвигается на единицу прямо в её сохранённом состоянии;
        //  2) у одной постройки отнимается единица прочности.
        // Первая версия брала лишнее число через Rand.Value между тиками, и хеши у клиентов
        // остались одинаковыми (прогон TST-034 у агента B) — причина не найдена, поэтому теперь
        // состояние меняется напрямую, а в журнал пишутся хеши до и после.
        if (sim != null)
        {
            if (!sim.randInitialized)
            {
                sim.randState = sim.InitialRandState();
                sim.randInitialized = true;
            }
            unchecked
            {
                sim.randState += 1UL << 32;
            }
        }
        Thing? victim = map.listerThings.AllThings
            .Where(t => t.def.category == ThingCategory.Building && t.def.useHitPoints && t.HitPoints > 1)
            .OrderBy(t => t.thingIDNumber)
            .FirstOrDefault();
        if (victim != null)
        {
            victim.HitPoints -= 1;
        }

        MapStateHash after = MapStateHasher.Compute(map);
        Note($"desync: broke map {map.uniqueID} at tick {Find.TickManager.TicksGame}: rand {before.rand:X16} -> {after.rand:X16}, "
            + $"victim {(victim != null ? victim.ThingID : "none")}, total {before.total:X16} -> {after.total:X16}, changed={before.total != after.total}");
    }

    // --- сценарий gizmo (T-021): нажатия кнопок выделенных объектов, приказ атаки, меню ---

    private static Pawn? gizmoPawn;

    private static void SelectOnly(object obj)
    {
        Find.Selector.ClearSelection();
        Find.Selector.Select(obj, false, false);
    }

    private static void SquadDraft(int colonistIndex, bool bypass, bool select = true)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Skip(colonistIndex).FirstOrDefault();
        if (pawn == null)
        {
            Note("squads: draft: no colonist #" + colonistIndex);
            return;
        }
        if (select)
        {
            SelectOnly(pawn);
        }
        else
        {
            Find.Selector.ClearSelection(); // кнопка чужой пешки без выделения (замечание B 20.11 00:16)
        }
        RWMLWC.Client.Maps.SquadRules.BypassLocalCheck = bypass;
        int before = LockstepClient.PlayerCommandsSent;
        try
        {
            bool sent = GizmoCommands.SendClick(map, pawn, g => g is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_ColonistDraft);
            Note($"squads: draft {pawn.LabelShort} (id {pawn.thingIDNumber}, bypass={bypass}, selected={select}): click={sent}, commands sent={LockstepClient.PlayerCommandsSent - before}");
        }
        finally
        {
            RWMLWC.Client.Maps.SquadRules.BypassLocalCheck = false;
        }
    }

    private static void SquadForeignWork()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Skip(1).FirstOrDefault();
        WorkTypeDef? work = pawn == null || pawn.workSettings == null ? null
            : DefDatabase<WorkTypeDef>.AllDefsListForReading.OrderBy(w => w.defName).FirstOrDefault(w => !pawn.WorkTypeIsDisabled(w));
        if (pawn == null || work == null)
        {
            Note("squads: work: no colonist or work type");
            return;
        }
        int before = pawn.workSettings!.GetPriority(work);
        int sentBefore = LockstepClient.PlayerCommandsSent;
        RWMLWC.Client.Maps.SquadRules.BypassLocalCheck = true;
        try
        {
            pawn.workSettings.SetPriority(work, before == 0 ? 3 : 0);
        }
        finally
        {
            RWMLWC.Client.Maps.SquadRules.BypassLocalCheck = false;
        }
        Note($"squads: work {work.defName} of {pawn.LabelShort} (id {pawn.thingIDNumber}) {before} -> {(before == 0 ? 3 : 0)} bypassing UI, commands sent={LockstepClient.PlayerCommandsSent - sentBefore}");
    }

    private static bool cameraHeld;

    private static void CursorAt(float dx, float dz)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        RWMLWC.Client.Maps.RemoteCursors.FakeCursor = map.Center.ToVector3Shifted() + new UnityEngine.Vector3(dx, 0f, dz);
        Note($"cursors: my cursor at {RWMLWC.Client.Maps.RemoteCursors.FakeCursor.Value.x:0.#},{RWMLWC.Client.Maps.RemoteCursors.FakeCursor.Value.z:0.#}");
    }

    private static void CursorLook()
    {
        cameraHeld = true; // камера c2 больше не гуляет
        foreach (KeyValuePair<int, RWMLWC.Client.SessionView.SessionUi.RemoteCursor> c in RWMLWC.Client.SessionView.SessionUi.Cursors)
        {
            if (c.Key != LockstepClient.PlayerId)
            {
                Find.CameraDriver.SetRootPosAndSize(new UnityEngine.Vector3(c.Value.X, 0f, c.Value.Z), 10f);
                Note($"cursors: camera on player {c.Key} cursor");
                return;
            }
        }
        Note("cursors: no remote cursor to look at");
    }

    private static void SquadsStep(Action<Map> act)
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        act(map);
        Note("squads: now " + (RWMLWC.Client.Maps.Squads.Component?.Digest() ?? "no component"));
    }

    private static void GizmoDraft()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        gizmoPawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (gizmoPawn == null)
        {
            Note("gizmo: draft: no colonist");
            return;
        }
        SelectOnly(gizmoPawn);
        bool sent = GizmoCommands.SendClick(map, gizmoPawn, g => g is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_ColonistDraft);
        Note($"gizmo: draft {gizmoPawn.LabelShort} (id {gizmoPawn.thingIDNumber}): sent={sent}");
    }

    private static void GizmoForbid()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Thing? item = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
            .Where(t => t.Spawned && !t.Fogged() && t.TryGetComp<CompForbiddable>() != null)
            .OrderBy(t => t.thingIDNumber).FirstOrDefault();
        if (item == null)
        {
            Note("gizmo: forbid: no item");
            return;
        }
        SelectOnly(item);
        bool sent = GizmoCommands.SendClick(map, item, g => g is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_ItemForbid);
        Note($"gizmo: forbid {item.LabelShort} (id {item.thingIDNumber}, forbidden before={item.IsForbidden(Faction.OfPlayer)}): sent={sent}");
    }

    private static void GizmoAttack()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = gizmoPawn;
        if (pawn == null || !pawn.Spawned)
        {
            Note("gizmo: attack: no pawn");
            return;
        }
        Pawn? prey = map.mapPawns.AllPawnsSpawned
            .Where(p => p.RaceProps.Animal && p.Faction == null && !p.Fogged())
            .OrderBy(p => p.Position.DistanceToSquared(pawn.Position)).ThenBy(p => p.thingIDNumber).FirstOrDefault();
        Verb? verb = pawn.TryGetAttackVerb(prey);
        if (prey == null || verb == null)
        {
            Note("gizmo: attack: no target or verb");
            return;
        }
        SelectOnly(pawn);
        int before = LockstepClient.CommandsSent;
        // Тот же вызов, что делает прицел после щелчка по цели; в сессии он перехватывается.
        verb.OrderForceTarget(new LocalTargetInfo(prey));
        Note($"gizmo: attack {prey.LabelShort} (id {prey.thingIDNumber}) by {pawn.LabelShort}, drafted={pawn.Drafted}: sent={LockstepClient.CommandsSent - before}");
    }

    private static void GizmoPlantMenu()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Zone? zone = map.zoneManager.AllZones.Where(z => z is Zone_Growing).OrderBy(z => z.ID).FirstOrDefault();
        if (zone == null)
        {
            Note("gizmo: plant menu: no growing zone in this save");
            return;
        }
        SelectOnly(zone);
        bool sent = GizmoCommands.SendClick(map, zone, g => g.GetType().Name.Contains("SetPlantToGrow"));
        Note($"gizmo: plant menu of zone {zone.ID} ({((Zone_Growing)zone).GetPlantDefToGrow()?.defName}): sent={sent}");
    }

    // --- сценарий rightclick (T-022): правый щелчок по карте ---

    private static void RightClickMove()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = gizmoPawn;
        if (pawn == null || !pawn.Spawned)
        {
            Note("rightclick: move: no pawn");
            return;
        }
        SelectOnly(pawn);
        IntVec3 cell = CellFinder.StandableCellNear(pawn.Position + new IntVec3(4, 0, 4), map, 5f);
        if (!cell.IsValid)
        {
            Note("rightclick: move: no standable cell");
            return;
        }
        MapClickCommands.Send(map, cell.ToVector3Shifted());
        Note($"rightclick: move {pawn.LabelShort} from {pawn.Position} to {cell}, drafted={pawn.Drafted}: sent");
    }

    private static void RightClickItem()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        Pawn? pawn = gizmoPawn;
        if (pawn == null || !pawn.Spawned)
        {
            Note("rightclick: item: no pawn");
            return;
        }
        Thing? item = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
            .Where(t => t.Spawned && !t.Fogged() && !t.IsForbidden(Faction.OfPlayer))
            .OrderBy(t => t.Position.DistanceToSquared(pawn.Position)).ThenBy(t => t.thingIDNumber).FirstOrDefault();
        if (item == null)
        {
            Note("rightclick: item: no item");
            return;
        }
        SelectOnly(pawn);
        MapClickCommands.Send(map, item.Position.ToVector3Shifted());
        Note($"rightclick: item {item.LabelShort} (id {item.thingIDNumber}) at {item.Position} for {pawn.LabelShort}, drafted={pawn.Drafted}: sent");
    }

    private static void GizmoMenuOption()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        bool sent = VirtualUi.TestChooseFirstOption(map);
        Note($"gizmo: first menu option: sent={sent}");
    }

    // Те же вызовы, что делает интерфейс: в сессии они перехватываются и уходят командами (T-020).
    // TST-052: десять деревянных стен в ряд к северу от центра — обычной разметкой (уходит командой).
    private static void BlueprintsPropose(Map map)
    {
        Designator_Build wall = new Designator_Build(ThingDefOf.Wall);
        wall.SetStuffDef(ThingDefOf.WoodLog);
        List<IntVec3> cells = new List<IntVec3>();
        for (int i = -5; i < 5; i++)
        {
            IntVec3 cell = map.Center + new IntVec3(i, 0, 12);
            if (cell.InBounds(map) && wall.CanDesignateCell(cell).Accepted)
            {
                cells.Add(cell);
            }
        }
        wall.DesignateMultiCell(cells);
        Note($"blueprints: proposing {cells.Count} walls as player {LockstepClient.PlayerId}");
        // Постройка без работы (место для сна) — должна быть отклонена, а не поставлена сразу.
        ThingDef? spot = DefDatabase<ThingDef>.GetNamedSilentFail("SleepingSpot");
        if (spot != null)
        {
            Designator_Build sleep = new Designator_Build(spot);
            IntVec3 c = map.Center + new IntVec3(0, 0, 16);
            if (sleep.CanDesignateCell(c).Accepted) sleep.DesignateSingleCell(c);
        }
    }

    // TST-052: нажать «Утвердить»/«Отклонить» у первых n неутверждённых чертежей (по номеру) — кнопкой, командой.
    private static void BlueprintsDecide(Map map, int n, bool approve)
    {
        string label = approve ? "Утвердить" : "Отклонить";
        List<Blueprint> pending = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).OfType<Blueprint>()
            .Where(RWMLWC.Client.Maps.BlueprintApproval.IsPending).OrderBy(b => b.thingIDNumber).Take(n).ToList();
        int sent = 0;
        foreach (Blueprint b in pending)
        {
            if (GizmoCommands.SendClick(map, b, g => g is Command_Action a && a.defaultLabel == label))
            {
                sent++;
            }
        }
        Note($"blueprints: player {LockstepClient.PlayerId} pressed '{label}' on {sent}/{pending.Count}: [{string.Join(",", pending.Select(b => b.thingIDNumber))}]");
    }

    private static void BlueprintsState(Map map)
    {
        List<Thing> bps = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint);
        int frames = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame).Count(f => f.def.entityDefToBuild == ThingDefOf.Wall);
        int walls = map.listerThings.ThingsOfDef(ThingDefOf.Wall).Count(w => w.Stuff == ThingDefOf.WoodLog);
        Note($"blueprints: sleeping spots {map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamedSilentFail("SleepingSpot") ?? ThingDefOf.Wall).Count}");
        Note($"blueprints: tick {Find.TickManager.TicksGame}: blueprints {bps.Count}, pending [{RWMLWC.Client.Maps.BlueprintApprovalComponent.Component?.Digest()}], wall frames {frames}, wooden walls {walls}");
    }

    private static void ScenarioDesignate()
    {
        Map map = Find.CurrentMap ?? Find.Maps[0];
        IntVec3 center = map.Center;

        Designator_PlantsCut cut = new Designator_PlantsCut();
        List<IntVec3> cutCells = CellRect.CenteredOn(center, 15).ClipInsideMap(map).Cells.ToList();
        cut.DesignateMultiCell(cutCells);

        Designator_Build wall = new Designator_Build(ThingDefOf.Wall);
        wall.SetStuffDef(ThingDefOf.WoodLog);
        List<IntVec3> wallCells = new List<IntVec3>();
        for (int i = -5; i < 5; i++)
        {
            IntVec3 cell = center + new IntVec3(i, 0, 20);
            if (cell.InBounds(map))
            {
                wallCells.Add(cell);
            }
        }
        wall.DesignateMultiCell(wallCells);
        if (wallCells.Count > 0)
        {
            wall.DesignateSingleCell(wallCells[0] + new IntVec3(0, 0, 2));
        }

        Designator_ZoneAddStockpile_Resources stockpile = new Designator_ZoneAddStockpile_Resources();
        List<IntVec3> zoneCells = CellRect.CenteredOn(center + new IntVec3(25, 0, 0), 3).ClipInsideMap(map).Cells
            .Where(c => stockpile.CanDesignateCell(c).Accepted).ToList();
        stockpile.DesignateMultiCell(zoneCells);

        Designator_Hunt hunt = new Designator_Hunt();
        Pawn? prey = map.mapPawns.AllPawnsSpawned.Where(p => hunt.CanDesignateThing(p).Accepted).OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (prey != null)
        {
            hunt.DesignateThing(prey);
        }
        // Метка huntall=1: охота на всех подходящих животных карты (расхождение при охоте, 01.12).
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("huntall=1"))
        {
            List<Pawn> all = map.mapPawns.AllPawnsSpawned.Where(p => hunt.CanDesignateThing(p).Accepted).OrderBy(p => p.thingIDNumber).ToList();
            foreach (Pawn p in all) hunt.DesignateThing(p);
            Note($"designate: huntall — {all.Count} animals: {string.Join(", ", all.Take(20).Select(p => p.def.defName + "#" + p.thingIDNumber))}");
        }

        Note($"designate: tick={Find.TickManager.TicksGame}, cut={cutCells.Count} cells, wall={wallCells.Count}+1, zone={zoneCells.Count}, hunt={(prey != null ? prey.LabelShort : "none")}; captured={DesignatorCommands.Captured}, sent={LockstepClient.CommandsSent}");
    }

    private static MechanitorControlGroup? MechModeGroup() =>
        Find.Maps.Count == 0 ? null : Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber)
            .Select(p => p.mechanitor?.controlGroups?.FirstOrDefault(g => g.MechsForReading.Count > 0)).FirstOrDefault(g => g != null);

    private static void MechModeSet()
    {
        MechanitorControlGroup? g = MechModeGroup();
        if (g == null)
        {
            Note("mechmode: no control group with mechs");
            return;
        }
        MechWorkModeDef target = g.WorkMode == MechWorkModeDefOf.Recharge ? MechWorkModeDefOf.Work : MechWorkModeDefOf.Recharge;
        FloatMenuOption? opt = MechanitorControlGroupGizmo.GetWorkModeOptions(g).FirstOrDefault(o => o.Label == target.LabelCap.ToString());
        MethodCommands.ForceUi = true; // меню кнопки — из OnGUI; тест зовёт из кадра
        try { opt?.action?.Invoke(); }
        finally { MethodCommands.ForceUi = false; }
        Note($"mechmode: chose {target.defName} (option {(opt != null ? "found" : "missing")}) at tick {Find.TickManager.TicksGame}, local now {g.WorkMode.defName}");
    }

    private static void MechModeCheck()
    {
        MechanitorControlGroup? g = MechModeGroup();
        Note($"mechmode: check group {g?.Index} mode {g?.WorkMode?.defName} mechs {g?.MechsForReading.Count} at tick {Find.TickManager.TicksGame}");
    }

    private static Pawn? CeLoadoutPawn() =>
        Find.Maps.Count == 0 ? null : Find.Maps[0].mapPawns.FreeColonistsSpawned.Where(p => p.outfits != null).OrderBy(p => p.thingIDNumber).FirstOrDefault();

    private static void CeLoadoutSet()
    {
        Type? worker = HarmonyLib.AccessTools.TypeByName("CombatExtended.PawnColumnWorker_Loadout");
        Type? manager = HarmonyLib.AccessTools.TypeByName("CombatExtended.LoadoutManager");
        Pawn? pawn = CeLoadoutPawn();
        if (worker == null || manager == null || pawn == null)
        {
            Note("celoadout: CE or colonist not found");
            return;
        }
        var loadouts = (System.Collections.IList)HarmonyLib.AccessTools.Property(manager, "Loadouts").GetValue(null);
        object? current = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("CombatExtended.Utility_Loadouts"), "GetLoadout")?.Invoke(null, new object[] { pawn });
        object? pick = null;
        foreach (object l in loadouts)
        {
            if (!ReferenceEquals(l, current)) { pick = l; break; }
        }
        if (pick == null)
        {
            Note($"celoadout: no other loadout (count {loadouts.Count})");
            return;
        }
        HarmonyLib.AccessTools.Method(worker, "SetLoadout").Invoke(null, new[] { pawn, pick });
        Note($"celoadout: set pawn {pawn.thingIDNumber} to '{pick}' (was '{current}') at tick {Find.TickManager.TicksGame}");
    }

    /// <summary>Галочки окна комплектов (Compat/CombatExtendedLoadoutFields): как при щелчке в DrawExtraOptions.</summary>
    private static void CeLoadoutFields()
    {
        Type? dialogType = HarmonyLib.AccessTools.TypeByName("CombatExtended.Dialog_ManageLoadouts");
        Type? manager = HarmonyLib.AccessTools.TypeByName("CombatExtended.LoadoutManager");
        object? l = manager == null ? null : HarmonyLib.AccessTools.Method(manager, "GetLoadoutById").Invoke(null, new object[] { 7777 });
        if (dialogType == null || l == null)
        {
            Note("celoadout: fields — no dialog type or loadout 7777");
            return;
        }
        object dialog = Activator.CreateInstance(dialogType, l)!;
        RWMLWC.Client.Compat.CombatExtendedLoadoutFields.Prefix(dialog);
        HarmonyLib.Traverse t = HarmonyLib.Traverse.Create(l);
        t.Field("dropUndefined").SetValue(false);
        t.Field("adHoc").SetValue(true);
        t.Field("adHocMags").SetValue(9);
        RWMLWC.Client.Compat.CombatExtendedLoadoutFields.Postfix();
        Note($"celoadout: fields toggled at tick {Find.TickManager.TicksGame}, local now drop={t.Field("dropUndefined").GetValue()} adHoc={t.Field("adHoc").GetValue()} (до команды — откат)");
    }

    private static void CeLoadoutCheck()
    {
        Type? mgr = HarmonyLib.AccessTools.TypeByName("CombatExtended.LoadoutManager");
        object? test = mgr == null ? null : HarmonyLib.AccessTools.Method(mgr, "GetLoadoutById").Invoke(null, new object[] { 7777 });
        if (test != null)
        {
            HarmonyLib.Traverse tt = HarmonyLib.Traverse.Create(test);
            Note($"celoadout: fields check loadout 7777 drop={tt.Field("dropUndefined").GetValue()} adHoc={tt.Field("adHoc").GetValue()} mags={tt.Field("adHocMags").GetValue()}");
        }
        Pawn? pawn = CeLoadoutPawn();
        object? current = pawn == null ? null : HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("CombatExtended.Utility_Loadouts"), "GetLoadout")?.Invoke(null, new object[] { pawn });
        int id = current == null ? -1 : (int)HarmonyLib.AccessTools.Property(current.GetType(), "UniqueID").GetValue(current);
        Note($"celoadout: check pawn {pawn?.thingIDNumber} loadout id {id} '{current}' at tick {Find.TickManager.TicksGame}");
    }

    private static void NoteMapSummary()
    {
        if (Current.Game == null)
        {
            return;
        }
        if (Current.Game != null && Find.Maps.Count > 0 && Find.Maps[0].listerThings.AllThings.Any(t => t.def.defName == "PilotConsole") || Current.Game?.Gravship != null)
        {
            Note($"summary: gravship tilepicker active={Find.TilePicker.Active}, in flight={(Current.Game?.Gravship != null)}, maps={Find.Maps.Count}");
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].mapPawns.FreeColonistsSpawned.Any(x => x.BillStack.Count > 0))
        {
            Note("summary: surgery bills " + string.Join(", ", Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).Where(x => x.BillStack.Count > 0)
                .Select(x => x.thingIDNumber + ":[" + string.Join("|", x.BillStack.Bills.OfType<Bill_Medical>().Select(b => b.recipe.defName + "@" + (b.Part?.def.defName ?? "-"))) + "]")));
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].mapPawns.FreeColonistsSpawned.Count > 0)
        {
            Pawn gp = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).First();
            Note($"summary: first colonist name '{gp.Name?.ToStringFull}' title '{gp.story?.title}'");
            Note($"summary: gear inv [{string.Join(",", gp.inventory.innerContainer.Select(x => x.def.defName + "x" + x.stackCount))}] apparel {gp.apparel.WornApparelCount} forced {gp.outfits?.forcedHandler.SomethingIsForced} job {gp.CurJobDef?.defName}");
        }
        if (bedIds.Count > 0 && Find.Maps.Count > 0)
        {
            Note("summary: beds " + string.Join(", ", bedIds.Select(id => ValueCodec.FindThing(Find.Maps[0], id) is Building_Bed b ? $"{id}:[{string.Join("|", b.OwnersForReading.Select(o => o.thingIDNumber))}]" : $"{id}:gone")));
        }
        if (prisonerId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], prisonerId) is Pawn ppr && ValueCodec.FindThing(Find.Maps[0], slaveId) is Pawn psl)
        {
            Note($"summary: prisoner mode {ppr.guest.ExclusiveInteractionMode?.defName} nonexclusive [{string.Join(",", DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading.Where(d => d.isNonExclusiveInteraction && ppr.guest.IsInteractionEnabled(d)).Select(d => d.defName))}], slave mode {psl.guest.slaveInteractionMode?.defName}");
        }
        if (platformId >= 0 && Find.Maps.Count > 0)
        {
            Building_HoldingPlatform? sp2 = ValueCodec.FindThing(Find.Maps[0], platformId) as Building_HoldingPlatform;
            CompHoldingPlatformTarget? ht = sp2?.HeldPawn?.TryGetComp<CompHoldingPlatformTarget>();
            Pawn? hostile = ValueCodec.FindPawnAnywhere(hostileEntityId);
            Note($"summary: anomaly held {sp2?.HeldPawn?.LabelShort}, mode {ht?.containmentMode}, bio {ht?.extractBioferrite}, study {sp2?.HeldPawn?.TryGetComp<CompStudiable>()?.studyEnabled}, hostile dead {hostile?.Dead}, at {hostile?.PositionHeld}");
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].zoneManager.AllZones.OfType<Zone_Fishing>().FirstOrDefault() is Zone_Fishing fz)
        {
            Note($"summary: fishing mode {fz.repeatMode} x{fz.repeatCount}, pause {fz.pauseWhenSatisfied}, owned fish {fz.OwnedFishCount}");
        }
        if (clipZoneIds.Count > 0 && Find.Maps.Count > 0)
        {
            Note("summary: clipjoin allowed " + string.Join(",", clipZoneIds.Select(id => (Find.Maps[0].zoneManager.AllZones.FirstOrDefault(z => z.ID == id) as Zone_Stockpile)?.settings.filter.AllowedDefCount.ToString() ?? "-")));
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].zoneManager.AllZones.OfType<Zone_Stockpile>().Count() >= 15)
        {
            // Для вернувшегося клиента (номера складов сценария он не знает): все склады по порядку номеров.
            Note("summary: stockpiles allowed " + string.Join(",", Find.Maps[0].zoneManager.AllZones.OfType<Zone_Stockpile>().OrderBy(z => z.ID).Select(z => z.settings.filter.AllowedDefCount)));
        }
        if (sliderThingId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], sliderThingId) is ThingWithComps sb)
        {
            CompRefuelable? rc = sb.TryGetComp<CompRefuelable>();
            Pawn? sp = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).FirstOrDefault();
            if (podId >= 0 && ValueCodec.FindThing(Find.Maps[0], podId) is ThingWithComps spod)
            {
                Note($"summary: sliders pod steel {spod.TryGetComp<CompTransporter>()?.innerContainer.TotalStackCountOfDef(ThingDefOf.Steel)}, steel on map {Find.Maps[0].listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(x => x.stackCount)}");
            }
            List<Pawn> scols = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).ToList();
            CompGlower? sg = (ValueCodec.FindThing(Find.Maps[0], lampId) as ThingWithComps)?.GetComp<CompGlower>();
            Area_Allowed? sa = Find.Maps[0].areaManager.AllAreas.OfType<Area_Allowed>().OrderBy(a => a.ID).FirstOrDefault();
            Note($"summary: sliders timetable2 {string.Join("", Enumerable.Range(0, 24).Select(h => scols.Count > 1 ? scols[1].timetable?.GetAssignment(h).defName[0] ?? '-' : '-'))}, glow {sg?.GlowColor}, area {sa?.Color}");
            DrugPolicyEntry? de = Current.Game.drugPolicyDatabase.AllPolicies.OrderBy(p => p.id).FirstOrDefault()?[0];
            Note($"summary: sliders turbine autocut {(ValueCodec.FindThing(Find.Maps[0], turbineId) as ThingWithComps)?.TryGetComp<CompAutoCut>()?.autoCut}, genebank autoload {(ValueCodec.FindThing(Find.Maps[0], geneBankId) as ThingWithComps)?.TryGetComp<CompGenepackContainer>()?.autoLoad}");
            Note($"summary: sliders drug {de?.drug?.defName} sched {de?.allowScheduled}, days {de?.daysFrequency}");
            Note($"summary: sliders fuel target {rc?.TargetFuelLevel:F1}, auto {rc?.allowAutoRefuel}, psyfocus {sp?.psychicEntropy?.TargetPsyfocus:F2}, limit {sp?.psychicEntropy?.limitEntropyAmount}");
        }
        if (dryadTreeId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], dryadTreeId) is ThingWithComps dtree)
        {
            Note($"summary: dryad tree mode {dtree.TryGetComp<CompTreeConnection>()?.desiredMode?.defName}");
        }
        if (genesAsmId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], genesAsmId) is Building_GeneAssembler gasm)
        {
            Note($"summary: gene assembler working={gasm.Working} name='{gasm.xenotypeName}'");
        }
        if (growthChildId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], growthChildId) is Pawn gch)
        {
            Note($"summary: growth child traits [{string.Join(",", gch.story.traits.allTraits.Select(t => t.def.defName + "/" + t.Degree))}] passions [{string.Join(",", gch.skills.skills.Where(s => s.passion != Passion.None).Select(s => s.def.defName + ":" + s.passion))}] letters {Find.LetterStack.LettersListForReading.Count}");
        }
        if (turretId >= 0 && Find.Maps.Count > 0 && ValueCodec.FindThing(Find.Maps[0], turretId) is Building_TurretGun tg)
        {
            Note($"summary: turret {turretId} forced target {tg.ForcedTarget}");
        }
        if (Find.Maps.Count > 0)
        {
            Note("summary: areas " + string.Join(", ", Find.Maps[0].areaManager.AllAreas.OrderBy(a => a.ID).Select(a => $"{a.ID}:{a.Label}:{a.TrueCount}")));
        }
        if (Current.Game != null)
        {
            Note("summary: apparel policies " + string.Join(", ", Current.Game.outfitDatabase.AllOutfits.OrderBy(p => p.id).Select(p => $"{p.id}:{p.label}")) + $"; default {Current.Game.outfitDatabase.DefaultOutfit()?.id}");
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].Parent is Settlement nst && nst.namedByPlayer)
        {
            Note($"summary: naming faction '{Faction.OfPlayer.Name}', settlement '{nst.Name}', dialogs open {Find.WindowStack.Windows.Count(w => w is Dialog_NamePlayerFactionAndSettlement)}");
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].listerThings.AllThings.Any(t => t is UnnaturalCorpse))
        {
            Note("summary: unnatural corpses " + string.Join(", ", Find.Maps[0].listerThings.AllThings.OfType<UnnaturalCorpse>().Select(c => $"{c.thingIDNumber}@{c.PositionHeld}")));
        }
        if (Find.Maps.Count > 0 && Find.Maps[0].lordManager.lords.Any(l => l.LordJob is LordJob_Ritual || l.LordJob is LordJob_PsychicRitual))
        {
            Note("summary: ritual lords " + string.Join(", ", Find.Maps[0].lordManager.lords.Select(l => $"{l.LordJob?.GetType().Name}:{l.ownedPawns.Count}:{l.CurLordToil?.GetType().Name}")));
        }
        if (vehicleIds.Count > 0 && Find.Maps.Count > 0)
        {
            Note("summary: vehicles " + string.Join(", ", vehicleIds.Select(id => ValueCodec.FindThing(Find.Maps[0], id) is Pawn v
                ? $"{id}@{v.Position} drafted={v.Drafted} job={v.CurJobDef?.defName ?? "-"} inside={HarmonyLib.Traverse.Create(v).Property("AllPawnsAboard").GetValue<System.Collections.ICollection>()?.Count ?? -1}"
                : $"{id}:gone")));
        }
        if (playersQuestId >= 0)
        {
            Quest? pq = Find.QuestManager.QuestsListForReading.FirstOrDefault(q => q.id == playersQuestId);
            Note($"summary: players quest {playersQuestId} state={pq?.State.ToString() ?? "-"}");
        }
        Building_WorkTable? ptable = playersStart >= 0 ? FirstWorkTable() : null;
        if (ptable != null)
        {
            Note($"summary: players bills [{string.Join(", ", ptable.billStack.Bills.OfType<Bill_Production>().Select(b => b.recipe.defName + ":" + b.repeatMode.defName + ":" + b.GetStoreMode()?.defName + ":" + (((b.GetSlotGroup() as SlotGroup)?.parent as Zone)?.ID ?? -1) + (b.suspended ? ":susp" : "")))}]");
        }
        if (modWinBasinId >= 0 && Find.Maps.Count > 0)
        {
            Thing? basin = ValueCodec.FindThing(Find.Maps[0], modWinBasinId);
            Note($"summary: modwin basin {modWinBasinId} plant={(basin as IPlantToGrowSettable)?.GetPlantDefToGrow()?.defName ?? "-"}");
            Thing? item = ValueCodec.FindThing(Find.Maps[0], modWinItemId);
            string ejected = string.Join(",", Find.Maps[0].listerThings.AllThings.Where(t => item != null && t.def == item.def && t != item && t.IsForbidden(Faction.OfPlayer))
                .OrderBy(t => t.thingIDNumber).Select(t => t.thingIDNumber + "x" + t.stackCount));
            Note($"summary: modwin item {modWinItemId} x{item?.stackCount ?? -1}, forbidden same-def stacks [{ejected}]");
            Pawn? ub = Find.Maps[0].mapPawns.FreeColonistsSpawned.OrderBy(x => x.thingIDNumber).FirstOrDefault();
            Note($"summary: userbugs pawn {ub?.thingIDNumber} psyfocus {ub?.psychicEntropy?.TargetPsyfocus:F2} selftend {ub?.playerSettings?.selfTend}");
            Note($"summary: areas [{string.Join(",", Find.Maps[0].areaManager.AllAreas.OfType<Area_Allowed>().Select(a => a.ID + ":" + a.Label + ":" + a.TrueCount))}] plans [{string.Join(",", Find.Maps[0].planManager.AllPlans.Select(p => ValueCodec.PlanId(p) + ":" + p.Cells.Count))}] zones {Find.Maps[0].zoneManager.AllZones.Count}");
            Note($"summary: install blueprints [{string.Join(",", Find.Maps[0].listerThings.AllThings.OfType<Blueprint_Install>().OrderBy(t => t.thingIDNumber).Select(t => t.thingIDNumber + "@" + t.Position.x + "," + t.Position.z))}]");
        }
        foreach (Map map in Find.Maps)
        {
            string plants = string.Join(",", map.zoneManager.AllZones.Where(z => z is Zone_Growing).OrderBy(z => z.ID)
                .Select(z => ((Zone_Growing)z).GetPlantDefToGrow()?.defName ?? "-"));
            Note($"summary: map{map.uniqueID} drafted={map.mapPawns.FreeColonistsSpawned.Count(p => p.Drafted)} forbidden={map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver).Count(t => t.IsForbidden(Faction.OfPlayer))} plants=[{plants}]");
            string jobs = string.Join(",", map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber)
                .Select(p => p.thingIDNumber + ":" + (p.CurJobDef != null ? p.CurJobDef.defName : "-") + "@" + p.Position));
            Note($"summary: map{map.uniqueID} jobs=[{jobs}]");
            if (cameraJumps > 0)
            {
                Note($"camera: this client moved its camera {cameraJumps} times during the run");
            }
            Note($"summary: map{map.uniqueID} settings={SettingsDigest(map)}");
            Note("summary: yart queue=" + YartQueueDigest() + " mpapi sent=" + RWMLWC.Client.Input.MpApi.MpSync.Sent);
            RimWorld.Planet.Caravan? car = PlayerCaravan();
            Note($"summary: maps={Find.Maps.Count} player settlements={Find.WorldObjects.Settlements.Count(s => s.Faction == Faction.OfPlayer)} caravans={Find.WorldObjects.Caravans.Count(c => c.Faction == Faction.OfPlayer)}"
                + (car != null ? $" caravan at {car.Tile.tileId} moving={car.pather.Moving} dest={car.pather.Destination.tileId}" : ""));
            Note("summary: absence=" + (RWMLWC.Client.Maps.AbsenceModes.Component?.Digest() ?? "-") + " offline=[" + (RWMLWC.Client.Maps.PlayerPresence.Component?.Digest() ?? "-") + "]");
            Note("summary: squads=" + (RWMLWC.Client.Maps.Squads.Component?.Digest() ?? "-") + " rejected=" + RWMLWC.Client.Maps.SquadRules.Rejected
                + " drafted=[" + string.Join(",", map.mapPawns.FreeColonistsSpawned.Where(p => p.Drafted).Select(p => p.thingIDNumber).OrderBy(i => i)) + "]");
            Note($"summary: map{map.uniqueID} designations={map.designationManager.AllDesignations.Count} blueprints={map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Count} zones={map.zoneManager.AllZones.Count}; commands sent={LockstepClient.CommandsSent} executed={CommandBus.Executed} failed={CommandBus.Failed} byKind=[{string.Join(",", LockstepClient.SentByKind.OrderBy(kv => kv.Key).Select(kv => kv.Key + ":" + kv.Value))}]");
        }
    }

    public static void OnRunFinished(string? hashFile)
    {
        Note("tick time: " + TickTimer.Summary());
        if (WorldWriteProbe.Enabled && Current.Game != null)
        {
            WorldWriteProbe.MaybeReport(true);
        }
        NoteMapSummary();
        if (LockstepClient.InSession && LockstepClient.PlayerCommandsSent > CommandBus.ExecutedOwn)
        {
            // Команда встаёт в общий порядок там, где сервер на момент её прихода; отстающий клиент
            // может закончить прогон раньше, чем дойдёт до неё. Тогда совпадение хешей ничего не доказывает.
            Note($"FAILED: own commands executed {CommandBus.ExecutedOwn} of {LockstepClient.PlayerCommandsSent} by the end of the run; increase ticks");
        }
        Note("run finished: file=" + Path.GetFileName(hashFile));
        Config? cfg = activeConfig;
        activeConfig = null;
        if (cfg != null && cfg.queue != null)
        {
            int next = cfg.queueIndex + 1;
            WriteProgress(next);
            if (next < cfg.queue.Count && cfg.perProcess)
            {
                // Следующий прогон — в новом процессе игры: штатный перезапуск, как после смены модов.
                Note("queue: restarting game for run #" + next + " (" + cfg.queue[next] + ")");
                automationActive = false;
                quitWhenDone = false;
                GenCommandLine.Restart();
                return;
            }
            if (next < cfg.queue.Count && cfg.save != null)
            {
                // Следующий прогон очереди: перезагрузить сейв. Делается из кадра, не из тика.
                PerMapSim.SetEnabled(false);
                reloadSave = cfg.save;
                reloadPending = true;
                Note("queue: reloading save for run #" + next + " (" + cfg.queue[next] + ")");
                return;
            }
            Note("queue: finished");
        }
        automationActive = false;
        if (quitWhenDone)
        {
            quitWhenDone = false;
            LockstepClient.Disconnect("прогон завершён");
            Note("quitting game");
            Root.Shutdown();
        }
    }

    /// <summary>Вызывается раз в кадр во время автоматического прогона: снять автопаузу (например, от письма о рейде).</summary>
    /// <summary>
    /// Вызывается перед каждым тиком идущего прогона, вне тика (Rand симуляции убран).
    /// Сценарии снимка: snap-save — снять снимок и идти дальше; snap-reload — снять снимок и
    /// загрузить его же. Оба прогона должны совпасть с обычным прогоном без снимка.
    /// </summary>
    public static void BeforeTickDuringRun(HashRecorder recorder, int elapsedTicks)
    {
        Config? cfg = activeConfig;
        if (cfg != null && cfg.breakWallAt > 0 && elapsedTicks == cfg.breakWallAt && Find.Maps.Count > 0)
        {
            BreakWallForProbe(Find.Maps[0]);
        }
        if (cfg != null && cfg.scenario == "map-splice")
        {
            MapSpliceStep(recorder, cfg, elapsedTicks);
            return;
        }
        if (cfg == null || snapshotDone || elapsedTicks != cfg.snapAt)
        {
            return;
        }
        bool reload = cfg.scenario == "snap-reload";
        if (!reload && cfg.scenario != "snap-save")
        {
            return;
        }
        snapshotDone = true;
        try
        {
            byte[] data = Maps.GameSnapshot.Take(out Maps.GameSnapshot.Stats stats);
            Note($"snapshot taken at tick {Find.TickManager.TicksGame}: {stats}");
            if (reload)
            {
                // Загрузка уничтожает текущую игру, поэтому не отсюда (мы внутри цикла тиков),
                // а из ближайшего кадра. Тики, которые успеют пройти до этого, отбрасываются вместе с игрой.
                recorder.SuspendForSnapshotReload();
                snapshotToApply = data;
            }
        }
        catch (Exception ex)
        {
            Note("snapshot FAILED: " + ex);
            Log.Error("[RWMLWC] снимок не удался: " + ex);
        }
    }

    // T-030 этап 2 (сценарий map-splice, без сервера): на snapAt — снимок A и хеш карты 0; через 1000 тиков —
    // снимок B, в него вшивается карта 0 из A, загрузка. После загрузки хеш карты 0 должен совпасть с хешем A.
    private static string? spliceMapXml;
    private static string? spliceExpected;
    private static string? spliceExpectedThings;

    // Вещи карты без номеров (как DumpThings) и множество номеров. Камни, руды и обломки игра хранит сжатой сеткой
    // и при любой загрузке создаёт заново с новыми номерами (t030-splice2) — номера сравниваются отдельно.
    private static HashSet<int>? spliceIdsA;

    private static string SpliceThingsKey(Map map)
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        MapStateHasher.DumpThings(map, sb);
        List<string> lines = sb.ToString().Split((char)10).Where(l => l.Length > 0).Select(l => l.Substring(l.IndexOf(';') + 1)).ToList();
        lines.Sort(StringComparer.Ordinal);
        return string.Join("|", lines);
    }

    private static HashSet<int> SpliceIds(Map map) => new HashSet<int>(map.listerThings.AllThings.Select(t => t.thingIDNumber));

    private static void MapSpliceStep(HashRecorder recorder, Config cfg, int elapsedTicks)
    {
        if (snapshotDone || Find.Maps.Count == 0)
        {
            return;
        }
        try
        {
            Map map = Find.Maps[0];
            if (elapsedTicks == cfg.snapAt)
            {
                byte[] raw = Maps.GameSnapshot.Unpack(Maps.GameSnapshot.Take(out Maps.GameSnapshot.Stats stats));
                spliceMapXml = Maps.MapSnapshot.ExtractMap(raw, map.uniqueID);
                spliceExpected = MapStateHasher.Compute(map).ToString();
                DumpSpliceThings(map, "A");
                spliceExpectedThings = SpliceThingsKey(map);
                spliceIdsA = SpliceIds(map);
                Note($"map-splice: snapshot A at tick {Find.TickManager.TicksGame}: {stats}, map {map.uniqueID} xml {spliceMapXml?.Length ?? -1} chars, hash {spliceExpected}");
            }
            else if (elapsedTicks == cfg.snapAt + 1000 && spliceMapXml != null)
            {
                snapshotDone = true;
                Note($"map-splice: before splice at tick {Find.TickManager.TicksGame}, map hash now {MapStateHasher.Compute(map)}");
                byte[] raw = Maps.GameSnapshot.Unpack(Maps.GameSnapshot.Take(out Maps.GameSnapshot.Stats stats));
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                byte[]? composed = Maps.MapSnapshot.Splice(raw, map.uniqueID, spliceMapXml);
                Note($"map-splice: snapshot B {stats}, splice {(composed == null ? "FAILED" : composed.Length + " bytes")} in {sw.ElapsedMilliseconds} ms");
                if (composed != null)
                {
                    recorder.SuspendForSnapshotReload();
                    snapshotToApply = Maps.GameSnapshot.Pack(composed);
                }
            }
        }
        catch (Exception ex)
        {
            Note("map-splice FAILED: " + ex);
        }
    }

    private static void DumpSpliceThings(Map map, string tag)
    {
        try
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            MapStateHasher.DumpThings(map, sb);
            string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC");
            File.WriteAllText(Path.Combine(dir, $"splice-{tag}-map{map.uniqueID}.txt"), sb.ToString());
        }
        catch (Exception ex)
        {
            Note("map-splice: dump failed: " + ex.Message);
        }
    }

    /// <summary>Сразу после загрузки снимка, до первого тика (HashRecorder).</summary>
    public static void OnResumedAfterReload()
    {
        if (spliceExpected != null && Find.Maps.Count > 0)
        {
            string now = MapStateHasher.Compute(Find.Maps[0]).ToString();
            Note($"map-splice: after load at tick {Find.TickManager.TicksGame}, map hash {now}; equals snapshot A: {now == spliceExpected}");
            DumpSpliceThings(Find.Maps[0], "loaded");
            string things = SpliceThingsKey(Find.Maps[0]);
            MapStateHash h = MapStateHasher.Compute(Find.Maps[0]);
            string renumbered = string.Join(",", Find.Maps[0].listerThings.AllThings.Where(t => spliceIdsA != null && !spliceIdsA.Contains(t.thingIDNumber))
                .GroupBy(t => t.def.defName).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + "x" + g.Count()));
            Note($"map-splice: things without ids equal to snapshot A: {things == spliceExpectedThings}; pawns/rand equal: {spliceExpected!.Contains("pawns=" + h.pawns.ToString("X16"))}/{spliceExpected.Contains("rand=" + h.rand.ToString("X16"))}; renumbered: {renumbered}");
            spliceExpected = null;
        }
    }

    /// <summary>
    /// Диагностика T-076 (ключ breakwall=T): детерминированный снос стены — все клиенты на одном
    /// тике прогона ломают первую по номеру стену игрока, держащую крышу. Обрушение крыши в тике
    /// теряется уведомление о сбросе кэша района (регион ещё невалиден) — механизм расхождения.
    /// </summary>
    private static void BreakWallForProbe(Map map)
    {
        Thing? wall = map.listerThings.AllThings
            .Where(t => t.Faction == Faction.OfPlayer && t.def.holdsRoof && t.def.category == ThingCategory.Building && !t.Destroyed)
            .OrderBy(t => t.thingIDNumber)
            .FirstOrDefault();
        if (wall == null)
        {
            Note("breakwall: no roof holder found");
            return;
        }
        string def = wall.def.defName;
        int id = wall.thingIDNumber;
        IntVec3 pos = wall.Position;
        wall.Destroy();
        Note($"breakwall: destroyed {def} #{id} at {pos} (T-076 roof collapse probe)");
    }

    // --- вход без мира (T-045): подключение из главного меню ---

    private static Config? entryConnect;

    // Как «Присоединиться» в списке друзей Steam: хост объявляет rich presence connect = "+rwmlwc_join <SteamID>"
    // (SteamInvite.AdvertiseHost). SteamID берётся оттуда и никуда не записывается.
    // Явный SteamID64 хоста из метки (steamhost=<число>); 0 — искать среди друзей.
    private static ulong steamHostId;

    private static async System.Threading.Tasks.Task<RWMLWC.Net.IConnection> ConnectToHostingFriend()
    {
        await RWMLWC.Client.Net.SteamNet.WaitForRelayAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        int seenPlaying = -1;
        for (int attempt = 1; ; attempt++)
        {
            ulong host = steamHostId;
            int count = Steamworks.SteamFriends.GetFriendCount(Steamworks.EFriendFlags.k_EFriendFlagImmediate);
            int playing = 0;
            for (int i = 0; i < count && host == 0; i++)
            {
                Steamworks.CSteamID friend = Steamworks.SteamFriends.GetFriendByIndex(i, Steamworks.EFriendFlags.k_EFriendFlagImmediate);
                // Без запроса Steam может не прислать rich presence друга (B, TST-080: автопоиск не находил хоста).
                Steamworks.SteamFriends.RequestFriendRichPresence(friend);
                if (Steamworks.SteamFriends.GetFriendGamePlayed(friend, out Steamworks.FriendGameInfo_t game) && game.m_gameID.AppID().m_AppId == 294100u)
                {
                    playing++;
                }
                string connect = Steamworks.SteamFriends.GetFriendRichPresence(friend, "connect") ?? "";
                if (connect.StartsWith("+rwmlwc_join ", StringComparison.Ordinal) && ulong.TryParse(connect.Substring(13).Trim(), out ulong id))
                {
                    host = id;
                }
            }
            if (steamHostId == 0 && playing != seenPlaying)
            {
                seenPlaying = playing; // сколько друзей в RimWorld — без имён и номеров
                Note($"entry: Steam friends in RimWorld: {playing}, hosting RWMLWC: {(host != 0 ? 1 : 0)}");
            }
            if (host != 0)
            {
                try
                {
                    return await RWMLWC.Client.Net.SteamNet.ConnectAsync(host, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }
                catch (Exception) when (attempt < (steamHostId != 0 ? 360 : 10)) // с явным номером ждём хоста до 30 минут
                {
                }
            }
            else if (attempt >= 360) // до 30 минут: хост может открыть сессию позже
            {
                throw new InvalidOperationException("no Steam friend hosts an RWMLWC session");
            }
            await System.Threading.Tasks.Task.Delay(5000).ConfigureAwait(false);
        }
    }
    private static readonly System.Diagnostics.Stopwatch entryClock = new System.Diagnostics.Stopwatch();

    /// <summary>В метке задан сервер, но не задан сейв: подключиться из главного меню через connectdelay секунд.</summary>
    public static void ScheduleEntryConnect(Config cfg)
    {
        entryConnect = cfg;
        entryClock.Restart();
        Note($"entry: will connect to {cfg.serverHost}:{cfg.serverPort} in {cfg.connectDelaySec} s without a loaded game");
    }

    private static Config? newWorldCfg;

    /// <summary>Раз в кадр в главном меню.</summary>
    public static void EntryFrame()
    {
        // Ключ newworld=1: сервер пуст и без мира — как кнопка «Создать новый мир» окна подключения, только мир
        // создаётся как «Быстрый тест» режима разработчика (без страниц выбора сценария).
        if (newWorldCfg != null && LockstepClient.CurrentState == LockstepClient.State.Off
            && LockstepClient.LastRejectReason == RWMLWC.Shared.Protocol.RejectReason.NoWorld && !LongEventHandler.AnyEventNowOrWaiting)
        {
            Config nw = newWorldCfg;
            newWorldCfg = null;
            Note("entry: server has no world (" + LockstepClient.LastReject + "): creating a new world, then connecting");
            RWMLWC.Client.Net.NetworkGameMenu.JoinServerAfterLoad("", nw.playerName, "", nw.serverHost!, nw.serverPort, nw.thumbprint);
            LongEventHandler.QueueLongEvent(() =>
            {
                Root_Play.SetupForQuickTestPlay();
                PageUtility.InitGameStart();
            }, "GeneratingMap", doAsynchronously: true, null);
            return;
        }
        Config? cfg = entryConnect;
        if (cfg == null || (cfg.serverHost == null && !cfg.steamAuto) || entryClock.ElapsedMilliseconds < cfg.connectDelaySec * 1000L)
        {
            return;
        }
        entryConnect = null;
        if (cfg.quit)
        {
            automationActive = true;
        }
        if (LockstepClient.CurrentState != LockstepClient.State.Off)
        {
            // Уже подключаемся сами: перезапуск со списком модов сессии (JoinMemory).
            Note("entry: already connecting (rejoin after restart), not connecting again");
            return;
        }
        if (cfg.steamAuto)
        {
            Note("entry: joining a Steam friend who hosts an RWMLWC session");
            LockstepClient.Connect(ConnectToHostingFriend(), "steam friend", cfg.playerName);
            return;
        }
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("newworld=1"))
        {
            newWorldCfg = cfg;
        }
        // Как кнопка окна подключения: код и имя запоминаются (после перезапуска со списком модов — вход сам).
        RWMLWC.Client.Net.JoinMemory.RememberServer(RWMLWC.Net.ConnectionCode.Format(cfg.serverHost!, cfg.serverPort, cfg.thumbprint), cfg.playerName);
        LockstepClient.Connect(cfg.serverHost!, cfg.serverPort, cfg.thumbprint, cfg.playerName);
    }

    public static void KeepRunning()
    {
        if (!LockstepClient.OwnsTicking)
        {
            SessionFrame(); // шаги сценариев без сессии (ui)
        }
        if (snapshotToApply != null)
        {
            byte[] data = snapshotToApply;
            snapshotToApply = null;
            try
            {
                Note("applying snapshot (" + data.Length + " bytes)");
                Maps.GameSnapshot.Apply(data);
            }
            catch (Exception ex)
            {
                Note("snapshot apply FAILED: " + ex);
            }
            return;
        }
        if (reloadPending)
        {
            reloadPending = false;
            string? save = reloadSave;
            reloadSave = null;
            if (save != null)
            {
                try
                {
                    // TST-054: тестовый сейв сделан без модов, со сборкой игра показала бы окно «моды не совпадают»
                // (а с частью модов его создание падает). Тест сравнивает клиенты между собой — загружаем сразу.
                GameDataSaveLoader.LoadGame(save);
                }
                catch (Exception ex)
                {
                    Note("queue: reload FAILED: " + ex);
                }
            }
            return;
        }
        if (automationActive && Current.Game != null && Find.TickManager.CurTimeSpeed == TimeSpeed.Paused && !TestPerf.HoldPause)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
        }
        WatchFreeze();
    }

    private static int watchTick = -1;
    private static int watchStill;
    private static bool watchNoteWritten;

    /// <summary>Сторож заморозки (T-076): тики не идут 300 кадров подряд — записать состояние.</summary>
    private static void WatchFreeze()
    {
        if (!automationActive || Current.Game == null || !LockstepClient.InSession)
        {
            return;
        }
        int t = Find.TickManager.TicksGame;
        if (t == watchTick)
        {
            watchStill++;
        }
        else
        {
            watchStill = 0;
            watchTick = t;
            watchNoteWritten = false;
        }
        if (watchStill >= 120 && watchStill % 30 == 0)
        {
            ClosePausingWindows();
        }
        if (watchStill == 300 && !watchNoteWritten)
        {
            watchNoteWritten = true;
            string top = Find.WindowStack.Windows.Count > 0 ? Find.WindowStack.Windows[Find.WindowStack.Windows.Count - 1].GetType().Name : "-";
            Note($"watchdog: no tick advance for 300 frames at tick {t}: speed={Find.TickManager.CurTimeSpeed}, paused={Find.TickManager.Paused}, topWindow={top}, windows={Find.WindowStack.Windows.Count}");
        }
    }

    /// <summary>
    /// TST-054: моды показывают окна, которые ставят игру на паузу (VEF спрашивает про каждую фракцию, которой нет
    /// в старом сейве). В сессии пауза одного останавливает всех; прогон без людей закрывает такие окна, пока тики стоят.
    /// </summary>
    private static void ClosePausingWindows()
    {
        for (int i = Find.WindowStack.Windows.Count - 1; i >= 0; i--)
        {
            Window w = Find.WindowStack.Windows[i];
            if (w.forcePause || w is Dialog_NodeTree || w is Dialog_MessageBox)
            {
                Note("watchdog: closing pausing window " + w.GetType().FullName);
                Find.WindowStack.TryRemove(w, doCloseSound: false);
            }
        }
    }

    // Вражеский рейд на первую карту: бой, генерация пешек, выстрелы.
    private static void ScenarioRaid()
    {
        Map map = Find.Maps[0];
        IncidentParms parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
        parms.points = 500f;
        parms.forced = true;
        bool ok = IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
        // С модами игра может не подобрать фракцию сама (коллекция 3848446320: faction=null) — по очереди враждебные
        // человеческие фракции, пешком с края карты, больше очков (порядок по номеру фракции — одинаков у всех).
        if (!ok)
        {
            foreach (Faction f in Find.FactionManager.AllFactionsListForReading
                .Where(f => !f.IsPlayer && !f.Hidden && !f.defeated && f.def.humanlikeFaction && f.HostileTo(Faction.OfPlayer) && f.def.pawnGroupMakers != null)
                .OrderBy(f => f.loadID))
            {
                IncidentParms p = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
                p.faction = f;
                p.points = 1000f;
                p.forced = true;
                p.raidStrategy = RaidStrategyDefOf.ImmediateAttack;
                p.raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn;
                ok = IncidentDefOf.RaidEnemy.Worker.TryExecute(p);
                if (ok) { parms = p; break; }
            }
        }
        Note("scenario raid: executed=" + ok + ", faction=" + (parms.faction != null ? parms.faction.Name : "null"));
    }

    // TST-072: рейд рассказчика не приходит на карту, чей владелец (выбравший режим отсутствия) не в сети.
    private static void ScenarioAbsenceRaid()
    {
        Map map = Find.Maps[0];
        RWMLWC.Client.Maps.AbsenceModes.Component?.SetDirect(map.uniqueID, RWMLWC.Client.Maps.AbsenceMode.Autopilot, 7);
        RWMLWC.Client.Maps.PlayerPresence.Component?.Apply(7, false);
        Note("absence-raid: offline owner, raid fired=" + FireRaidViaStoryteller(map));
        // Как рейд из задания (QuestPart_Incident): мимо рассказчика, прямо через IncidentWorker.
        Note("absence-raid: offline owner, quest-style raid executed=" + FireRaidDirect(map));
        RWMLWC.Client.Maps.PlayerPresence.Component?.Apply(7, true);
        Note("absence-raid: owner back, raid fired=" + FireRaidViaStoryteller(map));
    }

    // T-072: очки угроз карты отсутствующего владельца не растут вместе с богатством. Одно и то же зерно Rand
    // для каждого замера — сравнивается только зависимость от состояния карты. Только в сессии (вне её — как в игре).
    private static void ScenarioAbsencePoints()
    {
        Map map = Find.Maps[0];
        MapSimState? state = MapSimState.For(map);
        if (state == null || !LockstepClient.InSession)
        {
            Note("absence-points: needs a session and map state");
            return;
        }
        float Points()
        {
            Rand.PushState(12345);
            try { return StorytellerUtility.DefaultThreatPointsNow(map); }
            finally { Rand.PopState(); }
        }
        float before = Points();
        RWMLWC.Client.Maps.AbsenceModes.Component?.SetDirect(map.uniqueID, RWMLWC.Client.Maps.AbsenceMode.Autopilot, 7);
        RWMLWC.Client.Maps.PlayerPresence.Component?.Apply(7, false);
        RWMLWC.Client.Maps.AbsentThreatPoints.Update(map, state);
        float absent0 = Points();
        // +200 000 богатства: 40 стопок золота по 500 (в начале игры очки — у нижней границы, нужен заметный рост).
        for (int i = 0; i < 40; i++)
        {
            Thing gold = ThingMaker.MakeThing(ThingDefOf.Gold);
            gold.stackCount = gold.def.stackLimit;
            GenPlace.TryPlaceThing(gold, map.Center, map, ThingPlaceMode.Near);
        }
        map.wealthWatcher.ForceRecount();
        float absentRich = Points();
        RWMLWC.Client.Maps.PlayerPresence.Component?.Apply(7, true);
        RWMLWC.Client.Maps.AbsentThreatPoints.Update(map, state);
        float back = Points();
        Note($"absence-points: before {before:F1}, absent {absent0:F1}, absent after +gold {absentRich:F1}, owner back {back:F1}, wealth now {map.PlayerWealthForStoryteller:F0}");
        Note($"absence-points: frozen while absent={(System.Math.Abs(absentRich - absent0) < 0.01f)}, grows after return={(back > absentRich + 0.01f)}");
    }

    // T-073: «основать поселение» караваном из одного колониста — на соседней с колонией клетке (как самопроверка B)
    // или на клетке, которую игра считает подходящей для поселения. Без сервера — поведение самой игры.
    private static void ScenarioSettle(bool adjacent)
    {
        Map home = Find.Maps[0];
        Pawn? pawn = home.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (pawn == null)
        {
            Note("settle: no colonist");
            return;
        }
        RimWorld.Planet.PlanetTile tile = RimWorld.Planet.PlanetTile.Invalid;
        if (adjacent)
        {
            List<RimWorld.Planet.PlanetTile> neighbors = new List<RimWorld.Planet.PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(home.Tile, neighbors);
            tile = neighbors.OrderBy(t => t.tileId).FirstOrDefault(t => !Find.WorldObjects.AnyWorldObjectAt(t));
        }
        else
        {
            tile = RimWorld.Planet.TileFinder.RandomSettlementTileFor(Faction.OfPlayer);
        }
        string valid = tile.Valid ? RimWorld.Planet.TileFinder.IsValidTileForNewSettlement(tile).ToString() : "-";
        pawn.DeSpawn();
        RimWorld.Planet.Caravan caravan = RimWorld.Planet.CaravanMaker.MakeCaravan(new[] { pawn }, Faction.OfPlayer, tile, true);
        Note($"settle: caravan {caravan.ID} at tile {tile.tileId}, valid for settlement={valid}, adjacent={adjacent}");
        RimWorld.Planet.SettleInEmptyTileUtility.Settle(caravan);
        LongEventHandler.ExecuteWhenFinished(() =>
            Note($"settle: after long events: maps {Find.Maps.Count}, player settlements {Find.WorldObjects.Settlements.Count(s => s.Faction == Faction.OfPlayer)}, caravan alive={Find.WorldObjects.Caravans.Contains(caravan)}"));
    }

    private static RimWorld.Planet.PlanetTile settleTarget = RimWorld.Planet.PlanetTile.Invalid;

    private static RimWorld.Planet.Caravan? PlayerCaravan() =>
        Find.WorldObjects.Caravans.Where(c => c.Faction == Faction.OfPlayer).OrderBy(c => c.ID).FirstOrDefault();

    private static void SettleFormCaravan()
    {
        Map map = Find.Maps[0];
        Pawn? pawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
        if (pawn == null || !RCellFinder.TryFindClosestEdgeCellTo(pawn.Position, map, out IntVec3 exit))
        {
            Note("settle: no colonist or exit spot");
            return;
        }
        TransferableOneWay t = new TransferableOneWay();
        t.things.Add(pawn);
        t.AdjustTo(1);
        CaravanFormingUtility.StartFormingCaravan(new List<Pawn> { pawn }, new List<Pawn>(), Faction.OfPlayer, new List<TransferableOneWay> { t },
            pawn.Position, exit, map.Tile, RimWorld.Planet.PlanetTile.Invalid);
        Note($"settle: form caravan with {pawn.LabelShort}, sent={LockstepClient.PlayerCommandsSent}");
    }

    private static void SettleRoute()
    {
        RimWorld.Planet.Caravan c = PlayerCaravan()!;
        // Поселения нельзя ставить вплотную к колонии: ближайшая подходящая клетка в 4–8 переходах.
        if (!RimWorld.Planet.TileFinder.TryFindPassableTileWithTraversalDistance(c.Tile, 4, 8, out settleTarget,
                x => RimWorld.Planet.TileFinder.IsValidTileForNewSettlement(x)))
        {
            Note("settle: no valid tile within 8 steps");
            return;
        }
        c.pather.StartPath(settleTarget, null, true);
        Note($"settle: route caravan {c.ID} to tile {settleTarget.tileId}");
    }

    private static bool FireRaidDirect(Map map)
    {
        IncidentParms parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
        parms.points = 500f;
        parms.forced = true;
        return IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
    }

    private static bool FireRaidViaStoryteller(Map map)
    {
        IncidentParms parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
        parms.points = 500f;
        parms.forced = true;
        return Find.Storyteller.TryFire(new FiringIncident(IncidentDefOf.RaidEnemy, null, parms));
    }

    // TST-015, ч. 2: неестественная тьма (Anomaly) — яркость карты меняется в тике, шаг раньше брался из длительности кадра.
    private static void ScenarioDarkness()
    {
        Map map = Find.Maps[0];
        if (!ModsConfig.AnomalyActive || GameConditionDefOf.UnnaturalDarkness == null)
        {
            Note("scenario darkness: Anomaly is not active");
            return;
        }
        GameCondition condition = GameConditionMaker.MakeCondition(GameConditionDefOf.UnnaturalDarkness, 30000);
        map.gameConditionManager.RegisterCondition(condition);
        Note($"scenario darkness: registered {condition.def.defName} for {condition.Duration} ticks");
    }

    // Второе поселение игрока на случайной клетке: вторая карта с дикой природой, без колонистов.
    private static void ScenarioSecondMap(bool freeze)
    {
        PlanetTile tile = TileFinder.RandomSettlementTileFor(Faction.OfPlayer);
        if (!tile.Valid)
        {
            Note("scenario twomaps: no valid tile");
            return;
        }
        SettleUtility.AddNewHome(tile, Faction.OfPlayer);
        Map map = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(150, 1, 150), WorldObjectDefOf.Settlement);
        MapSimState? state = MapSimState.For(map);
        if (freeze && state != null)
        {
            state.frozen = true;
        }
        List<Map> maps = Find.Maps;
        Note($"scenario twomaps: tile={tile}, new map id={map.uniqueID}, frozen={freeze}, maps now={maps.Count}");
    }
}

/// <summary>Какие тестовые сценарии уже применены к этому миру (в сейве и снимке).</summary>
public sealed class TestScenarioState : GameComponent
{
    public List<string> applied = new List<string>();

    public TestScenarioState(Game game)
    {
    }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref applied, "rwmlwcTestScenarios", LookMode.Value);
        applied ??= new List<string>();
    }
}

/// <summary>
/// Выполняется один раз при запуске игры, когда загрузка модов завершена.
/// Если в файле-метке указан сейв, загружает его без участия человека.
/// </summary>
[StaticConstructorOnStartup]
public static class TestAutomationBoot
{
    static TestAutomationBoot()
    {
        try
        {
            TestAutomation.Config cfg = TestAutomation.Read();
            if (cfg.bumpIds > 0 && cfg.playerName == "c2")
            {
                // Диагностика T-076: только у c2, чтобы ID комнат разошлись с c1 с первой загрузки.
                DeterministicRegionIds.TestBump = cfg.bumpIds;
                TestAutomation.Note("regionids: test bump " + cfg.bumpIds + " enabled for this client");
            }
            if (cfg.armed && cfg.save == null && (cfg.serverHost != null || cfg.steamAuto))
            {
                TestAutomation.ScheduleEntryConnect(cfg);
                return;
            }
            if (!cfg.armed || cfg.save == null)
            {
                return;
            }
            string save = cfg.save;
            if (!File.Exists(GenFilePaths.FilePathForSavedGame(save)))
            {
                TestAutomation.Note("autoload: save not found: " + save);
                return;
            }
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                TestAutomation.Note("autoload: loading save '" + save + "'");
                // TST-054: тестовый сейв сделан без модов; со сборкой игра показала бы окно «моды не совпадают»
                // (а с частью модов его создание падает). Тест сравнивает клиенты между собой — загружаем сразу.
                GameDataSaveLoader.LoadGame(save);
            });
        }
        catch (Exception ex)
        {
            TestAutomation.Note("autoload FAILED: " + ex);
        }
    }
}
