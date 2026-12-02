using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Только для проверок (метка speedprobe=1): тик зависит от скорости игры и паузы, как у модов, которые читают
/// CurTimeSpeed в тике (ReGrowth 2). Игрок 1 каждые 2 с меняет скорость по кругу 1 → 2 → 3 → пауза.
/// Если скорость в тике у игроков разная, Rand карты 0 расходится и сервер сообщает о расхождении.
/// </summary>
internal static class SpeedProbe
{
    private static int armed = -1;
    private static float nextChange;
    private static int step;

    private static bool Armed
    {
        get
        {
            if (armed < 0) armed = RWMLWC.Client.World.CaravanSelfTest.ArmKey("speedprobe=1") ? 1 : 0;
            return armed == 1;
        }
    }

    public static void Frame()
    {
        if (!Armed || LockstepClient.PlayerId != 1 || !LockstepClient.InSession) return;
        float now = Time.realtimeSinceStartup;
        if (nextChange == 0f) nextChange = now + 10f;
        if (now < nextChange) return;
        nextChange = now + 2f;
        int[] speeds = { 1, 2, 3, 0 };
        int speed = speeds[step++ % speeds.Length];
        TestAutomation.Note("speedprobe: request speed " + speed + " at tick " + Find.TickManager.TicksGame);
        LockstepClient.RequestSpeed(speed, true);
    }

    [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
    private static class Patch_DoSingleTick
    {
        private static void Postfix()
        {
            if (!Armed || !LockstepClient.InSession || Find.Maps.Count == 0) return;
            int n = (int)Find.TickManager.CurTimeSpeed + (Find.TickManager.Paused ? 10 : 0);
            MapRandContext.Enter(Find.Maps[0]);
            try
            {
                for (int i = 0; i < n; i++) Rand.Value.ToString();
            }
            finally
            {
                MapRandContext.ExitToGlobal();
            }
        }
    }
}
