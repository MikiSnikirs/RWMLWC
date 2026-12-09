using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Custom Weapons Expanded (CWE.HarmonyPatches.EnemyModdingSettings.EvaluateTargetModCount): сколько модулей навесить
/// на оружие пешки чужой фракции (гости, торговцы, путники, рейды) решает UnityEngine.Random.Range — генератор Unity,
/// у каждого игрока свой. У одного на оружие ставился модуль (вызов Rand в WeightedPick), у другого нет — дальше
/// генерация группы расходилась (десинки 09.12 на приходе групп; тест visitors: десинк на каждом приходе, первая
/// разница трассировки — EnemyWeaponModder.WeightedPick). Правка: вызов заменён на Verse.Rand.Range(int, int) —
/// те же границы (верхняя не включается), общий для всех Rand. Без мода патч не ставится.
/// </summary>
[HarmonyPatch]
internal static class Patch_CweEnemyModCount_Rand
{
    private static MethodBase? TargetMethod()
    {
        Type? t = AccessTools.TypeByName("CWE.HarmonyPatches.EnemyModdingSettings");
        return t == null ? null : AccessTools.Method(t, "EvaluateTargetModCount");
    }

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo verseRange = AccessTools.Method(typeof(Rand), nameof(Rand.Range), new[] { typeof(int), typeof(int) });
        List<CodeInstruction> list = instructions.ToList();
        int replaced = 0;
        foreach (CodeInstruction ci in list)
        {
            if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo m
                && m.DeclaringType?.FullName == "UnityEngine.Random" && m.Name == "Range"
                && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(int), typeof(int) }))
            {
                ci.opcode = OpCodes.Call;
                ci.operand = verseRange;
                replaced++;
            }
        }
        if (replaced == 0)
        {
            Log.Warning("[RWMLWC] Custom Weapons Expanded: EvaluateTargetModCount изменился (нет UnityEngine.Random.Range) — правка десинка не поставлена.");
        }
        return list;
    }
}
