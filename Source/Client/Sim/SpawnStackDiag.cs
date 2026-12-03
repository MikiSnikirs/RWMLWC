using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Только для разбора (метка spawnstack=Def1,Def2 в arm-determinism-run.txt или replay.txt): при появлении вещи
/// этих видов пишет в журнал прогона тик, номер и стек вызовов — откуда она взялась (расхождение 03.12: падающая
/// капсула DropPodIncoming с вещами из места на карте мира была только у одного игрока).
/// </summary>
internal static class SpawnStackDiag
{
    private static HashSet<string>? defs;

    internal static void Install(Harmony harmony)
    {
        defs = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in new[] { "arm-determinism-run.txt", "replay.txt" })
        {
            string path = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", file);
            if (!File.Exists(path)) continue;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith("spawnstack=", StringComparison.Ordinal))
                    foreach (string d in line.Substring(11).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) defs.Add(d);
            }
        }
        if (defs.Count == 0) return;
        var postfix = new HarmonyMethod(typeof(SpawnStackDiag), nameof(Postfix));
        foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(GenSpawn)).Where(m => m.Name == "Spawn" && m.ReturnType == typeof(Thing) && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(Thing)))
            harmony.Patch(m, postfix: postfix);
        Log.Message("[RWMLWC] spawnstack: " + string.Join(",", defs));
    }

    private static void Postfix(Thing __result)
    {
        if (__result == null || defs == null || !defs.Contains(__result.def.defName)) return;
        string stack = string.Join(" <- ", new System.Diagnostics.StackTrace(1, false).GetFrames()!.Take(30)
            .Select(f => f.GetMethod()).Where(m => m != null).Select(m => m!.DeclaringType?.Name + "." + m.Name));
        TestAutomation.Note($"spawnstack: tick {Find.TickManager.TicksGame} {__result.def.defName}#{__result.thingIDNumber} at {__result.Position} inTick={MapRandContext.InTick} stack {stack}");
    }
}

[StaticConstructorOnStartup]
internal static class SpawnStackDiagStartup
{
    static SpawnStackDiagStartup()
    {
        try { SpawnStackDiag.Install(RwmlwcMod.HarmonyInstance); } catch (Exception ex) { Log.Warning("[RWMLWC] spawnstack: " + ex.Message); }
    }
}
