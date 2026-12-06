using System;
using System.Collections.Generic;
using System.Linq;
using RWMLWC.Net;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;

namespace RWMLWC.Server;

/// <summary>Настройки сессии.</summary>
public sealed class SessionOptions
{
    /// <summary>Тик мира на старте сессии (пока задаётся вручную; из сейва — T-044).</summary>
    public int StartTick;

    /// <summary>Зерно сессии для <c>Welcome.SessionSeed</c>.</summary>
    public uint SessionSeed;

    /// <summary>Сколько ждать <c>Hello</c> после подключения.</summary>
    // 10 с не хватало: со сборкой из 260 модов игра после загрузки сейва ~30 с почти не отрисовывает кадры, и Hello
    // (собирается в кадре, после установки соединения) уходит позже — сервер закрывал соединение (тесты mechmode 04.12).
    public TimeSpan HelloTimeout = TimeSpan.FromSeconds(60);

    public int MaxPlayers = 8;

    /// <summary>Хранилище сейвов (T-044); null — сервер копии мира не хранит.</summary>
    public SaveStore? Store;

    /// <summary>Предел размера одного собираемого снимка мира.</summary>
    public long MaxSnapshotBytes = 512L * 1024 * 1024;

    /// <summary>Предел размера одного отчёта об ошибке (v8); больше — отброшен.</summary>
    public long MaxBugReportBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Выделенный сервер (T-058): мира в процессе нет ни у кого постоянно. Когда в сессии никого нет,
    /// часы встают на тик мира, с которым придёт первый игрок: копия на сервере или его сейв, если он новее.
    /// Игроку без мира, который входит в пустую сессию, сервер сам отдаёт сохранённую копию.
    /// </summary>
    public bool Dedicated;

    /// <summary>
    /// Автосохранение (T-065): раз в столько времени сервер просит отдающего прислать мир и сохраняет копию.
    /// null — выключено (сессия в игре хоста: у хоста свои сейвы).
    /// </summary>
    public TimeSpan? AutosaveInterval;

    /// <summary>
    /// Автосохранение по игровому времени: раз в столько тиков мира (60000 — игровые сутки). 0 — выключено.
    /// Работает вместе с <see cref="AutosaveInterval"/>: что наступит раньше. Сессия в игре хоста берёт оба из личных
    /// настроек хоста (окно настроек мода), выделенный сервер — из server.txt.
    /// </summary>
    public int AutosaveEveryTicks;

    /// <summary>
    /// Насколько часы сервера могут уйти вперёд от самого медленного игрока с миром (T-066). Где игрок, сервер знает
    /// по его хешам (раз в 60 тиков). 0 — без ограничения. Меньше отставание — быстрее исполняются команды,
    /// лечится расхождение и входит новичок.
    /// </summary>
    public int MaxLeadTicks;

    /// <summary>
    /// То же ограничение в реальном времени (v9): часы сервера не дальше от самого медленного, чем он проходит за
    /// столько миллисекунд при своей скорости (её сервер меряет сам). Со сборкой в сотни модов игра идёт ~20 тиков в
    /// секунду, и 180 тиков — это несколько секунд разницы между игроками (письма и сообщения приходят в разное
    /// время). 0 — только MaxLeadTicks. Не меньше MinLeadTicks.
    /// </summary>
    public int MaxLeadMs;

    /// <summary>Нижняя граница отрыва при MaxLeadMs, тиков: меньше — быстрый игрок стоит на каждой мелкой задержке.</summary>
    public int MinLeadTicks = 15;

    /// <summary>
    /// Белый список имён (T-067, без учёта регистра); null или пусто — пускать всех. Имя игрок задаёт сам, поэтому
    /// это защита от случайных людей, а не от того, кто знает имя из списка.
    /// </summary>
    public ISet<string>? AllowedNames;

    /// <summary>Где хранить игроков и права между перезапусками (T-071); null — не хранить (сессия в игре хоста).</summary>
    public SessionStateFile? State;

    /// <summary>Пароль сервера (T-068); null или пусто — без пароля.</summary>
    public string? Password;

    /// <summary>Сколько секунд длится общая пауза по тревоге (T-040), если позванный не вернётся раньше.</summary>
    public int AlarmSeconds = 45;

    /// <summary>Сколько ждать хеши остальных игроков, чтобы выбрать отдающего из большинства при расхождении.</summary>
    public TimeSpan MajorityWait = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Сессия сервера (T-013): рукопожатие, общие часы, правило меньшей скорости, общий порядок команд.
/// Однопоточная и без таймеров: хост вызывает <see cref="Pump"/> и <see cref="Advance"/> из одного цикла,
/// тесты — вручную. Поэтому поведение воспроизводимо.
/// </summary>
public sealed class Session
{
    /// <summary>
    /// Тиков в секунду на скорости 1; скорости 2..4 — базовые множители игры (<c>TickManager.TickRateMultiplier</c>): 3, 6, 15.
    /// Игра сама меняет множитель по обстановке: бой — принудительно 1x (<c>ForcedNormalSpeed</c>),
    /// «ничего не происходит» — 12x вместо 6x. Сервер этого не видит; учитывать это — дело клиента (T-014).
    /// </summary>
    public const int TicksPerSecondAtSpeed1 = 60;

    private static readonly int[] SpeedMultiplier = { 0, 1, 3, 6, 15 };

    /// <summary>Вид команды «общий снимок мира» (<see cref="ProtocolIds.RequestWorldSnapshotKind"/>).</summary>
    public const int RequestWorldSnapshotKind = ProtocolIds.RequestWorldSnapshotKind;

    /// <summary>Номер «игрока» самого сервера (чат из консоли, команды сервера).</summary>
    public const int ServerPlayerId = ProtocolIds.ServerPlayerId;

    private readonly SessionOptions _options;
    private readonly List<Pending> _pending = new();
    private readonly List<Player> _players = new();
    // Хеши по (карта, тик): игрок → Total. Нужны все, чтобы при расхождении найти большинство (T-066).
    private readonly Dictionary<(int map, int tick), Dictionary<int, ulong>> _hashes = new();
    private readonly Action<string> _log;
    // Права по картам (T-031). Номер игрока постоянен в сессии (возврат по имени), поэтому храним номера.
    private readonly SortedDictionary<int, MapRights> _maps = new();

    private sealed class MapRights
    {
        public int Owner;
        public readonly SortedDictionary<int, PermissionLevel> Grants = new();
        /// <summary>Права «управляющего» (T-042): действуют, пока владельца нет в сети; снимаются при его возвращении.</summary>
        public readonly HashSet<int> UntilReturn = new();
    }
    private int _nextPlayerId = 1;
    private long _nextSeq = 1;
    private double _tickAccumulator;
    private byte _lastSentSpeed = byte.MaxValue;

    public Session(SessionOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log ?? (_ => { });
        TickUpTo = options.StartTick;
        RestoreState();
        SaveCopy? latest = options.Store?.Latest;
        if (latest != null)
        {
            SaveWorldId = latest.WorldId;
            SaveTick = latest.Tick;
            WorldId = latest.WorldId;
        }
    }

    /// <summary>Мир сессии: из копии сервера или от первого игрока со своим сейвом; 0 — неизвестен.</summary>
    public ulong WorldId { get; private set; }

    /// <summary>Мир последней копии на сервере; 0 — копии нет.</summary>
    public ulong SaveWorldId { get; private set; }

    /// <summary>Тик последней копии на сервере; 0 — копии нет.</summary>
    public int SaveTick { get; private set; }

    // Сборка снимков мира из кусков: (игрок, номер снимка) → куски.
    private readonly Dictionary<(int player, int snapshot), SnapshotAssembly> _assemblies = new();

    private sealed class SnapshotAssembly
    {
        public required int Tick;
        public required byte[]?[] Chunks;
        public long Bytes;
        public int Received;
    }

    /// <summary>
    /// Клиентам разрешено дотикать до этого тика включительно. Растёт только вперёд; исключение —
    /// пустая выделенная сессия, где часы встают на тик мира следующего игрока (T-058).
    /// Команда, принятая сейчас, исполняется после тика <see cref="TickUpTo"/>.
    /// </summary>
    public int TickUpTo { get; private set; }

    /// <summary>Общая скорость: 0 — пауза, 1..4.</summary>
    public byte Speed { get; private set; }

    public IReadOnlyList<Player> Players => _players;

    /// <summary>Обнаружено расхождение хешей карты между игроками (T-034 будет на это реагировать).</summary>
    public event Action<MapHashMessage, int, MapHashMessage, int>? Desync;

    public sealed class Player
    {
        internal Player(int id, string name, IConnection connection)
        {
            Id = id;
            Name = name;
            Connection = connection;
        }

        public int Id { get; }
        public string Name { get; }
        public IConnection Connection { get; internal set; }
        public bool Online => Connection.IsOpen;

        /// <summary>Скорость, выбранная игроком. Новый игрок держит паузу, пока не пришлёт <c>SpeedRequest</c>.</summary>
        public byte RequestedSpeed { get; internal set; }
        /// <summary>Пауза от окна у этого игрока (служебная просьба 0): выбор скорости другими её не снимает.</summary>
        internal bool WindowPause { get; set; }

        /// <summary>Мир и тик локальной копии сейва, о которых игрок сообщил в <c>Hello</c>.</summary>
        public ulong SaveWorldId { get; internal set; }
        public int SaveTick { get; internal set; }

        /// <summary>Когда (часы сессии, мс) игрок писал в чат в последнем окне — для ограничения частоты.</summary>
        internal Queue<double> ChatTimes { get; } = new();

        /// <summary>
        /// У игрока загружен мир сессии: вошёл со своим сейвом на тике сервера или подтвердил снимок
        /// (<c>SnapshotApplied</c>). Только такой может отдавать мир другим.
        /// </summary>
        public bool HasWorld { get; internal set; }

        /// <summary>Последний общий снимок, который игрок применил (v13: основа разницы); 0 — не было.</summary>
        public int LastSnapshotId { get; internal set; }

        /// <summary>До какого тика игрок точно дошёл: Welcome с миром, SnapshotApplied, последний присланный хеш.</summary>
        public int LastTick { get; internal set; }

        /// <summary>Игрок в сети, но отошёл (v6, T-040): его выбор скорости не учитывается.</summary>
        public bool Idle { get; internal set; }

