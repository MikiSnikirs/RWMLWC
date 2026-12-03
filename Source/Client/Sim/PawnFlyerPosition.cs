using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Летящая пешка (PawnFlyer: прыжок, способности) пересчитывает свою клетку (Position) только при отрисовке —
/// RecomputePosition зовут DrawPos и DynamicDrawPhaseAt, тик его не зовёт. У игрока, который видит прыжок, клетка
/// летуна меняется по пути, у другого остаётся стартовой: сетка вещей и всё, что ищет по клеткам, расходятся
/// (рейд с коллекцией 3848446320: тик 18000, отличается только PawnFlyer). Здесь клетка — функция хода симуляции:
/// после каждого тика летуна положение пересчитывается (у всех одинаково), а вне симуляции пересчёт только для
/// картинки — без записи Position и без отметки «посчитано», которую видит тик.
/// </summary>
internal static class PawnFlyerPosition
{
    internal static readonly AccessTools.FieldRef<PawnFlyer, int> LastTick = AccessTools.FieldRefAccess<PawnFlyer, int>("positionLastComputedTick");
    internal static readonly AccessTools.FieldRef<PawnFlyer, int> Flying = AccessTools.FieldRefAccess<PawnFlyer, int>("ticksFlying");
    internal static readonly AccessTools.FieldRef<PawnFlyer, int> FlightTime = AccessTools.FieldRefAccess<PawnFlyer, int>("ticksFlightTime");
    internal static readonly AccessTools.FieldRef<PawnFlyer, Vector3> StartVec = AccessTools.FieldRefAccess<PawnFlyer, Vector3>("startVec");
    internal static readonly AccessTools.FieldRef<PawnFlyer, Vector3> GroundPos = AccessTools.FieldRefAccess<PawnFlyer, Vector3>("groundPos");
    internal static readonly AccessTools.FieldRef<PawnFlyer, Vector3> EffectivePos = AccessTools.FieldRefAccess<PawnFlyer, Vector3>("effectivePos");
    internal static readonly AccessTools.FieldRef<PawnFlyer, float> EffectiveHeight = AccessTools.FieldRefAccess<PawnFlyer, float>("effectiveHeight");
    internal static readonly System.Action<PawnFlyer> Recompute = AccessTools.MethodDelegate<System.Action<PawnFlyer>>(AccessTools.Method(typeof(PawnFlyer), "RecomputePosition"));
}

[HarmonyPatch(typeof(PawnFlyer), "RecomputePosition")]
internal static class Patch_PawnFlyer_RecomputePosition
{
    private static bool Prefix(PawnFlyer __instance)
    {
        if (!LazyPolicyReads.OutsideSim || __instance.GetDirectlyHeldThings().Count == 0)
        {
            return true;
        }
        // Как в игре, но без Position и positionLastComputedTick.
        float t = (float)PawnFlyerPosition.Flying(__instance) / Mathf.Max(1, PawnFlyerPosition.FlightTime(__instance));
        float t2 = __instance.def.pawnFlyer.Worker.AdjustedProgress(t);
        float h = __instance.def.pawnFlyer.Worker.GetHeight(t2);
        Vector3 ground = Vector3.Lerp(PawnFlyerPosition.StartVec(__instance), __instance.DestinationPos, t2);
        PawnFlyerPosition.EffectiveHeight(__instance) = h;
        PawnFlyerPosition.GroundPos(__instance) = ground;
        PawnFlyerPosition.EffectivePos(__instance) = ground + Altitudes.AltIncVect * h + Vector3.forward * (__instance.def.pawnFlyer.heightFactor * h);
        return false;
    }
}

[HarmonyPatch(typeof(PawnFlyer), "TickInterval")]
internal static class Patch_PawnFlyer_TickInterval
{
    private static void Postfix(PawnFlyer __instance)
    {
        if (!LockstepClient.InSession || !__instance.Spawned || __instance.GetDirectlyHeldThings().Count == 0)
        {
            return;
        }
        PawnFlyerPosition.Recompute(__instance);
    }
}
