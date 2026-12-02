using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Combat Extended на RimWorld 1.7 (Waylith): патч CE на PawnRenderUtility.DrawEquipmentAiming вставляет вызовы по
/// номерам локальных переменных и позициям инструкций метода из 1.6. В 1.7 метод скомпилирован иначе — в
/// Graphics.DrawMesh попадает float вместо int, JIT отвергает метод (InvalidProgramException), исключение прерывает
/// HarmonyBase.InitPatches, и вся загрузка CE после него не выполняется (остальные патчи, модули CE, подстановка
/// патронов). Здесь его Transpiler подменяется таким же по смыслу, но ищущим места по вызываемым методам.
/// CE создаётся раньше RWMLWC: если он уже упал — его патчи снимаются и загрузка (PostLoad) запускается заново.
/// Без CE (или если CE загрузился сам без ошибок) не делает ничего; на CE ссылок при сборке нет — только по имени.
/// </summary>
internal static class CombatExtendedWaylithFix
{
    private static Type? patchType;
    private static MethodInfo? recoilCe, drawMeshCe;

    public static void Apply(Harmony harmony)
    {
        patchType = AccessTools.TypeByName("CombatExtended.HarmonyCE.Harmony_PawnRenderer_DrawEquipmentAiming");
        Type? controllerType = AccessTools.TypeByName("CombatExtended.Controller");
        if (patchType == null || controllerType == null) return;
        MethodInfo? transpiler = AccessTools.Method(patchType, "Transpiler");
        recoilCe = AccessTools.Method(patchType, "RecoilCE");
        drawMeshCe = AccessTools.Method(patchType, "DrawMesh");
        if (transpiler == null || recoilCe == null || drawMeshCe == null)
        {
            Log.Warning("[RWMLWC] Combat Extended: патч DrawEquipmentAiming изменился — исправление для 1.7 не ставится");
            return;
        }
        // CE уже создан удачно (есть в списке модов) — его патч работает (например, исправленная версия CE): ничего не трогаем.
        var running = AccessTools.Field(typeof(LoadedModManager), "runningModClasses")?.GetValue(null) as Dictionary<Type, Mod>;
        if (running == null) return;
        object? instance = AccessTools.Field(controllerType, "instance")?.GetValue(null);
        if (running.ContainsKey(controllerType)) return;
        // CE ещё не создан (RWMLWC выше CE в списке модов) или упал — свой Transpiler вместо патча CE.
        harmony.Patch(transpiler, prefix: new HarmonyMethod(typeof(CombatExtendedWaylithFix), nameof(TranspilerPrefix)));
        if (instance == null) return; // CE создастся позже — уже с исправленным патчем
        try
        {
            harmony.UnpatchAll("CombatExtended.HarmonyCE"); // снять частично наложенные патчи CE (своим экземпляром: id CE не занимаем)
            AccessTools.Method(controllerType, "PostLoad").Invoke(instance, null);
            running[controllerType] = (Mod)instance;
            Log.Message("[RWMLWC] Combat Extended: загрузка CE прервалась на патче DrawEquipmentAiming (1.7) — патч исправлен, загрузка CE выполнена заново");
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] Combat Extended: повторная загрузка CE не удалась: " + (ex.InnerException ?? ex));
        }
    }

    private static bool TranspilerPrefix(IEnumerable<CodeInstruction> instructions, ref IEnumerable<CodeInstruction> __result)
    {
        __result = Fixed(instructions.ToList());
        return false;
    }

    private static List<CodeInstruction> Fixed(List<CodeInstruction> list)
    {
        MethodInfo drawMesh = AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMesh), new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int) });
        int call = list.FindLastIndex(i => i.Calls(drawMesh));
        // Локальные: угол (первая запись в float после «aimAngle - 90») и CompEquippable (запись после TryGetComp<CompEquippable>).
        CodeInstruction? numStore = list.FirstOrDefault(i => i.IsStloc());
        int compCall = list.FindIndex(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m && m.Name == "TryGetComp" && m.ReturnType.Name == "CompEquippable");
        CodeInstruction? compStore = compCall >= 0 && compCall + 1 < list.Count && list[compCall + 1].IsStloc() ? list[compCall + 1] : null;
        if (call < 0 || numStore == null || compStore == null)
        {
            Log.Warning("[RWMLWC] Combat Extended: в DrawEquipmentAiming не найдены места вставки — отдача и отрисовка оружия CE не подключены");
            return list;
        }
        // Перед вызовом DrawMesh его аргументы уже на стеке; RecoilCE ничего не возвращает — стек после него тот же.
        list.InsertRange(call, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
            LoadOf(numStore), LoadOf(compStore),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CombatExtendedWaylithFix), nameof(SafeRecoil))),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
        });
        list[call + 9].opcode = OpCodes.Call;
        list[call + 9].operand = drawMeshCe;
        return list;
    }

    // Как RecoilCE, но без CompEquippable не зовётся (CE вставлял вызов внутрь проверки compEquippable != null).
    private static void SafeRecoil(Thing eq, Vector3 position, float aimAngle, float num, CompEquippable? comp)
    {
        if (comp != null) recoilCe!.Invoke(null, new object[] { eq, position, aimAngle, num, comp });
    }

    private static CodeInstruction LoadOf(CodeInstruction store)
    {
        if (store.opcode == OpCodes.Stloc_0) return new CodeInstruction(OpCodes.Ldloc_0);
        if (store.opcode == OpCodes.Stloc_1) return new CodeInstruction(OpCodes.Ldloc_1);
        if (store.opcode == OpCodes.Stloc_2) return new CodeInstruction(OpCodes.Ldloc_2);
        if (store.opcode == OpCodes.Stloc_3) return new CodeInstruction(OpCodes.Ldloc_3);
        return new CodeInstruction(store.opcode == OpCodes.Stloc_S ? OpCodes.Ldloc_S : OpCodes.Ldloc, store.operand);
    }
}
