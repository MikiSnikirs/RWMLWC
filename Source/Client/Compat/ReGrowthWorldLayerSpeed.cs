using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// ReGrowth Core: слой украшений карты мира (ReGrowthCore.WorldDrawLayer_Beautification) при перестройке обходит все
/// клетки планеты и для каждой по 1–2 раза ищет текстуру ContentFinder&lt;Texture2D&gt;.Get по строке пути — замер 03.12
/// (сборка 3848446320): 2,4 с из ~4 с перестройки карты мира, которая идёт при первом её открытии после загрузки или
/// общего снимка. На время перестройки этого слоя ответы ContentFinder запоминаются по пути — текстуры те же, вид тот же.
/// Это только отрисовка, на симуляцию не влияет. Без ReGrowth ничего не ставится.
/// </summary>
[HarmonyPatch]
internal static class Patch_ReGrowthBeautification_Regenerate
{
    internal static bool Active;
    internal static readonly Dictionary<string, Texture2D?> Cache = new Dictionary<string, Texture2D?>();

    private static MethodBase? TargetMethod() => AccessTools.DeclaredMethod(AccessTools.TypeByName("ReGrowthCore.WorldDrawLayer_Beautification"), "Regenerate");

    private static bool Prepare() => TargetMethod() != null;

    private static void Postfix(ref IEnumerable __result) => __result = Wrap(__result);

    private static IEnumerable Wrap(IEnumerable inner)
    {
        IEnumerator e = inner.GetEnumerator();
        try
        {
            while (true)
            {
                Active = true;
                bool more;
                try { more = e.MoveNext(); }
                finally { Active = false; }
                if (!more) break;
                yield return e.Current;
            }
        }
        finally
        {
            Active = false;
            Cache.Clear();
        }
    }
}

[HarmonyPatch(typeof(ContentFinder<Texture2D>), nameof(ContentFinder<Texture2D>.Get))]
internal static class Patch_ContentFinder_Get_ReGrowthCache
{
    private static bool Prepare() => AccessTools.TypeByName("ReGrowthCore.WorldDrawLayer_Beautification") != null;

    private static bool Prefix(string itemPath, ref Texture2D? __result, out bool __state)
    {
        __state = false;
        if (!Patch_ReGrowthBeautification_Regenerate.Active || itemPath == null) return true;
        if (Patch_ReGrowthBeautification_Regenerate.Cache.TryGetValue(itemPath, out __result)) return false;
        __state = true;
        return true;
    }

    private static void Postfix(string itemPath, Texture2D? __result, bool __state)
    {
        if (__state) Patch_ReGrowthBeautification_Regenerate.Cache[itemPath] = __result;
    }
}
