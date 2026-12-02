using System;
using UnityEngine;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Только для проверок (метка pacestats=1): ровность хода игры по кадрам. Каждый кадр с идущей игрой сравнивает
/// число тиков с идеальным (скорость × время кадра); раз в 10 с пишет в журнал прогона среднее отклонение,
/// долю кадров без тиков и наибольшее число тиков за кадр.
/// </summary>
internal static class FramePacingStats
{
    private static int armed = -1;
    private static int frames, zero, maxTicks;
    private static double absErr, ticks, ideal;
    private static float windowStart = -1f;

    private static bool Armed
    {
        get
        {
            if (armed < 0) armed = RWMLWC.Client.World.CaravanSelfTest.ArmKey("pacestats=1") ? 1 : 0;
            return armed == 1;
        }
    }

    public static void Frame(int done, int speed, int backlog)
    {
        if (!Armed || speed <= 0) return;
        float now = Time.realtimeSinceStartup;
        if (windowStart < 0f) windowStart = now;
        double want = Time.unscaledDeltaTime * 60.0 * Multiplier(speed);
        frames++;
        ticks += done;
        ideal += want;
        absErr += Math.Abs(done - want);
        if (done == 0) zero++;
        if (done > maxTicks) maxTicks = done;
        if (now - windowStart >= 10f)
        {
            TestAutomation.Note($"pace: frames={frames} ticks/frame={ticks / frames:0.00} ideal={ideal / frames:0.00} "
                + $"meanAbsErr={absErr / frames:0.00} zeroFrames={100.0 * zero / frames:0.0}% maxTicks={maxTicks} backlog={backlog} speed={speed}");
            frames = zero = maxTicks = 0;
            absErr = ticks = ideal = 0;
            windowStart = now;
        }
    }

    public static int Multiplier(int speed) => speed switch { 1 => 1, 2 => 3, 3 => 6, 4 => 15, _ => 0 };
}