        /// <summary>v23: занят долгой операцией вне симуляции (карта мира) — часы сессии его не ждут.</summary>
        public bool Busy { get; internal set; }

        /// <summary>Цвет 0xRRGGBB (v5); 0 — не выбран. Сохраняется при переподключении, как имя.</summary>
        public int Color { get; internal set; } = PlayerColors.None;

        /// <summary>Когда (часы сессии, мс) пересылались курсоры игрока за последнюю секунду — для ограничения частоты.</summary>
        internal Queue<double> CursorTimes { get; } = new();
        internal Queue<double> PingTimes { get; } = new();
    }

    private sealed class Pending
    {
        public required IConnection Connection;
        public TimeSpan Waited;
    }

    /// <summary>Новое подключение: ждём от него <c>Hello</c>.</summary>
    public void Accept(IConnection connection) => _pending.Add(new Pending { Connection = connection });

    /// <summary>Обработать всё, что пришло. Вызывать часто (каждые ~10 мс).</summary>
    public void Pump()
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            Pending p = _pending[i];
            if (!p.Connection.IsOpen) { _pending.RemoveAt(i); continue; }
            if (!p.Connection.TryReceive(out Message m)) continue;
            _pending.RemoveAt(i);
            if (m is HelloMessage hello) Handshake(p.Connection, hello);
            else p.Connection.Close("первым сообщением ожидался Hello, пришёл " + m.Type);
        }

        // Игроки обрабатываются по возрастанию номера, сообщения каждого — по порядку прихода.
        foreach (Player player in _players)
        {
            while (player.Online && player.Connection.TryReceive(out Message m))
                Handle(player, m);
        }

