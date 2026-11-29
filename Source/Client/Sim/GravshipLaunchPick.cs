using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Input;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Выбор клетки посадки после ритуала взлёта (Odyssey). Итог ритуала (RitualOutcomeEffectWorker_GravshipLaunch.Apply,
/// в тике у всех) открывает выбор клетки на карте мира — у каждого игрока, а выбранная клетка (вырубка деревьев,
/// расход топлива, взлёт) применялась только у выбравшего. Теперь в сессии выбор видит только тот, кто начал ритуал
/// (RitualSync запоминает его; неизвестен — докладчик мира), а выбор уходит командой мира (операция 59) и у всех
/// делает то же, что делал бы обратный вызов игры.
/// </summary>
public static class GravshipLaunchPick
{
    public const byte OpLaunch = 59;

    /// <summary>Номер пульта → игрок, начавший ритуал взлёта (только для решения, кому показать выбор клетки).</summary>
    private static readonly Dictionary<int, int> starterByConsole = new Dictionary<int, int>();

    [ThreadStatic] private static CompPilotConsole? picking;

    public static void NoteStarter(Thing console, int playerId) => starterByConsole[console.thingIDNumber] = playerId;

    internal static bool ShowPickerHere(CompPilotConsole console)
    {
        int starter = starterByConsole.TryGetValue(console.parent.thingIDNumber, out int p) ? p : QuestSync.ReporterOfWorldPublic();
        return starter == LockstepClient.PlayerId;
    }

    internal static void BeginPicking(CompPilotConsole console) => picking = console;

    internal static void EndPicking() => picking = null;

    /// <summary>Подмена обратного вызова выбора клетки, пока его открывает пульт в сессии.</summary>
    internal static void WrapTileChosen(ref Action<PlanetTile> tileChosen)
    {
        CompPilotConsole? console = picking;
        if (console == null || !LockstepClient.InSession)
        {
            return;
        }
        tileChosen = tile =>
        {
            Building_GravEngine engine = console.engine;
            SettlementProximityGoodwillUtility.CheckConfirmSettle(tile, () =>
            {
                Find.World.renderer.wantedMode = WorldRenderMode.None;
                Send(engine, tile);
            }, () => console.StartChoosingDestination_NewTemp(), engine);
        };
    }

    private static void Send(Building_GravEngine engine, PlanetTile tile)
    {
        Map map = engine.Map;
        WorldCommands.SendOp(OpLaunch, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(engine.thingIDNumber);
            WorldCommands.WriteTile(w, tile);
        });
        TestAutomation.Note($"gravship: launch to tile {tile} sent");
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int engineId = r.ReadInt32();
        PlanetTile tile = WorldCommands.ReadTile(ref r);
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (map == null || !(ValueCodec.FindThing(map, engineId) is Building_GravEngine engine) || !tile.Valid)
        {
            TestAutomation.Note($"gravship: launch on map {mapId}, engine {engineId} dropped");
            return;
        }
        MapRandContext.Enter(map);
        WorldComponent_GravshipController.DestroyTreesAroundSubstructure(engine.Map, engine.ValidSubstructure);
        engine.ConsumeFuel(tile);
        Find.GravshipController.InitiateTakeoff(engine, tile);
        TestAutomation.Note($"gravship: launch to tile {tile} by player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(CompPilotConsole), nameof(CompPilotConsole.StartChoosingDestination_NewTemp))]
internal static class Patch_CompPilotConsole_StartChoosingDestination
{
    private static bool Prefix(CompPilotConsole __instance, bool launching)
    {
        if (!LockstepClient.InSession || !launching)
        {
            return true;
        }
        // Из итога ритуала (тик, у всех) — выбор только у начавшего ритуал.
        bool inSim = MapRandContext.InTick || CommandBus.Executing;
        bool here = !inSim || GravshipLaunchPick.ShowPickerHere(__instance);
        TestAutomation.Note($"gravship: choose destination requested (in sim {inSim}), picker here {here}");
        if (!here)
        {
            return false;
        }
        GravshipLaunchPick.BeginPicking(__instance);
        return true;
    }

    private static void Finalizer() => GravshipLaunchPick.EndPicking();
}

[HarmonyPatch(typeof(TilePicker), nameof(TilePicker.StartTargeting_NewTemp))]
internal static class Patch_TilePicker_StartTargeting_GravshipLaunch
{
    private static void Prefix(ref Action<PlanetTile> tileChosen) => GravshipLaunchPick.WrapTileChosen(ref tileChosen);
}
