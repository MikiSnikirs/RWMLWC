using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RWMLWC.Net;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Verse;
using Message = RWMLWC.Shared.Protocol.Message;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Повтор записанного отрезка (ReplayFile) у себя, без сервера: загрузить основу, поставить состояние клиента как у
/// записавшего (очередь, разрешённый тик, скорость) и прогнать записанные сообщения тем же кодом, что в игре.
/// Хеши проверок сравниваются с записанными (своими и, по метке replaycompare, другого игрока). Запись стеков
/// (RandTracer) — только здесь, по метке replaytrace=от-до: живую игру она замедлила бы.
/// Метки — файл RWMLWC/replay.txt: replay=путь, replaycompare=путь, replaytrace=T1-T2, replayquit=1.
/// Итог — RWMLWC/replay-result.txt.
/// </summary>
internal static class ReplayPlayer
{
    private static ReplayFile? file;
    private static ReplayConnection? conn;
    private static bool checkedArm;
    private static string? otherPath;
    private static int traceFrom = -1, traceTo = -1;
    private static bool quit;
    private static readonly Dictionary<(int map, int tick), MapHashMessage> own = new();
    private static readonly Dictionary<(int map, int tick), MapHashMessage> other = new();
    private static int compared, matched, comparedOther, matchedOther;
    private static readonly StringBuilder log = new();
    private static string? firstMismatch, firstMismatchOther;
    private static readonly Dictionary<int, string> firstByMap = new Dictionary<int, string>(), firstByMapOther = new Dictionary<int, string>();

    public static bool Active => file != null;

    private static readonly HashSet<string> extraKeys = new HashSet<string>();

    /// <summary>Есть ли строка в replay.txt (тестовые метки записанного прогона, меняющие симуляцию, например gizmoscan=1).</summary>
    public static bool HasKey(string line) => extraKeys.Contains(line);

