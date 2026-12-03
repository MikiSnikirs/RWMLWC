using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Combat Extended: чёрный дым от огня под крышей (BlackSmokeTracker) считается каждый тик в Parallel.ForEach, и
/// каждая порция дыма там же выбирает случайный порядок соседних клеток (GenCollection.InRandomOrder → Rand).
/// Потоки на разных компьютерах идут в разном порядке — случайные числа достаются разным порциям, дым растекается
/// по-разному. Ночной прогон 04.12 (сценарий players на снимке колонии пользователя): пожар на складе — десинк после
/// каждой общей перезагрузки, первым расходится Rand в MapPostTick, дым есть только у одного игрока.
/// В сессии порции дыма считаются по очереди в основном потоке, в порядке списка (порядок появления). Без CE — ничего.
/// </summary>
[StaticConstructorOnStartup]
internal static class CombatExtendedSmoke
{
    private static readonly FieldInfo? smokeList;
    private static readonly MethodInfo? parallelTick;
    private static readonly MethodInfo? spread;

    static CombatExtendedSmoke()
    {
        Type? tracker = AccessTools.TypeByName("CombatExtended.BlackSmokeTracker");
        Type? smoke = AccessTools.TypeByName("CombatExtended.Smoke");
        if (tracker == null || smoke == null) return;
        smokeList = AccessTools.Field(tracker, "_smoke");
        parallelTick = AccessTools.Method(smoke, "ParallelTick");
        spread = AccessTools.Method(smoke, "DoSpreadToAdjacentCells");
        MethodInfo? tick = AccessTools.DeclaredMethod(tracker, "MapComponentTick");
        if (smokeList == null || parallelTick == null || spread == null || tick == null)
        {
            Log.Warning("[RWMLWC] Combat Extended: не найден расчёт дыма (BlackSmokeTracker)");
            return;
        }
        new Harmony("MikiSnikirs.RWMLWC.CESmoke").Patch(tick, prefix: new HarmonyMethod(typeof(CombatExtendedSmoke), nameof(Prefix)));
    }

    private static bool Prefix(object __instance)
    {
        if (!LockstepClient.InSession) return true;
        if (smokeList!.GetValue(__instance) is not IList list) return true;
        object[] none = Array.Empty<object>();
        for (int i = 0; i < list.Count; i++) parallelTick!.Invoke(list[i], none);
        for (int i = 0; i < list.Count; i++) spread!.Invoke(list[i], none);
        return false;
    }
}
