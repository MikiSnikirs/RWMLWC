using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>Проверки: настроение одной пешки (ключ watchpawn=номер) на каждом шаге потребности — с мыслями и их вкладом.</summary>
[HarmonyPatch(typeof(Need_Mood), nameof(Need_Mood.NeedInterval))]
internal static class PawnMoodWatch
{
    internal static int PawnId = -1;
    private static readonly AccessTools.FieldRef<Need, Pawn> pawnRef = AccessTools.FieldRefAccess<Need, Pawn>("pawn");
    private static readonly List<Thought> tmp = new List<Thought>();

    private static void Postfix(Need_Mood __instance)
    {
        if (PawnId < 0) return;
        Pawn p = pawnRef(__instance);
        if (p == null || p.thingIDNumber != PawnId) return;
        tmp.Clear();
        __instance.thoughts.GetAllMoodThoughts(tmp);
        CultureInfo inv = CultureInfo.InvariantCulture;
        TestAutomation.Note($"moodwatch: tick {Find.TickManager.TicksGame} {p.thingIDNumber} cur={__instance.CurLevel.ToString("R", inv)} instant={__instance.CurInstantLevel.ToString("R", inv)} thoughts="
            + string.Join(",", tmp.Select(t => t.def.defName + ":" + t.MoodOffset().ToString("R", inv)))
            + " faction=" + string.Join(",", p.MapHeld.mapPawns.SpawnedPawnsInFaction(p.Faction).Select(x => x.thingIDNumber + ":" + (x.genes?.Xenotype?.defName ?? "-") + ":" + (x.genes?.CustomXenotype?.name ?? "") + ":" + (p.Ideo?.IsPreferredXenotype(x) ?? false)))
            + " ideo=" + p.Ideo?.id + " pref=" + string.Join("/", p.Ideo?.PreferredXenotypes.Select(x => x.defName) ?? Enumerable.Empty<string>()));
    }
}

[HarmonyPatch(typeof(Thought_Situational), nameof(Thought_Situational.RecalculateState))]
internal static class PawnThoughtRecalcWatch
{
    private static void Postfix(Thought_Situational __instance)
    {
        if (PawnMoodWatch.PawnId < 0 || __instance.pawn == null || __instance.pawn.thingIDNumber != PawnMoodWatch.PawnId) return;
        if (__instance.def.defName != "PreferredXenotypeMakeup") return;
        System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(1, false);
        string stack = string.Join(" <- ", Enumerable.Range(0, System.Math.Min(8, st.FrameCount)).Select(i => st.GetFrame(i)?.GetMethod()).Select(m => (m?.DeclaringType?.Name ?? "?") + "." + (m?.Name ?? "?")));
        Pawn p = __instance.pawn;
        TestAutomation.Note($"thoughtwatch: tick {Find.TickManager.TicksGame} inTick={MapRandContext.InTick} ui={SimUi.Interface} stage={__instance.CurStageIndex} spawned={p.Spawned} map={p.MapHeld?.uniqueID} fac={p.Faction?.loadID} list={string.Join(",", p.MapHeld?.mapPawns.SpawnedPawnsInFaction(p.Faction).Select(x => x.thingIDNumber) ?? Enumerable.Empty<int>())} by {stack}");
    }
}
