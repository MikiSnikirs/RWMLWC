using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Статические списки игры, которые перемешиваются НА МЕСТЕ и не перезаполняются: результат перемешивания зависит
/// не только от Rand, но и от порядка, оставленного всеми прошлыми вызовами — в том числе вызовами вне симуляции
/// (интерфейс, эффекты под изолированным Rand), на других картах и до загрузки общего снимка (статические поля
/// загрузка не сбрасывает). У игроков порядок разный — при одинаковом Rand выбор разный.
/// Найдено (игра пользователя с Miki 03.12, повтор с spawnstack=Filth_Blood): кровь лежащей пешки ложится в соседнюю
/// клетку через GenAdj.AdjacentCells8WayRandomized — у игроков в разные соседние клетки (расхождения thingPos
/// раз в минуту). Перед каждым перемешиванием список возвращается в исходный порядок: выбор зависит только от Rand.
/// </summary>
[HarmonyPatch(typeof(GenAdj), nameof(GenAdj.AdjacentCells8WayRandomized))]
internal static class Patch_GenAdj_AdjacentCells8WayRandomized_Order
{
    private static readonly AccessTools.FieldRef<List<IntVec3>> List = AccessTools.StaticFieldRefAccess<List<IntVec3>>(AccessTools.Field(typeof(GenAdj), "adjRandomOrderList"));

    private static void Prefix()
    {
        List<IntVec3>? list = List();
        if (list == null || list.Count != 8) return;
        for (int i = 0; i < 8; i++) list[i] = GenAdj.AdjacentCells[i];
    }
}

/// <summary>Клетки края карты (CellFinder.TryFindRandomEdgeCellWith): список общий для карт одного размера — строится заново.</summary>
[HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith), new[] { typeof(System.Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3) }, new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
internal static class Patch_CellFinder_EdgeCells_Order
{
    private static readonly AccessTools.FieldRef<List<IntVec3>> List = AccessTools.StaticFieldRefAccess<List<IntVec3>>(AccessTools.Field(typeof(CellFinder), "mapEdgeCells"));

    private static void Prefix() => List() = null!;
}

/// <summary>Место, куда положить еду рядом (Toils_Ingest): стороны и диагонали — в исходном порядке перед перемешиванием.</summary>
[HarmonyPatch(typeof(Toils_Ingest), nameof(Toils_Ingest.TryFindAdjacentIngestionPlaceSpot))]
internal static class Patch_ToilsIngest_PlaceSpot_Order
{
    private static readonly AccessTools.FieldRef<List<IntVec3>> Cardinals = AccessTools.StaticFieldRefAccess<List<IntVec3>>(AccessTools.Field(typeof(Toils_Ingest), "cardinals"));
    private static readonly AccessTools.FieldRef<List<IntVec3>> Diagonals = AccessTools.StaticFieldRefAccess<List<IntVec3>>(AccessTools.Field(typeof(Toils_Ingest), "diagonals"));

    private static void Prefix()
    {
        List<IntVec3>? c = Cardinals(), d = Diagonals();
        if (c != null && c.Count == 4) for (int i = 0; i < 4; i++) c[i] = GenAdj.CardinalDirections[i];
        if (d != null && d.Count == 4) for (int i = 0; i < 4; i++) d[i] = GenAdj.DiagonalDirections[i];
    }
}
