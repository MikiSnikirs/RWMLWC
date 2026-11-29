using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Каста дриад дерева гауранлен (Ideology): окно Dialog_ChangeDryadCaste в обратном вызове подтверждения пишет
/// CompTreeConnection.desiredMode и закрывается — только у нажавшего. При закрытии окна в сессии новое значение
/// откатывается и уходит командой мира (операция 69): дерево, номер компонента, каста; у всех — та же запись.
/// </summary>
public static class DryadCasteSync
{
    public const byte OpCaste = 69;
    internal static bool Executing;

    private static readonly AccessTools.FieldRef<Dialog_ChangeDryadCaste, CompTreeConnection> TreeRef = AccessTools.FieldRefAccess<Dialog_ChangeDryadCaste, CompTreeConnection>("treeConnection");
    private static readonly AccessTools.FieldRef<Dialog_ChangeDryadCaste, GauranlenTreeModeDef> CurrentRef = AccessTools.FieldRefAccess<Dialog_ChangeDryadCaste, GauranlenTreeModeDef>("currentMode");

    internal static void OnClose(Window w)
    {
        if (!(w is Dialog_ChangeDryadCaste dlg) || !LockstepClient.InSession || Executing || !CommandBus.CaptureActive)
        {
            return;
        }
        CompTreeConnection comp = TreeRef(dlg);
        GauranlenTreeModeDef before = CurrentRef(dlg);
        if (comp?.parent == null || comp.desiredMode == before || comp.parent.MapHeld == null)
        {
            return;
        }
        GauranlenTreeModeDef chosen = comp.desiredMode;
        comp.desiredMode = before; // игру меняет только команда
        int index = comp.parent.AllComps.IndexOf(comp);
        Map map = comp.parent.MapHeld;
        WorldCommands.SendOp(OpCaste, wr =>
        {
            wr.WriteInt32(map.uniqueID);
            wr.WriteInt32(comp.parent.thingIDNumber);
            wr.WriteInt32(index);
            wr.WriteString(chosen?.defName ?? "");
        });
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int thingId = r.ReadInt32();
        int index = r.ReadInt32();
        string mode = r.ReadString();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        ThingWithComps? tree = map == null ? null : ValueCodec.FindThing(map, thingId) as ThingWithComps;
        if (tree == null || index < 0 || index >= tree.AllComps.Count || !(tree.AllComps[index] is CompTreeConnection comp))
        {
            TestAutomation.Note($"dryad caste: tree {thingId} not found, dropped");
            return;
        }
        Executing = true;
        try
        {
            comp.desiredMode = mode.Length > 0 ? DefDatabase<GauranlenTreeModeDef>.GetNamedSilentFail(mode) : null;
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"dryad caste: tree {thingId} -> {mode} by player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(Window), nameof(Window.Close))]
internal static class Patch_Window_Close_DryadCaste
{
    private static void Prefix(Window __instance) => DryadCasteSync.OnClose(__instance);
}
