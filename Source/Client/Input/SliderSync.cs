using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Ползунки на кнопках (наследники Gizmo_Slider) из модов. Игровой Gizmo_Slider.GizmoOnGUI каждый кадр пишет значение
/// в Target — у того, кто видит кнопку. Игровые ползунки (топливо, активность, ресурс гена) RWMLWC ведёт через
/// FieldWatch; ползунки модов не синхронизировались вовсе: перетаскивание меняло значение только у одного игрока,
/// а запись «того же» значения при отрисовке расходила сохранения (сканер кнопок, коллекция 3848446320:
/// DMSAM Gizmo_AmmoPoolLevel — targetLevel -1 → 2000 у одного игрока).
/// Здесь: запись при отрисовке, не меняющая значение, пропускается; изменение — командой SetSliderTarget
/// (адрес кнопки — объект и номер среди его кнопок, как у нажатий), у всех исполняется сеттер Target.
/// </summary>
public static class SliderSync
{
    internal static Gizmo_Slider? Drawing;
    internal static bool Applying;
    private static readonly Dictionary<(int owner, int index), float> lastSent = new Dictionary<(int, int), float>();
    private static readonly Dictionary<Type, (MethodInfo? get, MethodInfo? set, MethodInfo? dragging)> accessors = new Dictionary<Type, (MethodInfo?, MethodInfo?, MethodInfo?)>();

    private static (MethodInfo? get, MethodInfo? set, MethodInfo? dragging) Access(Type t)
    {
        if (!accessors.TryGetValue(t, out var a))
        {
            a = (AccessTools.PropertyGetter(t, "Target"), AccessTools.PropertySetter(t, "Target"), AccessTools.PropertyGetter(t, "DraggingBar"));
            accessors[t] = a;
        }
        return a;
    }

    // Игровые ползунки ведёт FieldWatch (поля их объектов) — здесь их не трогаем.
    internal static bool HandledElsewhere(Gizmo_Slider g) => g is Gizmo_SetFuelLevel || g is ActivityGizmo || g is GeneGizmo_Resource;

    /// <summary>Из префикса сеттера Target. true — записать на месте.</summary>
    internal static bool OnSetTarget(Gizmo_Slider slider, float value)
    {
        if (Applying || !ReferenceEquals(Drawing, slider) || !CommandBus.CaptureActive || HandledElsewhere(slider)) return true;
        var (get, _, dragging) = Access(slider.GetType());
        float current;
        try { current = get == null ? float.NaN : (float)get.Invoke(slider, null); }
        catch (Exception) { return true; }
        if (!float.IsNaN(current) && Mathf.Abs(value - current) < 0.0005f) return false; // перерисовка того же значения
        if (!GizmoCommands.TryAddress(slider, out Thing? owner, out int index) || owner == null)
        {
            return true; // кнопка не с панели выделения — механизм её не знает
        }
        if (lastSent.TryGetValue((owner.thingIDNumber, index), out float sent) && Mathf.Abs(sent - value) < 0.0005f) return false;
        lastSent[(owner.thingIDNumber, index)] = value;
        SetSliderTarget(owner, index, slider.GetType().FullName ?? "", value); // перехват MethodCommands: команда
        return false;
    }

    /// <summary>Значение ползунка кнопки номер index объекта owner (тип кнопки — для проверки, что кнопка та же).</summary>
    public static void SetSliderTarget(Thing owner, int index, string type, float value)
    {
        if (owner is not ISelectable selectable) return;
        Gizmo? g = selectable.GetGizmos().ElementAtOrDefault(index);
        if (g is not Gizmo_Slider slider || slider.GetType().FullName != type)
        {
            g = selectable.GetGizmos().FirstOrDefault(x => x.GetType().FullName == type);
            slider = (g as Gizmo_Slider)!;
            if (slider == null) { TestAutomation.Note($"slider: {type} of {owner} not found, dropped"); return; }
        }
        var (_, set, _) = Access(slider.GetType());
        if (set == null) return;
        Applying = true;
        try { set.Invoke(slider, new object[] { value }); }
        finally { Applying = false; }
        TestAutomation.Note($"slider: {owner.def.defName}#{owner.thingIDNumber} [{type}] = {value:0.###} by player {CommandBus.CurrentPlayerId}");
    }

    internal static void PatchAll(Harmony harmony)
    {
        int n = 0;
        HarmonyMethod prefix = new HarmonyMethod(typeof(SliderSync), nameof(SetterPrefix));
        foreach (Type t in GenTypes.AllSubclasses(typeof(Gizmo_Slider)))
        {
            MethodInfo? set = AccessTools.DeclaredPropertySetter(t, "Target");
            if (set == null || set.IsAbstract || set.GetMethodBody() == null) continue;
            try { harmony.Patch(set, prefix: prefix); n++; }
            catch (Exception ex) { Log.Warning($"[RWMLWC] ползунки: {t.FullName} не перехвачен: {ex.Message}"); }
        }
        Log.Message($"[RWMLWC] ползунки кнопок: перехвачено сеттеров {n}");
    }

    private static bool SetterPrefix(Gizmo_Slider __instance, float value) => OnSetTarget(__instance, value);
}

[HarmonyPatch(typeof(Gizmo_Slider), nameof(Gizmo_Slider.GizmoOnGUI))]
internal static class Patch_GizmoSlider_Drawing
{
    private static void Prefix(Gizmo_Slider __instance, out Gizmo_Slider? __state)
    {
        __state = SliderSync.Drawing;
        SliderSync.Drawing = __instance;
    }

    private static void Finalizer(Gizmo_Slider? __state) => SliderSync.Drawing = __state;
}

[StaticConstructorOnStartup]
internal static class SliderSyncStartup
{
    static SliderSyncStartup()
    {
        try { SliderSync.PatchAll(RwmlwcMod.HarmonyInstance); }
        catch (Exception ex) { Log.Error("[RWMLWC] ползунки: установка перехвата упала: " + ex); }
    }
}
