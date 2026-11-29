using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Окно «Назначить владельца» (кровать, могила, трон, место медитации, капсула сна и такие же у модов):
/// CompAssignableToPawn.TryAssignPawn / TryUnassignPawn из интерфейса шли только у нажавшего. Теперь — команда мира
/// (операция 66): вещь, номер компонента среди её компонентов, пешка, назначить/снять; у всех — тот же вызов.
/// Перехватываются все наследники игры и модов, которые сами объявляют эти методы.
/// </summary>
[StaticConstructorOnStartup]
public static class AssignSync
{
    public const byte OpAssign = 66;
    internal static bool Executing;

    static AssignSync()
    {
        int n = 0;
        foreach (Type t in GenTypes.AllTypes.Where(t => typeof(CompAssignableToPawn).IsAssignableFrom(t) && !t.IsAbstract || t == typeof(CompAssignableToPawn)).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            MethodInfo? assign = AccessTools.DeclaredMethod(t, nameof(CompAssignableToPawn.TryAssignPawn), new[] { typeof(Pawn) });
            MethodInfo? unassign = AccessTools.DeclaredMethod(t, nameof(CompAssignableToPawn.TryUnassignPawn), new[] { typeof(Pawn), typeof(bool), typeof(bool) });
            try
            {
                if (assign != null && assign.GetMethodBody() != null)
                {
                    RwmlwcMod.HarmonyInstance.Patch(assign, prefix: new HarmonyMethod(typeof(AssignSync), nameof(AssignPrefix)));
                    n++;
                }
                if (unassign != null && unassign.GetMethodBody() != null)
                {
                    RwmlwcMod.HarmonyInstance.Patch(unassign, prefix: new HarmonyMethod(typeof(AssignSync), nameof(UnassignPrefix)));
                    n++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RWMLWC] назначение владельца: {t.FullName} не перехвачен: {ex.Message}");
            }
        }
        Log.Message($"[RWMLWC] назначение владельца: перехвачено методов {n}");
    }

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    private static bool AssignPrefix(CompAssignableToPawn __instance, Pawn pawn) => !TrySend(__instance, pawn, true);

    private static bool UnassignPrefix(CompAssignableToPawn __instance, Pawn pawn) => !TrySend(__instance, pawn, false);

    private static bool TrySend(CompAssignableToPawn comp, Pawn pawn, bool assign)
    {
        if (!ShouldSend() || pawn == null || !(comp.parent is ThingWithComps owner) || owner.MapHeld == null)
        {
            return false;
        }
        int index = owner.AllComps.IndexOf(comp);
        if (index < 0)
        {
            return false;
        }
        WorldCommands.SendOp(OpAssign, w =>
        {
            w.WriteInt32(owner.MapHeld.uniqueID);
            w.WriteInt32(owner.thingIDNumber);
            w.WriteInt32(index);
            w.WriteInt32(pawn.thingIDNumber);
            w.WriteBool(assign);
        });
        return true;
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int thingId = r.ReadInt32();
        int index = r.ReadInt32();
        int pawnId = r.ReadInt32();
        bool assign = r.ReadBool();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        ThingWithComps? owner = map == null ? null : ValueCodec.FindThing(map, thingId) as ThingWithComps;
        Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
        if (owner == null || pawn == null || index < 0 || index >= owner.AllComps.Count || !(owner.AllComps[index] is CompAssignableToPawn comp))
        {
            TestAutomation.Note($"assign: thing {thingId} comp {index} or pawn {pawnId} not found, dropped");
            return;
        }
        MapRandContext.Enter(map);
        Executing = true;
        try
        {
            if (assign)
            {
                comp.TryAssignPawn(pawn);
            }
            else
            {
                comp.TryUnassignPawn(pawn);
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"assign: {(assign ? "assigned" : "unassigned")} {pawn.LabelShort} to {owner.LabelShort} ({thingId}) by player {CommandBus.CurrentPlayerId}");
    }
}
