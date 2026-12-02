using System;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

// Поворот пешек по тикам (T-007).
//
// В игре поворот пешки пересчитывает Pawn_RotationTracker.UpdateRotation, вызываемый из
// ProcessPostTickVisuals — раз в кадр, из Map.MapUpdate. Поэтому поворот меняется на тик раньше
// или позже в зависимости от частоты кадров (найдено в TST-010: животные, сдвиг 1–4 тика).
//
// При включённой раздельной симуляции:
//  - покадровый пересчёт отключается;
//  - тот же UpdateRotation вызывается в конце тика каждой пешки.
// Сам расчёт не меняется, меняется только момент вызова.
//
// Позиции для поворота (UpdateRotation, FaceTarget, Face): все чтения Thing.DrawPos в этих методах заменены на
// RotationStablePos (ниже): в тике у пешки — PawnTweener.TweenedPosRoot (как TickStableDrawPos), у прикреплённой к
// пешке вещи (огонь на пешке) — позиция пешки. Через DrawPos поворот всё же расходился (сценарий modpsycasts,
// коллекция 3848446320: пешка тушит себя, поворот к огню на себе — «на восток» у одного игрока, «на запад» у
// другого): у огня AttachableThing.DrawPos → parent.DrawPos в тике давал позицию с кадровыми добавками, хотя
// Pawn.DrawPos напрямую — без них (вероятно, тело Pawn_DrawTracker.DrawPos встроено JIT мимо патча).

[HarmonyPatch(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.ProcessPostTickVisuals))]
internal static class Patch_RotationTracker_ProcessPostTickVisuals
{
    private static bool Prefix()
    {
        return !PerMapSim.Enabled;
    }
}

[HarmonyPatch(typeof(Pawn), "Tick")]
internal static class Patch_Pawn_Tick
{
    private static void Postfix(Pawn __instance)
    {
        if (PerMapSim.Enabled && __instance.Spawned && !__instance.Suspended)
        {
            __instance.rotationTracker.UpdateRotation();
        }
    }
}

internal static class RotationStablePos
{
    private static readonly Func<PawnTweener, UnityEngine.Vector3>? root = MakeRoot();

    private static Func<PawnTweener, UnityEngine.Vector3>? MakeRoot()
    {
        System.Reflection.MethodInfo? m = AccessTools.Method(typeof(PawnTweener), "TweenedPosRoot");
        return m == null ? null : (Func<PawnTweener, UnityEngine.Vector3>)Delegate.CreateDelegate(typeof(Func<PawnTweener, UnityEngine.Vector3>), null, m);
    }

    /// <summary>Позиция вещи для поворота: в тике у пешки и прикреплённой к пешке вещи — без кадровых добавок.</summary>
    public static UnityEngine.Vector3 Of(Thing t)
    {
        if (root != null && PerMapSim.Enabled && MapRandContext.InTick && VisualRandIsolation.Depth == 0)
        {
            Thing anchor = t is AttachableThing a && a.parent != null ? a.parent : t;
            if (anchor is Pawn p && p.Drawer?.tweener != null)
            {
                UnityEngine.Vector3 r = root(p.Drawer.tweener);
                return new UnityEngine.Vector3(r.x, p.def.Altitude, r.z);
            }
        }
        return t.DrawPos;
    }
}

[HarmonyPatch]
internal static class Patch_RotationTracker_StableDrawPos
{
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.UpdateRotation));
        yield return AccessTools.Method(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.FaceTarget));
        yield return AccessTools.Method(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.Face));
    }

    private static System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> code)
    {
        System.Reflection.MethodInfo drawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        System.Reflection.MethodInfo stable = AccessTools.Method(typeof(RotationStablePos), nameof(RotationStablePos.Of));
        foreach (CodeInstruction ci in code)
        {
            if ((ci.opcode == System.Reflection.Emit.OpCodes.Callvirt || ci.opcode == System.Reflection.Emit.OpCodes.Call) && ci.operand is System.Reflection.MethodInfo m
                && (m == drawPos || (m.Name == "get_DrawPos" && typeof(Thing).IsAssignableFrom(m.DeclaringType))))
            {
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, stable).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
            }
            else
            {
                yield return ci;
            }
        }
    }
}
