using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.World;

/// <summary>
/// Мир, созданный с модами, которых больше нет: ориентиры (Odyssey landmarks) и биомы тайлов ссылаются на
/// несуществующие определения (<c>def == null</c>). Отрисовка мира падает на них — «Could not regenerate WorldLayer»
/// в WorldDrawLayer_Landmarks и WorldDrawLayer_Terrain (отчёт 03.12), и планета остаётся пустой. После загрузки
/// такие ориентиры убираются, а тайл без биома получает ванильный (вода — океан, суша — умеренный лес). Работает и
/// без сессии; у всех игроков одинаково (зависит только от сейва).
/// </summary>
internal static class WorldRepair
{
    internal static void RepairBiomes(WorldGrid grid)
    {
        foreach (KeyValuePair<int, PlanetLayer> kv in grid.PlanetLayers) RepairLayer(kv.Value);
    }

    internal static void RepairLayer(PlanetLayer layer)
    {
        int fixedTiles = 0;
        BiomeDef? fallbackOther = layer.Def?.backgroundBiome;
        for (int i = 0; i < layer.TilesCount; i++)
        {
            Tile tile = layer[i];
            if (tile == null || tile.PrimaryBiome != null) continue;
            tile.PrimaryBiome = layer.IsRootSurface || fallbackOther == null
                ? (tile.WaterCovered ? BiomeDefOf.Ocean : BiomeDefOf.TemperateForest)
                : fallbackOther;
            fixedTiles++;
        }
        if (fixedTiles > 0) Log.Warning($"[RWMLWC] мир: у {fixedTiles} тайлов не было биома (мод удалён) — поставлен ванильный.");
    }

    internal static void RepairLandmarks(WorldLandmarks? lm)
    {
        if (lm?.landmarks == null) return;
        List<PlanetTile> broken = lm.landmarks.Where(kv => kv.Value == null || kv.Value.def == null).Select(kv => kv.Key).ToList();
        foreach (PlanetTile t in broken) lm.landmarks.Remove(t);
        if (broken.Count > 0) Log.Warning($"[RWMLWC] мир: убрано ориентиров без определения (мод удалён): {broken.Count}.");
    }
}

/// <summary>
/// Слой планеты в PostLoadInit строит кэш тайлов (FastTileFinder.CachedTileData) — там и падал мир без биомов и
/// с ориентирами удалённых модов («Could not do PostLoadInit on RimWorld.SurfaceLayer»). Чиним до этого.
/// </summary>
[HarmonyPatch(typeof(PlanetLayer), nameof(PlanetLayer.ExposeData))]
internal static class Patch_PlanetLayer_ExposeData_Repair
{
    private static void Prefix(PlanetLayer __instance)
    {
        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;
        try
        {
            WorldRepair.RepairLayer(__instance);
            WorldRepair.RepairLandmarks(Find.World?.landmarks);
        }
        catch (System.Exception ex)
        {
            Log.Warning("[RWMLWC] мир: починка слоя не удалась: " + ex.Message);
        }
    }
}

[HarmonyPatch(typeof(WorldLandmarks), nameof(WorldLandmarks.ExposeData))]
internal static class Patch_WorldLandmarks_ExposeData_Repair
{
    private static void Postfix(WorldLandmarks __instance)
    {
        if (Scribe.mode == LoadSaveMode.PostLoadInit) WorldRepair.RepairLandmarks(__instance);
    }
}

[HarmonyPatch(typeof(RimWorld.Planet.World), nameof(RimWorld.Planet.World.FinalizeInit))]
internal static class Patch_World_FinalizeInit_RepairBiomes
{
    private static void Prefix(RimWorld.Planet.World __instance)
    {
        try
        {
            if (__instance.grid != null) WorldRepair.RepairBiomes(__instance.grid);
        }
        catch (System.Exception ex)
        {
            Log.Warning("[RWMLWC] мир: проверка биомов не удалась: " + ex.Message);
        }
    }
}
