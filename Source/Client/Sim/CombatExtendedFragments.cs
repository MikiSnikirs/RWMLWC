using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Combat Extended: осколки взрыва (<c>CompFragments.Throw</c>) вне сетевой игры выпускаются корутиной Unity —
/// порциями по кадрам (<c>WaitForEndOfFrame</c>), то есть вне тика и в числе, зависящем от частоты кадров. В сессии
/// RWMLWC это давало плавающее расхождение карты боя (t101b/f/g: осколки <c>Fragment_Small/Large</c> с временными
/// отрицательными номерами, у игроков их разное число; найдено кольцевым буфером T-087).
/// Сам CE для Multiplayer выпускает все осколки сразу, в тике, — если <c>CombatExtended.Compatibility.Multiplayer.
/// InMultiplayer</c>. Этот флаг CE включает только при моде Multiplayer, поэтому здесь он включается на время
/// <c>Throw</c> в сессии (и только тогда: другие места CE с этим флагом ждут функций настоящего Multiplayer).
/// </summary>
[StaticConstructorOnStartup]
internal static class CombatExtendedFragments
{
    private static FieldInfo? activeField;
    private static FieldInfo? inMpField;
    private static readonly Func<bool> AlwaysTrue = () => true;

    static CombatExtendedFragments()
    {
        try
        {
            Type? frags = AccessTools.TypeByName("CombatExtended.CompFragments");
            Type? mp = AccessTools.TypeByName("CombatExtended.Compatibility.Multiplayer");
            if (frags == null || mp == null)
            {
                return;
            }
            activeField = AccessTools.Field(mp, "isMultiplayerActive");
            inMpField = AccessTools.Field(mp, "_inMultiplayer");
            MethodInfo? thr = AccessTools.Method(frags, "Throw");
            if (activeField == null || inMpField == null || thr == null)
            {
                Log.Warning("[RWMLWC] Combat Extended: не найдены поля/метод для синхронных осколков — осколки останутся покадровыми");
                return;
            }
            RwmlwcMod.HarmonyInstance.Patch(thr,
                prefix: new HarmonyMethod(typeof(CombatExtendedFragments), nameof(Prefix)),
                finalizer: new HarmonyMethod(typeof(CombatExtendedFragments), nameof(Finalizer)));
            Log.Message("[RWMLWC] Combat Extended: осколки в сессии — сразу в тике");
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] Combat Extended: патч осколков не поставлен: " + ex.Message);
        }
    }

    private static void Prefix(out (bool on, bool active, object? inMp) __state)
    {
        if (!LockstepClient.InSession || activeField == null || inMpField == null)
        {
            __state = (false, false, null);
            return;
        }
        __state = (true, (bool)activeField.GetValue(null), inMpField.GetValue(null));
        activeField.SetValue(null, true);
        inMpField.SetValue(null, AlwaysTrue);
    }

    private static void Finalizer((bool on, bool active, object? inMp) __state)
    {
        if (!__state.on)
        {
            return;
        }
        activeField!.SetValue(null, __state.active);
        inMpField!.SetValue(null, __state.inMp);
    }
}
