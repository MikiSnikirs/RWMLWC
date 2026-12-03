using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Только для проверок (метка tickprofile=N или tickprofile=от-до): на тике N (в диапазоне) меряет время компонентов
/// карты, мира и игры и крупных частей тика; пишет в журнал прогона самые долгие. В диапазоне — только для тиков
/// дольше 1 с: медленные тики сдвигаются между прогонами, и один номер их не ловит.
/// </summary>
internal static class TickProfiler
{
    internal static int TargetTick = -1;
    internal static int TargetTo = -1;
    private static readonly Dictionary<string, double> totals = new Dictionary<string, double>();
    private static readonly Dictionary<string, int> calls = new Dictionary<string, int>();
    private static readonly List<string> patchNotes = new List<string>();
    private static bool installed;

    private static bool IsRange => TargetTo > TargetTick;

    internal static bool Active => TargetTick >= 0 && Find.TickManager != null
        && (IsRange ? Find.TickManager.TicksGame >= TargetTick && Find.TickManager.TicksGame <= TargetTo : Find.TickManager.TicksGame == TargetTick);

    internal static void Install(Harmony harmony)
    {
        if (installed) return;
        installed = true;
        try
        {
            string arm = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
            if (System.IO.File.Exists(arm))
                foreach (string raw in System.IO.File.ReadAllLines(arm))
                {
                    string line = raw.Trim();
                    if (line == "roomkeycheck=1") Patch_RegionAndRoomUpdater_RoomOrder.VerifyKeys = true;
                    if (!line.StartsWith("tickprofile=", StringComparison.Ordinal)) continue;
                    string[] parts = line.Substring(12).Split('-');
                    if (int.TryParse(parts[0], out int t)) TargetTick = t;
                    if (parts.Length > 1 && int.TryParse(parts[1], out int to)) TargetTo = to;
                }
        }
        catch (Exception) { }
        if (TargetTick < 0) return;
        var prefix = new HarmonyMethod(typeof(TickProfiler), nameof(Prefix));
        var finalizer = new HarmonyMethod(typeof(TickProfiler), nameof(Finalizer));
        var targets = new List<MethodBase>();
        void Add(Type baseType, string name)
        {
            foreach (Type t in GenTypes.AllSubclasses(baseType).Concat(new[] { baseType }))
            {
                MethodInfo? m = AccessTools.DeclaredMethod(t, name, Type.EmptyTypes);
                if (m != null && !m.IsAbstract && m.GetMethodBody() != null) targets.Add(m);
            }
        }
        Add(typeof(MapComponent), nameof(MapComponent.MapComponentTick));
        Add(typeof(WorldComponent), nameof(WorldComponent.WorldComponentTick));
        Add(typeof(GameComponent), nameof(GameComponent.GameComponentTick));
        foreach (var (type, name) in new[] { (typeof(Map), "MapPreTick"), (typeof(Map), "MapPostTick"), (typeof(RimWorld.Planet.World), "WorldTick"), (typeof(RimWorld.Planet.World), "WorldPostTick"),
                     (typeof(Storyteller), "StorytellerTick"), (typeof(TickList), "Tick"), (typeof(QuestManager), "QuestManagerTick"), (typeof(WorldPawns), "WorldPawnsTick"),
                     (typeof(FactionManager), "FactionManagerTick"), (typeof(StoryWatcher), "StoryWatcherTick"), (typeof(WealthWatcher), "ForceRecount") })
        {
            MethodInfo? m = AccessTools.Method(type, name);
            if (m != null) targets.Add(m);
        }
        // Тик отдельных вещей: какой вещи принадлежит тяжёлый TickList.Tick (записываются вещи дольше 100 мс).
        MethodInfo? doTick = AccessTools.Method(typeof(Thing), "DoTick");
        if (doTick != null)
        {
            try { harmony.Patch(doTick, prefix: new HarmonyMethod(typeof(TickProfiler), nameof(ThingPrefix)), finalizer: new HarmonyMethod(typeof(TickProfiler), nameof(ThingFinalizer))); } catch (Exception) { }
        }
        // Шаги, которые идут внутри тика вещей (падение, взрыв, крыша, размещение, сетки) — для разбора тяжёлого тика.
        void AddAll(string typeName, string name)
        {
            Type? t = AccessTools.TypeByName(typeName);
            if (t == null) return;
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
                if (m.Name == name && !m.IsAbstract && !m.IsGenericMethodDefinition && m.GetMethodBody() != null) targets.Add(m);
        }
        foreach (var (tn, mn) in new[] {
                     ("RimWorld.Skyfaller", "Impact"), ("RimWorld.Skyfaller", "HitRoof"), ("RimWorld.Skyfaller", "SpawnThings"),
                     ("Verse.GenExplosion", "DoExplosion"), ("Verse.Explosion", "StartExplosion"), ("Verse.GenPlace", "TryPlaceThing"),
                     ("Verse.GenSpawn", "Spawn"), ("RimWorld.RoofCollapserImmediate", "DropRoofInCells"), ("Verse.TerrainGrid", "SetTerrain"),
                     ("Verse.TerrainGrid", "Notify_TerrainDestroyed"), ("Verse.TerrainGrid", "RemoveTopLayer"), ("Verse.MapDrawer", "MapMeshDirty"),
                     ("Verse.RegionDirtyer", "Notify_WalkabilityChanged"), ("Verse.RegionDirtyer", "Notify_ThingAffectingRegionsSpawned"),
                     ("Verse.RegionAndRoomUpdater", "TryRebuildDirtyRegionsAndRooms"), ("Verse.PathGrid", "RecalculatePerceivedPathCostAt"),
                     ("RimWorld.PawnUtility", "RecoverFromUnwalkablePositionOrKill"), ("Verse.GenSpawn", "CheckMoveItemsAside"),
                     ("Verse.Thing", "SpawnSetup"), ("Verse.Thing", "DeSpawn"), ("Verse.Thing", "Destroy"), ("Verse.ThingWithComps", "SpawnSetup"),
                     ("Verse.RegionAndRoomUpdater", "RegenerateNewRegionsFromDirtyCells"), ("Verse.RegionAndRoomUpdater", "CreateOrUpdateRooms"),
                     ("Verse.RegionAndRoomUpdater", "NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum"), ("Verse.RegionAndRoomUpdater", "CreateOrAttachToExistingRooms"),
                     ("Verse.RegionAndRoomUpdater", "CreateOrAttachToExistingDistricts"), ("Verse.RegionAndRoomUpdater", "FloodAndSetRooms"),
                     ("Verse.RegionAndRoomUpdater", "CombineNewAndReusedDistrictsIntoContiguousRooms"), ("Verse.RegionAndRoomUpdater", "CombineNewRegionsIntoContiguousGroups"),
                     ("Verse.Room", "Notify_RoomShapeChanged"), ("Verse.District", "Notify_RoomShapeOrContainedBedsChanged"), ("Verse.Region", "DangerFor"),
                     ("Verse.GenPlace", "TryFindPlaceSpotNear"), ("Verse.GenPlace", "PlaceSpotQualityAt"), ("Verse.RegionMaker", "TryGenerateRegionFrom"),
                     ("Verse.RegionMaker", "FloodFillAndAddCells"), ("Verse.RegionMaker", "CreateLinks"), ("Verse.RegionMaker", "RegisterThingsInRegionListers"),
                     ("Verse.RegionMaker", "AddCell"), ("Verse.RegionListersUpdater", "RegisterAllAt"), ("Verse.FloodFiller", "FloodFill"),
                     ("Verse.Region", "MakeNewUnfilled"), ("Verse.RegionTypeUtility", "GetExpectedRegionType"), ("Verse.ListerThings", "Add"),
                     ("Verse.ListerThings", "EverListable"), ("Verse.RegionLinkDatabase", "LinkFrom"), ("Verse.RegionGrid", "SetRegionAt") })
            AddAll(tn, mn);
        // Чужие патчи на перестройку регионов — кто ещё работает внутри неё.
        foreach (string mn in new[] { "TryRebuildDirtyRegionsAndRooms", "CreateOrUpdateRooms", "NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum", "RegenerateNewRegionsFromDirtyCells" })
        {
            MethodInfo? m = AccessTools.Method(typeof(RegionAndRoomUpdater), mn);
            Patches? info = m == null ? null : Harmony.GetPatchInfo(m);
            if (info != null)
                patchNotes.Add($"патчи {mn}: " + string.Join(", ", info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Select(p => p.owner + ":" + p.PatchMethod.DeclaringType?.FullName)));
        }
        foreach (string mn in new[] { "GetValidRegionAt", "GetValidRegionAt_NoRebuild", "GetRegionAt_NoRebuild_InvalidAllowed" })
        {
            MethodInfo? m = AccessTools.Method(typeof(RegionGrid), mn);
            Patches? info = m == null ? null : Harmony.GetPatchInfo(m);
            if (info != null)
                patchNotes.Add($"патчи RegionGrid.{mn}: " + string.Join(", ", info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Select(p => p.owner + ":" + p.PatchMethod.DeclaringType?.FullName)));
        }
        foreach (string mn in new[] { "Notify_RoomShapeChanged" })
        {
            MethodInfo? m = AccessTools.Method(typeof(Room), mn);
            Patches? info = m == null ? null : Harmony.GetPatchInfo(m);
            if (info != null)
                patchNotes.Add($"патчи Room.{mn}: " + string.Join(", ", info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Select(p => p.owner + ":" + p.PatchMethod.DeclaringType?.FullName)));
        }
        int n = 0;
        foreach (MethodBase m in targets.Distinct())
        {
            try { harmony.Patch(m, prefix: prefix, finalizer: finalizer); n++; } catch (Exception) { }
        }
        Log.Message($"[RWMLWC] tickprofile: тик {TargetTick}{(IsRange ? "-" + TargetTo : "")}, методов {n}");
    }

