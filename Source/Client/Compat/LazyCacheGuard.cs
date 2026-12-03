using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Ленивые кэши модов: свойство при чтении пересчитывает значение, если с прошлого раза прошло N тиков (или сменился
/// тик), и запоминает его в полях объекта. Кэш не сохраняется в сейве и заполняется тем, кто прочёл первым, — в том
/// числе интерфейсом (вкладки, подсказки, кнопки). У игрока, который смотрел, кэш заполнялся в другой момент, чем у
/// остальных, и решения симуляции, читающие его, расходились. Бесконечный десинк 03.12: Romance on the Rim
/// (Need_Romance.CachedLovers, найдено по журналу Rand и повтору). Остальные — поиск по всем модам сборки 3848446320
/// (свойство пишет тик в поле): Combat Extended, Fortified, Dead Man's Switch, WVC Biotech Framework, Rimdark Core40k.
/// Вне симуляции значение считается как обычно, а поля кэша после чтения возвращаются как были. Мода нет — ничего.
/// </summary>
internal static class LazyCacheGuard
{
    internal static readonly (string type, string getter, string[] fields)[] Caches =
    {
        ("RomanceOnTheRim.Need_Romance", "CachedLovers", new[] { "cachedLovers", "lastCacheLoversTick", "shouldRecacheNow" }),
        ("RomanceOnTheRim.Need_Romance", "MostLikedLovePartner", new[] { "mostLikedLovePartner", "lastCacheMostLikeLoverTick" }),
        ("RomanceOnTheRim.Comp_MarriageStarter", "EngagedCouples", new[] { "engagedCouples", "lastCacheTick" }),
        ("CombatExtended.AI.CompFireSelection", "NightVisionEfficiency", new[] { "_NVEfficiency", "_NVEfficiencyAge" }),
        ("CombatExtended.AI.CompOpportunisticSwitch", "NightVisionEfficiency", new[] { "_NVEfficiency", "_NVEfficiencyAge" }),
        ("CombatExtended.CompTacticalManager", "TargetedByEnemy", new[] { "_targetedByEnemyTick", "_targetedByEnemyCache" }),
        ("Fortified.PileNetwork", "Survey", new[] { "survey", "surveyTick" }),
        ("Fortified.AirspaceRestrictionUtility", "ActiveZones", new[] { "cacheTick", "zones" }),
        ("DMS.OccultechSanctionUtility", "CourtMartialOngoing", new[] { "courtCacheTick", "courtCached" }),
        ("DMS.OccultechSanctionUtility", "IsAllyLocked", new[] { "allyLockCacheTick", "allyLockCached" }),
        ("WVC_XenotypesAndGenes.ScenPart_PawnModifier_DynamicXenotypes", "XenotypeGetterDefs", new[] { "cachedXenotypeGetterDefs", "lastCachedTick" }),
        ("Core40k.Comp_ConversionField", "FieldActive", new[] { "fieldActiveCached", "fieldActiveCheckedTick" }),
        ("Core40k.GameComponent_PersistentQuests", "PlayerTechLevel", new[] { "cachedTechLevel", "techLevelCacheTick" }),
        ("Core40k.Gene_DisabledBy", "Active", new[] { "cachedActive", "cachedTick" }),
        // WVC: есть ли оборотни в колонии и лидер ли оборотень — статические, заполняются первым прочитавшим (04.12).
        ("WVC_XenotypesAndGenes.GeneshiftUtility", "AnyShapeshifters", new[] { "anyShapeshiftersInFaction" }),
        ("WVC_XenotypesAndGenes.GeneshiftUtility", "GetShapeshifterLeader", new[] { "shapeshifterLeader", "lastRecacheTick" }),
    };

    internal static readonly Dictionary<MethodBase, FieldInfo[]> FieldsOf = new Dictionary<MethodBase, FieldInfo[]>();
    private static bool resolved;

    internal static IEnumerable<MethodBase> Targets(bool statics)
    {
        Resolve();
        return FieldsOf.Keys.Where(m => m.IsStatic == statics);
    }

    private static void Resolve()
    {
        if (resolved) return;
        resolved = true;
        foreach ((string type, string getter, string[] fields) in Caches)
        {
            Type? t = AccessTools.TypeByName(type);
            if (t == null) continue; // мода нет
            MethodInfo? m = AccessTools.DeclaredPropertyGetter(t, getter) ?? AccessTools.PropertyGetter(t, getter) ?? AccessTools.DeclaredMethod(t, getter);
            if (m == null || m.IsAbstract)
            {
                Log.Warning("[RWMLWC] ленивый кэш: нет " + type + "." + getter);
                continue;
            }
            var list = new List<FieldInfo>();
            foreach (string f in fields)
            {
                FieldInfo? fi = AccessTools.Field(t, f);
                if (fi != null) list.Add(fi);
                else Log.Warning("[RWMLWC] ленивый кэш: нет поля " + type + "." + f);
            }
            if (list.Count > 0) FieldsOf[m] = list.ToArray();
        }
    }

    internal static object?[]? Save(object? instance, MethodBase method)
    {
        if (!SimUi.Interface || !FieldsOf.TryGetValue(method, out FieldInfo[]? fields)) return null;
        var state = new object?[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            object? v = fields[i].GetValue(fields[i].IsStatic ? null : instance);
            // Список, который мод меняет на месте (Clear/Add), — копия содержимого.
            state[i] = v is IList list && !(v is Array) ? new SavedList(list, new ArrayList(list)) : v;
        }
        return state;
    }

    internal static void Restore(object? instance, MethodBase method, object?[]? state)
    {
        if (state == null || !FieldsOf.TryGetValue(method, out FieldInfo[]? fields)) return;
        for (int i = 0; i < fields.Length; i++)
        {
            object? owner = fields[i].IsStatic ? null : instance;
            if (state[i] is SavedList saved)
            {
                // Тот же объект списка, что был, с прежним содержимым.
                saved.List.Clear();
                foreach (object? o in saved.Items) saved.List.Add(o);
                fields[i].SetValue(owner, saved.List);
            }
            else
            {
                fields[i].SetValue(owner, state[i]);
            }
        }
    }

    private sealed class SavedList
    {
        public readonly IList List;
        public readonly ArrayList Items;
        public SavedList(IList list, ArrayList items) { List = list; Items = items; }
    }
}

[HarmonyPatch]
internal static class Patch_LazyCacheGuard_Instance
{
    private static bool Prepare() => LazyCacheGuard.Targets(false).Any();
    private static IEnumerable<MethodBase> TargetMethods() => LazyCacheGuard.Targets(false);
    private static void Prefix(object __instance, MethodBase __originalMethod, out object?[]? __state) => __state = LazyCacheGuard.Save(__instance, __originalMethod);
    private static Exception? Finalizer(object __instance, MethodBase __originalMethod, object?[]? __state, Exception? __exception)
    {
        LazyCacheGuard.Restore(__instance, __originalMethod, __state);
        return __exception;
    }
}

[HarmonyPatch]
internal static class Patch_LazyCacheGuard_Static
{
    private static bool Prepare() => LazyCacheGuard.Targets(true).Any();
    private static IEnumerable<MethodBase> TargetMethods() => LazyCacheGuard.Targets(true);
    private static void Prefix(MethodBase __originalMethod, out object?[]? __state) => __state = LazyCacheGuard.Save(null, __originalMethod);
    private static Exception? Finalizer(MethodBase __originalMethod, object?[]? __state, Exception? __exception)
    {
        LazyCacheGuard.Restore(null, __originalMethod, __state);
        return __exception;
    }
}
