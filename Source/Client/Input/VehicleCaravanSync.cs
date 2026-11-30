using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Vehicle Framework: караван с машинами и посадка группы пешек в машину. Оба действия VF делает мимо того, что
/// RWMLWC отправляет командой, — в Multiplayer они расходились или не работали.
/// <list type="bullet">
/// <item>«Отправить» в окне каравана с машиной: префикс VF на Dialog_FormCaravan.TrySend уходит в
/// VehicleCaravanFormingUtility.StartFormingCaravan, а рассадку LordJob_FormAndSendVehicles берёт из
/// CaravanHelper.assignedSeats — списка окна рассадки, который есть только у автора. Вызов перехватывается и уходит
/// командой мира (операция 72) вместе с рассадкой; у всех рассадка ставится, караван начинает формироваться, рассадка
/// снимается.</item>
/// <item>Посадка группы: правый щелчок по машине при нескольких выделенных пешках VF ведёт своим префиксом
/// Selector.HandleMapClicks → VehiclePawn.MultiplePawnFloatMenuOptions (своё меню). Вызов уходит командой
/// (операция 73), у всех строится то же меню; выбор пункта — через VirtualUi, как у правого щелчка.</item>
/// </list>
/// </summary>
public static class VehicleCaravanSync
{
    public const byte OpForm = 72;
    public const byte OpGroupBoard = 73;

    private static Type? vehicleType;
    private static MethodInfo? startForming;  // StartFormingCaravan(List<TransferableOneWay>, in IntVec3, in IntVec3, in PlanetTile, in PlanetTile)
    private static MethodInfo? groupMenu;     // VehiclePawn.MultiplePawnFloatMenuOptions(List<Pawn>)
    private static FieldInfo? assignedSeatsField;
    private static Type? assignedSeatType;
    private static PropertyInfo? handlersProp;
    private static bool executing;
    private static int sendingCaravan;

    internal static void Install(Harmony h)
    {
        vehicleType = AccessTools.TypeByName("Vehicles.VehiclePawn");
        Type? util = AccessTools.TypeByName("Vehicles.World.VehicleCaravanFormingUtility");
        Type? helper = AccessTools.TypeByName("Vehicles.CaravanHelper");
        Type? formation = AccessTools.TypeByName("Vehicles.World.CaravanFormation");
        assignedSeatType = AccessTools.TypeByName("Vehicles.AssignedSeat");
        if (vehicleType == null || util == null || helper == null || assignedSeatType == null)
        {
            Log.Warning($"[RWMLWC] Vehicle Framework: не найдены типы каравана (VehiclePawn {vehicleType != null}, VehicleCaravanFormingUtility {util != null}, CaravanHelper {helper != null}, AssignedSeat {assignedSeatType != null}) — караван и посадка группы не синхронизированы");
            return;
        }
        handlersProp = AccessTools.Property(vehicleType, "Handlers");
        assignedSeatsField = AccessTools.Field(helper, "assignedSeats");
        startForming = AccessTools.GetDeclaredMethods(util).FirstOrDefault(m => m.Name == "StartFormingCaravan"
            && m.GetParameters().Length == 5 && m.GetParameters()[0].ParameterType == typeof(List<TransferableOneWay>));
        groupMenu = AccessTools.Method(vehicleType, "MultiplePawnFloatMenuOptions", new[] { typeof(List<Pawn>) });
        MethodInfo? disembark = AccessTools.Method(vehicleType, "DisembarkAll");
        MethodInfo? trySend = formation == null ? null : AccessTools.Method(formation, "TrySendVehicleCaravan");
        if (startForming != null && assignedSeatsField != null && handlersProp != null)
        {
            h.Patch(startForming, prefix: new HarmonyMethod(typeof(VehicleCaravanSync), nameof(FormPrefix)));
            if (trySend != null && disembark != null)
            {
                // Перед StartFormingCaravan VF у автора высаживает всех из машин каравана — в окне, у одного игрока.
                // Пока «Отправить» идёт у автора, высадка пропускается: её сделает StartFormingCaravan у всех.
                h.Patch(trySend, prefix: new HarmonyMethod(typeof(VehicleCaravanSync), nameof(SendBegin)),
                    finalizer: new HarmonyMethod(typeof(VehicleCaravanSync), nameof(SendEnd)));
                h.Patch(disembark, prefix: new HarmonyMethod(typeof(VehicleCaravanSync), nameof(DisembarkPrefix)));
            }
        }
        else
        {
            Log.Warning("[RWMLWC] Vehicle Framework: не найден StartFormingCaravan/assignedSeats — караван с машинами не синхронизирован");
        }
        Log.Message($"[RWMLWC] Vehicle Framework: караван с машинами — {(startForming != null ? "командой" : "нет")}, посадка группы — {(groupMenu != null ? "командой" : "нет")}");
        if (groupMenu != null)
        {
            h.Patch(groupMenu, prefix: new HarmonyMethod(typeof(VehicleCaravanSync), nameof(GroupMenuPrefix)));
        }
        else
        {
            Log.Warning("[RWMLWC] Vehicle Framework: не найден MultiplePawnFloatMenuOptions — посадка группы не синхронизирована");
        }
    }

