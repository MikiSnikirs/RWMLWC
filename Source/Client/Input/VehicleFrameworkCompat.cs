using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Vehicle Framework (SmashPhil): приказ машине «ехать сюда» VF ведёт интерактивно — правый щелчок открывает
/// расстановку с поворотом (VehicleOrientationController), а итог при отпускании кнопки — вызов
/// FloatMenuOptionProvider_OrderVehicle.PawnGotoAction(клетка щелчка, машина, клетка, поворот Rot8). Своей поддержки
/// сети у VF нет. Как и с группой пешек: расстановка остаётся в интерфейсе автора (MapClickCommands не отправляет
/// такой щелчок командой — иначе расстановка открылась бы у всех и закончилась у каждого в свой кадр), а итог
/// перехватывается и уходит командой PawnGoto с поворотом в хвосте.
/// </summary>
[StaticConstructorOnStartup]
internal static class VehicleFrameworkCompat
{
    private static Type? vehicleType;
    private static Type? rot8Type;
    private static PropertyInfo? rotAsInt;
    private static MethodInfo? gotoAction;

    public static bool Loaded => gotoAction != null;

    static VehicleFrameworkCompat()
    {
        try
        {
            vehicleType = AccessTools.TypeByName("Vehicles.VehiclePawn");
            Type? provider = AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle");
            rot8Type = AccessTools.TypeByName("SmashTools.Rot8");
            if (vehicleType == null || provider == null || rot8Type == null)
            {
                return;
            }
            rotAsInt = AccessTools.Property(rot8Type, "AsInt");
            MethodInfo? m = AccessTools.Method(provider, "PawnGotoAction", new[] { typeof(IntVec3), vehicleType, typeof(IntVec3), rot8Type });
            if (m == null || rotAsInt == null || rotAsInt.GetSetMethod(true) == null)
            {
                Log.Warning("[RWMLWC] Vehicle Framework: не найден PawnGotoAction/Rot8.AsInt — приказы машинам не синхронизированы");
                return;
            }
            RwmlwcMod.HarmonyInstance.Patch(m, prefix: new HarmonyMethod(typeof(VehicleFrameworkCompat), nameof(Prefix)));
            gotoAction = m;
            // Пути машин VF считает в своём потоке (VehiclePathingSystem.dedicatedThread): готовый путь приходит у игроков на
            // разных тиках, и машина едет по-разному (rf-vve: расхождение позиций вещей посреди поездки). В сессии поток
            // считается недоступным — VF идёт штатным путём без потока (как с выключенным debugUseMultithreading).
            Type? pathing = AccessTools.TypeByName("Vehicles.VehiclePathingSystem");
            // Области путей машин VF перестраивает в MapComponentUpdate — в кадре, у игроков в разные моменты между
            // тиками (без потока — прямо там же). В сессии — в тике карты (как RWMLWC делает и с областями игры).
            MethodInfo? update = pathing == null ? null : AccessTools.DeclaredMethod(pathing, "MapComponentUpdate");
            MethodInfo? tick = pathing == null ? null : AccessTools.DeclaredMethod(pathing, "MapComponentTick");
            updateRegions = pathing == null ? null : AccessTools.Method(pathing, "UpdateRegions");
            if (update != null && tick != null && updateRegions != null)
            {
                RwmlwcMod.HarmonyInstance.Patch(update, prefix: new HarmonyMethod(typeof(VehicleFrameworkCompat), nameof(NotInFrameInSession)));
                RwmlwcMod.HarmonyInstance.Patch(tick, postfix: new HarmonyMethod(typeof(VehicleFrameworkCompat), nameof(RegionsInTick)));
            }
            else
            {
                Log.Warning("[RWMLWC] Vehicle Framework: не найдены MapComponentUpdate/Tick/UpdateRegions — области путей машин перестраиваются в кадре");
            }
            foreach (string prop in new[] { "ThreadAlive", "ThreadAvailable" })
            {
                MethodInfo? getter = pathing == null ? null : AccessTools.PropertyGetter(pathing, prop);
                if (getter != null)
                {
                    RwmlwcMod.HarmonyInstance.Patch(getter, prefix: new HarmonyMethod(typeof(VehicleFrameworkCompat), nameof(NoThreadInSession)));
                }
                else
                {
                    Log.Warning("[RWMLWC] Vehicle Framework: не найден VehiclePathingSystem." + prop + " — пути машин могут считаться в потоке");
                }
            }
            // Поворот: в сессии RWMLWC пересчитывает поворот пешек в конце Pawn.Tick, а покадровый отключает
            // (TickDrivenRotation). VehiclePawn.Tick переопределяет Pawn.Tick без вызова базового — машины в сессии не
            // поворачивались вовсе (спрайт ехал боком). Тот же пересчёт — после тика машины.
            MethodInfo? vtick = AccessTools.DeclaredMethod(vehicleType, "Tick");
            if (vtick != null)
            {
                RwmlwcMod.HarmonyInstance.Patch(vtick, postfix: new HarmonyMethod(typeof(VehicleFrameworkCompat), nameof(RotateAfterTick)));
            }
            else
            {
                Log.Warning("[RWMLWC] Vehicle Framework: не найден VehiclePawn.Tick — в сессии машины не поворачиваются");
            }
            VehicleCaravanSync.Install(RwmlwcMod.HarmonyInstance);
            Log.Message("[RWMLWC] Vehicle Framework: приказы машинам «ехать сюда» — командой");
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] Vehicle Framework: патч не поставлен: " + ex.Message);
        }
    }

    private static MethodInfo? updateRegions;

    private static void RotateAfterTick(Pawn __instance)
    {
        if (RWMLWC.Client.Sim.PerMapSim.Enabled && __instance.Spawned && !__instance.Suspended)
        {
            __instance.rotationTracker.UpdateRotation();
        }
    }

    private static bool NotInFrameInSession() => RWMLWC.Client.Sim.LockstepClient.CurrentState == RWMLWC.Client.Sim.LockstepClient.State.Off;

    private static void RegionsInTick(object __instance)
    {
        if (RWMLWC.Client.Sim.LockstepClient.CurrentState != RWMLWC.Client.Sim.LockstepClient.State.Off)
        {
            updateRegions?.Invoke(__instance, null);
        }
    }

    private static bool NoThreadInSession(ref bool __result)
    {
        if (RWMLWC.Client.Sim.LockstepClient.CurrentState == RWMLWC.Client.Sim.LockstepClient.State.Off)
        {
            return true;
        }
        __result = false;
        return false;
    }

    public static bool IsVehicle(Pawn? p) => p != null && vehicleType != null && vehicleType.IsInstanceOfType(p);

    /// <summary>Правый щелчок, который у VF открывает расстановку машин: выбран приказ «ехать» и среди выделенных есть машина.</summary>
    public static bool IsInteractiveGoto(List<FloatMenuOption>? options, FloatMenuContext? context)
    {
        if (!Loaded || options == null || context == null || !context.ValidSelectedPawns.Any(IsVehicle))
        {
            return false;
        }
        FloatMenuOption? auto = FloatMenuMakerMap.GetAutoTakeOption(options);
        return auto != null && auto.isGoto;
    }

    private static bool Prefix(object[] __args)
    {
        IntVec3 clickCell = (IntVec3)__args[0];
        Pawn vehicle = (Pawn)__args[1];
        IntVec3 gotoLoc = (IntVec3)__args[2];
        object rot = __args[3];
        if (!CommandBus.CaptureActive || vehicle == null || !vehicle.Spawned)
        {
            return true;
        }
        Map map = vehicle.Map;
        PacketWriter w = CommandBus.Begin(map);
        w.WriteInt32(vehicle.thingIDNumber);
        ValueCodec.WriteCell(w, clickCell);
        ValueCodec.WriteCell(w, gotoLoc);
        w.WriteInt32((int)rotAsInt!.GetValue(rot)); // хвост: поворот машины (у пешек его нет)
        CommandBus.Send(map, CommandKinds.PawnGoto, PermissionLevel.Full, w);
        return false;
    }

    /// <summary>Исполнение PawnGoto с поворотом (у всех, в общем порядке).</summary>
    public static void ExecuteGoto(IntVec3 clickCell, Pawn vehicle, IntVec3 gotoLoc, int rot)
    {
        if (gotoAction == null || !IsVehicle(vehicle))
        {
            return;
        }
        object r = Activator.CreateInstance(rot8Type!);
        rotAsInt!.SetValue(r, rot);
        gotoAction.Invoke(null, new object[] { clickCell, vehicle, gotoLoc, r });
    }
}
