using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Окна выбора цвета (Dialog_ColorPickerBase): цвет светильника (Dialog_GlowerColorPicker, вместе со всеми
/// выделенными светильниками) и цвет разрешённой области (Dialog_AllowedAreaColorPicker) пишутся в SaveColor —
/// только у нажавшего. Теперь — команда мира (операция 71): что красим, цвет; у всех тот же SaveColor игры
/// на заготовке окна с теми же полями.
/// </summary>
public static class ColorPickSync
{
    public const byte OpColor = 71;
    private const byte KindGlower = 0, KindArea = 1;
    internal static bool Executing;

    private static readonly AccessTools.FieldRef<Dialog_GlowerColorPicker, CompGlower> GlowerRef = AccessTools.FieldRefAccess<Dialog_GlowerColorPicker, CompGlower>("glower");
    private static readonly AccessTools.FieldRef<Dialog_GlowerColorPicker, CompGlower[]> ExtraRef = AccessTools.FieldRefAccess<Dialog_GlowerColorPicker, CompGlower[]>("extraGlowers");
    private static readonly AccessTools.FieldRef<Dialog_AllowedAreaColorPicker, Area_Allowed> AreaRef = AccessTools.FieldRefAccess<Dialog_AllowedAreaColorPicker, Area_Allowed>("area");

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static bool OnGlower(Dialog_GlowerColorPicker dlg, Color color)
    {
        if (!ShouldSend())
        {
            return true;
        }
        CompGlower main = GlowerRef(dlg);
        Map? map = main?.parent?.MapHeld;
        if (main == null || map == null)
        {
            return true;
        }
        List<int> ids = new List<int> { main.parent.thingIDNumber };
        ids.AddRange((ExtraRef(dlg) ?? Array.Empty<CompGlower>()).Where(g => g?.parent != null).Select(g => g.parent.thingIDNumber));
        Send(KindGlower, map, ids, color);
        return false;
    }

    internal static bool OnArea(Dialog_AllowedAreaColorPicker dlg, Color color)
    {
        if (!ShouldSend())
        {
            return true;
        }
        Area_Allowed area = AreaRef(dlg);
        Map? map = area?.Map;
        if (area == null || map == null)
        {
            return true;
        }
        Send(KindArea, map, new List<int> { area.ID }, color);
        return false;
    }

    private static void Send(byte kind, Map map, List<int> ids, Color color)
    {
        WorldCommands.SendOp(OpColor, w =>
        {
            w.WriteByte(kind);
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(ids.Count);
            foreach (int id in ids)
            {
                w.WriteInt32(id);
            }
            w.WriteInt32(Bits(color.r));
            w.WriteInt32(Bits(color.g));
            w.WriteInt32(Bits(color.b));
            w.WriteInt32(Bits(color.a));
        });
    }

    private static int Bits(float f) => BitConverter.ToInt32(BitConverter.GetBytes(f), 0);

    private static float Float(int bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

    public static void Execute(ref PacketReader r)
    {
        byte kind = r.ReadByte();
        int mapId = r.ReadInt32();
        int count = r.ReadCount(4096, 4);
        List<int> ids = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            ids.Add(r.ReadInt32());
        }
        Color color = new Color(Float(r.ReadInt32()), Float(r.ReadInt32()), Float(r.ReadInt32()), Float(r.ReadInt32()));
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (map == null || ids.Count == 0)
        {
            TestAutomation.Note($"color: map {mapId} not found, dropped");
            return;
        }
        Window dlg;
        if (kind == KindGlower)
        {
            List<CompGlower> glowers = ids.Select(id => (ValueCodec.FindThing(map, id) as ThingWithComps)?.GetComp<CompGlower>()).Where(g => g != null).ToList()!;
            if (glowers.Count == 0)
            {
                TestAutomation.Note("color: glowers gone, dropped");
                return;
            }
            Dialog_GlowerColorPicker g = (Dialog_GlowerColorPicker)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_GlowerColorPicker));
            GlowerRef(g) = glowers[0];
            ExtraRef(g) = glowers.Skip(1).ToArray();
            dlg = g;
        }
        else
        {
            Area_Allowed? area = map.areaManager.AllAreas.OfType<Area_Allowed>().FirstOrDefault(a => a.ID == ids[0]);
            if (area == null)
            {
                TestAutomation.Note($"color: area {ids[0]} gone, dropped");
                return;
            }
            Dialog_AllowedAreaColorPicker a = (Dialog_AllowedAreaColorPicker)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_AllowedAreaColorPicker));
            AreaRef(a) = area;
            dlg = a;
        }
        Executing = true;
        try
        {
            AccessTools.Method(dlg.GetType(), "SaveColor", new[] { typeof(Color) }).Invoke(dlg, new object[] { color });
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"color: {(kind == KindGlower ? "glower" : "area")} x{ids.Count} -> {color}, player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(Dialog_GlowerColorPicker), "SaveColor")]
internal static class Patch_Dialog_GlowerColorPicker_SaveColor
{
    private static bool Prefix(Dialog_GlowerColorPicker __instance, Color color) => ColorPickSync.OnGlower(__instance, color);
}

[HarmonyPatch(typeof(Dialog_AllowedAreaColorPicker), "SaveColor")]
internal static class Patch_Dialog_AllowedAreaColorPicker_SaveColor
{
    private static bool Prefix(Dialog_AllowedAreaColorPicker __instance, Color color) => ColorPickSync.OnArea(__instance, color);
}
