using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Input;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Текущие политики пешки (питание, одежда, наркотики, чтение) назначаются лениво: пустое поле при первом ЧТЕНИИ
/// получает политику по умолчанию. Интерфейс читает их у выделенных пешек (вкладки, панель, всплывающие подсказки) —
/// вне тика, только у одного игрока: у него поле записано, у других пусто (найдено сканером кнопок, gizmoscan,
/// коллекция 3848446320: curRestriction у колонистов). Пока политика по умолчанию та же, игра не отличается; после её
/// смены пешки одного игрока остаются на старой, у другого берут новую. В сессии вне тика и вне исполнения команды
/// чтение отдаёт политику по умолчанию, не записывая её; запись — только в симуляции, одинаково у всех.
/// </summary>
internal static class LazyPolicyReads
{
    internal static bool OutsideSim => LockstepClient.InSession && !MapRandContext.InTick && !CommandBus.Executing;
}

[HarmonyPatch(typeof(Pawn_FoodRestrictionTracker), nameof(Pawn_FoodRestrictionTracker.CurrentFoodPolicy), MethodType.Getter)]
internal static class Patch_FoodPolicy_LazyRead
{
    private static bool Prefix(Pawn_FoodRestrictionTracker __instance, FoodPolicy ___curPolicy, ref FoodPolicy __result)
    {
        if (___curPolicy != null || !LazyPolicyReads.OutsideSim || (__instance.pawn.IsMutant && __instance.pawn.mutant.Def.disablePolicies)) return true;
        __result = Current.Game.foodRestrictionDatabase.DefaultFoodRestriction();
        return false;
    }
}

[HarmonyPatch(typeof(Pawn_OutfitTracker), nameof(Pawn_OutfitTracker.CurrentApparelPolicy), MethodType.Getter)]
internal static class Patch_ApparelPolicy_LazyRead
{
    private static bool Prefix(Pawn_OutfitTracker __instance, ApparelPolicy ___curApparelPolicy, ref ApparelPolicy __result)
    {
        if (___curApparelPolicy != null || !LazyPolicyReads.OutsideSim) return true;
        Pawn p = __instance.pawn;
        if (p.IsMutant && (p.mutant.Def.disableApparel || p.mutant.Def.disablePolicies)) return true;
        __result = Current.Game.outfitDatabase.DefaultOutfit();
        return false;
    }
}

[HarmonyPatch(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.CurrentPolicy), MethodType.Getter)]
internal static class Patch_DrugPolicy_LazyRead
{
    private static bool Prefix(Pawn_DrugPolicyTracker __instance, DrugPolicy ___curPolicy, ref DrugPolicy __result)
    {
        if (___curPolicy != null || !LazyPolicyReads.OutsideSim || (__instance.pawn.IsMutant && __instance.pawn.mutant.Def.disablePolicies)) return true;
        __result = Current.Game.drugPolicyDatabase.DefaultDrugPolicy();
        return false;
    }
}

[HarmonyPatch(typeof(Pawn_ReadingTracker), nameof(Pawn_ReadingTracker.CurrentPolicy), MethodType.Getter)]
internal static class Patch_ReadingPolicy_LazyRead
{
    private static bool Prefix(Pawn_ReadingTracker __instance, ReadingPolicy ___curPolicy, ref ReadingPolicy __result)
    {
        if (___curPolicy != null || !LazyPolicyReads.OutsideSim || (__instance.pawn.IsMutant && __instance.pawn.mutant.Def.disablePolicies)) return true;
        __result = Current.Game.readingPolicyDatabase.DefaultReadingPolicy();
        return false;
    }
}
