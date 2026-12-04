using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Диагностика выбора клетки склада для пешек из RandRing.StackThings (тестовый ключ ringstack или само после
/// десинка): каждая зона склада, которую перебирает StoreUtility, — приоритет, принимает ли вещь, найдена ли клетка.
/// Десинк 04.12 (тест long6): у давно идущей копии перебор останавливался на 9 зонах, у только что загруженной — на 13.
/// </summary>
[HarmonyPatch(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker")]
internal static class Patch_StoreDiag
{
    private static void Prefix(Pawn carrier, out IntVec3 __state, ref IntVec3 closestSlot) => __state = closestSlot;

    private static void Postfix(Thing t, Pawn carrier, ISlotGroup slotGroup, IntVec3 __state, ref IntVec3 closestSlot, ref StoragePriority foundPriority)
    {
        if (carrier == null || RandRing.StackThings.Count == 0 || !RandRing.StackThings.Contains(carrier.thingIDNumber)) return;
        string parent = slotGroup is SlotGroup sg ? (sg.parent is Thing th ? th.def.defName + "#" + th.thingIDNumber + "@" + th.Position : sg.parent?.GetType().Name + "@" + (sg.CellsList.Count > 0 ? sg.CellsList[0].ToString() : "-")) : slotGroup?.GetType().Name ?? "null";
        bool accept = slotGroup != null && slotGroup.Settings.AllowedToAccept(t);
        RandRing.Note(carrier.thingIDNumber, $"store {t?.def?.defName}#{t?.thingIDNumber} group {parent} prio {slotGroup?.Settings?.Priority} cells {slotGroup?.CellsList?.Count} accept {accept} slot {__state}->{closestSlot} found {foundPriority}");
    }
}
