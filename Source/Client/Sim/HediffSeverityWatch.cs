using System;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Тест (ключ watchhediff=&lt;defName&gt;): каждое изменение Severity этого недуга — тик, пешка, было/стало, стек.
/// Проверка «сохранить → загрузить» 04.12: PsychicAmplifier у пешек менялся на +2 (12→14, 3→5) при сохранённом уровне 1.
/// </summary>
[HarmonyPatch(typeof(Hediff), nameof(Hediff.Severity), MethodType.Setter)]
internal static class Patch_HediffSeverityWatch
{
    internal static string? Def;
    private static int notes;

    private static void Prefix(Hediff __instance, out float __state) => __state = __instance.Severity;

    private static void Postfix(Hediff __instance, float __state)
    {
        if (Def == null || notes >= 300 || __instance?.def?.defName != Def || Math.Abs(__instance.Severity - __state) < 0.0001f) return;
        notes++;
        string[] fr = Environment.StackTrace.Split('\n');
        var sb = new System.Text.StringBuilder();
        for (int i = 3; i < fr.Length && i < 18; i++) sb.Append(" < ").Append(fr[i].Trim());
        TestAutomation.Note($"watchhediff: tick={Find.TickManager?.TicksGame ?? -1} state={Current.ProgramState} pawn={__instance.pawn?.thingIDNumber} {__state}->{__instance.Severity}{sb}");
    }
}
