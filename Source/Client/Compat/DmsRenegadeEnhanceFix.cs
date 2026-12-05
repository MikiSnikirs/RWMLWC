using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// DMS Renegade Clan (DMSRC.Patch_Enhance, постфикс PawnGroupMakerUtility.GeneratePawns): после каждой пешки группы
/// зерно считается как checked(p.GetHashCode() + p.LabelNoCount.GetHashCode()) — сумма двух хешей часто выходит за int,
/// и генерация группы падает OverflowException (караваны торговцев, гости, рейды; ошибка есть в Player.log игроков,
/// тестовый караван торговцев 05.12 не создавался). Кроме того, хеш строки подписи — не гарантированно одинаков у
/// игроков. Правка: сложение без проверки, хеш подписи — GenText.StableStringHash. Без мода патч не ставится.
/// </summary>
[HarmonyPatch]
internal static class Patch_DmsRenegadeEnhance_Overflow
{
    private static MethodBase? TargetMethod()
    {
        Type? outer = AccessTools.TypeByName("DMSRC.Patch_Enhance");
        if (outer == null) return null;
        foreach (Type nested in outer.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (nested.Name.Contains("Postfix"))
            {
                MethodInfo? moveNext = AccessTools.Method(nested, "MoveNext");
                if (moveNext != null) return moveNext;
            }
        }
        return null;
    }

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo labelNoCount = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.LabelNoCount));
        MethodInfo stable = AccessTools.Method(typeof(GenText), nameof(GenText.StableStringHash));
        List<CodeInstruction> list = instructions.ToList();
        int adds = 0, hashes = 0;
        for (int i = 0; i < list.Count; i++)
        {
            CodeInstruction ci = list[i];
            if (ci.opcode == OpCodes.Add_Ovf)
            {
                ci.opcode = OpCodes.Add;
                adds++;
            }
            else if (i > 0 && list[i - 1].Calls(labelNoCount) && (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
                && ci.operand is MethodInfo m && m.Name == nameof(GetHashCode))
            {
                ci.opcode = OpCodes.Call;
                ci.operand = stable;
                hashes++;
            }
        }
        if (adds == 0 || hashes == 0)
        {
            Log.Warning($"[RWMLWC] DMS Renegade Clan: Patch_Enhance изменился (сложений {adds}, хешей подписи {hashes}) — правка переполнения не полная.");
        }
        return list;
    }
}
