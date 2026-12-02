using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using UnityEngine;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Combat Extended: гильзы-грязь (Filth_*AmmoCasings — вещи карты) CE кладёт в клетку Verb_ShootCE.drawPos, а это поле
/// заполняет отрисовка оружия (Harmony_PawnRenderer_DrawEquipmentAiming) — у каждого игрока своё, по кадру и камере.
/// Долгий бой с коллекцией 3848446320: расхождение thingPos на гильзах (longraid2, тики 17460–20520).
/// В симуляции на время выстрела drawPos обнуляется — CE берёт caster.DrawPos, а он в тике у всех одинаков
/// (TickStableDrawPos). Вне симуляции не трогается. Без CE патч не ставится.
/// </summary>
[HarmonyPatch]
internal static class Patch_CE_CasingsFromSimPosition
{
    private static readonly Type? VerbType = AccessTools.TypeByName("CombatExtended.Verb_ShootCE");
    private static readonly FieldInfo? DrawPos = VerbType == null ? null : AccessTools.Field(VerbType, "drawPos");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        if (VerbType == null) yield break;
        foreach (string name in new[] { "OnCastSuccessful", "ExternalCallDropCasing" })
        {
            MethodInfo? m = AccessTools.DeclaredMethod(VerbType, name);
            if (m != null) yield return m;
        }
    }

    private static bool Prepare() => VerbType != null && DrawPos != null;

    private static void Prefix(object __instance, out Vector3? __state)
    {
        __state = null;
        if (!PerMapSim.Enabled || !MapRandContext.InTick || VisualRandIsolation.Depth > 0) return;
        __state = (Vector3)DrawPos!.GetValue(__instance);
        DrawPos.SetValue(__instance, Vector3.zero);
    }

    private static void Finalizer(object __instance, Vector3? __state)
    {
        if (__state is { } v) DrawPos!.SetValue(__instance, v);
    }
}
