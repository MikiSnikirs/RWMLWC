using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Диагностика (метка diagjobs=от-до): начало работ колонистов с целями; для HaulToInventory (Pick Up And Haul) —
/// группы хранения по порядку и их первые клетки (так найден разный порядок клеток склада у игроков).
/// </summary>
[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
internal static class JobStartDiag
{
    private static int from = -2, to = -1;

    private static bool InWindow()
    {
        if (from == -2)
        {
            from = -1;
            try
            {
                foreach (string raw in System.IO.File.ReadAllLines(System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt")))
                {
                    string l = raw.Trim();
                    if (!l.StartsWith("diagjobs=", StringComparison.Ordinal)) continue;
                    string[] p = l.Substring(9).Split('-');
                    if (p.Length == 2 && int.TryParse(p[0], out int a) && int.TryParse(p[1], out int b)) { from = a; to = b; }
                }
            }
            catch (Exception) { }
        }
        int t = Find.TickManager?.TicksGame ?? 0;
        return from >= 0 && t >= from && t <= to;
    }

    private static string T(LocalTargetInfo t) => !t.IsValid ? "-" : t.HasThing ? t.Thing.def.defName + "#" + t.Thing.thingIDNumber + "@" + t.Thing.Position : t.Cell.ToString();

    private static void Prefix(Job newJob, Pawn ___pawn)
    {
        if (newJob == null || ___pawn.Faction != Faction.OfPlayer || !___pawn.RaceProps.Humanlike || !InWindow()) return;
        string qa = newJob.targetQueueA == null ? "" : " qA=" + string.Join(",", newJob.targetQueueA.Select(T));
        string qb = newJob.targetQueueB == null ? "" : " qB=" + string.Join(",", newJob.targetQueueB.Select(T));
        string cq = newJob.countQueue == null ? "" : " cnt=" + string.Join(",", newJob.countQueue);
        TestAutomation.Note($"jobstart diag: tick {Find.TickManager.TicksGame} pawn {___pawn.thingIDNumber} {newJob.def.defName} A={T(newJob.targetA)} B={T(newJob.targetB)} C={T(newJob.targetC)} count={newJob.count}{qa}{qb}{cq} inTick={MapRandContext.InTick}");
        if (newJob.def.defName == "HaulToInventory" && newJob.targetQueueA != null && newJob.targetQueueA.Count > 0 && newJob.targetQueueA[0].HasThing)
        {
            Thing thing = newJob.targetQueueA[0].Thing;
            Map map = ___pawn.Map;
            var groups = map.haulDestinationManager.AllGroupsListInPriorityOrder;
            string g = string.Join(" | ", groups.Select(sg => $"{sg.parent.GetType().Name}:{sg.Settings.Priority}:{sg.CellsList.Count}:{(sg.parent as IHaulDestination)?.Accepts(thing)}:" + string.Join(",", sg.CellsList.Take(4))));
            TestAutomation.Note($"store diag: tick {Find.TickManager.TicksGame} thing {thing.thingIDNumber} cur={StoreUtility.CurrentStoragePriorityOf(thing)} groups[{g}]");
        }
    }
}
