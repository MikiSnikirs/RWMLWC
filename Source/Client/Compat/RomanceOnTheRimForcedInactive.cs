using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Input;
using RWMLWC.Client.Input.MpApi;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Romance on the Rim: крестик «отключить потребность романтики» на вкладке потребностей — подтверждение ставит
/// поле Need_Romance.forcedInactive прямо из интерфейса, у остальных игроков потребность оставалась (и ход пешки
/// расходился). Здесь нажатие уходит командой: синхронный метод SetForcedInactive(пешка) через свой Multiplayer API.
/// Без Romance on the Rim ничего не ставится.
/// </summary>
[StaticConstructorOnStartup]
internal static class RomanceOnTheRimForcedInactive
{
    private static readonly Type? NeedType = AccessTools.TypeByName("RomanceOnTheRim.Need_Romance");
    private static readonly FieldInfo? Field = NeedType == null ? null : AccessTools.Field(NeedType, "forcedInactive");

    static RomanceOnTheRimForcedInactive()
    {
        if (NeedType == null || Field == null) return;
        MethodInfo setter = AccessTools.Method(typeof(RomanceOnTheRimForcedInactive), nameof(SetForcedInactive));
        MpSync.Add(new ApiMethod(setter, null));
        Harmony h = new Harmony("MikiSnikirs.RWMLWC.RomanceOnTheRim");
        int patched = 0;
        foreach (MethodInfo m in Writers())
        {
            h.Patch(m, prefix: new HarmonyMethod(typeof(RomanceOnTheRimForcedInactive), nameof(Prefix)));
            patched++;
        }
        if (patched == 0) Log.Warning("[RWMLWC] Romance on the Rim: не найдено, где интерфейс ставит forcedInactive");
    }

    // Методы самой потребности (лямбды кнопки), которые записывают forcedInactive = true.
    private static IEnumerable<MethodInfo> Writers()
    {
        foreach (MethodInfo m in AccessTools.GetDeclaredMethods(NeedType!))
        {
            if (!m.Name.StartsWith("<", StringComparison.Ordinal) || m.GetParameters().Length != 0 || m.IsStatic) continue;
            List<CodeInstruction> code;
            try { code = PatchProcessor.GetOriginalInstructions(m); }
            catch { continue; }
            if (code.Any(ci => ci.opcode == System.Reflection.Emit.OpCodes.Stfld && Equals(ci.operand, Field))) yield return m;
        }
    }

    private static bool Prefix(object __instance)
    {
        if (!CommandBus.CaptureActive) return true;
        if (AccessTools.Field(NeedType!, "pawn")?.GetValue(__instance) is not Pawn pawn) return true;
        SetForcedInactive(pawn); // перехватывается и уходит командой
        return false;
    }

    /// <summary>Синхронный: у всех игроков отключает потребность романтики пешки.</summary>
    internal static void SetForcedInactive(Pawn pawn)
    {
        object? need = pawn?.needs?.AllNeeds.FirstOrDefault(n => NeedType!.IsInstanceOfType(n));
        if (need != null) Field!.SetValue(need, true);
    }
}
