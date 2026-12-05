using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using Unity.Jobs;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Поиск клеток мира (FastTileFinder.Query: места заданий, лагерей) в сессии без потери скорости. Ванильный поиск
/// идёт параллельными пакетами и заполняет 50 мест результата «кто первый успел» — у игроков разный набор клеток;
/// поэтому раньше (Patch_FastTileFinder_Query_SingleBatch) он шёл одним потоком: результат — первые 50 подходящих
/// клеток по номеру, но в 3–25 раз медленнее (замер 05.12 на сборке игрока: GiveQuest_Random — 635 мс поиска против
/// 126 мс, задания подвисают). Здесь клетки делятся на непрерывные куски; каждый кусок — отдельное задание одним
/// потоком (свои 50 мест), куски идут параллельно, затем результаты склеиваются по порядку кусков и берутся первые 50.
/// Это ровно тот же список, что у однопоточного поиска, при любом числе кусков и ядер. Если что-то в игре
/// поменялось (поля, задание) — остаётся однопоточный путь.
/// </summary>
[HarmonyPatch(typeof(FastTileFinder), nameof(FastTileFinder.Query))]
internal static class Patch_FastTileFinder_Query_Chunked
{
    private static readonly Type T = typeof(FastTileFinder);
    private static readonly FieldInfo? CacheDirty = AccessTools.Field(T, "cacheDirty");
    private static readonly FieldInfo? TileChanged = AccessTools.Field(T, "tileChangedSinceQuery");
    private static readonly FieldInfo? LastNormal = AccessTools.Field(T, "lastNormalQuery");
    private static readonly FieldInfo? LastDesperate = AccessTools.Field(T, "lastDesperateQuery");
    private static readonly FieldInfo? Output = AccessTools.Field(T, "tmpOutputResults");
    private static readonly FieldInfo? Cached = AccessTools.Field(T, "cachedTileData");
    private static readonly MethodInfo? PrepareBuffers = AccessTools.Method(T, "PrepareBuffers");
    private static readonly MethodInfo? Parameterize = AccessTools.Method(T, "ParameterizeJob");
    private static readonly Type? JobType = AccessTools.Inner(T, "ComputeQueryJob");
    private static readonly FieldInfo? JobTiles = JobType == null ? null : AccessTools.Field(JobType, "tiles");
    private static readonly FieldInfo? JobNormal = JobType == null ? null : AccessTools.Field(JobType, "normalResult");
    private static readonly FieldInfo? JobDesperate = JobType == null ? null : AccessTools.Field(JobType, "desperateResult");
    private static readonly MethodInfo? Schedule = JobType == null ? null : typeof(IJobParallelForExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(m => m.Name == "Schedule" && m.IsGenericMethodDefinition && m.GetParameters().Length == 4
            && m.GetParameters()[1].ParameterType == typeof(int) && m.GetParameters()[2].ParameterType == typeof(int))
        ?.MakeGenericMethod(JobType);
    private static MethodInfo? subArray;
    private static PropertyInfo? cachedLength;

    private static bool broken;
    private static bool bypass;
    private static int checks;

    private static bool Prepare() => CacheDirty != null && TileChanged != null && LastNormal != null && LastDesperate != null && Output != null
        && Cached != null && PrepareBuffers != null && Parameterize != null && JobTiles != null && JobNormal != null && JobDesperate != null && Schedule != null;

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(FastTileFinder __instance, FastTileFinder.TileQueryParams query, List<BiomeDef> biomes, List<LandmarkDef> landmarks,
        FastTileFinder.TileQueryParams desperate, ref List<PlanetTile> __result)
    {
        if (bypass || broken || !PerMapSim.Enabled)
        {
            return true;
        }
        try
        {
            __result = Run(__instance, query, biomes, landmarks, desperate);
        }
        catch (Exception ex)
        {
            broken = true;
            Log.Warning("[RWMLWC] параллельный поиск клеток мира не сработал, дальше — однопоточный: " + ex);
            return true;
        }
        if (checks < 200 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("tilecheck=1"))
        {
            Check(__instance, query, biomes, landmarks, desperate, __result);
        }
        return false;
    }

    private static List<PlanetTile> Run(FastTileFinder f, FastTileFinder.TileQueryParams query, List<BiomeDef> biomes, List<LandmarkDef> landmarks, FastTileFinder.TileQueryParams desperate)
    {
        List<PlanetTile> output = (List<PlanetTile>)Output!.GetValue(f);
        if ((bool)CacheDirty!.GetValue(f))
        {
            f.RegenerateCache();
        }
        else if (!(bool)TileChanged!.GetValue(f) && (FastTileFinder.TileQueryParams)LastNormal!.GetValue(f) == query && (FastTileFinder.TileQueryParams)LastDesperate!.GetValue(f) == desperate)
        {
            return output;
        }
        object[] prepArgs = { biomes, landmarks, null!, null! };
        PrepareBuffers!.Invoke(f, prepArgs);
        var nBiomes = (NativeArray<ushort>)prepArgs[2];
        var nLandmarks = (NativeArray<ushort>)prepArgs[3];
        object cached = Cached!.GetValue(f);
        subArray ??= cached.GetType().GetMethod("GetSubArray", new[] { typeof(int), typeof(int) });
        cachedLength ??= cached.GetType().GetProperty("Length");
        int length = (int)cachedLength!.GetValue(cached);
        int max = f.MaxResults;
        int chunks = Math.Max(1, Math.Min(Math.Min(Environment.ProcessorCount, 16), length / 4096));
        var normals = new NativeArray<PlanetTile>[chunks];
        var desperates = new NativeArray<PlanetTile>[chunks];
        var starts = new int[chunks];
        var handles = new JobHandle[chunks];
        try
        {
            for (int k = 0; k < chunks; k++)
            {
                int start = (int)((long)length * k / chunks);
                int end = (int)((long)length * (k + 1) / chunks);
                starts[k] = start;
                normals[k] = new NativeArray<PlanetTile>(max, Allocator.TempJob);
                desperates[k] = new NativeArray<PlanetTile>(max, Allocator.TempJob);
                for (int i = 0; i < max; i++)
                {
                    normals[k][i] = PlanetTile.Invalid;
                    desperates[k][i] = PlanetTile.Invalid;
                }
                object job = Parameterize!.Invoke(f, new object[] { query, desperate, nBiomes, nLandmarks });
                JobTiles!.SetValue(job, subArray!.Invoke(cached, new object[] { start, end - start }));
                JobNormal!.SetValue(job, normals[k]);
                JobDesperate!.SetValue(job, desperates[k]);
                handles[k] = (JobHandle)Schedule!.Invoke(null, new object[] { job, end - start, Math.Max(1, end - start), default(JobHandle) });
            }
            JobHandle.ScheduleBatchedJobs();
            for (int k = 0; k < chunks; k++)
            {
                handles[k].Complete();
            }
            output.Clear();
            Collect(normals, starts, max, f.Layer, output);
            if (output.Count == 0)
            {
                Collect(desperates, starts, max, f.Layer, output);
            }
        }
        finally
        {
            for (int k = 0; k < chunks; k++)
            {
                if (normals[k].IsCreated) normals[k].Dispose();
                if (desperates[k].IsCreated) desperates[k].Dispose();
            }
            nBiomes.Dispose();
            nLandmarks.Dispose();
        }
        LastNormal!.SetValue(f, query);
        LastDesperate!.SetValue(f, desperate);
        TileChanged!.SetValue(f, false);
        return output;
    }

    private static void Collect(NativeArray<PlanetTile>[] parts, int[] starts, int max, PlanetLayer layer, List<PlanetTile> output)
    {
        for (int k = 0; k < parts.Length && output.Count < max; k++)
        {
            for (int i = 0; i < parts[k].Length && output.Count < max; i++)
            {
                PlanetTile t = parts[k][i];
                if (t.Valid)
                {
                    output.Add(new PlanetTile(t.tileId + starts[k], layer));
                }
            }
        }
    }

    /// <summary>Только тестовый прогон (tilecheck=1): тот же запрос однопоточным путём — списки должны совпасть.</summary>
    private static void Check(FastTileFinder f, FastTileFinder.TileQueryParams query, List<BiomeDef> biomes, List<LandmarkDef> landmarks, FastTileFinder.TileQueryParams desperate, List<PlanetTile> got)
    {
        checks++;
        List<PlanetTile> mine = got.ToList();
        bypass = true;
        try
        {
            TileChanged!.SetValue(f, true);
            List<PlanetTile> single = f.Query(query, biomes, landmarks, desperate).ToList();
            bool same = single.SequenceEqual(mine);
            TestAutomation.Note($"tilefinder check #{checks}: chunked {mine.Count}, single {single.Count}, same {same}"
                + (same ? "" : $" [{string.Join(",", mine.Take(8).Select(t => t.tileId))}] vs [{string.Join(",", single.Take(8).Select(t => t.tileId))}]"));
        }
        finally
        {
            bypass = false;
        }
    }
}
