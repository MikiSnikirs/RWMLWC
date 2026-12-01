using System;
using System.Collections.Concurrent;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Input.MpApi;

/// <summary>
/// Кэш <c>AccessTools.TypeByName</c>. Поиск типа по имени перебирает все сборки (со сборкой из 350 модов — сотни
/// сборок), а модули Multiplayer Compatibility зовут его в тике: Cinders of the Embergarden — для каждого игрового
/// компонента в каждом тике (постфикс GameComponent.GameComponentTick сравнивает тип с TypeByName(...)). Замер DPA
/// (t113d): 33 мс из 40 мс тика уходили на эти поиски. Найденные типы запоминаются сразу; ненайденные — только
/// когда игра уже идёт (набор сборок после загрузки модов не меняется).
/// </summary>
[HarmonyPatch(typeof(AccessTools), nameof(AccessTools.TypeByName), new[] { typeof(string) })]
internal static class Patch_AccessTools_TypeByName_Cache
{
    private static readonly ConcurrentDictionary<string, Type?> cache = new ConcurrentDictionary<string, Type?>(StringComparer.Ordinal);

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(string name, ref Type? __result, out bool __state)
    {
        __state = false;
        if (name != null && cache.TryGetValue(name, out Type? known))
        {
            __result = known;
            return false;
        }
        __state = name != null;
        return true;
    }

    private static void Postfix(string name, Type? __result, bool __state)
    {
        if (!__state) return;
        if (__result != null || (UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing))
            cache[name] = __result;
    }
}
