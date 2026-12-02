using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Код тика (игры и модов), который ведёт себя по-разному в зависимости от того, какую карту и где смотрит игрок
/// (Find.CurrentMap, камера). Найдено разбором DLL модов сборки 02.12.2026 (поиск чтения «своих» значений
/// игрока внутри методов тика): при разных открытых картах у игроков общий Rand карты расходился.
/// Исправления действуют только в симуляции сессии (LockstepClient.InSimulation).
/// </summary>
internal static class ViewDependentTick
{
    private static bool InSim => LockstepClient.InSimulation && PerMapSim.Enabled;

    /// <summary>Rand.MTBEventOccurs, не сдвигающий общий Rand в симуляции (результат нужен только для тряски камеры).</summary>
    public static bool MtbIsolated(float mtb, float mtbUnit, float checkDuration)
    {
        if (!InSim) return Rand.MTBEventOccurs(mtb, mtbUnit, checkDuration);
        Rand.PushState();
        try
        {
            return Rand.MTBEventOccurs(mtb, mtbUnit, checkDuration);
        }
        finally
        {
            Rand.PopState();
        }
    }

    /// <summary>Find.CurrentMap, но в симуляции — никакой (видимое только смотрящему не создаётся ни у кого).</summary>
    public static Map? CurrentMapNullInSim() => InSim ? null : Find.CurrentMap;

    /// <summary>Find.CurrentMap, но в симуляции — первая домашняя карта игрока (одна у всех).</summary>
    public static Map? CurrentMapHomeInSim() => InSim ? Find.AnyPlayerHomeMap : Find.CurrentMap;

    /// <summary>CameraDriver.MapPosition, но в симуляции — центр той же домашней карты.</summary>
    public static IntVec3 CameraMapPositionInSim(CameraDriver driver) => InSim ? (Find.AnyPlayerHomeMap?.Center ?? IntVec3.Zero) : driver.MapPosition;

    internal static readonly MethodInfo Mtb = AccessTools.Method(typeof(Rand), nameof(Rand.MTBEventOccurs), new[] { typeof(float), typeof(float), typeof(float) });
    internal static readonly MethodInfo CurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
    internal static readonly MethodInfo MapPosition = AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.MapPosition));

    /// <summary>Заменить вызовы from на to; сколько заменено — в журнал, если ни одного.</summary>
    internal static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> code, MethodBase original, params (MethodInfo from, string to)[] map)
    {
        int n = 0;
        foreach (CodeInstruction ci in code)
        {
            foreach ((MethodInfo from, string to) m in map)
            {
                if (ci.Calls(m.from))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.Method(typeof(ViewDependentTick), m.to);
                    n++;
                    break;
                }
            }
            yield return ci;
        }
        if (n == 0) Log.Warning($"[RWMLWC] ViewDependentTick: в {original.DeclaringType?.FullName}.{original.Name} нечего заменять — мод изменился, правка не действует");
    }
}

// PitGate.Tick (Anomaly) и FacilityDestroyer.Tick (Dead Man's Switch: Renegade Clan):
// if (Find.CurrentMap == map && Rand.MTBEventOccurs(...)) тряска камеры — Rand берётся только у смотрящего.
[HarmonyPatch]
internal static class Patch_ViewDependent_ShakeMtb
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (string name in new[] { "RimWorld.PitGate:Tick", "DMSRC.FacilityDestroyer:Tick" })
        {
            MethodInfo? m = AccessTools.Method(name);
            if (m != null) yield return m;
        }
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) =>
        ViewDependentTick.Replace(code, __originalMethod, (ViewDependentTick.Mtb, nameof(ViewDependentTick.MtbIsolated)));
}

// KCSG_Skyfaller.Tick (Vanilla Expanded Framework): пыль (MoteThrown) с Rand.Range — только если карта открыта у игрока.
// В симуляции её не создаёт никто.
[HarmonyPatch]
internal static class Patch_ViewDependent_KcsgSkyfaller
{
    private static bool Prepare() => AccessTools.Method("KCSG.KCSG_Skyfaller:Tick") != null;
    private static MethodBase TargetMethod() => AccessTools.Method("KCSG.KCSG_Skyfaller:Tick");

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) =>
        ViewDependentTick.Replace(code, __originalMethod, (ViewDependentTick.CurrentMap, nameof(ViewDependentTick.CurrentMapNullInSim)));
}

// WorldComponent_WeaponFiesta.WorldComponentTick (Alpha Armoury, настройка «присылать капсулы с оружием»):
// карта — Find.CurrentMap, точка падения — по камере игрока. В симуляции — первая домашняя карта и её центр.
[HarmonyPatch]
internal static class Patch_ViewDependent_WeaponFiesta
{
    private static bool Prepare() => AccessTools.Method("AlphaMemes.WorldComponent_WeaponFiesta:WorldComponentTick") != null;
    private static MethodBase TargetMethod() => AccessTools.Method("AlphaMemes.WorldComponent_WeaponFiesta:WorldComponentTick");

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) =>
        ViewDependentTick.Replace(code, __originalMethod,
            (ViewDependentTick.CurrentMap, nameof(ViewDependentTick.CurrentMapHomeInSim)),
            (ViewDependentTick.MapPosition, nameof(ViewDependentTick.CameraMapPositionInSim)));
}

// GameCondition_ArchotechPsychosis.GameConditionTick (Leo's Events): видения (ложные огни, цвет имён) только для
// открытой у игрока карты, с вызовами Rand. Всё это — вид; Rand метода изолирован, как в VisualRandIsolation.
[HarmonyPatch]
internal static class Patch_ViewDependent_ArchotechPsychosis
{
    private static bool Prepare() => AccessTools.Method("Leo.Events.GameCondition_ArchotechPsychosis:GameConditionTick") != null;
    private static MethodBase TargetMethod() => AccessTools.Method("Leo.Events.GameCondition_ArchotechPsychosis:GameConditionTick");

    private static void Prefix(out bool __state)
    {
        __state = PerMapSim.Enabled;
        if (__state) Rand.PushState();
    }

    private static void Finalizer(bool __state)
    {
        if (__state) Rand.PopState();
    }
}