    public static bool IsVehicle(Thing? t) => t != null && vehicleType != null && vehicleType.IsInstanceOfType(t);

    /// <summary>Правый щелчок по машине при нескольких выделенных пешках игрока — его ведёт VF (меню посадки группы).</summary>
    public static bool IsGroupBoardClick(List<Pawn> pawns, Map map, Vector3 clickPos)
    {
        if (groupMenu == null || pawns.Count < 2 || pawns.Any(p => p.Faction != Faction.OfPlayer || IsVehicle(p)))
        {
            return false;
        }
        IntVec3 cell = clickPos.ToIntVec3();
        return cell.InBounds(map) && map.thingGrid.ThingsAt(cell).Any(IsVehicle);
    }

    private static void SendBegin() => sendingCaravan++;

    private static Exception? SendEnd(Exception? __exception)
    {
        sendingCaravan--;
        return __exception;
    }

    private static bool DisembarkPrefix() => !(sendingCaravan > 0 && CommandBus.CaptureActive && !executing);

    // ---------- караван ----------

    private static IDictionary? Seats() => assignedSeatsField?.GetValue(null) is object a ? AccessTools.Property(a.GetType(), "AllAssignments")?.GetValue(a) as IDictionary : null;

    private static bool FormPrefix(object[] __args)
    {
        if (executing || !CommandBus.CaptureActive)
        {
            return true;
        }
        List<TransferableOneWay> transferables = (List<TransferableOneWay>)__args[0];
        IntVec3 meeting = (IntVec3)__args[1];
        IntVec3 exit = (IntVec3)__args[2];
        PlanetTile start = (PlanetTile)__args[3];
        PlanetTile dest = (PlanetTile)__args[4];
        Map? map = transferables.Select(t => t.AnyThing?.MapHeld).FirstOrDefault(m => m != null);
        if (map == null)
        {
            return true;
        }
        List<TransferableOneWay> chosen = transferables.Where(t => t.CountToTransfer != 0 && t.HasAnyThing).ToList();
        HashSet<Pawn> inCaravan = new HashSet<Pawn>(chosen.Select(t => t.AnyThing).OfType<Pawn>());
        List<(int pawn, int vehicle, int handler)> seats = new List<(int, int, int)>();
        IDictionary? all = Seats();
        if (all != null)
        {
            foreach (DictionaryEntry e in all)
            {
                if (!(e.Key is Pawn p) || e.Value == null)
                {
                    continue;
                }
                object? handler = AccessTools.Field(assignedSeatType, "handler")?.GetValue(e.Value);
                Pawn? vehicle = handler == null ? null : AccessTools.Field(handler.GetType(), "vehicle")?.GetValue(handler) as Pawn;
                if (vehicle == null || !(inCaravan.Contains(p) || inCaravan.Contains(vehicle)))
                {
                    continue;
                }
                IList handlers = (IList)handlersProp!.GetValue(vehicle)!;
                seats.Add((p.thingIDNumber, vehicle.thingIDNumber, handlers.IndexOf(handler)));
            }
        }
        WorldCommands.SendOp(OpForm, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(chosen.Count);
            foreach (TransferableOneWay t in chosen)
            {
                w.WriteInt32(t.CountToTransfer);
                w.WriteInt32(t.things.Count);
                foreach (Thing thing in t.things)
                {
                    w.WriteInt32(thing.thingIDNumber);
                }
            }
            ValueCodec.WriteCell(w, meeting);
            ValueCodec.WriteCell(w, exit);
            w.WriteInt32(start.tileId);
            w.WriteInt32(start.Layer?.LayerID ?? 0);
            w.WriteInt32(dest.tileId);
            w.WriteInt32(dest.Layer?.LayerID ?? 0);
            w.WriteInt32(seats.Count);
            foreach (var s in seats)
            {
                w.WriteInt32(s.pawn);
                w.WriteInt32(s.vehicle);
                w.WriteInt32(s.handler);
            }
        });
        TestAutomation.Note($"vf caravan: form sent, groups {chosen.Count}, seats {seats.Count}");
        return false;
    }

    private static PlanetTile ReadTile(ref PacketReader r)
    {
        int id = r.ReadInt32();
        int layer = r.ReadInt32();
        if (id < 0)
        {
            return PlanetTile.Invalid;
        }
        PlanetLayer? l = Find.WorldGrid.PlanetLayers.Values.FirstOrDefault(x => x.LayerID == layer) ?? Find.WorldGrid.Surface;
        return new PlanetTile(id, l);
    }

    public static void ExecuteForm(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        int groups = r.ReadInt32();
        List<TransferableOneWay> transferables = new List<TransferableOneWay>();
        for (int i = 0; i < groups; i++)
        {
            int count = r.ReadInt32();
            int n = r.ReadInt32();
            TransferableOneWay t = new TransferableOneWay();
            for (int k = 0; k < n; k++)
            {
                int id = r.ReadInt32();
                Thing? thing = map == null ? null : ValueCodec.FindThing(map, id) ?? FindInInventories(map, id) ?? ValueCodec.FindPawnAnywhere(id);
                if (thing != null)
                {
                    t.things.Add(thing);
                }
            }
            if (t.HasAnyThing)
            {
                t.AdjustTo(Math.Min(count, t.MaxCount));
                transferables.Add(t);
            }
        }
        IntVec3 meeting = ValueCodec.ReadCell(ref r);
        IntVec3 exit = ValueCodec.ReadCell(ref r);
        PlanetTile start = ReadTile(ref r);
        PlanetTile dest = ReadTile(ref r);
        int seatCount = r.ReadInt32();
        List<(int pawn, int vehicle, int handler)> seats = new List<(int, int, int)>();
        for (int i = 0; i < seatCount; i++)
        {
            seats.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
        }
        if (map == null || transferables.Count == 0 || startForming == null)
        {
            TestAutomation.Note("vf caravan: form dropped (map or things gone)");
            return;
        }
        object seatsObj = assignedSeatsField!.GetValue(null)!;
        MethodInfo set = AccessTools.Method(seatsObj.GetType(), "SetAssignment");
        MethodInfo remove = AccessTools.Method(seatsObj.GetType(), "RemoveAssignment", new[] { typeof(Pawn) });
        List<Pawn> seated = new List<Pawn>();
        foreach (var s in seats)
        {
            Pawn? p = ValueCodec.FindThing(map, s.pawn) as Pawn ?? ValueCodec.FindPawnAnywhere(s.pawn);
            Pawn? v = ValueCodec.FindThing(map, s.vehicle) as Pawn ?? ValueCodec.FindPawnAnywhere(s.vehicle);
            IList? handlers = v == null ? null : handlersProp!.GetValue(v) as IList;
            if (p == null || handlers == null || s.handler < 0 || s.handler >= handlers.Count)
            {
                continue;
            }
            set.Invoke(seatsObj, new[] { Activator.CreateInstance(assignedSeatType!, p, handlers[s.handler]) });
            seated.Add(p);
        }
        executing = true;
        try
        {
            startForming.Invoke(null, new object[] { transferables, meeting, exit, start, dest });
        }
        finally
        {
            executing = false;
            // Рассадку LordJob_FormAndSendVehicles уже скопировал; общий список окна у всех — как у автора после закрытия окна.
            foreach (Pawn p in seated)
            {
                remove.Invoke(seatsObj, new object[] { p });
            }
        }
        SharedWindows.CloseMatching(w => w is Dialog_FormCaravan);
        TestAutomation.Note($"vf caravan: forming started by player {CommandBus.CurrentPlayerId}, groups {transferables.Count}, seats {seated.Count}");
    }

    private static Thing? FindInInventories(Map map, int id)
    {
        foreach (Pawn p in map.mapPawns.AllPawns)
        {
            if (p.inventory == null)
            {
                continue;
            }
            foreach (Thing t in p.inventory.innerContainer)
            {
                if (t.thingIDNumber == id)
                {
                    return t;
                }
            }
        }
        return null;
    }

    // ---------- посадка группы ----------

    private static bool GroupMenuPrefix(Pawn __instance, List<Pawn> pawns)
    {
        if (executing || !CommandBus.CaptureActive || !__instance.Spawned)
        {
            return true;
        }
        Map map = __instance.Map;
        WorldCommands.SendOp(OpGroupBoard, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(__instance.thingIDNumber);
            w.WriteInt32(pawns.Count);
            foreach (Pawn p in pawns)
            {
                w.WriteInt32(p.thingIDNumber);
            }
        });
        TestAutomation.Note($"vf group board: sent, vehicle {__instance.thingIDNumber}, pawns {pawns.Count}");
        return false;
    }

    public static void ExecuteGroupBoard(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int vehicleId = r.ReadInt32();
        int n = r.ReadInt32();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        List<Pawn> pawns = new List<Pawn>();
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadInt32();
            if (map != null && ValueCodec.FindThing(map, id) is Pawn p && p.Spawned)
            {
                pawns.Add(p);
            }
        }
        Pawn? vehicle = map == null ? null : ValueCodec.FindThing(map, vehicleId) as Pawn;
        if (vehicle == null || !vehicle.Spawned || pawns.Count == 0 || groupMenu == null)
        {
            TestAutomation.Note("vf group board: dropped");
            return;
        }
        executing = true;
        try
        {
            // Меню — у автора настоящее, у остальных — запомненные действия (VirtualUi), как у правого щелчка.
            groupMenu.Invoke(vehicle, new object[] { pawns });
        }
        finally
        {
            executing = false;
        }
        TestAutomation.Note($"vf group board: menu built by player {CommandBus.CurrentPlayerId}, vehicle {vehicle.LabelShort}, pawns {pawns.Count}");
    }
}
