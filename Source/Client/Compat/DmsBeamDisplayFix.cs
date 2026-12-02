using System;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;

namespace RWMLWC.Client.Compat;

/// <summary>
/// DMS Synthriada (DMSSR), лучевая турель: показ заряда на кнопке (Gizmo_MechParticleBeamCharge → Verb_MechParticleBeam.
/// GetDisplayChargePercent) сглаживает значение и пишет поля smoothedChargePercent и lastChargeUpdateTick — у того,
/// кто видит кнопку; поле сохраняется, и сохранения игроков расходились (сканер кнопок, коллекция 3848446320).
/// На игру поле не влияет — только показ. Вне симуляции поля после вызова возвращаются. Без мода патч не ставится.
/// </summary>
[HarmonyPatch]
internal static class Patch_DmsBeam_DisplayChargePercent
{
    private static readonly Type? VerbType = AccessTools.TypeByName("DMSSR.Verbs.Verb_MechParticleBeam");
    private static readonly FieldInfo? Smoothed = VerbType == null ? null : AccessTools.Field(VerbType, "smoothedChargePercent");
    private static readonly FieldInfo? LastTick = VerbType == null ? null : AccessTools.Field(VerbType, "lastChargeUpdateTick");

    private static MethodBase? TargetMethod() => VerbType == null ? null : AccessTools.Method(VerbType, "GetDisplayChargePercent");

    private static bool Prepare() => TargetMethod() != null && Smoothed != null && LastTick != null;

    private static void Prefix(object __instance, out (bool restore, object? smoothed, object? last) __state)
    {
        __state = SimUi.Interface && LockstepClient.InSession ? (true, Smoothed!.GetValue(__instance), LastTick!.GetValue(__instance)) : (false, null, null);
    }

    private static void Finalizer(object __instance, (bool restore, object? smoothed, object? last) __state)
    {
        if (!__state.restore) return;
        Smoothed!.SetValue(__instance, __state.smoothed);
        LastTick!.SetValue(__instance, __state.last);
    }
}
