using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка «сохранить → загрузить» (как heavy mode в Factorio): отдающий общий снимок снимает подробное состояние
/// перед сохранением и сравнивает его с состоянием после загрузки на том же тике. Разница — состояние, которое сейв не
/// переносит (поля модов, кэши): у загрузивших снимок оно уже другое, чем было у отдающего, — источник расхождений сразу
/// после перезагрузки. Итог — в журнал прогона и в RWMLWC/saveload-check.txt (последняя проверка, идёт в отчёт об ошибке).
/// Метка heavymode=N — просить общий снимок каждые N тиков (проверка в автопрогоне, лучше одним клиентом).
/// </summary>
internal static class SaveLoadCheck
{
    private sealed class MapState
    {
        public int id;
        public string parts = "";
        public int[] ids = Array.Empty<int>();
        public ulong[] rows = Array.Empty<ulong>();
        public int[] defs = Array.Empty<int>();
        public string pawns = "";
    }

    private sealed class State
    {
        public int tick;
        public readonly List<MapState> maps = new();
        public string world = "";
        public ulong worldHash;
    }

    private static State? before;

    /// <summary>Текст последней проверки; пусто — проверок не было.</summary>
    public static string LastReport { get; private set; } = "";

    public static string FilePath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "saveload-check.txt");

    private static State Take(int tick)
    {
        var s = new State { tick = tick };
        foreach (Map map in Find.Maps)
        {
            if (PerMapSim.IsSleeping(map)) continue;
            MapStateHash h = MapStateHasher.Compute(map);
            var sb = new StringBuilder();
            MapStateHasher.DumpPawns(map, sb);
            s.maps.Add(new MapState
            {
                id = map.uniqueID,
                parts = h.ToString(),
                ids = MapStateHasher.lastRowIds.ToArray(),
                rows = MapStateHasher.lastRowHashes.ToArray(),
                defs = MapStateHasher.lastRowDefs.ToArray(),
                pawns = sb.ToString(),
            });
        }
        s.world = WorldStateHasher.Parts();
        s.worldHash = WorldStateHasher.Compute();
        return s;
    }

    /// <summary>Перед сохранением общего снимка (отдающий, между тиками).</summary>
    public static void Before(int tick)
    {
        try
        {
            before = Take(tick);
        }
        catch (Exception ex)
        {
            before = null;
            TestAutomation.Note("saveload: capture before FAILED: " + ex.Message);
        }
    }

    /// <summary>Первый кадр после загрузки снимка: сравнить с состоянием до сохранения.</summary>
    public static void After(int tick)
    {
        State? pre = before;
        before = null;
        if (pre == null) return;
        if (pre.tick != tick)
        {
            TestAutomation.Note($"saveload: tick changed {pre.tick} -> {tick}, not compared");
            return;
        }
        try
        {
            State post = Take(tick);
            int differences;
            string report = Diff(pre, post, out differences);
            LastReport = report;
            File.WriteAllText(FilePath, report);
            if (differences > 0) File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", $"saveload-check-{tick}.txt"), report);
            TestAutomation.Note(differences == 0
                ? $"saveload: tick {tick} — state identical after save/load"
                : $"saveload: tick {tick} — {differences} differences after save/load (RWMLWC/saveload-check.txt)");
            if (differences > 0) Log.Warning($"[RWMLWC] сохранение и загрузка изменили состояние на тике {tick}: {differences} различий — RWMLWC/saveload-check.txt");
        }
        catch (Exception ex)
        {
            TestAutomation.Note("saveload: compare FAILED: " + ex.Message);
        }
    }

    private static string Diff(State a, State b, out int differences)
    {
        differences = 0;
        var sb = new StringBuilder();
        sb.AppendLine($"# RWMLWC: проверка сохранения и загрузки, тик {a.tick}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        if (a.worldHash != b.worldHash || a.world != b.world)
        {
            differences++;
            sb.AppendLine("## мир: различается");
            foreach (string line in FieldDiff(a.world, b.world)) sb.AppendLine("  " + line);
        }
        foreach (MapState ma in a.maps)
        {
            MapState? mb = b.maps.FirstOrDefault(m => m.id == ma.id);
            if (mb == null)
            {
                differences++;
                sb.AppendLine($"## карта {ma.id}: после загрузки нет");
                continue;
            }
            List<string> partDiff = FieldDiff(ma.parts, mb.parts).ToList();
            int dupA = ma.ids.Length - ma.ids.Distinct().Count();
            int dupB = mb.ids.Length - mb.ids.Distinct().Count();
            if (dupA > 0 || dupB > 0)
            {
                differences++;
                sb.AppendLine($"## карта {ma.id}: повторяющихся номеров вещей до {dupA}, после {dupB}");
                foreach (var g in mb.ids.Select((id, i) => (id, i)).GroupBy(x => x.id).Where(g => g.Count() > 1).Take(20))
                    sb.AppendLine($"  номер {g.Key}: " + string.Join(", ", g.Select(x => DefName(mb.defs[x.i]))));
            }
            var rowsB = new Dictionary<int, (ulong row, int def)>(mb.ids.Length);
            for (int i = 0; i < mb.ids.Length; i++) rowsB[mb.ids[i]] = (mb.rows[i], mb.defs[i]);
            var rowsA = new Dictionary<int, (ulong row, int def)>(ma.ids.Length);
            for (int i = 0; i < ma.ids.Length; i++) rowsA[ma.ids[i]] = (ma.rows[i], ma.defs[i]);
            var lines = new List<string>();
            var missing = new List<(int id, ulong row, int def)>();
            var appeared = new List<(int id, ulong row, int def)>();
            foreach (var kv in rowsA)
            {
                if (!rowsB.TryGetValue(kv.Key, out var rb)) missing.Add((kv.Key, kv.Value.row, kv.Value.def));
                else if (rb.row != kv.Value.row) lines.Add($"  вещь {kv.Key} ({DefName(kv.Value.def)}): свойства различаются");
            }
            foreach (var kv in rowsB)
                if (!rowsA.ContainsKey(kv.Key)) appeared.Add((kv.Key, kv.Value.row, kv.Value.def));
            // Камни и обломки с полной прочностью сейв хранит сжатой сеткой без номеров (CompressibilityDeciderUtility):
            // после загрузки они получают новые номера — одинаково у всех, кто грузит тот же сейв. Сопоставляем по свойствам.
            var pool = appeared.GroupBy(x => x.row).ToDictionary(g => g.Key, g => g.Count());
            int renumbered = 0;
            foreach (var m in missing)
            {
                if (pool.TryGetValue(m.row, out int left) && left > 0) { pool[m.row] = left - 1; renumbered++; }
                else lines.Add($"  вещь {m.id} ({DefName(m.def)}): после загрузки нет");
            }
            var leftRows = new Dictionary<ulong, int>(pool);
            foreach (var a2 in appeared)
                if (leftRows.TryGetValue(a2.row, out int left) && left > 0) { leftRows[a2.row] = left - 1; lines.Add($"  вещь {a2.id} ({DefName(a2.def)}): появилась после загрузки"); }
            if (renumbered > 0) sb.AppendLine($"## карта {ma.id}: перенумеровано при загрузке (сжатые сейвом камни и обломки), свойства совпали: {renumbered}");
            if (partDiff.Count > 0)
            {
                // Только номера вещей (things, tId, total) и всё объяснено перенумерацией — не различие.
                // Хеши вещей считаются по списку, отсортированному по номеру: новые номера меняют и порядок, поэтому
                // сдвигаются и части по свойствам (tDef, tPos…), хотя каждая вещь сопоставилась.
                string[] orderDependent = { "things:", "total:", "tId:", "tDef:", "tPos:", "tRot:", "tStack:", "tHp:" };
                bool onlyIds = renumbered > 0 && lines.Count == 0 && partDiff.All(p => orderDependent.Any(p.StartsWith));
                if (!onlyIds) differences++;
                sb.AppendLine($"## карта {ma.id}: части хеша различаются" + (onlyIds ? " (только номера — из-за перенумерации)" : ""));
                foreach (string line in partDiff) sb.AppendLine("  " + line);
            }
            if (lines.Count > 0)
            {
                differences += lines.Count;
                sb.AppendLine($"## карта {ma.id}: вещей различается {lines.Count}");
                foreach (string l in lines.Take(200)) sb.AppendLine(l);
            }
            var pa = ma.pawns.Split('\n');
            var pb = new HashSet<string>(mb.pawns.Split('\n'));
            var pawnLines = pa.Where(l => l.Length > 0 && !pb.Contains(l)).ToList();
            if (pawnLines.Count > 0)
            {
                differences += pawnLines.Count;
                var byId = mb.pawns.Split('\n').Where(l => l.Length > 0).ToDictionary(l => l.Split(';')[0], l => l);
                sb.AppendLine($"## карта {ma.id}: пешек различается {pawnLines.Count}");
                foreach (string l in pawnLines.Take(50))
                {
                    string id = l.Split(';')[0];
                    sb.AppendLine("  до:    " + l.TrimEnd('\r'));
                    sb.AppendLine("  после: " + (byId.TryGetValue(id, out string? after) ? after.TrimEnd('\r') : "(нет)"));
                    if (after != null) foreach (string f in FieldDiff(l.TrimEnd('\r'), after.TrimEnd('\r'))) sb.AppendLine("    " + f);
                }
            }
        }
        if (differences == 0) sb.AppendLine("различий нет");
        return sb.ToString();
    }

    // Поля «ключ=значение;…»: какие отличаются.
    private static IEnumerable<string> FieldDiff(string a, string b)
    {
        Dictionary<string, string> Parse(string s) => s.Split(';').Select(p => p.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        var da = Parse(a);
        var db = Parse(b);
        foreach (var kv in da)
        {
            db.TryGetValue(kv.Key, out string? v);
            if (v != kv.Value) yield return $"{kv.Key}: {Short(kv.Value)} → {Short(v ?? "(нет)")}";
        }
    }

    private static string Short(string s) => s.Length > 300 ? s.Substring(0, 300) + "…" : s;

    private static string DefName(int shortHash) => DefDatabase<ThingDef>.GetByShortHash((ushort)shortHash)?.defName ?? shortHash.ToString();
}
