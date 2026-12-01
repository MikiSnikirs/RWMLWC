using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Тест (метки): perflog=1 — раз в 5 с пишет в журнал прогона кадры/с, тики/с и среднее время тика, отдельно видно
/// паузу; pausetest=1 — игрок 1 через 60 с в сессии ставит паузу на 30 с; pingtest=1 — игрок 1 через 45 с
/// отмечает центр карты.
/// </summary>
internal static class TestPerf
{
    private static float _windowStart = -1f, _sessionStart = -1f;
    private static int _frames, _ticksAtStart;
    private static bool _pinged, _paused, _resumed;

    internal static void Frame()
    {
        if (!LockstepClient.InSession || Find.TickManager == null)
        {
            _sessionStart = -1f;
            return;
        }
        float now = Time.realtimeSinceStartup;
        if (_sessionStart < 0f) _sessionStart = now;
        float inSession = now - _sessionStart;

        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("perflog=1"))
        {
            if (_windowStart < 0f) { _windowStart = now; _ticksAtStart = Find.TickManager.TicksGame; _frames = 0; }
            _frames++;
            float span = now - _windowStart;
            if (span >= 5f)
            {
                int ticks = Find.TickManager.TicksGame - _ticksAtStart;
                TestAutomation.Note($"perf: fps={_frames / span:0.0} tps={ticks / span:0.0} tickms={RWMLWC.Client.SessionView.Perf.TickMs:0.00} paused={Find.TickManager.Paused} speed={Find.TickManager.CurTimeSpeed}");
                _windowStart = now; _ticksAtStart = Find.TickManager.TicksGame; _frames = 0;
            }
        }
        if (LockstepClient.PlayerId != 1) return;
        if (!_pinged && inSession > 45f && RWMLWC.Client.World.CaravanSelfTest.ArmKey("pingtest=1"))
        {
            _pinged = true;
            RWMLWC.Client.Maps.MapPings.TestPing();
        }
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("pausetest=1"))
        {
            if (!_paused && inSession > 60f) { _paused = true; TestAutomation.Note("pausetest: pause"); LockstepClient.RequestSpeed(0); }
            if (_paused && !_resumed && inSession > 90f) { _resumed = true; TestAutomation.Note("pausetest: resume"); LockstepClient.RequestSpeed(1); }
        }
    }
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate))]
internal static class Patch_MapInterface_TestPerf
{
    private static void Postfix() => TestPerf.Frame();
}