    public static string ResultPath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "replay-result.txt");

    /// <summary>Раз в кадр в главном меню: метка replay=путь — начать повтор.</summary>
    public static void EntryFrame()
    {
        if (checkedArm || Current.ProgramState != ProgramState.Entry || LongEventHandler.AnyEventNowOrWaiting) return;
        checkedArm = true;
        // Свой файл меток: в arm-determinism-run.txt запускался бы HashRecorder, а он сбрасывает Rand карт к тестовым константам.
        string arm = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "replay.txt");
        if (!File.Exists(arm)) return;
        string? path = null;
        foreach (string raw in File.ReadAllLines(arm))
        {
            int eq = raw.IndexOf('=');
            if (eq <= 0) continue;
            string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
            extraKeys.Add(k + "=" + v);
            if (k == "replay") path = v;
            else if (k == "replaycompare") otherPath = v;
            else if (k == "replayquit") quit = v == "1";
            else if (k == "replaytrace")
            {
                string[] p = v.Split('-');
                if (p.Length == 2 && int.TryParse(p[0], out int a) && int.TryParse(p[1], out int b)) { traceFrom = a; traceTo = b; }
            }
        }
        if (path != null) Start(path);
    }

    private static void Start(string path)
    {
        try
        {
            using (FileStream fs = File.OpenRead(path)) file = ReplayFile.Read(fs);
            foreach (byte[] h in file.OwnHashes)
                if (ProtocolCodec.DecodeBody(h) is MapHashMessage m) own[(m.MapId, m.Tick)] = m;
            if (otherPath != null)
            {
                using FileStream fo = File.OpenRead(otherPath);
                foreach (byte[] h in ReplayFile.Read(fo).OwnHashes)
                    if (ProtocolCodec.DecodeBody(h) is MapHashMessage m) other[(m.MapId, m.Tick)] = m;
            }
            log.AppendLine($"# RWMLWC: повтор {Path.GetFileName(path)}: игрок {file.PlayerId}, основа — снимок {file.BaseSnapshotId} на тике {file.BaseTick}, "
                + $"сообщений {file.Messages.Count}, своих хешей {own.Count}, хешей другого {other.Count}; {file.Note}");
            if (file.ProtocolVersion != ProtocolInfo.ProtocolVersion)
                log.AppendLine($"ВНИМАНИЕ: записан протоколом v{file.ProtocolVersion}, повтор — v{ProtocolInfo.ProtocolVersion}");
            TestAutomation.Note($"replay: start {path}, base tick {file.BaseTick}, {file.Messages.Count} messages");
            conn = new ReplayConnection(file.Messages);
            byte[] raw = RWMLWC.Client.Maps.GameSnapshot.Unpack(file.BasePacked);
            LockstepClient.BeginReplayLoad(conn, raw, file.BaseSnapshotId, file.SessionSeed);
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] повтор не запущен: " + ex);
            TestAutomation.Note("replay: start FAILED: " + ex.Message);
            file = null;
        }
    }

    /// <summary>Основа загружена: состояние клиента как у записавшего (зовёт LockstepClient.FinishSnapshotLoad).</summary>
    internal static ReplayFile? File0 => file;

    internal static void Release() => conn?.Release();

    /// <summary>Раз в кадр в сессии повтора: запись стеков в окне, конец повтора.</summary>
    public static void Frame(TickManager tm)
    {
        if (file == null || conn == null) return;
        if (traceFrom >= 0 && !RandTracer.Running && tm.TicksGame >= traceFrom - 1 && tm.TicksGame < traceTo)
        {
            string tracePath = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", $"replay-trace-{traceFrom}-{traceTo}.txt");
            RandTracer.Start(tracePath, traceFrom, traceTo);
            log.AppendLine($"запись стеков Rand: тики {traceFrom}–{traceTo} → {tracePath}");
            TestAutomation.Note($"replay: Rand trace {traceFrom}-{traceTo} to {tracePath}");
        }
        if (conn.Drained && tm.TicksGame >= LockstepClient.TickUpTo) Finish(tm.TicksGame);
    }

    internal static void OnHashSent(MapHashMessage m)
    {
        if (own.TryGetValue((m.MapId, m.Tick), out MapHashMessage? rec))
        {
            compared++;
            if (rec.Total == m.Total) matched++;
            else
            {
                if (firstMismatch == null) firstMismatch = Describe(m, rec);
                if (!firstByMap.ContainsKey(m.MapId))
                {
                    firstByMap[m.MapId] = Describe(m, rec);
                    DumpAt(m.MapId, m.Tick);
                }
            }
        }
        if (other.TryGetValue((m.MapId, m.Tick), out MapHashMessage? oth))
        {
            comparedOther++;
            if (oth.Total == m.Total) matchedOther++;
            else
            {
                if (firstMismatchOther == null) firstMismatchOther = Describe(m, oth);
                if (!firstByMapOther.ContainsKey(m.MapId)) firstByMapOther[m.MapId] = Describe(m, oth);
            }
        }
    }

    // Таблицы вещей и пешек повтора на тике первого расхождения со своей записью — сравнить с things-at/pawns-at
    // из отчёта об ошибке (свой и другого игрока): видно, чья игра отклонилась и на какой вещи.
    private static void DumpAt(int mapId, int tick)
    {
        if (mapId == ProtocolIds.WorldMapId) return;
        try
        {
            string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC");
            string? things = MapStateHasher.ThingsAt(mapId, tick);
            if (things != null) File.WriteAllText(Path.Combine(dir, $"replay-things-at-{tick}-map{mapId}.txt"), things);
            string? pawns = MapStateHasher.PawnsAt(mapId, tick);
            if (pawns != null) File.WriteAllText(Path.Combine(dir, $"replay-pawns-at-{tick}-map{mapId}.txt"), pawns);
            // Вызовы Rand перед расхождением — сравнить с randring.txt отчёта (tools/compare_randring.py).
            if (RandRing.Count > 0) File.WriteAllText(Path.Combine(dir, $"replay-randring-{tick}.txt"), RandRing.DumpText(tick - 400));
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] повтор: таблицы на тике " + tick + ": " + ex.Message);
        }
    }

    private static string Describe(MapHashMessage replay, MapHashMessage recorded)
    {
        var diff = new List<string>();
        foreach (HashPart p in replay.Parts)
        {
            HashPart? q = recorded.Parts.FirstOrDefault(x => x.Name == p.Name);
            if (q is { } r && r.Value != p.Value) diff.Add(p.Name);
        }
        string where = replay.MapId == ProtocolIds.WorldMapId ? "мир" : "карта " + replay.MapId;
        return $"{where}, тик {replay.Tick}: повтор {replay.Total:X16}, записано {recorded.Total:X16}" + (diff.Count > 0 ? "; различаются: " + string.Join(", ", diff) : "");
    }

    private static void Finish(int tick)
    {
        RandTracer.Stop();
        log.AppendLine($"повтор дошёл до тика {tick}");
        log.AppendLine($"со своими хешами записавшего: совпало {matched} из {compared}" + (firstMismatch != null ? "; первое расхождение — " + firstMismatch : ""));
        if (other.Count > 0)
            log.AppendLine($"с хешами другого игрока: совпало {matchedOther} из {comparedOther}" + (firstMismatchOther != null ? "; первое расхождение — " + firstMismatchOther : ""));
        // По отдельности для каждой карты и мира: в хеше мира бывает шум интерфейса (архив сообщений автора), он не должен скрывать карту.
        foreach (var kv in firstByMap.OrderBy(k => k.Key)) log.AppendLine("  свои, первое по " + kv.Value);
        foreach (var kv in firstByMapOther.OrderBy(k => k.Key)) log.AppendLine("  другого, первое по " + kv.Value);
        File.WriteAllText(ResultPath, log.ToString());
        TestAutomation.Note($"replay: done at tick {tick}: own {matched}/{compared}, other {matchedOther}/{comparedOther}; {ResultPath}");
        Log.Message("[RWMLWC] повтор окончен: " + ResultPath);
        file = null;
        LockstepClient.Disconnect("повтор окончен");
        if (quit) Root.Shutdown();
    }
}

/// <summary>Соединение повтора: отдаёт записанные сообщения (после Release), отправленное — только хеши на сравнение.</summary>
internal sealed class ReplayConnection : IConnection
{
    private readonly ConcurrentQueue<Message> _in = new();
    private readonly List<byte[]> _bodies;
    private bool _released;
    private readonly TaskCompletionSource _closed = new();

    public ReplayConnection(List<byte[]> bodies) => _bodies = bodies;

    public void Release()
    {
        if (_released) return;
        _released = true;
        foreach (byte[] b in _bodies) _in.Enqueue(ProtocolCodec.DecodeBody(b));
    }

    public bool Drained => _released && _in.IsEmpty;
    public string Remote => "replay";
    public bool IsOpen => CloseReason == null;
    public string? CloseReason { get; private set; }
    public Task Closed => _closed.Task;

    public void Send(Message message)
    {
        if (message is MapHashMessage h) ReplayPlayer.OnHashSent(h);
    }

    public bool TryReceive(out Message message) => _in.TryDequeue(out message!);
    public ValueTask<Message> ReceiveAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public void Close(string reason)
    {
        CloseReason ??= reason;
        _closed.TrySetResult();
    }

    public void SendPing() { }
    public int RoundTripMs => 0;
    public ValueTask DisposeAsync() { Close("закрыто"); return ValueTask.CompletedTask; }
}
