using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Romance on the Rim: ленивые кэши, которые не сохраняются в сейве и заполняются при первом чтении —
/// Need_Romance.CachedLovers (список возлюбленных, на 15 000 тиков), Need_Romance.MostLikedLovePartner,
/// Comp_MarriageStarter.EngagedCouples (на 5000 тиков). Их читает и интерфейс (список потребностей, вкладка «Социум»).
/// После общего снимка у того, кто смотрел на пешку, кэш заполнялся раньше, чем у остальных, и когда между этими
/// моментами менялись отношения, ход потребности расходился. Бесконечный десинк 03.12 (19:38–19:40): повтор записи
/// пользователя совпал со всеми хешами Miki и разошёлся со своей на тике 2861254 — у пользователя
/// Need_Romance.NeedInterval колониста Mikael не вызвал Rand (ссора), у Miki вызвал.
/// Вне симуляции значение считается как обычно, а поля кэша после чтения возвращаются как были.
/// </summary>
[HarmonyPatch]
internal static class Patch_RomanceOnTheRim_CachesSimOnly
{
    private static readonly (string type, string getter, string[] fields)[] Caches =
    {
        ("RomanceOnTheRim.Need_Romance", "CachedLovers", new[] { "cachedLovers", "lastCacheLoversTick", "shouldRecacheNow" }),
        ("RomanceOnTheRim.Need_Romance", "MostLikedLovePartner", new[] { "mostLikedLovePartner", "lastCacheMostLikeLoverTick" }),
        ("RomanceOnTheRim.Comp_MarriageStarter", "EngagedCouples", new[] { "engagedCouples", "lastCacheTick" }),
    };

    private static readonly Dictionary<MethodBase, FieldInfo[]> fieldsOf = new Dictionary<MethodBase, FieldInfo[]>();

    private static bool Prepare() => AccessTools.TypeByName("RomanceOnTheRim.Need_Romance") != null;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach ((string type, string getter, string[] fields) in Caches)
        {
            Type? t = AccessTools.TypeByName(type);
            MethodInfo? m = t == null ? null : AccessTools.PropertyGetter(t, getter);
            if (m == null)
            {
                Log.Warning("[RWMLWC] Romance on the Rim: нет " + type + "." + getter);
                continue;
            }
            var list = new List<FieldInfo>();
            foreach (string f in fields)
            {
                FieldInfo? fi = AccessTools.Field(t, f);
                if (fi != null) list.Add(fi);
                else Log.Warning("[RWMLWC] Romance on the Rim: нет поля " + type + "." + f);
            }
            fieldsOf[m] = list.ToArray();
            yield return m;
        }
    }

    private static void Prefix(object __instance, MethodBase __originalMethod, out object?[]? __state)
    {
        __state = null;
        if (!SimUi.Interface || !fieldsOf.TryGetValue(__originalMethod, out FieldInfo[]? fields)) return;
        __state = new object?[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            object? v = fields[i].GetValue(__instance);
            // Список меняется на месте (Clear/Add) — копия содержимого.
            __state[i] = v is IList list && fields[i].IsInitOnly ? new ArrayList(list) : v;
        }
    }

    private static Exception? Finalizer(object __instance, MethodBase __originalMethod, object?[]? __state, Exception? __exception)
    {
        if (__state != null && fieldsOf.TryGetValue(__originalMethod, out FieldInfo[]? fields))
        {
            for (int i = 0; i < fields.Length; i++)
            {
                if (__state[i] is ArrayList copy && fields[i].GetValue(__instance) is IList target)
                {
                    target.Clear();
                    foreach (object? o in copy) target.Add(o);
                }
                else
                {
                    fields[i].SetValue(__instance, __state[i]);
                }
            }
        }
        return __exception;
    }
}
