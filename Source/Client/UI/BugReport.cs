using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using RWMLWC.Client.Sim;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Отчёт об ошибке: игрок пишет, что не так, — отчёт (текст, состояние сессии, журналы игры и мода, хеши,
/// список модов) собирается в zip, сохраняется у игрока в RWMLWC/bugreports/ и, если есть связь с сервером,
/// отправляется ему кусками (ProtocolIds.BugReportMapId, v8). Сервер кладёт его в bugreports/ рядом с копиями мира.
/// </summary>
public static class BugReport
{
    private const int ChunkBytes = 200 * 1024;
    private const long LogTailBytes = 4L * 1024 * 1024;
    private static int nextId = (int)(DateTime.UtcNow.Ticks & 0x3FFFFFFF);

    /// <summary>Собрать, сохранить у себя и отправить на сервер. Возвращает путь локальной копии.</summary>
    private static byte[]? deferred;

    // Запись повтора этого расхождения: кладётся в отчёт, который уходит другому игроку (просьба 03.12 — у Miki записи
    // есть, но остаются у него; с обеими записями повтор сравнивается сразу с хешами другого, -Compare).
    private static (string path, System.Threading.Tasks.Task? task)? deferredReplay;
    private const long MaxReplayBytes = 40L * 1024 * 1024;

    // v14: отчёты других игроков, которые переслал сервер (в куске Tick — номер игрока).
    private static readonly Dictionary<(int from, int id), byte[]?[]> forwarded = new();

    /// <summary>Своё кольцо Rand из последнего отчёта о расхождении — сравнить с кольцом из отчёта другого игрока.</summary>
    private static string? lastOwnRing;

    /// <summary>Свои статические поля из последнего отчёта о расхождении — сравнить с полями другого игрока.</summary>
    private static string? lastOwnStatics;

    public static void OnForwardedChunk(SnapshotChunkMessage chunk)
    {
        try
        {
            if (chunk.ChunkCount <= 0 || chunk.ChunkCount > 512 || chunk.ChunkIndex < 0 || chunk.ChunkIndex >= chunk.ChunkCount) return;
            var key = (chunk.Tick, chunk.SnapshotId);
            if (!forwarded.TryGetValue(key, out byte[]?[]? parts) || parts.Length != chunk.ChunkCount)
                forwarded[key] = parts = new byte[]?[chunk.ChunkCount];
            parts[chunk.ChunkIndex] = chunk.Data;
            if (parts.Any(p => p == null)) return;
            forwarded.Remove(key);
            byte[] zip = parts.SelectMany(p => p!).ToArray();
            string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "bugreports");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"from-player{chunk.Tick}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
            File.WriteAllBytes(path, zip);
            TestAutomation.Note($"bugreport: received report of player {chunk.Tick}, {zip.Length} bytes, {path}");
            WatchFromReport(zip);
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] отчёт другого игрока не сохранён: " + ex.Message);
        }
    }

    /// <summary>Кольцо Rand другого игрока против своего: чьи вызовы разошлись — их стеки писать дальше (RandRing.StackThings).</summary>
    private static void WatchFromReport(byte[] zip)
    {
        try
        {
            if (lastOwnRing == null) return;
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip), System.IO.Compression.ZipArchiveMode.Read);
            var entry = archive.GetEntry("randring.txt");
            if (entry == null) return;
            using var reader = new StreamReader(entry.Open());
            string result = RWMLWC.Client.Sim.RandRing.WatchFromRings(lastOwnRing, reader.ReadToEnd());
            Log.Message("[RWMLWC] разбор расхождения: " + result);
            TestAutomation.Note("bugreport: ring compare: " + result);
            var st = archive.GetEntry("statics.txt");
            if (st != null && lastOwnStatics != null)
            {
                using var sr = new StreamReader(st.Open());
                List<string> diff = RWMLWC.Client.Sim.StaticStateProbe.Diff(lastOwnStatics, sr.ReadToEnd());
                string text = diff.Count == 0 ? "статические поля совпадают" : "статические поля различаются (" + diff.Count + "): " + string.Join("; ", diff.Take(15));
                Log.Message("[RWMLWC] разбор расхождения: " + text);
                TestAutomation.Note("bugreport: statics compare: " + string.Join(" || ", diff));
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] кольца Rand не сравнены: " + ex.Message);
        }
    }

    /// <summary>Отправить отчёт, отложенный до конца общей перезагрузки (зовёт LockstepClient после загрузки снимка).</summary>
    public static void SendDeferred()
    {
        byte[]? zip = deferred;
        deferred = null;
        if (zip == null) return;
        zip = WithReplay(zip);
        bool sent = Send(zip);
        TestAutomation.Note($"bugreport: deferred {zip.Length} bytes, sent={sent}");
    }

    public static string Submit(string userText, bool withThingDumps = false, bool deferSend = false)
    {
        byte[] zip = Collect(userText, withThingDumps, out string stamp);
        string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "bugreports");
        Directory.CreateDirectory(dir);
        string local = Path.Combine(dir, $"bugreport-{stamp}.zip");
        File.WriteAllBytes(local, zip);
        // Отчёт о расхождении собирается до перезагрузки, а отправляется после неё: иначе 0,5–6 МБ отчёта шли по каналу
        // игрока одновременно с общим снимком.
        if (deferSend)
        {
            deferred = zip;
            deferredReplay = RWMLWC.Client.Sim.ReplayRecorder.LastSavedPath is { } rp ? (rp, RWMLWC.Client.Sim.ReplayRecorder.LastSaveTask) : null;
            Log.Message($"[RWMLWC] отчёт об ошибке: {zip.Length} байт, сохранён {local}, отправка — после перезагрузки");
            TestAutomation.Note($"bugreport: {zip.Length} bytes, local {local}, send deferred");
            return local;
        }
        bool sent = Send(zip);
        Log.Message($"[RWMLWC] отчёт об ошибке: {zip.Length} байт, сохранён {local}, на сервер {(sent ? "отправлен" : "не отправлен (нет связи)")}");
        TestAutomation.Note($"bugreport: {zip.Length} bytes, local {local}, sent={sent}");
        return local;
    }

    private static byte[] WithReplay(byte[] zip)
    {
        var replay = deferredReplay;
        deferredReplay = null;
        if (replay == null) return zip;
        try
        {
            replay.Value.task?.Wait(5000); // запись сжимается в фоне; к концу общей перезагрузки обычно готова
            FileInfo fi = new FileInfo(replay.Value.path);
            if (!fi.Exists || fi.Length > MaxReplayBytes)
            {
                TestAutomation.Note($"bugreport: replay not attached ({(fi.Exists ? fi.Length + " bytes" : "no file")})");
                return zip;
            }
            using MemoryStream ms = new MemoryStream();
            ms.Write(zip, 0, zip.Length);
            using (ZipArchive za = new ZipArchive(ms, ZipArchiveMode.Update, true))
            {
                za.CreateEntryFromFile(fi.FullName, fi.Name, CompressionLevel.NoCompression); // запись уже сжата
            }
            TestAutomation.Note($"bugreport: replay {fi.Name} attached, {fi.Length} bytes");
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] запись повтора к отчёту не приложена: " + ex.Message);
            return zip;
        }
    }

    private static bool Send(byte[] zip)
    {
        if (LockstepClient.Connection is not { } connection || LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            return false;
        }
        int id = ++nextId;
        int count = Math.Max(1, (zip.Length + ChunkBytes - 1) / ChunkBytes);
        int tick = Find.TickManager?.TicksGame ?? 0;
        for (int i = 0; i < count; i++)
        {
            int offset = i * ChunkBytes;
            int len = Math.Min(ChunkBytes, zip.Length - offset);
            byte[] part = new byte[Math.Max(0, len)];
            Buffer.BlockCopy(zip, offset, part, 0, part.Length);
            connection.Send(new SnapshotChunkMessage
            {
                SnapshotId = id,
                MapId = ProtocolIds.BugReportMapId,
                Tick = tick,
                ChunkIndex = i,
                ChunkCount = count,
                Data = part,
            });
        }
        return true;
    }

    private static byte[] Collect(string userText, bool withThingDumps, out string stamp)
    {
        DateTime now = DateTime.UtcNow;
        stamp = now.ToString("yyyyMMdd-HHmmss");
        using MemoryStream ms = new MemoryStream();
        using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            AddText(zip, "report.txt", Describe(userText, now));
            AddFileTail(zip, "Player.log", PlayerLogPath());
            string modDir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC");
            AddFileTail(zip, "automation-log.txt", Path.Combine(modDir, "automation-log.txt"));
            if (Directory.Exists(modDir))
            {
                // Только файл хешей текущего прогона (за последние 2 ч): в обычной игре его нет, а старый только путает.
                foreach (string hash in Directory.GetFiles(modDir, "hash-*.txt").Where(f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddHours(-2)).OrderByDescending(File.GetLastWriteTimeUtc).Take(1))
                {
                    AddFileTail(zip, Path.GetFileName(hash), hash);
                }
            }
            AddText(zip, "state.txt", StateDigest() + "\n" + LockstepClient.CmdDigest + "\n");
            // v14: последняя проверка «сохранить → загрузить» (если этот игрок отдавал общий снимок).
            if (RWMLWC.Client.Sim.SaveLoadCheck.LastReport.Length > 0) AddText(zip, "saveload-check.txt", RWMLWC.Client.Sim.SaveLoadCheck.LastReport);
            // T-087: вызовы Rand последних ~400 тиков перед расхождением (сравнение — tools/compare_randring.py).
            if (Current.Game != null && RWMLWC.Client.Sim.RandRing.Count > 0)
            {
                int since = (LockstepClient.LastDesyncTick >= 0 ? LockstepClient.LastDesyncTick : Find.TickManager.TicksGame) - 400;
                lastOwnStatics = RWMLWC.Client.Sim.StaticStateProbe.Dump();
                AddText(zip, "statics.txt", lastOwnStatics);
                lastOwnRing = RWMLWC.Client.Sim.RandRing.DumpText(since);
                AddText(zip, "randring.txt", lastOwnRing);
                if (RWMLWC.Client.Sim.RandRing.StackThings.Count > 0) AddText(zip, "randstack.txt", RWMLWC.Client.Sim.RandRing.DumpStacks(since - 20000));
            }
            if (withThingDumps && Current.Game != null)
            {
                foreach (Map map in Find.Maps)
                {
                    try
                    {
                        StringBuilder dump = new StringBuilder();
                        MapStateHasher.DumpThings(map, dump);
                        AddText(zip, $"things-map{map.uniqueID}.txt", dump.ToString());
                        StringBuilder pawns = new StringBuilder();
                        MapStateHasher.DumpPawns(map, pawns);
                        AddText(zip, $"pawns-map{map.uniqueID}.txt", pawns.ToString());
                        AddText(zip, $"reservations-map{map.uniqueID}.txt", RWMLWC.Client.Sim.ReservationDigest.Dump(map));
                        // Разбивка на тике, где сервер увидел расхождение, — одинаковый тик у обоих игроков.
                        int at = LockstepClient.DesyncHashTick;
                        string? atDump = at >= 0 ? MapStateHasher.PawnsAt(map.uniqueID, at) : null;
                        if (atDump != null) AddText(zip, $"pawns-at-{at}-map{map.uniqueID}.txt", atDump);
                        // v14: таблица вещей на том же тике — какие именно вещи разошлись (tools/compare_bugreports.py).
                        string? thingsAt = at >= 0 ? MapStateHasher.ThingsAt(map.uniqueID, at) : null;
                        if (thingsAt != null) AddText(zip, $"things-at-{at}-map{map.uniqueID}.txt", thingsAt);
                    }
                    catch (Exception ex)
                    {
                        AddText(zip, $"things-map{map.uniqueID}.error.txt", ex.ToString());
                    }
                }
            }
            AddText(zip, "mods.txt", string.Join("\n", LoadedModManager.RunningModsListForReading.Select(m => $"{m.PackageId} | {m.Name}")));
        }
        return ms.ToArray();
    }

    /// <summary>Хеш мира и карт по частям — по двум отчётам одного расхождения видно, какая часть разошлась.</summary>
    private static string StateDigest()
    {
        if (Current.Game == null)
        {
            return "нет игры";
        }
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"tick={Find.TickManager.TicksGame}");
        try
        {
            sb.AppendLine("world;" + WorldStateHasher.Parts());
        }
        catch (Exception ex)
        {
            sb.AppendLine("world: " + ex.Message);
        }
        foreach (Map map in Find.Maps)
        {
            try
            {
                sb.AppendLine($"map{map.uniqueID};" + MapStateHasher.Compute(map));
            }
            catch (Exception ex)
            {
                sb.AppendLine($"map{map.uniqueID}: " + ex.Message);
            }
        }
        return sb.ToString();
    }

    private static DateTime lastAuto = DateTime.MinValue;

    /// <summary>Расхождение замечено сервером: отчёт с разбором хеша и списками вещей — у себя и на сервер, не чаще раза в 5 минут.</summary>
    public static void OnDesync(int tick)
    {
        LogArchive.OnDesync(tick); // журнал — при каждом расхождении, даже если отчёт пропущен (не чаще раза в 5 минут)
        if ((DateTime.UtcNow - lastAuto).TotalMinutes < 5)
        {
            return;
        }
        lastAuto = DateTime.UtcNow;
        try
        {
            Submit($"(автоматически) сервер заметил расхождение, тик {tick}", withThingDumps: true, deferSend: true);
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] автоотчёт о расхождении не собран: " + ex.Message);
        }
    }

    private static string Describe(string userText, DateTime now)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# Отчёт об ошибке RWMLWC");
        sb.AppendLine("Что не так (со слов игрока):");
        sb.AppendLine(userText);
        sb.AppendLine();
        sb.AppendLine($"Время (UTC): {now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Игра: {RimWorld.VersionControl.CurrentVersionStringWithRev}; протокол RWMLWC v{ProtocolInfo.ProtocolVersion}");
        sb.AppendLine($"Сессия: {LockstepClient.CurrentState}; игрок {LockstepClient.PlayerId}");
        foreach (var p in SessionUi.Players)
        {
            sb.AppendLine($"  игрок {p.PlayerId} «{p.Name}», в сети {p.Online}, пинг {p.PingMs} мс");
        }
        if (Current.Game != null)
        {
            sb.AppendLine($"Тик: {Find.TickManager.TicksGame}; скорость {Find.TickManager.CurTimeSpeed}; раздельный счёт {SplitColonies.ModeOn}");
            sb.AppendLine($"Текущая карта: {Find.CurrentMap?.uniqueID.ToString() ?? "-"}; выделено: {string.Join(", ", Find.Selector.SelectedObjects.Take(10).Select(o => o.ToString()))}");
            foreach (Map map in Find.Maps)
            {
                sb.AppendLine($"  карта {map.uniqueID}: {map.Parent?.Label} (#{map.Parent?.ID}), пешек {map.mapPawns.AllPawnsCount}, владелец {RWMLWC.Client.Maps.MapAccess.OwnerOf(map.uniqueID)}");
            }
        }
        return sb.ToString();
    }

    internal static string PlayerLogPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string lowPath = Path.Combine(Path.GetDirectoryName(local) ?? local, "LocalLow", "Ludeon Studios", "RimWorld by Ludeon Studios", "Logs", "Player.log");
        return File.Exists(lowPath) ? lowPath : Path.Combine(GenFilePaths.SaveDataFolderPath, "Logs", "Player.log");
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using Stream s = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open();
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Хвост файла (журнал игра пишет прямо сейчас — открываем с общим доступом).</summary>
    private static void AddFileTail(ZipArchive zip, string name, string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - LogTailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using Stream s = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open();
            fs.CopyTo(s);
        }
        catch (Exception ex)
        {
            AddText(zip, name + ".error.txt", ex.ToString());
        }
    }
}

