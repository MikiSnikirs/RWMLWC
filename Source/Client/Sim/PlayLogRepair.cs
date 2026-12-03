using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Журнал взаимодействий (PlayLog) после загрузки сейва без своего списка (в сейве нет узла или записи модов не
/// загрузились) остаётся с <c>entries == null</c>. Тогда <c>PlayLog.AnyEntryConcerns</c> падает в очистке мировых
/// пешек (WorldPawnGC) при каждом проходе — «Error in WorldPawnGCTick» каждые ~40 с у всех игроков (отчёты 03.12),
/// мировые пешки не убираются, мир растёт. Записи взаимодействий модов, которых больше нет (<c>intDef == null</c>),
/// роняют вкладку «Социум» («Exception filling tab ITab_Pawn_Social» в PlayLogEntry_Interaction) — вкладкой нельзя
/// пользоваться. После загрузки пустой список создаётся заново, пустые записи и записи без определения взаимодействия
/// выбрасываются, пустые наборы фраз вычищаются. Одинаково у всех: зависит только от сейва.
/// </summary>
[HarmonyPatch(typeof(PlayLog), nameof(PlayLog.ExposeData))]
internal static class Patch_PlayLog_ExposeData_Repair
{
    private static readonly AccessTools.FieldRef<PlayLog, List<LogEntry>> Entries = AccessTools.FieldRefAccess<PlayLog, List<LogEntry>>("entries");

    private static readonly Dictionary<System.Type, System.Reflection.FieldInfo?> IntDefFields = new Dictionary<System.Type, System.Reflection.FieldInfo?>();
    private static readonly AccessTools.FieldRef<PlayLogEntry_Interaction, List<RulePackDef>> ExtraPacks =
        AccessTools.FieldRefAccess<PlayLogEntry_Interaction, List<RulePackDef>>("extraSentencePacks");

    /// <summary>Запись ссылается на определение взаимодействия, которого нет (поле intDef у записей взаимодействий).</summary>
    private static bool Broken(LogEntry e)
    {
        System.Type t = e.GetType();
        if (!IntDefFields.TryGetValue(t, out System.Reflection.FieldInfo? f))
        {
            f = AccessTools.Field(t, "intDef");
            if (f != null && !typeof(InteractionDef).IsAssignableFrom(f.FieldType)) f = null;
            IntDefFields[t] = f;
        }
        if (f != null && f.GetValue(e) == null) return true;
        if (e is PlayLogEntry_Interaction pi) ExtraPacks(pi)?.RemoveAll(p => p == null);
        return false;
    }

    private static void Postfix(PlayLog __instance)
    {
        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;
        List<LogEntry>? list = Entries(__instance);
        if (list == null)
        {
            Entries(__instance) = new List<LogEntry>();
            Log.Warning("[RWMLWC] журнал взаимодействий загрузился пустым (null) — создан новый.");
            return;
        }
        int removed = list.RemoveAll(e => e == null || Broken(e));
        if (removed > 0) Log.Warning($"[RWMLWC] журнал взаимодействий: убрано {removed} записей без данных (мод удалён).");
    }
}
