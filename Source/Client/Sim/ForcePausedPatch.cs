using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// В сессии меню по Esc, «Параметры», настройки модов и окна мода не ставят игру на паузу — ни у открывшего,
/// ни у остальных (раньше пауза была у всех; после первой правки — только у открывшего).
/// </summary>
[HarmonyPatch(typeof(TickManager), nameof(TickManager.ForcePaused), MethodType.Getter)]
internal static class Patch_TickManager_ForcePaused
{
    private static void Postfix(ref bool __result)
    {
        if (__result && LockstepClient.InSession) __result = LockstepClient.ForcePausedInSession();
    }
}