/// <summary>Окно «Сообщить об ошибке»: поле «что не так» и кнопка «Отправить».</summary>
public sealed class Dialog_BugReport : RWMLWC.Client.SessionView.ModWindow
{
    private string text = "";

    public override Vector2 InitialSize => new Vector2(560f, 380f);

    public Dialog_BugReport()
    {
        forcePause = false;
        doCloseX = true;
        absorbInputAroundWindow = true;
        closeOnClickedOutside = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0f, 0f, inRect.width, 36f), "Сообщить об ошибке");
        Text.Font = GameFont.Small;
        Widgets.Label(new Rect(0f, 40f, inRect.width, 44f),
            "Опишите, что пошло не так и что вы делали перед этим. Вместе с текстом сохранятся журналы игры и мода и состояние сессии.");
        text = Widgets.TextArea(new Rect(0f, 88f, inRect.width, inRect.height - 140f), text);
        if (Widgets.ButtonText(new Rect(inRect.width - 160f, inRect.height - 40f, 160f, 36f), "Отправить"))
        {
            try
            {
                string path = BugReport.Submit(text.NullOrEmpty() ? "(без описания)" : text);
                Messages.Message("RWMLWC: отчёт отправлен и сохранён у вас: " + path, RimWorld.MessageTypeDefOf.TaskCompletion, false);
            }
            catch (Exception ex)
            {
                Log.Error("[RWMLWC] отчёт об ошибке не собран: " + ex);
                Messages.Message("RWMLWC: отчёт не удалось собрать — подробности в журнале", RimWorld.MessageTypeDefOf.RejectInput, false);
            }
            Close();
        }
    }
}
