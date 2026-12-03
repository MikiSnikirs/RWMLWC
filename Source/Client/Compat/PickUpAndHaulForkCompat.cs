using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;
using Verse.AI;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Pick Up And Haul, форк Memegoddess.PickUpAndHaul. Исправления Multiplayer Compatibility для этого мода
/// ([MpCompatFor("Mehni.PickUpAndHaul")], Multiplayer.Compat.PickupAndHaul) привязаны к оригиналу и к форку не
/// применяются, а API форка другое. Здесь они же — под имена форка:
/// 1) порядок выгрузки вещей из инвентаря: после сортировки по категории и виду — по номеру вещи (как
///    SortByThingIDNumber у MP Compat) — иначе вещи одного вида шли в порядке HashSet;
/// 2) выгрузку инвентаря не планировать во время загрузки сейва в сессии (как AllowUnloadScheduling).
/// Найдено сценарием tabs с коллекцией 3848446320 (колонист после смены фильтра/приоритета склада шёл в разные
/// клетки у игроков). Признак форка — метод FirstUnloadableThingWithDestination; без форка ничего не ставится.
/// Список «что перевозить» форк уже копирует сам (SortedHaulables) — третье исправление MP Compat не нужно.
/// </summary>
[HarmonyPatch]
internal static class Patch_PuahFork_UnloadOrder
{
    private static MethodBase? TargetMethod() => AccessTools.Method("PickUpAndHaul.JobDriver_UnloadYourHauledInventory:FirstUnloadableThingWithDestination");

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        bool patched = false;
        foreach (CodeInstruction ci in code)
        {
            yield return ci;
            if (!patched && ci.operand is MethodInfo m && m.Name.Contains("ThenBy"))
            {
                yield return CodeInstruction.Call(typeof(Patch_PuahFork_UnloadOrder), nameof(ThenByThingId));
                patched = true;
            }
        }
        if (!patched) Log.Warning("[RWMLWC] Pick Up And Haul (форк): порядок выгрузки не исправлен — не найден ThenBy");
    }

    private static IOrderedEnumerable<Thing> ThenByThingId(IOrderedEnumerable<Thing> things) => things.ThenBy(t => t.thingIDNumber);
}

internal static class PuahFork
{
    internal static bool IsFork => AccessTools.Method("PickUpAndHaul.JobDriver_UnloadYourHauledInventory:FirstUnloadableThingWithDestination") != null;

    internal static MethodBase? Checker(string name) =>
        IsFork ? AccessTools.Method("PickUpAndHaul.PawnUnloadChecker:" + name, new[] { typeof(Pawn), typeof(bool) }) : null;

    // Как AllowUnloadScheduling у MP Compat: в сессии во время загрузки сейва — не планировать.
    internal static bool Loading => LockstepClient.InSession
        && (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.ResolvingCrossRefs || Scribe.mode == LoadSaveMode.PostLoadInit);
}

[HarmonyPatch]
internal static class Patch_PuahFork_UnloadScheduling
{
    private static MethodBase? TargetMethod() => PuahFork.Checker("CheckIfPawnShouldUnloadInventory");
    private static bool Prepare() => TargetMethod() != null;
    private static bool Prefix() => !PuahFork.Loading;
}

[HarmonyPatch]
internal static class Patch_PuahFork_UnloadSchedulingAsJob
{
    private static MethodBase? TargetMethod() => PuahFork.Checker("CheckIfPawnShouldUnloadInventoryAsJob");
    private static bool Prepare() => TargetMethod() != null;

    private static bool Prefix(ref Job? __result)
    {
        if (!PuahFork.Loading) return true;
        __result = null;
        return false;
    }
}
