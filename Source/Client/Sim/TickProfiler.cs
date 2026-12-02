using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Только для проверок (метка tickprofile=N): на тике N меряет время компонентов карты, мира и игры и крупных частей
/// тика; пишет в журнал прогона самые долгие. Для поиска тяжёлых тиков (slow tick в TickTimer).
/// </summary>
internal static class TickProfiler
{
    internal static int TargetTick = -1;
    private static readonly Dictionary<string, double> totals = new Dictionary<string, double>();
    private static bool installed;

    internal static bool Active => TargetTick >= 0 && Find.TickManager != null && Find.TickManager.TicksGame == TargetTick;

    internal static void Install(Harmony harmony)
    {
        if (installed) return;
        installed = true;
        try
        {
            string arm = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
            if (System.IO.File.Exists(arm))
                foreach (string raw in System.IO.File.ReadAllLines(arm))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("tickprofile=", StringComparison.Ordinal) && int.TryParse(line.Substring(12), out int t)) TargetTick = t;
                }
        }
        catch (Exception) { }
        if (TargetTick < 0) return;
        var prefix = new HarmonyMethod(typeof(TickProfiler), nameof(Prefix));
        var finalizer = new HarmonyMethod(typeof(TickProfiler), nameof(Finalizer));
        var targets = new List<MethodBase>();
        void Add(Type baseType, string name)
        {
            foreach (Type t in GenTypes.AllSubclasses(baseType).Concat(new[] { baseType }))
            {
                MethodInfo? m = AccessTools.DeclaredMethod(t, name, Type.EmptyTypes);
                if (m != null && !m.IsAbstract && m.GetMethodBody() != null) targets.Add(m);
            }
        }
        Add(typeof(MapComponent), nameof(MapComponent.MapComponentTick));
        Add(typeof(WorldComponent), nameof(WorldComponent.WorldComponentTick));
        Add(typeof(GameComponent), nameof(GameComponent.GameComponentTick));
        foreach (var (type, name) in new[] { (typeof(Map), "MapPreTick"), (typeof(Map), "MapPostTick"), (typeof(RimWorld.Planet.World), "WorldTick"), (typeof(RimWorld.Planet.World), "WorldPostTick"),
                     (typeof(Storyteller), "StorytellerTick"), (typeof(TickList), "Tick"), (typeof(QuestManager), "QuestManagerTick"), (typeof(WorldPawns), "WorldPawnsTick"),
                     (typeof(FactionManager), "FactionManagerTick"), (typeof(StoryWatcher), "StoryWatcherTick"), (typeof(WealthWatcher), "ForceRecount") })
        {
            MethodInfo? m = AccessTools.Method(type, name);
            if (m != null) targets.Add(m);
        }
        int n = 0;
        foreach (MethodBase m in targets.Distinct())
        {
            try { harmony.Patch(m, prefix: prefix, finalizer: finalizer); n++; } catch (Exception) { }
        }
        Log.Message($"[RWMLWC] tickprofile: тик {TargetTick}, методов {n}");
    }

    private static void Prefix(out long __state) => __state = Active ? Stopwatch.GetTimestamp() : 0;

    private static void Finalizer(MethodBase __originalMethod, long __state)
    {
        if (__state == 0) return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        string key = __originalMethod.DeclaringType?.FullName + "." + __originalMethod.Name;
        totals[key] = (totals.TryGetValue(key, out double v) ? v : 0) + ms;
    }

    /// <summary>После тика (TickTimer.End).</summary>
    internal static void AfterTick()
    {
        if (!Active || totals.Count == 0) return;
        TestAutomation.Note($"tickprofile {TargetTick}: " + string.Join("; ", totals.OrderByDescending(kv => kv.Value).Take(15).Select(kv => $"{kv.Key} {kv.Value:0.0} ms")));
        totals.Clear();
    }
}

[StaticConstructorOnStartup]
internal static class TickProfilerStartup
{
    static TickProfilerStartup()
    {
        try { TickProfiler.Install(RwmlwcMod.HarmonyInstance); } catch (Exception ex) { Log.Warning("[RWMLWC] tickprofile: " + ex.Message); }
    }
}
