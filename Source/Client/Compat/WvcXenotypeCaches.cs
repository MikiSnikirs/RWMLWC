using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Input;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// WVC – Xenotypes and Genes держит статические кэши (кто предпочитаемого ксенотипа, оборотни, семьи, счётчики) и
/// сбрасывает их по событиям генов — в том числе когда интерфейс создаёт временную пешку (Numbers при открытии
/// вкладки). Ночной прогон 04.12 на снимке колонии пользователя: у открывшего Numbers кэш сбросился, а
/// PreferredXenotypesUtility.IsPreferredXenotype после сброса в первый раз всегда отвечает «да» — мысль гостя
/// «состав колонии по ксенотипам» на шаг стала +2 вместо −4, настроение разошлось.
/// В сессии: проверка ксенотипа считается без кэша (совпадение генов с любым предпочитаемым ксенотипом); сбросы и
/// пересчёты по сроку из интерфейса не выполняются (их сделает симуляция); сроки пересчёта (статические, сейв их не
/// хранит) при загрузке мира у всех начинаются заново. Без WVC ничего не ставится.
/// </summary>
[StaticConstructorOnStartup]
internal static class WvcXenotypeCaches
{
    private const string Ns = "WVC_XenotypesAndGenes.";
    private static readonly Func<List<Gene>, List<GeneDef>, float, bool>? genesIsMatch;
    private static readonly PropertyInfo? reqMatch;
    private static readonly List<FieldInfo> tickGates = new List<FieldInfo>();

    static WvcXenotypeCaches()
    {
        Type? preferred = AccessTools.TypeByName(Ns + "PreferredXenotypesUtility");
        if (preferred == null) return;
        Harmony h = new Harmony("MikiSnikirs.RWMLWC.WvcCaches");
        MethodInfo? match = AccessTools.Method(AccessTools.TypeByName(Ns + "XaG_GeneUtility"), "GenesIsMatch", new[] { typeof(List<Gene>), typeof(List<GeneDef>), typeof(float) });
        reqMatch = AccessTools.Property(preferred, "ReqMatch");
        MethodInfo? isPreferred = AccessTools.Method(preferred, "IsPreferredXenotype", new[] { typeof(Pawn), typeof(Ideo) });
        if (match != null && reqMatch != null && isPreferred != null)
        {
            genesIsMatch = (Func<List<Gene>, List<GeneDef>, float, bool>)Delegate.CreateDelegate(typeof(Func<List<Gene>, List<GeneDef>, float, bool>), match);
            h.Patch(isPreferred, prefix: new HarmonyMethod(typeof(WvcXenotypeCaches), nameof(IsPreferredPrefix)));
        }
        else
        {
            Log.Warning("[RWMLWC] WVC: не найдена проверка предпочитаемого ксенотипа");
        }
        int blocked = 0;
        foreach ((string type, string method) in new[]
        {
            ("GeneshiftUtility", "ResetXenotypesCollection"), ("GeneshiftUtility", "UpdLeader"),
            ("PreferredXenotypesUtility", "UpdCollection"), ("StaticCollectionsClass", "ResetCollection"),
            ("StaticCollectionsClass", "ResetStaticCache_PerSave"), ("StaticCollectionsClass", "UpdateStaticCollection"),
            ("HivemindUtility", "ResetCollection"), ("FamilyUtility", "UpdCollection"),
            ("ThoughtWorker_Precept_WithCollectionCheck", "UpdCollection"),
        })
        {
            MethodInfo? m = AccessTools.DeclaredMethod(AccessTools.TypeByName(Ns + type), method);
            if (m == null) continue;
            h.Patch(m, prefix: new HarmonyMethod(typeof(WvcXenotypeCaches), nameof(NotFromInterface)));
            blocked++;
        }
        foreach (string type in new[] { "GeneshiftUtility", "FamilyUtility", "ThoughtWorker_Precept_WithCollectionCheck" })
        {
            FieldInfo? f = AccessTools.Field(AccessTools.TypeByName(Ns + type), "lastRecacheTick");
            if (f != null && f.IsStatic && f.FieldType == typeof(int)) tickGates.Add(f);
        }
        MethodInfo? loaded = AccessTools.DeclaredMethod(AccessTools.TypeByName(Ns + "XaG_GameComponent"), "LoadedGame");
        if (loaded != null) h.Patch(loaded, prefix: new HarmonyMethod(typeof(WvcXenotypeCaches), nameof(ResetTickGates)));
        if (blocked == 0) Log.Warning("[RWMLWC] WVC: не найдены сбросы кэшей");
    }

    private static bool InSessionInterface => LockstepClient.InSession && SimUi.Interface && !CommandBus.Executing;

    private static bool NotFromInterface() => !InSessionInterface;

    private static void ResetTickGates()
    {
        if (!LockstepClient.SessionWorld) return; // LoadedGame снимка идёт до InSession
        foreach (FieldInfo f in tickGates) f.SetValue(null, -1);
    }

    private static bool IsPreferredPrefix(Pawn caller, Ideo ideo, ref bool __result)
    {
        if (!LockstepClient.InSession || genesIsMatch == null) return true;
        __result = false;
        List<Gene>? genes = caller?.genes?.GenesListForReading;
        if (genes == null || ideo == null) return false;
        float req = (float)reqMatch!.GetValue(null);
        foreach (XenotypeDef x in ideo.PreferredXenotypes)
        {
            if (genesIsMatch(genes, x.genes, req)) { __result = true; return false; }
        }
        foreach (CustomXenotype x in ideo.PreferredCustomXenotypes)
        {
            if (genesIsMatch(genes, x.genes, req)) { __result = true; return false; }
        }
        return false;
    }
}
