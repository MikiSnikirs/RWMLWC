using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Окно «Области» (Dialog_ManageAreas): «Новая область», «Копировать», «Инвертировать», «Удалить» меняли области
/// карты только у нажавшего (AreaManager.TryMakeNewAllowed, клетки копии, Area.Invert, Area.Delete). Теперь в сессии
/// это команда мира (операция 62). «Новая»/«Копировать» дают окну временную область вне списка карты; в конце события
/// интерфейса уходит команда с клетками, которые окно в неё записало (копия), сжатыми отрезками по номеру клетки.
/// </summary>
public static class AreaSync
{
    public const byte OpArea = 62;
    private const byte DoCreate = 0, DoInvert = 1, DoDelete = 2;

    private static readonly List<(Map map, Area_Allowed temp)> pending = new List<(Map, Area_Allowed)>();
    internal static bool Executing;

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static bool TryMakePrefix(AreaManager __instance, ref Area_Allowed area, ref bool __result)
    {
        if (!ShouldSend())
        {
            return true;
        }
        if (!__instance.CanMakeNewAllowed())
        {
            area = null!;
            __result = false;
            return false;
        }
        area = new Area_Allowed(__instance);
        pending.Add((__instance.map, area));
        __result = true;
        return false;
    }

    internal static bool InvertPrefix(Area __instance) => !Capture(__instance, DoInvert);

    internal static bool DeletePrefix(Area __instance) => !Capture(__instance, DoDelete);

    private static bool Capture(Area area, byte what)
    {
        if (!ShouldSend() || !(area is Area_Allowed) || area.ID < 0 || pending.Any(p => ReferenceEquals(p.temp, area)))
        {
            return false;
        }
        Map map = area.Map;
        WorldCommands.SendOp(OpArea, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteByte(what);
            w.WriteInt32(area.ID);
        });
        return true;
    }

    internal static void Flush()
    {
        if (pending.Count == 0)
        {
            return;
        }
        foreach ((Map map, Area_Allowed temp) in pending)
        {
            // Клетки — отрезками подряд идущих номеров клеток карты.
            List<int> idx = temp.ActiveCells.Select(c => map.cellIndices.CellToIndex(c)).OrderBy(i => i).ToList();
            List<(int start, int len)> runs = new List<(int, int)>();
            foreach (int i in idx)
            {
                if (runs.Count > 0 && runs[runs.Count - 1].start + runs[runs.Count - 1].len == i)
                {
                    runs[runs.Count - 1] = (runs[runs.Count - 1].start, runs[runs.Count - 1].len + 1);
                }
                else
                {
                    runs.Add((i, 1));
                }
            }
            WorldCommands.SendOp(OpArea, w =>
            {
                w.WriteInt32(map.uniqueID);
                w.WriteByte(DoCreate);
                w.WriteInt32(runs.Count);
                foreach ((int start, int len) in runs)
                {
                    w.WriteInt32(start);
                    w.WriteInt32(len);
                }
            });
        }
        pending.Clear();
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        byte what = r.ReadByte();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (what == DoCreate)
        {
            int n = r.ReadCount(65536, 8);
            List<(int, int)> runs = new List<(int, int)>(n);
            for (int i = 0; i < n; i++)
            {
                runs.Add((r.ReadInt32(), r.ReadInt32()));
            }
            if (map == null)
            {
                return;
            }
            MapRandContext.Enter(map);
            Executing = true;
            try
            {
                if (map.areaManager.TryMakeNewAllowed(out Area_Allowed area))
                {
                    int cells = map.cellIndices.NumGridCells;
                    foreach ((int start, int len) in runs)
                    {
                        for (int i = start; i < start + len && i >= 0 && i < cells; i++)
                        {
                            area[map.cellIndices.IndexToCell(i)] = true;
                        }
                    }
                    TestAutomation.Note($"area: created {area.ID} '{area.Label}' on map {mapId} with {area.TrueCount} cells by player {CommandBus.CurrentPlayerId}");
                }
            }
            finally
            {
                Executing = false;
            }
            return;
        }
        int id = r.ReadInt32();
        Area? target = map?.areaManager.AllAreas.FirstOrDefault(a => a.ID == id);
        if (map == null || target == null)
        {
            return;
        }
        MapRandContext.Enter(map);
        Executing = true;
        try
        {
            if (what == DoInvert)
            {
                target.Invert();
            }
            else if (what == DoDelete)
            {
                target.Delete();
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"area: {(what == DoInvert ? "inverted" : "deleted")} {id} on map {mapId} by player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(AreaManager), nameof(AreaManager.TryMakeNewAllowed))]
internal static class Patch_AreaManager_TryMakeNewAllowed
{
    private static bool Prefix(AreaManager __instance, ref Area_Allowed area, ref bool __result) => AreaSync.TryMakePrefix(__instance, ref area, ref __result);
}

[HarmonyPatch(typeof(Area), nameof(Area.Invert))]
internal static class Patch_Area_Invert
{
    private static bool Prefix(Area __instance) => AreaSync.InvertPrefix(__instance);
}

[HarmonyPatch(typeof(Area), nameof(Area.Delete))]
internal static class Patch_Area_Delete
{
    private static bool Prefix(Area __instance) => AreaSync.DeletePrefix(__instance);
}

[HarmonyPatch(typeof(WindowStack), nameof(WindowStack.WindowStackOnGUI))]
internal static class Patch_WindowStack_FlushAreas
{
    private static void Postfix() => AreaSync.Flush();
}
