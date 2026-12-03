using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Замер кадра на карте мира (жалоба 03.12: «открыл карту мира — у второго игрока пауза»; в тесте у открывшего ~3 кадра/с).
/// Включается меткой автопрогона worldprof=1 или в режиме разработчика (действие RWMLWC). Пока открыта карта мира,
/// время методов отрисовки мира (вместе с патчами модов) копится и раз в 5 с пишется в журнал: мс на кадр по методам.
/// </summary>
internal static class WorldFrameProfiler
{
    internal static bool Enabled;
    private static bool patched;
    private static readonly Dictionary<string, double> totals = new Dictionary<string, double>();
    private static int frames;
    private static float startedAt = -1f;
    private static readonly Stopwatch frameWatch = new Stopwatch();
    private static double frameTotal;

    [ThreadStatic] private static Stack<long>? stack;

    internal static void Arm()
    {
        if (patched) { Enabled = true; return; }
        patched = true;
        Enabled = true;
        Harmony h = new Harmony("MikiSnikirs.RWMLWC.WorldFrameProfiler");
        HarmonyMethod pre = new HarmonyMethod(typeof(WorldFrameProfiler), nameof(Pre)) { priority = Priority.First };
        HarmonyMethod post = new HarmonyMethod(typeof(WorldFrameProfiler), nameof(Post)) { priority = Priority.Last };
        foreach (MethodBase m in Targets())
        {
            try { h.Patch(m, prefix: pre, postfix: post); }
            catch (Exception ex) { Log.Warning("[RWMLWC] worldprof: " + m.DeclaringType?.Name + "." + m.Name + ": " + ex.Message); }
        }
        HarmonyMethod regen = new HarmonyMethod(typeof(WorldFrameProfiler), nameof(RegenPost));
        foreach (Type t in GenTypes.AllSubclassesNonAbstract(typeof(global::RimWorld.Planet.WorldDrawLayerBase)))
        {
            MethodInfo? m = AccessTools.DeclaredMethod(t, "Regenerate");
            if (m == null) continue;
            try { h.Patch(m, postfix: regen); } catch (Exception ex) { Log.Warning("[RWMLWC] worldprof regen: " + t.Name + ": " + ex.Message); }
        }
        TestAutomation.Note("worldprof: armed");
    }

    private static IEnumerable<MethodBase> Targets()
    {
        var list = new List<MethodBase?>
        {
            AccessTools.Method("RimWorld.WorldInterface:WorldInterfaceUpdate"),
            AccessTools.Method("RimWorld.WorldInterface:WorldInterfaceOnGUI"),
            AccessTools.Method("RimWorld.Planet.WorldRenderer:DrawWorldLayers"),
            AccessTools.Method("RimWorld.Planet.ExpandableWorldObjectsUtility:ExpandableWorldObjectsOnGUI"),
            AccessTools.Method("RimWorld.Planet.WorldDynamicDrawManager:DrawDynamicWorldObjects"),
            AccessTools.Method("RimWorld.Planet.World:WorldUpdate"),
            AccessTools.Method("RimWorld.UIRoot_Play:UIRootOnGUI"),
            AccessTools.Method("RimWorld.UIRoot_Play:UIRootUpdate"),
            AccessTools.Method("Verse.Root_Play:Update"),
            AccessTools.Method("Verse.Game:UpdatePlay"),
            AccessTools.Method("RimWorld.Planet.WorldGizmoUtility:WorldUIOnGUI"),
        };
        foreach (Type t in GenTypes.AllSubclassesNonAbstract(typeof(global::RimWorld.Planet.WorldDrawLayerBase)))
        {
            list.Add(AccessTools.DeclaredMethod(t, "Render") ?? null);
            list.Add(AccessTools.DeclaredMethod(t, "RegenerateNow") ?? null);
        }
        list.Add(AccessTools.Method(typeof(global::RimWorld.Planet.WorldDrawLayerBase), "Render"));
        list.Add(AccessTools.Method(typeof(global::RimWorld.Planet.WorldDrawLayerBase), "RegenerateNow"));
        return list.Where(m => m != null && !m.IsAbstract).Distinct()!;
    }

    private static void Pre(out long __state) => __state = Enabled && WorldRendererUtility.WorldSelected ? Stopwatch.GetTimestamp() : 0;

    private static void Post(MethodBase __originalMethod, long __state)
    {
        if (__state == 0) return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        string key = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
        totals[key] = (totals.TryGetValue(key, out double v) ? v : 0) + ms;
    }

    // Перестройка слоя (IEnumerable, идёт кусками в долгой операции): время всех шагов по слою.
    private static void RegenPost(object __instance, ref System.Collections.IEnumerable __result)
    {
        if (!Enabled) return;
        __result = Timed(__result, __instance.GetType().Name);
    }

    private static System.Collections.IEnumerable Timed(System.Collections.IEnumerable inner, string name)
    {
        var sw = Stopwatch.StartNew();
        System.Collections.IEnumerator e = inner.GetEnumerator();
        sw.Stop();
        while (true)
        {
            sw.Start();
            bool more = e.MoveNext();
            sw.Stop();
            if (!more) break;
            yield return e.Current;
        }
        TestAutomation.Note($"worldprof: regenerate {name} {sw.Elapsed.TotalMilliseconds:F0} ms");
    }

    /// <summary>Раз в кадр (из LockstepClient): считать кадры и раз в 5 с писать итог.</summary>
    internal static void Frame()
    {
        if (!Enabled) return;
        if (!WorldRendererUtility.WorldSelected)
        {
            if (frames > 0) Flush();
            startedAt = -1f;
            return;
        }
        if (startedAt < 0f) { startedAt = UnityEngine.Time.realtimeSinceStartup; frameTotal = 0; }
        frames++;
        frameTotal += UnityEngine.Time.unscaledDeltaTime * 1000.0;
        if (UnityEngine.Time.realtimeSinceStartup - startedAt >= 5f) Flush();
    }

    private static void Flush()
    {
        if (frames == 0) return;
        string top = string.Join(", ", totals.OrderByDescending(kv => kv.Value).Take(15).Select(kv => $"{kv.Key} {kv.Value / frames:F1}"));
        TestAutomation.Note($"worldprof: {frames} frames, {frameTotal / frames:F1} ms/frame; ms/frame: {top}");
        Log.Message($"[RWMLWC] карта мира: {frames} кадров, {frameTotal / frames:F1} мс/кадр; {top}");
        totals.Clear();
        frames = 0;
        startedAt = UnityEngine.Time.realtimeSinceStartup;
        frameTotal = 0;
    }

    [LudeonTK.DebugAction("RWMLWC", "World map frame profiler", allowedGameStates = LudeonTK.AllowedGameStates.Playing)]
    private static void Toggle()
    {
        if (Enabled) { Enabled = false; Messages.Message("RWMLWC: замер карты мира выключен", RimWorld.MessageTypeDefOf.NeutralEvent, false); }
        else { Arm(); Messages.Message("RWMLWC: замер карты мира включён (итог — в журнале раз в 5 с)", RimWorld.MessageTypeDefOf.NeutralEvent, false); }
    }
}