    private static void Prefix(out long __state) => __state = Active ? Stopwatch.GetTimestamp() : 0;

    private static void Finalizer(MethodBase __originalMethod, long __state)
    {
        if (__state == 0) return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        string key = __originalMethod.DeclaringType?.FullName + "." + __originalMethod.Name + "(" + __originalMethod.GetParameters().Length + ")";
        totals[key] = (totals.TryGetValue(key, out double v) ? v : 0) + ms;
        calls[key] = (calls.TryGetValue(key, out int cnt) ? cnt : 0) + 1;
    }

    private static void ThingPrefix(out long __state) => __state = Active ? Stopwatch.GetTimestamp() : 0;

    private static void ThingFinalizer(Thing __instance, long __state)
    {
        if (__state == 0) return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        if (ms < 100.0) return;
        string where = __instance.Spawned ? " at " + __instance.Position : "";
        string job = __instance is Pawn p && p.CurJob != null ? " job " + p.CurJob.def.defName : "";
        totals["thing " + __instance.def.defName + "#" + __instance.thingIDNumber + where + job + " (" + __instance.GetType().FullName + ")"] = ms;
    }

    /// <summary>После тика (TickTimer.End).</summary>
    internal static void AfterTick(double tickMs)
    {
        if (!Active || totals.Count == 0) return;
        if (patchNotes.Count > 0)
        {
            foreach (string s in patchNotes) TestAutomation.Note("tickprofile: " + s);
            patchNotes.Clear();
        }
        if (!IsRange || tickMs > 1000.0)
        {
            double measured = totals.Values.Sum();
            TestAutomation.Note($"tickprofile {Find.TickManager.TicksGame}: tick {tickMs:0} ms, measured parts {measured:0} ms: "
                + string.Join("; ", totals.OrderByDescending(kv => kv.Value).Take(25).Select(kv => $"{kv.Key} {kv.Value:0.0} ms" + (calls.TryGetValue(kv.Key, out int c) && c > 1 ? $" x{c}" : ""))));
        }
        totals.Clear();
        calls.Clear();
    }
}

[StaticConstructorOnStartup]
internal static class TickProfilerStartup
{
    static TickProfilerStartup()
    {
        try { TickProfiler.Install(RwmlwcMod.HarmonyInstance); } catch (Exception ex) { Log.Warning("[RWMLWC] tickprofile: " + ex.Message); }
    }
}
