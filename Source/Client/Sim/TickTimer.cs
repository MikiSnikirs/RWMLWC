using System.Diagnostics;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Время самого тика (T-056, критерий этапа 1: «время кадра не зависит от размера чужого поселения»).
/// Темп прогона задаёт сервер и скорость игры, поэтому длительность прогона ничего не говорит о нагрузке —
/// меряется только <c>TickManager.DoSingleTick</c>. Только диагностика; итог — в журнале прогона.
/// </summary>
internal static class TickTimer
{
    private static readonly Stopwatch watch = new Stopwatch();
    private static long totalTicks;
    private static long count;

    public static void Reset()
    {
        totalTicks = 0;
        count = 0;
    }

    private static int gcAtBegin;

    internal static void Begin()
    {
        gcAtBegin = System.GC.CollectionCount(0);
        watch.Restart();
    }

    private static int slowNotes;

    internal static void End()
    {
        totalTicks += watch.ElapsedTicks;
        count++;
        // Медленный тик (рывок у всех игроков): номер и длительность — для поиска тяжёлых событий (только автопрогон).
        // Сборки мусора за тик и размер кучи: при куче в несколько ГБ полная сборка Mono идёт десятки секунд, и она
        // приходится у игроков на один тик (выделения симуляции одинаковы) — её легко принять за тяжёлое событие.
        double ms = watch.ElapsedTicks * 1000.0 / Stopwatch.Frequency;
        TickProfiler.AfterTick(ms);
        if (Patch_RegionAndRoomUpdater_RoomOrder.VerifyKeys && Find.TickManager.TicksGame % 2500 == 0)
            Sim.TestAutomation.Note($"roomkey check: {Patch_RegionAndRoomUpdater_RoomOrder.VerifyChecked} rooms, mismatches {Patch_RegionAndRoomUpdater_RoomOrder.VerifyMismatches}");
        if (ms > 150.0 && slowNotes < 60 && Sim.TestAutomation.AutomationActive)
        {
            slowNotes++;
            int gcs = System.GC.CollectionCount(0) - gcAtBegin;
            long heapMb = UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / (1024 * 1024);
            long usedMb = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / (1024 * 1024);
            Sim.TestAutomation.Note($"slow tick {Find.TickManager.TicksGame}: {ms:0} ms (tick % 60000 = {Find.TickManager.TicksGame % 60000}, % 2500 = {Find.TickManager.TicksGame % 2500}), gc {gcs}, mono heap {usedMb}/{heapMb} MB");
        }
    }

    public static string Summary() =>
        count == 0 ? "no ticks" : $"{count} ticks, avg {totalTicks * 1000.0 / Stopwatch.Frequency / count:F3} ms, total {totalTicks / (double)Stopwatch.Frequency:F1} s";
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
internal static class Patch_TickManager_DoSingleTick_Timer
{
    [HarmonyPriority(Priority.Last)]
    private static void Prefix(bool __runOriginal)
    {
        if (__runOriginal)
        {
            TickTimer.Begin();
        }
    }

    private static void Postfix(bool __runOriginal)
    {
        if (__runOriginal)
        {
            TickTimer.End();
        }
    }
}