        BroadcastPlayersIfChanged();
        CheckSnapshotSender();
        AnnouncePresence();
        TryResolveResync();
        UpdateSpeed();
    }

    // Что последним объявлено в общем порядке командой 102 (T-032): игрок → в сети.
    private readonly Dictionary<int, bool> _announcedOnline = new();

    /// <summary>
    /// «Игрок в сети / не в сети» как состояние игры (T-032): служебная команда 102 в общем порядке, когда
    /// присутствие игрока изменилось (вход, возврат, уход, вылет по таймауту). Возвращение владельца снимает
    /// права «управляющих» на его картах (T-042).
    /// </summary>
    private void AnnouncePresence()
    {
        foreach (Player p in _players)
        {
            bool online = p.Online;
            if (_announcedOnline.TryGetValue(p.Id, out bool was) && was == online) continue;
            _announcedOnline[p.Id] = online;
            Broadcast(new CommandOrderedMessage
            {
                Seq = _nextSeq++,
                Tick = TickUpTo,
                PlayerId = ServerPlayerId,
                MapId = ProtocolIds.WorldMapId,
                Kind = ProtocolIds.PlayerPresenceKind,
                Payload = PlayerPresence.Encode(p.Id, online),
            });
            _log($"игрок {p.Id} «{p.Name}» {(online ? "в сети" : "не в сети")} — с тика {TickUpTo} для всех");
            if (online) DropManagersOf(p.Id);
        }
    }

    /// <summary>Владелец вернулся — права «до моего возвращения» на его картах снимаются (T-042).</summary>
    private void DropManagersOf(int ownerId)
    {
        bool changed = false;
        foreach (var (mapId, rights) in _maps)
        {
            if (rights.Owner != ownerId || rights.UntilReturn.Count == 0) continue;
            foreach (int pid in rights.UntilReturn) rights.Grants.Remove(pid);
            _log($"карта {mapId}: владелец вернулся, права управляющих сняты ({string.Join(", ", rights.UntilReturn)})");
            rights.UntilReturn.Clear();
            changed = true;
        }
        if (changed)
        {
            SaveState();
            Broadcast(BuildPermissions());
        }
    }

    /// <summary>Восстановить игроков (не в сети) и права карт с диска (T-071).</summary>
    private void RestoreState()
    {
        SessionStateFile.Data? data;
        try
        {
            data = _options.State?.Load();
        }
        catch (Exception e)
        {
            _log("ВНИМАНИЕ: состояние сессии не прочитано (" + e.Message + "), начинаю с пустого");
            return;
        }
        if (data == null) return;
        if (data.ModListHash is ulong modHash)
        {
            _modListHash = modHash;
            _modIds = data.ModIds is { Count: > 0 } ids ? new List<string>(ids) : null;
        }
        _configOwner = data.ConfigOwner;
        if (_configOwner != null)
        {
            try
            {
                byte[]? packed = _options.State?.LoadBlob(ConfigsFile);
                _configs = packed != null ? ModConfigPack.Unpack(packed) : null;
            }
            catch (Exception e)
            {
                _log("ВНИМАНИЕ: настройки модов хозяина не прочитаны: " + e.Message);
                _configs = null;
            }
            if (_configs == null) _configOwner = null;
        }
        foreach (SessionStateFile.PlayerRecord r in data.Players)
            _players.Add(new Player(r.Id, r.Name, OfflineConnection.Instance) { Color = r.Color });
        _nextPlayerId = Math.Max(data.NextPlayerId, _players.Count == 0 ? 1 : _players.Max(p => p.Id) + 1);
        foreach (SessionStateFile.MapRecord m in data.Maps)
        {
            var rights = new MapRights { Owner = m.Owner };
            foreach (SessionStateFile.GrantRecord g in m.Grants)
            {
                rights.Grants[g.PlayerId] = g.Level;
                if (g.UntilReturn) rights.UntilReturn.Add(g.PlayerId);
            }
            _maps[m.MapId] = rights;
        }
        _log($"состояние сессии восстановлено: игроков {_players.Count}, карт с владельцем {_maps.Count}");
    }

    private void SaveState()
    {
        if (_options.State == null) return;
        var data = new SessionStateFile.Data { NextPlayerId = _nextPlayerId, ModListHash = _modListHash, ModIds = _modIds, ConfigOwner = _configOwner };
        foreach (Player p in _players) data.Players.Add(new SessionStateFile.PlayerRecord { Id = p.Id, Name = p.Name, Color = p.Color });
        foreach (var (mapId, rights) in _maps)
        {
            var m = new SessionStateFile.MapRecord { MapId = mapId, Owner = rights.Owner };
            foreach (var (pid, level) in rights.Grants)
                m.Grants.Add(new SessionStateFile.GrantRecord { PlayerId = pid, Level = level, UntilReturn = rights.UntilReturn.Contains(pid) });
            data.Maps.Add(m);
        }
        try
        {
            _options.State.Save(data);
        }
        catch (Exception e)
        {
            _log("ВНИМАНИЕ: состояние сессии не сохранено: " + e.Message);
        }
    }

    // Часы сессии (сумма elapsed из Advance) — для пинга и ограничения чата.
    private double _clockMs;

    // Скорость часов (тиков в секунду реального времени) за последние ~2 с — для MaxLeadMs.
    private readonly Queue<(double ms, int tick)> _rateSamples = new();

    /// <summary>Сколько тиков часы прошли за последние ~2 с реального времени, в пересчёте на секунду.</summary>
    private double ClockRate()
    {
        _rateSamples.Enqueue((_clockMs, TickUpTo));
        while (_rateSamples.Count > 2 && _clockMs - _rateSamples.Peek().ms > 2000) _rateSamples.Dequeue();
        (double ms, int tick) first = _rateSamples.Peek();
        double span = _clockMs - first.ms;
        return span < 250 ? -1 : (TickUpTo - first.tick) * 1000.0 / span;
    }

    /// <summary>Допустимый отрыв часов от самого медленного игрока сейчас, тиков.</summary>
    internal int EffectiveLead(double rate)
    {
        int lead = _options.MaxLeadTicks;
        if (_options.MaxLeadMs > 0)
        {
            // Пока скорость не измерена (начало, пауза) — номинальная скорость игры.
            double tps = rate >= 0 ? rate : TicksPerSecondAtSpeed1 * SpeedMultiplier[Math.Max(Speed, (byte)1)];
            int byTime = Math.Max(_options.MinLeadTicks, (int)Math.Ceiling(tps * _options.MaxLeadMs / 1000.0));
            lead = lead > 0 ? Math.Min(lead, byTime) : byTime;
        }
        return lead;
    }
    private double _lastPingMs;
    private double _lastPlayersRefreshMs;
    private string _lastPings = "";

    // Состав, разосланный последним: номер и «в сети» каждого игрока. Уход замечается здесь же, в Pump.
    private string _lastRoster = "";

    private bool BroadcastPlayersIfChanged()
    {
        string roster = string.Join(",", _players.Select(p => (p.Online ? p.Id.ToString() : "-" + p.Id) + ":" + p.Color + (p.Idle ? "i" : "")));
        if (roster == _lastRoster) return false;
        _lastRoster = roster;
        Broadcast(BuildPlayers());
        return true;
    }

    /// <summary>Игрок, которого сейчас ждут часы (самый медленный упёрся в отрыв); 0 — никого.</summary>
    private int _clockHolder;

    /// <summary>Последняя измеренная скорость часов, тиков/с (-1 — не измерена).</summary>
    private double _lastRate = -1;

    /// <summary>Насколько игрок отстаёт от часов, мс игры; -1 — не в сети, без мира или скорость неизвестна.</summary>
    private int BehindMs(Player p)
    {
        if (!p.Online || !p.HasWorld) return -1;
        double tps = _lastRate > 0 ? _lastRate : TicksPerSecondAtSpeed1 * SpeedMultiplier[Math.Max(Speed, (byte)1)];
        return (int)Math.Min(int.MaxValue, Math.Max(0, TickUpTo - p.LastTick) * 1000.0 / tps);
    }

    /// <summary>
    /// Разрешение тикать рассылается не чаще раза в столько мс (кроме смены скорости). Было — каждый проход (10 мс):
    /// по сообщению на игрока 100 раз в секунду. Клиент держит запас ~60 мс (ровный темп), этого хватает.
    /// </summary>
    public const int TickBroadcastMs = 30;
    private double _lastTickSentMs = double.NegativeInfinity;
    private int _lastSentTickUpTo = int.MinValue;

    private PlayersMessage BuildPlayers()
    {
        var msg = new PlayersMessage();
        foreach (Player p in _players)
            msg.Players.Add(new PlayerInfo(p.Id, p.Name, p.Online, p.Online ? p.Connection.RoundTripMs : -1, p.Color, p.Online && p.Idle,
                BehindMs(p), p.Online && p.Id == _clockHolder));
        return msg;
    }

    /// <summary>Продвинуть общие часы на прошедшее реальное время и разослать разрешение тикать.</summary>
    public void Advance(TimeSpan elapsed)
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            _pending[i].Waited += elapsed;
            if (_pending[i].Waited > _options.HelloTimeout)
            {
                _pending[i].Connection.Close("нет Hello за " + _options.HelloTimeout.TotalSeconds + " с");
                _pending.RemoveAt(i);
            }
        }

        _clockMs += elapsed.TotalMilliseconds;
        TryResolveResync();
        Autosave();
        if (_clockMs - _lastPingMs >= ProtocolLimits.PingIntervalMs)
        {
            _lastPingMs = _clockMs;
            foreach (Player p in _players)
                if (p.Online) p.Connection.SendPing();
        }
        if (_clockMs - _lastPlayersRefreshMs >= ProtocolLimits.PlayersRefreshMs)
        {
            _lastPlayersRefreshMs = _clockMs;
            // v13: и отставание (с шагом 250 мс), и кого ждут часы.
            string pings = string.Join(",", _players.Select(p => p.Online ? p.Connection.RoundTripMs + "/" + BehindMs(p) / 250 : "-1")) + "|" + _clockHolder;
            if (pings != _lastPings)
            {
                _lastPings = pings;
                Broadcast(BuildPlayers());
            }
        }

        UpdateSpeed();
        int before = TickUpTo;
        if (Speed > 0)
        {
            _tickAccumulator += elapsed.TotalSeconds * TicksPerSecondAtSpeed1 * SpeedMultiplier[Speed];
            int whole = (int)Math.Floor(_tickAccumulator);
            _tickAccumulator -= whole;
            int target = TickUpTo + whole;
            // Не уходить вперёд от самого медленного игрока с миром больше чем на MaxLeadTicks (T-066) / MaxLeadMs.
            _lastRate = ClockRate();
            int maxLead = EffectiveLead(_lastRate);
            _clockHolder = 0;
            if (maxLead > 0)
            {
                int slowest = int.MaxValue;
                Player? slowestPlayer = null;
                foreach (Player p in _players)
                    if (p.Online && p.HasWorld && !p.Busy && p.LastTick < slowest) { slowest = p.LastTick; slowestPlayer = p; }
                if (slowest != int.MaxValue && target > slowest + maxLead)
                {
                    target = Math.Max(TickUpTo, slowest + maxLead);
                    _tickAccumulator = 0; // не копим «долг»: после отставания часы не рвутся вперёд
                    _clockHolder = slowestPlayer?.Id ?? 0;
                }
            }
            TickUpTo = target;
        }
        if (Speed == 0) _clockHolder = 0;
        if (Speed != _lastSentSpeed || (TickUpTo != _lastSentTickUpTo && _clockMs - _lastTickSentMs >= TickBroadcastMs))
        {
            _lastSentSpeed = Speed;
            _lastSentTickUpTo = TickUpTo;
            _lastTickSentMs = _clockMs;
            Broadcast(new TickMessage { TickUpTo = TickUpTo, Speed = Speed });
        }
    }

    /// <summary>Адрес клиента без порта и пометок задержки: Steam ID, IP (v4/v6) или имя соединения в памяти.</summary>
    public static bool SameClientAddress(string a, string b)
    {
        static string Host(string r)
        {
            int note = r.IndexOf(" (", StringComparison.Ordinal);
            if (note >= 0) r = r.Substring(0, note);
            if (r.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                // «steam:friend-<хеш SteamID>#<номер соединения>»: номер у каждого соединения свой, игрока определяет хеш.
                int hash = r.IndexOf('#');
                string id = hash > 0 ? r.Substring(0, hash) : r;
                return id == "steam:friend" ? "" : id; // старый вид без хеша — не узнаём
            }
            if (r.StartsWith("mem:", StringComparison.Ordinal)) return r;
            foreach (string scheme in new[] { "quic:", "tcp:" })
                if (r.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) { r = r.Substring(scheme.Length); break; }
            int bracket = r.LastIndexOf(']');
            if (r.StartsWith("[", StringComparison.Ordinal) && bracket > 0) return r.Substring(1, bracket - 1);
            int colon = r.LastIndexOf(':');
            return colon > 0 && r.IndexOf(':') == colon ? r.Substring(0, colon) : r;
        }
        string ha = Host(a), hb = Host(b);
        return ha.Length > 0 && string.Equals(ha, hb, StringComparison.OrdinalIgnoreCase);
    }

    private void Handshake(IConnection connection, HelloMessage hello)
    {
        string? reject = null;
        RejectReason reason = RejectReason.Other;
        byte[]? configReject = null;
        Player? first = _players.FirstOrDefault();
        if (!ProtocolInfo.IsCompatible(hello.ProtocolVersion))
            (reason, reject) = (RejectReason.ProtocolMismatch, $"версия протокола клиента {hello.ProtocolVersion}, сервера {ProtocolInfo.ProtocolVersion}");
        else if (hello.ModId != ProtocolInfo.ModId)
            (reason, reject) = (RejectReason.ModMismatch, "чужой мод: " + hello.ModId);
        else if (!string.IsNullOrEmpty(_options.Password) && !PasswordMatches(hello.Password, _options.Password))
            (reason, reject) = (RejectReason.WrongPassword, string.IsNullOrEmpty(hello.Password) ? "на сервере пароль — укажите его" : "неверный пароль");
        else if (hello.PlayerName != null && hello.PlayerName.Trim().Length > 32)
            (reason, reject) = (RejectReason.Other, "имя игрока длиннее 32 символов");
        else if (string.IsNullOrWhiteSpace(hello.PlayerName))
            (reason, reject) = (RejectReason.Other, "пустое имя игрока");
        else if (_options.AllowedNames is { Count: > 0 } allowed && !allowed.Contains(hello.PlayerName.Trim()))
            (reason, reject) = (RejectReason.Other, $"имени «{hello.PlayerName}» нет в списке игроков этого сервера");
        else if (_gameVersion != null && hello.GameVersion != _gameVersion)
            (reason, reject) = (RejectReason.GameVersionMismatch, $"версия игры {hello.GameVersion}, в сессии {_gameVersion}");
        // Игра 04.12 на троих: у HS была 0.0.24, у остальных 0.0.25 (протокол один) — десинки, которых у
        // игроков с одной версией нет. Версия сессии — от первого вошедшего, как версия игры.
        else if (_modVersion != null && hello.ModVersion != _modVersion)
            (reason, reject) = (RejectReason.ModVersionMismatch, $"версия RWMLWC {hello.ModVersion}, в сессии {_modVersion} — поставьте {_modVersion}");
        else if (_modListHash != null && hello.ModListHash != _modListHash)
        {
            reason = RejectReason.ModListMismatch;
            reject = "список модов отличается от сессии";
            if (_modIds != null && hello.ModIds.Count > 0)
            {
                string summary = ModListDiff.Compare(_modIds, hello.ModIds).Summary();
                if (summary.Length > 0) reject += " (" + summary + ")";
            }
        }
        else if (!hello.AcceptConfigDiff && ConfigDiffFor(hello) is { Count: > 0 } configDiff)
        {
            reason = RejectReason.ModConfigMismatch;
            reject = $"моды и порядок совпадают, но настройки модов отличаются от настроек хозяина ({configDiff.Count})";
            // В журнал сервера — какие файлы (окно у игрока их и так перечисляет): разбирать разовые отказы.
            _log($"настройки, отличающиеся у {hello.PlayerName}: {string.Join(", ", configDiff.Take(8).Select(f => f.name))}{(configDiff.Count > 8 ? ", …" : "")}");
            configReject = ModConfigPack.Pack(configDiff);
        }

        Player? existing = _players.FirstOrDefault(p => p.Name == hello.PlayerName);
        // Тот же игрок вернулся с того же адреса (Steam ID или IP), а прежнее соединение сервер ещё не счёл оборванным
        // (обрыв замечается не сразу): прежнее закрывается, игрок входит под своим номером. Жалоба 03.12: «после вылета
        // или перехоста пишет "такой игрок уже есть на сервере"».
        if (reject == null && existing != null && existing.Online && SameClientAddress(existing.Connection.Remote, connection.Remote))
        {
            _log($"«{hello.PlayerName}» входит снова с того же адреса ({connection.Remote}) — прежнее соединение ({existing.Connection.Remote}) закрыто");
            existing.Connection.Close("тот же игрок переподключился");
        }
        if (reject == null && existing != null && existing.Online)
            (reason, reject) = (RejectReason.NameTaken, "игрок с таким именем уже в сессии");
        if (reject == null && existing == null && _players.Count(p => p.Online) >= _options.MaxPlayers)
            (reason, reject) = (RejectReason.ServerFull, "сервер заполнен");

        if (reject != null)
        {
            _log($"отказ {connection.Remote} ({hello.PlayerName}): {reject}");
            var rejectMessage = new RejectMessage { Reason = reason, Detail = reject };
            // Список сессии — чтобы клиент мог поставить такой же и перезапустить игру.
            if (reason == RejectReason.ModListMismatch && _modIds != null) rejectMessage.ModIds = _modIds;
            if (configReject != null) rejectMessage.ModConfigs = configReject;
            connection.Send(rejectMessage);
            connection.Close("отказ: " + reject);
            return;
        }

        // Выделенный сервер, сессия пуста: выбрать тик мира до Welcome (до создания игрока — он ещё не в сети).
        if (_options.Dedicated && !_players.Any(p => p.Online))
        {
            string? why = AlignEmptySession(hello);
            if (why != null)
            {
                _log($"отказ {connection.Remote} ({hello.PlayerName}): {why}");
                connection.Send(new RejectMessage { Reason = RejectReason.NoWorld, Detail = why });
                connection.Close("отказ: " + why);
                return;
            }
        }

        _gameVersion ??= hello.GameVersion;
        _modVersion ??= hello.ModVersion;
        if (_modListHash == null)
        {
            _modListHash = hello.ModListHash;
            _modIds = hello.ModIds.Count > 0 ? new List<string>(hello.ModIds) : null;
            _log($"список модов сессии — от «{hello.PlayerName}»: модов {hello.ModIds.Count}");
            SaveState();
        }
        TakeOwnerConfigs(hello);

        Player player;
        if (existing != null)
        {
            // Возврат того же игрока: тот же номер. Догон пропущенного — T-045.
            existing.Connection = connection;
            existing.RequestedSpeed = 0;
            existing.Idle = false;
            existing.Busy = false;
            player = existing;
            _log($"вернулся игрок {player.Id} «{player.Name}» ({connection.Remote})");
        }
        else
        {
            player = new Player(_nextPlayerId++, hello.PlayerName, connection);
            _players.Add(player);
            SaveState();
            _log($"вошёл игрок {player.Id} «{player.Name}» ({connection.Remote})");
        }

        player.SaveWorldId = hello.SaveWorldId;
        player.SaveTick = hello.SaveTick;
        // Мир есть, если сейв на тике сервера (иначе клиент сейчас попросит снимок).
        player.HasWorld = hello.SaveWorldId != 0 && hello.SaveTick == TickUpTo;
        player.LastTick = TickUpTo;
        if (player.HasWorld && WorldId == 0) WorldId = hello.SaveWorldId;
        connection.Send(new WelcomeMessage
        {
            PlayerId = player.Id,
            ServerTick = TickUpTo,
            SessionSeed = _options.SessionSeed,
            SaveWorldId = SaveWorldId,
            SaveTick = SaveTick,
        });
        connection.Send(BuildPermissions());
        // Состав: всем в сети, включая нового (он идёт сразу после Welcome и Permissions). Если игрок вернулся
        // раньше, чем сервер заметил его уход, состав не изменился — тогда только ему.
        if (!BroadcastPlayersIfChanged()) connection.Send(BuildPlayers());
        CheckSaveVersion(player);
        // Новому игроку — текущее разрешение, остальным — новая скорость (новый игрок держит паузу).
        connection.Send(new TickMessage { TickUpTo = TickUpTo, Speed = Speed });
        UpdateSpeed();
    }

    private string? _gameVersion;
    private string? _modVersion;
    // Скорость, которую последней выбрал игрок (v12); null — ещё никто не выбирал.
    private byte? _chosenSpeed;
    private ulong? _modListHash;
    // Список модов сессии (порядок загрузки); null — игрок с первым входом не прислал его (старый клиент).
    private List<string>? _modIds;

    // Настройки модов сессии: их хозяин (имя игрока, задавшего список модов) и его файлы. Хозяин при каждом входе
    // обновляет их своими; остальные при разнице получают отказ с нужными файлами (v11).
    private string? _configOwner;
    private List<(string name, byte[]? content)>? _configs;
    private const string ConfigsFile = "mod-configs.bin";

    /// <summary>Хозяин настроек модов сессии; null — не задан.</summary>
    public string? ConfigOwner => _configOwner;

    private List<(string name, byte[]? content)>? ConfigDiffFor(HelloMessage hello)
    {
        if (_configs == null || _configOwner == null || hello.PlayerName.Trim() == _configOwner || hello.ModConfigs.Length == 0) return null;
        try
        {
            return ModConfigPack.Diff(_configs, ModConfigPack.Unpack(hello.ModConfigs));
        }
        catch (Exception e)
        {
            _log($"настройки модов от «{hello.PlayerName}» не разобраны: {e.Message}");
            return null;
        }
    }

    // Первый вошедший (тот, кто задал список модов) становится хозяином настроек; хозяин при входе обновляет их.
    private void TakeOwnerConfigs(HelloMessage hello)
    {
        if (hello.ModConfigs.Length == 0) return;
        string name = hello.PlayerName.Trim();
        if (_configOwner != null && _configOwner != name) return;
        try
        {
            _configs = ModConfigPack.Unpack(hello.ModConfigs);
        }
        catch (Exception e)
        {
            _log($"настройки модов от «{name}» не разобраны: {e.Message}");
            return;
        }
        bool first = _configOwner == null;
        _configOwner = name;
        SaveConfigs(hello.ModConfigs);
        SaveState();
        _log(first ? $"настройки модов сессии — от «{name}»: файлов {_configs.Count}" : $"настройки модов хозяина «{name}» обновлены: файлов {_configs.Count}");
    }

    private void SaveConfigs(byte[]? packed = null)
    {
        try
        {
            _options.State?.SaveBlob(ConfigsFile, packed);
        }
        catch (Exception e)
        {
            _log("ВНИМАНИЕ: настройки модов хозяина не сохранены: " + e.Message);
        }
    }

    /// <summary>Список модов сессии: моды и хеш; null — ещё не задан (задаёт первый вошедший).</summary>
    public (ulong Hash, IReadOnlyList<string>? Ids)? ModList => _modListHash is ulong h ? (h, _modIds) : null;

    /// <summary>
    /// Забыть список модов сессии (команда сервера «mods reset»): его задаст следующий вошедший. Нужен, когда
    /// моды сессии меняют намеренно. Игроков в сети это не трогает.
    /// </summary>
    public void ResetModList()
    {
        _modListHash = null;
        _modIds = null;
        _configOwner = null;
        _configs = null;
        SaveConfigs();
        SaveState();
        _log("список модов сессии сброшен: его задаст следующий вошедший");
    }

    private void Handle(Player player, Message m)
    {
        switch (m)
        {
            case CommandMessage c:
                // Уровень прав присылает клиент; изменённый клиент мог бы прислать «не нужно ничего». Для известных видов
                // команд сервер поднимает его до своего минимума (номера видов не переиспользуются — Client CommandKinds).
                if (MinRequired.TryGetValue(c.Kind, out PermissionLevel floor) && c.Required < floor) c.Required = floor;
                PermissionLevel had = LevelOf(player.Id, c.MapId);
                if (had < c.Required)
                {
                    _log($"отклонена команда игрока {player.Id} #{c.ClientSeq} на карте {c.MapId}: нужно {c.Required}, есть {had}");
                    player.Connection.Send(new CommandRejectedMessage { ClientSeq = c.ClientSeq, MapId = c.MapId, Required = c.Required, Had = had });
                    break;
                }
                // Исполняется всеми после тика TickUpTo: ни один клиент ещё не ушёл дальше него,
                // а Tick с большим номером будет разослан только после этой команды.
                if (c.Kind == ProtocolIds.SaveWorldSnapshotKind)
                {
                    _log($"игрок {player.Id}: команда сохранения мира — только от сервера, отброшена");
                    break;
                }
                if (c.Kind == RequestWorldSnapshotKind)
                {
                    OrderWorldSnapshot(player, c.ClientSeq, "просьба игрока " + player.Id);
                    break;
                }
                if (c.Kind == ProtocolIds.ShareWorldKind)
                {
                    // v19: игрок изменил мир вне симуляции (редактор пешек) — все берут его мир.
                    if (player.HasWorld) OrderWorldSnapshot(null, 0, $"игрок {player.Id} раздаёт свой мир (правка вне симуляции)", new HashSet<int> { player.Id });
                    break;
                }
                Broadcast(new CommandOrderedMessage
                {
                    Seq = _nextSeq++,
                    Tick = TickUpTo,
                    PlayerId = player.Id,
                    ClientSeq = c.ClientSeq,
                    MapId = c.MapId,
                    Kind = c.Kind,
                    Payload = c.Payload,
                });
                break;

            case MapClaimMessage claim:
                Claim(player, claim.MapId);
                break;

            case GrantPermissionMessage grant:
                Grant(player, grant);
                break;

            case SnapshotAppliedMessage applied:
                // Поток «снимок → все загружают → все подтвердили → тики дальше» — T-032/T-034/T-045.
                _log($"игрок {player.Id}: снимок {applied.SnapshotId} применён, тик {applied.Tick}");
                player.HasWorld = true;
                player.LastTick = Math.Max(player.LastTick, applied.Tick);
                player.LastSnapshotId = applied.SnapshotId;
                break;

            case SpeedRequestMessage s:
            {
                byte speed = Math.Min(s.Speed, (byte)4);
                if (s.Explicit)
                {
                    // Игрок сам выбрал скорость (v12): она — всем. Раньше бралась наименьшая из выбранных, и
                    // ни один игрок не мог ускорить игру, пока другой стоял на меньшей скорости.
                    _chosenSpeed = speed;
                    player.WindowPause = false;
                    foreach (Player p in _players)
                        if (!p.WindowPause) p.RequestedSpeed = speed;
                    _log($"скорость {speed} — выбрал игрок {player.Id}");
                }
                else if (speed == 0)
                {
                    player.WindowPause = true; // окно у этого игрока (торговля и т. п.): пауза, пока он его не закроет
                    player.RequestedSpeed = 0;
                }
                else
                {
                    player.WindowPause = false;
                    player.RequestedSpeed = _chosenSpeed ?? speed; // возврат — к общей выбранной скорости
                }
                UpdateSpeed();
                break;
            }

            case MapHashMessage h:
                CompareHash(player, h);
                break;

            case TickAckMessage ack:
                if (ack.Tick > player.LastTick && ack.Tick <= TickUpTo) player.LastTick = ack.Tick;
                break;

            case ChatMessage chat:
                Chat(player, chat.Text);
                break;

            case ChooseColorMessage choose:
                ChooseColor(player, choose.Color);
                break;

            case CursorMessage cursor:
                ForwardCursor(player, cursor);
                break;

            case MapPingMessage ping:
                ForwardPing(player, ping);
                break;

            case PlayerStateMessage state:
                if (player.Busy != state.Busy)
                {
                    player.Busy = state.Busy;
                    _log($"игрок {player.Id} «{player.Name}» {(state.Busy ? "занят (карта мира), часы его не ждут" : "снова тикает")}");
                }
                if (player.Idle != state.Idle)
                {
                    player.Idle = state.Idle;
                    _log($"игрок {player.Id} «{player.Name}» {(state.Idle ? "отошёл" : "вернулся")}");
                    BroadcastPlayersIfChanged();
                    if (!state.Idle) EndAlarmIfAnswered();
                    UpdateSpeed();
                }
                break;

            case AlarmMessage alarm:
                RaiseAlarm(alarm.MapId, alarm.Text);
                break;

            case SnapshotChunkMessage chunk:
                if (chunk.MapId == ProtocolIds.BugReportMapId)
                {
                    CollectBugReport(player, chunk); // отчёт об ошибке (v8): только серверу
                    break;
                }
                // Пересылка снимка остальным; снимок автосохранения (101) — только серверу.
                if (!_saveSnapshotIds.Contains(chunk.SnapshotId))
                    foreach (Player other in _players)
                        if (other != player && other.Online) other.Connection.Send(chunk);
                if (chunk.MapId == ProtocolIds.WorldMapId && _options.Store != null)
                    CollectWorldSnapshot(player, chunk);
                if (_snapshotRound is { } round && player.Id == round.Sender && chunk.MapId == ProtocolIds.WorldMapId
                    && chunk.SnapshotId == WorldSnapshotOrder.SnapshotId(round.Seq))
                {
                    round.Got.Add(chunk.ChunkIndex);
                    if (round.Got.Count >= chunk.ChunkCount) _snapshotRound = null; // дослан целиком
                }
                break;

            default:
                player.Connection.Close("неожиданное сообщение от клиента: " + m.Type);
                break;
        }
    }

    // Тик последнего Notice Desync по каждой карте.
    private readonly Dictionary<int, int> _desyncNoticeTick = new();

    // Части хеша первого присланного за (карта, тик) — для текста уведомления о расхождении (v14).
    private readonly Dictionary<(int, int), List<HashPart>> _hashParts = new();

    /// <summary>«; различаются: pawns, rand; совпадают: cmds, things» — какие части хеша разошлись (пусто, если частей нет).</summary>
    internal static string DescribeParts(List<HashPart>? a, List<HashPart>? b)
    {
        if (a == null || b == null || a.Count == 0 || b.Count == 0) return "";
        var diff = new List<string>();
        var same = new List<string>();
        foreach (HashPart pa in a)
        {
            HashPart? pb = b.FirstOrDefault(x => x.Name == pa.Name);
            if (pb is not { } p) continue;
            (p.Value == pa.Value ? same : diff).Add(pa.Name);
        }
        if (diff.Count == 0 && same.Count == 0) return "";
        return "; различаются: " + (diff.Count > 0 ? string.Join(", ", diff) : "—") + "; совпадают: " + (same.Count > 0 ? string.Join(", ", same) : "—");
    }

    private void CompareHash(Player player, MapHashMessage h)
    {
        if (h.Tick > player.LastTick) player.LastTick = h.Tick;
        var key = (h.MapId, h.Tick);
        if (!_hashes.TryGetValue(key, out var reports))
        {
            reports = new Dictionary<int, ulong>();
            _hashes[key] = reports;
            // Держим ограниченную историю: старые тики больше не сравниваются.
            if (_hashes.Count > 4096)
                foreach (var k in _hashes.Keys.OrderBy(k => k.tick).Take(1024).ToList()) { _hashes.Remove(k); _hashParts.Remove(k); }
        }
        if (reports.ContainsKey(player.Id)) return;
        // С кем сравнивать: первый присланный хеш этого тика.
        int firstId = reports.Count > 0 ? reports.Keys.First() : 0;
        ulong firstTotal = reports.Count > 0 ? reports[firstId] : 0;
        reports[player.Id] = h.Total;
        if (reports.Count == 1) _hashParts[key] = h.Parts; // части первого — чтобы сказать, что именно разошлось
        if (reports.Count < 2 || firstTotal == h.Total) return;
        string partsDiff = DescribeParts(_hashParts.TryGetValue(key, out List<HashPart>? firstParts) ? firstParts : null, h.Parts);

        _log($"РАСХОЖДЕНИЕ {Where(h.MapId)} тик {h.Tick}: игрок {firstId} {firstTotal:X16}, игрок {player.Id} {h.Total:X16}{partsDiff}");
        Desync?.Invoke(new MapHashMessage { MapId = h.MapId, Tick = h.Tick, Total = firstTotal }, firstId, h, player.Id);
        // Хеш тика не позже уже заказанного общего снимка: этот снимок его и вылечит, второй не нужен.
        // (Клиенты присылают хеши с отставанием — без этой проверки за время одной перезагрузки заказывалось несколько.)
        if (h.Tick <= _lastWorldSnapshotTick || _pendingResync != null) return;
        if (!_desyncNoticeTick.TryGetValue(h.MapId, out int last) || h.Tick - last >= ProtocolLimits.DesyncNoticeIntervalTicks || h.Tick < last)
        {
            _desyncNoticeTick[h.MapId] = h.Tick;
            Broadcast(new NoticeMessage
            {
                Code = NoticeCode.Desync,
                Text = $"{Where(h.MapId)} тик {h.Tick}: игрок {firstId} ≠ игрок {player.Id}{partsDiff}",
            });
            // v4: лечит сервер. Отдающего выбираем из большинства (T-066): ждём хеши остальных, но не дольше MajorityWait.
            _pendingResync = (key, _clockMs + _options.MajorityWait.TotalMilliseconds);
            TryResolveResync();
        }
    }

    private ((int map, int tick) key, double deadlineMs)? _pendingResync;

    /// <summary>
    /// Что разошлось: карта или мир. Хеш с <see cref="ProtocolIds.WorldMapId"/> сравнивается так же, как хеш карты, —
    /// он ловит то, чего не видит сверка по картам: карта (поселение, лагерь), которая есть только у одного игрока,
    /// не попадает ни в одну пару для сравнения.
    /// </summary>
    private static string Where(int mapId) => mapId == ProtocolIds.WorldMapId ? "мир" : $"карта {mapId}";

    /// <summary>
    /// Заказать лечебный снимок, когда известны хеши всех игроков с миром за тик расхождения (или вышло время).
    /// Отдающий — лучший пинг среди большинства; при равенстве групп — среди всех.
    /// </summary>
    private void TryResolveResync()
    {
        if (_pendingResync is not { } pending) return;
        if (!_hashes.TryGetValue(pending.key, out var reports)) { _pendingResync = null; return; }
        var expected = _players.Where(p => p.Online && p.HasWorld).Select(p => p.Id).ToList();
        bool all = expected.All(reports.ContainsKey);
        if (!all && _clockMs < pending.deadlineMs) return;
        _pendingResync = null;

        var groups = reports.Where(r => expected.Contains(r.Key)).GroupBy(r => r.Value).OrderByDescending(g => g.Count()).ToList();
        HashSet<int>? among = null;
        if (groups.Count > 1 && groups[0].Count() > groups[1].Count())
            among = new HashSet<int>(groups[0].Select(r => r.Key));
        string note = among == null ? "большинства нет" : $"большинство: {string.Join(", ", among.OrderBy(x => x))}";
        OrderWorldSnapshot(null, 0, $"расхождение: {Where(pending.key.map)} на тике {pending.key.tick}; {note}", among);
    }

    /// <summary>
    /// Защита от запуска со старой копии (T-044): если у игрока копия того же мира с бо́льшим тиком,
    /// сервер, вероятно, поднят со старого сейва — предупреждаем всех и пишем в лог. Соединение не рвём.
    /// </summary>
    private void CheckSaveVersion(Player player)
    {
        if (player.SaveWorldId == 0 || SaveWorldId == 0) return;
        if (player.SaveWorldId != SaveWorldId)
        {
            string t = $"У игрока «{player.Name}» сейв другого мира ({player.SaveWorldId:X16}), на сервере — {SaveWorldId:X16}.";
            _log("ВНИМАНИЕ: " + t);
            player.Connection.Send(new NoticeMessage { Code = NoticeCode.DifferentWorld, Text = t });
            return;
        }
        if (player.SaveTick > SaveTick)
        {
            string t = $"У игрока «{player.Name}» копия сейва новее, чем на сервере (тик {player.SaveTick} против {SaveTick}). " +
                       "Похоже, сервер запущен со старой копии — продолжать с неё значит потерять прогресс.";
            _log("ВНИМАНИЕ: " + t);
            Broadcast(new NoticeMessage { Code = NoticeCode.NewerSaveOnClient, Text = t });
        }
    }

    // Отчёт об ошибке (v8): куски одного отчёта собираются и сохраняются в bugreports/ хранилища.
    // У игрока собирается не больше одного отчёта: куски нового отчёта сбрасывают недособранный прежний.
    // Сборки ушедших игроков выбрасываются, размер ограничен MaxBugReportBytes — память сервера не растёт.
    private sealed class BugReportAssembly
    {
        public int Id;
        public byte[]?[] Parts = Array.Empty<byte[]?>();
        public long Bytes;
    }

    private readonly Dictionary<int, BugReportAssembly> _bugReports = new();

    /// <summary>
    /// v14: отчёт об ошибке — ещё и остальным игрокам в сети (как дампы кадра в Photon Quantum): разобрать расхождение
    /// можно на любой машине, где лежат отчёты обеих сторон. В куске Tick — номер игрока, приславшего отчёт.
    /// </summary>
    private void ForwardBugReport(Player from, byte[] data)
    {
        const int chunkBytes = 200 * 1024;
        int count = Math.Max(1, (data.Length + chunkBytes - 1) / chunkBytes);
        int id = unchecked(_nextForwardId++);
        foreach (Player other in _players)
        {
            if (other == from || !other.Online) continue;
            for (int i = 0; i < count; i++)
            {
                int offset = i * chunkBytes;
                byte[] part = new byte[Math.Min(chunkBytes, data.Length - offset)];
                Buffer.BlockCopy(data, offset, part, 0, part.Length);
                other.Connection.Send(new SnapshotChunkMessage { SnapshotId = id, MapId = ProtocolIds.BugReportMapId, Tick = from.Id, ChunkIndex = i, ChunkCount = count, Data = part });
            }
        }
    }

    private int _nextForwardId = 1;

    private void CollectBugReport(Player player, SnapshotChunkMessage chunk)
    {
        foreach (int gone in _players.Where(p => !p.Online).Select(p => p.Id).Where(_bugReports.ContainsKey).ToList())
            _bugReports.Remove(gone);
        if (chunk.ChunkCount <= 0 || chunk.ChunkCount > 512 || chunk.ChunkIndex < 0 || chunk.ChunkIndex >= chunk.ChunkCount) return;
        if (!_bugReports.TryGetValue(player.Id, out BugReportAssembly? a) || a.Id != chunk.SnapshotId || a.Parts.Length != chunk.ChunkCount)
        {
            a = new BugReportAssembly { Id = chunk.SnapshotId, Parts = new byte[]?[chunk.ChunkCount] };
            _bugReports[player.Id] = a;
        }
        byte[]?[] parts = a.Parts;
        a.Bytes += chunk.Data.Length - (parts[chunk.ChunkIndex]?.Length ?? 0);
        parts[chunk.ChunkIndex] = chunk.Data;
        if (a.Bytes > _options.MaxBugReportBytes)
        {
            _bugReports.Remove(player.Id);
            _log($"игрок {player.Id}: отчёт об ошибке больше {_options.MaxBugReportBytes} байт, отброшен");
            return;
        }
        if (parts.Any(p => p == null)) return;
        _bugReports.Remove(player.Id);
        byte[] data = parts.SelectMany(p => p!).ToArray();
        if (_options.Store == null)
        {
            _log($"игрок {player.Id}: отчёт об ошибке ({data.Length} байт) не сохранён — у сервера нет хранилища");
            return;
        }
        try
        {
            string path = _options.Store.StoreBugReport(player.Id, player.Name, data);
            _log($"игрок {player.Id} «{player.Name}»: отчёт об ошибке сохранён — {path}");
            ForwardBugReport(player, data);
        }
        catch (Exception ex)
        {
            _log($"игрок {player.Id}: отчёт об ошибке не сохранён: {ex.Message}");
        }
    }

    /// <summary>Первый байт снимка-разницы (v13); полный снимок — 1.</summary>
    public const byte DeltaSnapshotFormat = 2;

    private void CollectWorldSnapshot(Player player, SnapshotChunkMessage chunk)
    {
        var key = (player.Id, chunk.SnapshotId);
        // Сборки ушедших игроков (отдающий отключился посреди снимка) не держим в памяти до конца работы сервера.
        foreach (var stale in _assemblies.Keys.Where(k => !_players.Any(p => p.Id == k.player && p.Online)).ToList())
            _assemblies.Remove(stale);
        if (!_assemblies.TryGetValue(key, out SnapshotAssembly? a))
        {
            if (chunk.ChunkCount > 65536) { _log($"игрок {player.Id}: снимок {chunk.SnapshotId} — слишком много кусков"); return; }
            a = new SnapshotAssembly { Tick = chunk.Tick, Chunks = new byte[]?[chunk.ChunkCount] };
            _assemblies[key] = a;
        }
        if (chunk.ChunkCount != a.Chunks.Length || chunk.Tick != a.Tick || a.Chunks[chunk.ChunkIndex] != null)
        {
            _log($"игрок {player.Id}: снимок {chunk.SnapshotId} — несогласованные куски, сборка сброшена");
            _assemblies.Remove(key);
            return;
        }
        a.Bytes += chunk.Data.Length;
        if (a.Bytes > _options.MaxSnapshotBytes)
        {
            _log($"игрок {player.Id}: снимок {chunk.SnapshotId} больше {_options.MaxSnapshotBytes} байт, отброшен");
            _assemblies.Remove(key);
            return;
        }
        a.Chunks[chunk.ChunkIndex] = chunk.Data;
        if (++a.Received < a.Chunks.Length) return;

        _assemblies.Remove(key);
        if (a.Chunks.Length > 0 && a.Chunks[0] is { Length: > 0 } first && first[0] == DeltaSnapshotFormat)
        {
            _log($"игрок {player.Id}: снимок {chunk.SnapshotId} — разница с прошлым общим снимком ({a.Bytes} байт), копией мира не сохраняется");
            return;
        }
        byte[] data = new byte[a.Bytes];
        int offset = 0;
        foreach (byte[]? part in a.Chunks)
        {
            Buffer.BlockCopy(part!, 0, data, offset, part!.Length);
            offset += part.Length;
        }
        ulong world = player.SaveWorldId != 0 ? player.SaveWorldId : WorldId;
        if (world == 0)
        {
            _log($"игрок {player.Id}: снимок мира без идентификатора мира — не сохранён");
            return;
        }
        try
        {
            SaveCopy copy = _options.Store!.Store(world, a.Tick, data);
            SaveWorldId = copy.WorldId;
            SaveTick = copy.Tick;
            _log($"сохранена копия мира {copy.WorldId:X16}, тик {copy.Tick}, {copy.Size} байт, sha256 {copy.Sha256[..16]}");
        }
        catch (Exception e)
        {
            _log($"игрок {player.Id}: копия мира не сохранена: {e.Message}");
        }
    }

    /// <summary>
    /// Уровень прав игрока на карте: мир и карта без владельца — полный для всех; владелец — полный;
    /// остальные — выданный владельцем уровень или «нет доступа».
    /// </summary>
    /// <summary>Минимальный уровень прав по виду команды: 1 разметка, 7/8 окна (фильтры складов — стройка), 9 отряды, остальные действия — полный.</summary>
    private static readonly Dictionary<int, PermissionLevel> MinRequired = new()
    {
        [1] = PermissionLevel.Build, [2] = PermissionLevel.Full, [3] = PermissionLevel.Full, [4] = PermissionLevel.Full,
        [5] = PermissionLevel.Full, [6] = PermissionLevel.Full, [7] = PermissionLevel.Build, [8] = PermissionLevel.Build,
        [9] = PermissionLevel.Observer, [10] = PermissionLevel.Full, [11] = PermissionLevel.Full, [13] = PermissionLevel.Full,
    };

    public PermissionLevel LevelOf(int playerId, int mapId)
    {
        if (mapId == ProtocolIds.WorldMapId || !_maps.TryGetValue(mapId, out MapRights? rights)) return PermissionLevel.Full;
        if (rights.Owner == playerId) return PermissionLevel.Full;
        if (!rights.Grants.TryGetValue(playerId, out PermissionLevel level)) return PermissionLevel.None;
        // «Управляющий» действует только в отсутствие владельца.
        if (rights.UntilReturn.Contains(playerId) && _players.Any(p => p.Id == rights.Owner && p.Online)) return PermissionLevel.None;
        return level;
    }

    /// <summary>Владелец карты или 0, если карта свободна.</summary>
    public int OwnerOf(int mapId) => _maps.TryGetValue(mapId, out MapRights? r) ? r.Owner : 0;

    private void Claim(Player player, int mapId)
    {
        if (mapId == ProtocolIds.WorldMapId)
        {
            _log($"игрок {player.Id}: заявка на мир как на карту — отклонена");
            return;
        }
        if (_maps.TryGetValue(mapId, out MapRights? existing))
        {
            if (existing.Owner != player.Id)
                _log($"игрок {player.Id}: карта {mapId} уже принадлежит игроку {existing.Owner} — заявка отклонена");
            player.Connection.Send(BuildPermissions());
            return;
        }
        if (_maps.Count >= ProtocolLimits.MaxMaps)
        {
            _log($"игрок {player.Id}: заявка на карту {mapId} — достигнут предел карт");
            return;
        }
        _maps[mapId] = new MapRights { Owner = player.Id };
        SaveState();
        _log($"карта {mapId} принадлежит игроку {player.Id} «{player.Name}»");
        Broadcast(BuildPermissions());
    }

    private void Grant(Player player, GrantPermissionMessage g)
    {
        if (!_maps.TryGetValue(g.MapId, out MapRights? rights) || rights.Owner != player.Id)
        {
            _log($"игрок {player.Id}: выдача прав на карту {g.MapId} — не владелец, отклонено");
            player.Connection.Send(BuildPermissions());
            return;
        }
        if (g.PlayerId == player.Id || _players.All(p => p.Id != g.PlayerId))
        {
            _log($"игрок {player.Id}: выдача прав на карту {g.MapId} игроку {g.PlayerId} — нет такого игрока или это владелец");
            return;
        }
        if (g.Level == PermissionLevel.None) rights.Grants.Remove(g.PlayerId);
        else if (rights.Grants.Count < ProtocolLimits.MaxGrantsPerMap || rights.Grants.ContainsKey(g.PlayerId)) rights.Grants[g.PlayerId] = g.Level;
        else return;
        if (g.Level != PermissionLevel.None && g.UntilReturn) rights.UntilReturn.Add(g.PlayerId);
        else rights.UntilReturn.Remove(g.PlayerId);
        SaveState();
        _log($"карта {g.MapId}: игрок {g.PlayerId} — {g.Level}{(g.UntilReturn ? " (управляющий, до возвращения владельца)" : "")}");
        Broadcast(BuildPermissions());
    }

    private PermissionsMessage BuildPermissions()
    {
        var msg = new PermissionsMessage();
        foreach (var (mapId, rights) in _maps)
        {
            var m = new MapPermissions { MapId = mapId, OwnerPlayerId = rights.Owner };
            foreach (var (pid, level) in rights.Grants) m.Grants.Add(new PermissionGrant(pid, level, rights.UntilReturn.Contains(pid)));
            msg.Maps.Add(m);
        }
        return msg;
    }

    private void Chat(Player player, string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > ProtocolLimits.MaxChatChars) text = text.Substring(0, ProtocolLimits.MaxChatChars);
        Queue<double> recent = player.ChatTimes;
        while (recent.Count > 0 && _clockMs - recent.Peek() >= ProtocolLimits.ChatWindowMs) recent.Dequeue();
        if (recent.Count >= ProtocolLimits.MaxChatPerWindow)
        {
            _log($"чат: игрок {player.Id} пишет слишком часто, сообщение отброшено");
            return;
        }
        recent.Enqueue(_clockMs);
        _log($"чат {player.Id} «{player.Name}»: {text}");
        Broadcast(new ChatMessage { PlayerId = player.Id, Text = text });
    }

    /// <summary>
    /// Пустая выделенная сессия: на какой тик встают часы. Новее — сейв игрока того же мира (его мир становится
    /// миром сессии), иначе копия на сервере. Мира нет ни там, ни там — отказ. Возвращает причину отказа или null.
    /// </summary>
    private string? AlignEmptySession(HelloMessage hello)
    {
        SaveCopy? latest = _options.Store?.Latest;
        bool playerHasWorld = hello.SaveWorldId != 0;
        int tick;
        string source;
        if (playerHasWorld && (latest == null || (hello.SaveWorldId == latest.WorldId && hello.SaveTick > latest.Tick)))
        {
            tick = hello.SaveTick;
            WorldId = hello.SaveWorldId;
            source = latest == null ? "сейв игрока (на сервере мира ещё нет)" : $"сейв игрока новее копии сервера ({latest.Tick})";
        }
        else if (latest != null)
        {
            tick = latest.Tick;
            source = $"копия сервера {latest.WorldId:X16}";
        }
        else
        {
            return "на сервере ещё нет мира: первым должен войти игрок со своим миром (загруженный сейв или новая колония)";
        }
        if (tick != TickUpTo)
        {
            _log($"сессия пуста: часы {TickUpTo} → {tick} ({source})");
            TickUpTo = tick;
            _tickAccumulator = 0;
            _hashes.Clear();
        }
        return null;
    }

    /// <summary>
    /// Кто отдаёт мир (T-065): из игроков в сети с загруженным миром — с наименьшим пингом до сервера.
    /// Путь «отдающий → сервер → получатель» короче всего через того, кто ближе к серверу; пинг между двумя
    /// игроками напрямую сервер не знает. Неизмеренный пинг считается худшим. 0 — отдать некому.
    /// </summary>
    public int ChooseWorldSender(Player? except = null, ISet<int>? among = null)
    {
        Player? best = null;
        foreach (Player p in _players)
        {
            if (!p.Online || !p.HasWorld || p == except || (among != null && !among.Contains(p.Id))) continue;
            int rtt = p.Connection.RoundTripMs < 0 ? int.MaxValue : p.Connection.RoundTripMs;
            int bestRtt = best == null ? int.MaxValue : (best.Connection.RoundTripMs < 0 ? int.MaxValue : best.Connection.RoundTripMs);
            if (best == null || rtt < bestRtt) best = p;
        }
        return best?.Id ?? ServerPlayerId;
    }

    /// <summary>
    /// Поставить в общий порядок «общий снимок мира» с назначенным отдающим. <paramref name="requester"/> — кто просил
    /// (null — сервер сам, например при расхождении). Отдающего нет — на выделенном сервере мир отдаёт сам сервер.
    /// </summary>
    private void OrderWorldSnapshot(Player? requester, int clientSeq, string why, ISet<int>? among = null)
    {
        // Просящий не отдаёт, пока есть кто-то ещё с миром: вошедший со своим сейвом просит мир тех, кто уже в игре
        // (клиент, CheckJoinWorld). Других с миром нет — отдаёт он сам, если мир у него есть.
        int sender = ChooseWorldSender(requester, among);
        if (sender == ServerPlayerId && requester != null && requester.HasWorld) sender = ChooseWorldSender(null, among);
        if (sender == ServerPlayerId && requester == null)
        {
            _log($"общий снимок ({why}) не заказан: мир некому отдать");
            return;
        }
        // Отдаёт сервер, а отдать нечего (не выделенный, нет копии или копия не на текущем тике): не рассылаем заказ —
        // иначе все, кто ждёт снимок, ждали бы куски вечно. Просящему — сообщение.
        if (sender == ServerPlayerId && requester != null && !CanServeStoredWorld(out string whyNot))
        {
            _log($"общий снимок ({why}) не заказан: мир некому отдать ({whyNot})");
            requester.Connection.Send(new NoticeMessage { Code = NoticeCode.Info, Text = "Мир сейчас некому отдать: " + whyNot + ". Попробуйте позже, когда в сети будет игрок с миром." });
            return;
        }
        long seq = _nextSeq++;
        _lastWorldSnapshotTick = TickUpTo;
        // v13: лечение расхождения (просящего нет), и все в сети с миром применили один и тот же общий снимок —
        // отдающий может прислать разницу с ним (в ~10 раз меньше). Входящему нужен весь мир.
        int baseId = 0;
        if (requester == null && sender != ServerPlayerId)
        {
            var bases = _players.Where(p => p.Online && p.HasWorld).Select(p => p.LastSnapshotId).Distinct().ToList();
            if (bases.Count == 1 && bases[0] > 0) baseId = bases[0];
        }
        Broadcast(new CommandOrderedMessage
        {
            Seq = seq,
            Tick = TickUpTo,
            PlayerId = requester?.Id ?? ServerPlayerId,
            ClientSeq = clientSeq,
            MapId = ProtocolIds.WorldMapId,
            Kind = RequestWorldSnapshotKind,
            Payload = WorldSnapshotOrder.Encode(sender, baseId),
        });
        _log($"общий снимок #{seq} ({why}): отдаёт {(sender == ServerPlayerId ? "сервер" : "игрок " + sender)}");
        _snapshotRound = sender == ServerPlayerId ? null : new SnapshotRound { Seq = seq, Sender = sender };
        if (sender == ServerPlayerId && requester != null) ServeStoredWorld(requester, seq);
    }

    /// <summary>Общий снимок, который ещё досылается: кто отдаёт и какие куски уже прошли через сервер.</summary>
    private sealed class SnapshotRound
    {
        public long Seq;
        public int Sender;
        public readonly HashSet<int> Got = new();
    }

    private SnapshotRound? _snapshotRound;

    /// <summary>
    /// Отдающий мир ушёл, не дослав снимок: иначе все, кто ждёт его, ждали бы вечно. Мир отдаёт другой игрок с миром
    /// (он стоит в той же точке общего порядка — снимок тот же), иначе копия сервера на этом тике, иначе ждущие без
    /// мира получают отказ «подключитесь снова».
    /// </summary>
    private void CheckSnapshotSender()
    {
        if (_snapshotRound is not { } round) return;
        Player? sender = _players.FirstOrDefault(p => p.Id == round.Sender);
        if (sender != null && sender.Online) return;
        int id = WorldSnapshotOrder.SnapshotId(round.Seq);
        int next = ChooseWorldSender(sender);
        if (next != ServerPlayerId && _players.FirstOrDefault(p => p.Id == next) is { } nextPlayer)
        {
            round.Sender = next;
            round.Got.Clear();
            nextPlayer.Connection.Send(new NoticeMessage { Code = NoticeCode.SnapshotTakeOver, Text = id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            _log($"общий снимок #{round.Seq}: игрок {round.Sender} ушёл — мир отдаёт игрок {next}");
            return;
        }
        _snapshotRound = null;
        if (CanServeStoredWorld(out string whyNot))
        {
            _log($"общий снимок #{round.Seq}: отдающий ушёл — мир отдаёт сервер (копия на тике {TickUpTo})");
            foreach (Player p in _players.Where(p => p.Online).ToList()) ServeStoredWorld(p, round.Seq);
            return;
        }
        _log($"общий снимок #{round.Seq}: отдающий ушёл, мир некому отдать ({whyNot}) — ждущим без мира отказ");
        foreach (Player p in _players.Where(p => p.Online && !p.HasWorld).ToList())
        {
            const string text = "игрок, который отдавал мир, вышел, а другого источника мира нет — подключитесь снова";
            p.Connection.Send(new RejectMessage { Reason = RejectReason.Other, Detail = text });
            p.Connection.Close("отказ: " + text);
        }
    }

    // Номера снимков автосохранения: их куски не пересылаются игрокам. Держим последние несколько.
    private readonly HashSet<int> _saveSnapshotIds = new();
    private readonly Queue<int> _saveSnapshotOrder = new();

    // Тик последнего заказанного общего снимка: расхождения до него уже лечатся.
    private int _lastWorldSnapshotTick = int.MinValue;

    private double _lastAutosaveMs;
    private int _lastAutosaveTick = -1;
    private int _autosaveBaseTick = int.MinValue;
    private int _onlineWithWorld;

    /// <summary>
    /// Автосохранение: по таймеру и когда кто-то ушёл (пока ещё есть кому отдать мир). Тик не изменился — не сохраняем.
    /// </summary>
    private void Autosave()
    {
        bool byTime = _options.AutosaveInterval != null;
        bool byTicks = _options.AutosaveEveryTicks > 0;
        if ((!byTime && !byTicks) || _options.Store == null) return;
        int withWorld = _players.Count(p => p.Online && p.HasWorld);
        bool someoneLeft = withWorld < _onlineWithWorld;
        _onlineWithWorld = withWorld;
        // Отсчёт игрового времени — от последнего сохранения или от старта; часы ушли назад (мир с другого тика) — заново.
        if (_autosaveBaseTick == int.MinValue || TickUpTo < _autosaveBaseTick) _autosaveBaseTick = TickUpTo;
        bool due = (byTime && _clockMs - _lastAutosaveMs >= _options.AutosaveInterval!.Value.TotalMilliseconds)
            || (byTicks && TickUpTo - _autosaveBaseTick >= _options.AutosaveEveryTicks);
        if ((!due && !someoneLeft) || withWorld == 0 || TickUpTo == _lastAutosaveTick) return;
        OrderSave(someoneLeft ? " (игрок ушёл)" : "");
    }

    /// <summary>
    /// Сохранить мир сейчас (команда консоли <c>save</c>, T-069). Нужен игрок в сети с миром.
    /// Возвращает, у кого заказан мир, или null, если некому отдать.
    /// </summary>
    public int? SaveNow()
    {
        if (_options.Store == null || !_players.Any(p => p.Online && p.HasWorld)) return null;
        return OrderSave(" (по команде)");
    }

    /// <summary>
    /// Сменить расписание автосохранения на ходу (хост поменял настройку). null и 0 — выключить.
    /// Вызывать в потоке сессии (SessionHost.Post).
    /// </summary>
    public void SetAutosave(TimeSpan? interval, int everyTicks)
    {
        _options.AutosaveInterval = interval;
        _options.AutosaveEveryTicks = Math.Max(0, everyTicks);
        _lastAutosaveMs = _clockMs;
        _autosaveBaseTick = TickUpTo;
        _log($"автосохранение: {AutosaveText(interval, everyTicks)}");
    }

    public static string AutosaveText(TimeSpan? interval, int everyTicks)
    {
        var parts = new List<string>();
        if (interval is { } i) parts.Add($"каждые {i.TotalMinutes:0.##} мин");
        if (everyTicks > 0) parts.Add($"каждые {everyTicks} тиков ({60000.0 / everyTicks:0.##} раз за игровые сутки)");
        return parts.Count == 0 ? "выключено" : string.Join(" или ", parts);
    }

    private int OrderSave(string note)
    {
        _lastAutosaveMs = _clockMs;
        _lastAutosaveTick = TickUpTo;
        _autosaveBaseTick = TickUpTo;
        int sender = ChooseWorldSender();
        long seq = _nextSeq++;
        int snapshotId = WorldSnapshotOrder.SnapshotId(seq);
        _saveSnapshotIds.Add(snapshotId);
        _saveSnapshotOrder.Enqueue(snapshotId);
        while (_saveSnapshotOrder.Count > 8) _saveSnapshotIds.Remove(_saveSnapshotOrder.Dequeue());
        Broadcast(new CommandOrderedMessage
        {
            Seq = seq,
            Tick = TickUpTo,
            PlayerId = ServerPlayerId,
            MapId = ProtocolIds.WorldMapId,
            Kind = ProtocolIds.SaveWorldSnapshotKind,
            Payload = WorldSnapshotOrder.Encode(sender),
        });
        _log($"автосохранение #{seq} на тике {TickUpTo}{note}: мир отдаёт игрок {sender}");
        return sender;
    }

    private bool CanServeStoredWorld(out string whyNot)
    {
        SaveCopy? latest = _options.Store?.Latest;
        whyNot = !_options.Dedicated ? "сервер не выделенный"
            : latest == null ? "на сервере нет копии мира"
            : latest.Tick != TickUpTo ? $"копия на тике {latest.Tick}, часы на {TickUpTo}"
            : "";
        return whyNot.Length == 0;
    }

    /// <summary>
    /// Выделенный сервер: игрок просит мир, а отдать его некому (он в сети один) — отдаём копию сервера.
    /// Куски — с номером, который ждёт клиент (<c>Seq &amp; 0x7FFFFFFF</c> его просьбы), и тиком копии.
    /// </summary>
    private void ServeStoredWorld(Player player, long requestSeq)
    {
        if (!CanServeStoredWorld(out _)) return;
        SaveCopy? latest = _options.Store?.Latest;
        if (latest == null) return;
        if (latest.Tick != TickUpTo)
        {
            _log($"мир для игрока {player.Id} не отдан: копия на тике {latest.Tick}, часы на {TickUpTo}");
            return;
        }
        byte[] data;
        try
        {
            data = _options.Store!.Read(latest);
        }
        catch (Exception e)
        {
            _log($"мир для игрока {player.Id} не прочитан: {e.Message}");
            return;
        }
        int id = WorldSnapshotOrder.SnapshotId(requestSeq);
        int size = ProtocolLimits.SnapshotChunkBytes;
        int count = Math.Max(1, (data.Length + size - 1) / size);
        for (int i = 0; i < count; i++)
        {
            int offset = i * size;
            int length = Math.Min(size, data.Length - offset);
            byte[] part = new byte[length];
            Buffer.BlockCopy(data, offset, part, 0, length);
            player.Connection.Send(new SnapshotChunkMessage
            {
                SnapshotId = id,
                MapId = ProtocolIds.WorldMapId,
                Tick = latest.Tick,
                ChunkIndex = i,
                ChunkCount = count,
                Data = part,
            });
        }
        _log($"игроку {player.Id} отдан мир с сервера: тик {latest.Tick}, {data.Length} байт, {count} кусков");
    }

    /// <summary>Цвет игрока (v5): любой 0xRRGGBB, не занятый другим игроком этой сессии (в сети или нет).</summary>
    private void ChooseColor(Player player, int color)
    {
        if (!PlayerColors.IsValid(color))
        {
            _log($"игрок {player.Id}: цвет {color:X} недопустим — отклонён");
            return;
        }
        Player? owner = _players.FirstOrDefault(p => p != player && p.Color == color);
        if (owner != null)
        {
            player.Connection.Send(new NoticeMessage { Code = NoticeCode.ColorTaken, Text = $"Цвет занят игроком «{owner.Name}»" });
            return;
        }
        player.Color = color;
        SaveState();
        _log($"игрок {player.Id} «{player.Name}»: цвет {color:X6}");
        BroadcastPlayersIfChanged();
    }

    /// <summary>Курсор (v5): переслать остальным в сети, не чаще MaxCursorsPerSecond от игрока. В общий порядок не входит.</summary>
    private void ForwardCursor(Player player, CursorMessage cursor)
    {
        Queue<double> recent = player.CursorTimes;
        while (recent.Count > 0 && _clockMs - recent.Peek() >= 1000) recent.Dequeue();
        if (recent.Count >= ProtocolLimits.MaxCursorsPerSecond) return;
        recent.Enqueue(_clockMs);
        var forward = new CursorMessage { PlayerId = player.Id, MapId = cursor.MapId, X = cursor.X, Z = cursor.Z };
        foreach (Player p in _players)
            if (p != player && p.Online) p.Connection.Send(forward);
    }

    /// <summary>Отметка точки на карте (v11): остальным в сети, не больше MaxPingsPer3Seconds за 3 с от игрока.</summary>
    private void ForwardPing(Player player, MapPingMessage ping)
    {
        Queue<double> recent = player.PingTimes;
        while (recent.Count > 0 && _clockMs - recent.Peek() >= 3000) recent.Dequeue();
        if (recent.Count >= ProtocolLimits.MaxPingsPer3Seconds) return;
        recent.Enqueue(_clockMs);
        var forward = new MapPingMessage { PlayerId = player.Id, MapId = ping.MapId, X = ping.X, Z = ping.Z };
        foreach (Player p in _players)
            if (p != player && p.Online) p.Connection.Send(forward);
    }

    /// <summary>Сообщение в чат от сервера (консоль администратора).</summary>
    public void ServerChat(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > ProtocolLimits.MaxChatChars) text = text.Substring(0, ProtocolLimits.MaxChatChars);
        _log("чат сервера: " + text);
        Broadcast(new ChatMessage { PlayerId = ServerPlayerId, Text = text });
    }

    /// <summary>Отключить игрока (консоль администратора). Номер и права сохраняются — он может вернуться.</summary>
    public bool Kick(int playerId, string reason)
    {
        Player? p = _players.FirstOrDefault(x => x.Id == playerId && x.Online);
        if (p == null) return false;
        _log($"игрок {p.Id} «{p.Name}» отключён: {reason}");
        p.Connection.Send(new NoticeMessage { Code = NoticeCode.Kicked, Text = "вас отключил сервер: " + reason });
        p.Connection.Close("отключён сервером: " + reason);
        return true;
    }

    /// <summary>Правило меньшей скорости: игра идёт на минимальной из скоростей игроков в сети; пауза любого — пауза всех.</summary>
    private void UpdateSpeed()
    {
        if (_alarmUntilMs > _clockMs && _alarmUntilMs > 0)
        {
            Speed = 0; // тревога: общая пауза, пока позванный не вернётся или не выйдет время
            _tickAccumulator = 0;
            return;
        }
        if (_alarmUntilMs > 0) EndAlarm("время вышло");
        // Отошедшие не держат скорость (T-040); если отошли все — решают все.
        bool anyActive = _players.Any(p => p.Online && !p.Idle);
        byte speed = 0;
        bool any = false;
        foreach (Player p in _players)
        {
            if (!p.Online || (anyActive && p.Idle)) continue;
            speed = any ? Math.Min(speed, p.RequestedSpeed) : p.RequestedSpeed;
            any = true;
        }
        Speed = any ? speed : (byte)0;
        if (Speed == 0) _tickAccumulator = 0;
    }

    /// <summary>Сравнение пароля за постоянное время (не выдаёт по времени ответа, сколько символов совпало).</summary>
    private static bool PasswordMatches(string? given, string expected)
    {
        byte[] a = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(given ?? ""));
        byte[] b = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expected));
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ---- тревога (T-040) ----
    private double _alarmUntilMs;
    private int _alarmTarget = -1; // кого зовут: номер игрока; 0 — всех отошедших
    private int _alarmMap;
    private readonly Dictionary<int, double> _alarmLastByMap = new();

    /// <summary>Идёт тревога (общая пауза).</summary>
    public bool AlarmActive => _alarmUntilMs > _clockMs;

    /// <summary>
    /// Крупная угроза на карте. Хозяин карты в сети и отошёл — тревога для него; карта без хозяина — тревога,
    /// если кто-то отошёл. Хозяин на месте или не в сети — ничего (не в сети — режимы отсутствия, T-041/T-043).
    /// </summary>
    private void RaiseAlarm(int mapId, string text)
    {
        if (_alarmLastByMap.TryGetValue(mapId, out double last) && _clockMs - last < ProtocolLimits.AlarmRepeatSeconds * 1000.0) return;
        int owner = OwnerOf(mapId);
        int target;
        if (owner != 0)
        {
            Player? p = _players.FirstOrDefault(x => x.Id == owner);
            if (p == null || !p.Online || !p.Idle) return;
            target = owner;
        }
        else
        {
            if (!_players.Any(x => x.Online && x.Idle)) return;
            target = 0;
        }
        _alarmLastByMap[mapId] = _clockMs;
        _alarmUntilMs = _clockMs + _options.AlarmSeconds * 1000.0;
        _alarmTarget = target;
        _alarmMap = mapId;
        text = (text ?? "").Trim();
        if (text.Length > ProtocolLimits.MaxChatChars) text = text.Substring(0, ProtocolLimits.MaxChatChars);
        _log($"ТРЕВОГА карта {mapId}: {text}; зовём {(target == 0 ? "всех отошедших" : "игрока " + target)}, пауза {_options.AlarmSeconds} с");
        Broadcast(new AlarmMessage { MapId = mapId, PlayerId = target, Seconds = _options.AlarmSeconds, Text = text });
        UpdateSpeed();
    }

    private void EndAlarmIfAnswered()
    {
        if (!AlarmActive) return;
        bool answered = _alarmTarget == 0
            ? !_players.Any(x => x.Online && x.Idle)
            : _players.Any(x => x.Id == _alarmTarget && x.Online && !x.Idle);
        if (answered) EndAlarm("игрок вернулся");
    }

    private void EndAlarm(string why)
    {
        _alarmUntilMs = 0;
        _log($"тревога снята: {why}");
        Broadcast(new AlarmMessage { MapId = _alarmMap, PlayerId = _alarmTarget, Seconds = 0, Text = why });
        _alarmTarget = -1;
    }

    private void Broadcast(Message m)
    {
        foreach (Player p in _players)
            if (p.Online) p.Connection.Send(m);
    }
}
