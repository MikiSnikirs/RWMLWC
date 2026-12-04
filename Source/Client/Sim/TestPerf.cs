using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Тест (метки): perflog=1 — раз в 5 с пишет в журнал прогона кадры/с, тики/с и среднее время тика, отдельно видно
/// паузу. Когда в сессии двое: pingtest=1 — игрок 1 раз в 20 с отмечает центр карты; esctest=1 — игрок 2 открывает
/// меню по Esc на 20 с; pausetest=1 — игрок 1 через 60 с ставит паузу на 30 с.
/// </summary>
internal static class TestPerf
{
    private static float _windowStart = -1f, _sessionStart = -1f;
    private static int _frames, _ticksAtStart;
    private static bool _paused, _resumed, _escOpened, _escClosed;
    private static float _togetherSince = -1f, _lastPing = -100f;

    /// <summary>Тест держит паузу: автоматика прогона не снимает её (TestAutomation снимает паузу сама).</summary>
    internal static bool HoldPause;

    // ---- Dubs Performance Analyzer (метка dpa=1): замеры по очереди, верхние строки — в журнал прогона ----
    // Через reflection: DPA — чужой мод, ссылки на него нет. Окно анализатора открывается (так он ставит свои
    // патчи и начинает замер), затем выбираются записи по классу; каждая меряется DpaSeconds секунд.
    // Без H_HarmonyPatches: этот замер переписывает на лету все патчи Harmony (MethodTransplanting) и на 1.7 (Waylith)
    // портил память — ошибки в чужих простейших методах и вылет игры ровно через ~21 с после начала замера
    // (игра пользователя 04.12 14:52 и 18:24).
    private static readonly string[] DpaEntries = { "H_DoSingleTick", "H_TickListTick", "H_Root" };
    private const float DpaStart = 20f, DpaSeconds = 25f;
    private static int _dpaIndex = -1;
    private static float _dpaSwitched;
    private static Window? _dpaWindow;
    private static bool _dpaDone;

    private static readonly List<float> _frameMs = new List<float>();

    private static void PerfLog(float now)
    {
        if (!RWMLWC.Client.World.CaravanSelfTest.ArmKey("perflog=1")) return;
        if (_windowStart < 0f) { _windowStart = now; _ticksAtStart = Find.TickManager.TicksGame; _frames = 0; _frameMs.Clear(); }
        _frames++;
        _frameMs.Add(Time.unscaledDeltaTime * 1000f);
        float span = now - _windowStart;
        if (span < 5f) return;
        int ticks = Find.TickManager.TicksGame - _ticksAtStart;
        // Ровность кадров: процентили времени кадра и число «рывков» (кадр дольше 50 и 100 мс).
        _frameMs.Sort();
        float P(float q) => _frameMs.Count == 0 ? 0f : _frameMs[Math.Min(_frameMs.Count - 1, (int)(q * _frameMs.Count))];
        int over50 = _frameMs.Count(x => x > 50f), over100 = _frameMs.Count(x => x > 100f);
        TestAutomation.Note($"perf: fps={_frames / span:0.0} tps={ticks / span:0.0} tickms={RWMLWC.Client.SessionView.Perf.TickMs:0.00} frame p50={P(0.5f):0.0} p95={P(0.95f):0.0} p99={P(0.99f):0.0} max={P(1f):0} ms, >50ms {over50}, >100ms {over100}; paused={Find.TickManager.Paused} speed={Find.TickManager.CurTimeSpeed} session={LockstepClient.InSession}");
        _windowStart = now; _ticksAtStart = Find.TickManager.TicksGame; _frames = 0; _frameMs.Clear();
    }

    private static void DpaStep(float inSession)
    {
        if (_dpaDone || inSession < DpaStart) return;
        try
        {
            Type? winType = GenTypes.GetTypeInAnyAssembly("Analyzer.Window_Analyzer");
            Type? gui = GenTypes.GetTypeInAnyAssembly("Analyzer.Profiling.GUIController");
            Type? entryType = GenTypes.GetTypeInAnyAssembly("Analyzer.Profiling.Entry");
            Type? analyzer = GenTypes.GetTypeInAnyAssembly("Analyzer.Profiling.Analyzer");
            if (winType == null || gui == null || entryType == null || analyzer == null)
            {
                TestAutomation.Note("dpa: Dubs Performance Analyzer not loaded");
                _dpaDone = true;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (_dpaWindow == null)
            {
                _dpaWindow = (Window)Activator.CreateInstance(winType);
                Find.WindowStack.Add(_dpaWindow);
                _dpaSwitched = now - DpaSeconds; // сразу первая запись
            }
            if (now - _dpaSwitched < DpaSeconds) return;
            if (_dpaIndex >= 0) DpaDump(analyzer, DpaEntries[_dpaIndex]);
            _dpaIndex++;
            if (_dpaIndex >= DpaEntries.Length)
            {
                _dpaDone = true;
                _dpaWindow.Close(false);
                TestAutomation.Note("dpa: done");
                return;
            }
            // Записи окна — ключи Tab.entries у вкладок (заполняются при открытии окна, LoadEntries).
            var all = new List<object>();
            foreach (object tab in (IEnumerable)AccessTools.Property(gui, "Tabs").GetValue(null))
                all.AddRange(((IDictionary)AccessTools.Field(tab.GetType(), "entries").GetValue(tab)).Keys.Cast<object>());
            object? entry = all.FirstOrDefault(e => ((Type?)AccessTools.Field(entryType, "type").GetValue(e))?.Name == DpaEntries[_dpaIndex]);
            if (_dpaIndex == 0) TestAutomation.Note("dpa: entries " + string.Join(", ", all.Select(e => ((Type?)AccessTools.Field(entryType, "type").GetValue(e))?.Name)));
            if (entry == null)
            {
                TestAutomation.Note("dpa: entry " + DpaEntries[_dpaIndex] + " not found");
                _dpaSwitched = now - DpaSeconds;
                return;
            }
            string name = (string)AccessTools.Field(entryType, "name").GetValue(entry);
            AccessTools.Method(gui, "SwapToEntry").Invoke(null, new object[] { name });
            _dpaSwitched = now;
            TestAutomation.Note($"dpa: measuring {DpaEntries[_dpaIndex]} ({name}) for {DpaSeconds:0} s, paused={Find.TickManager.Paused}");
        }
        catch (Exception ex)
        {
            TestAutomation.Note("dpa: FAILED " + ex);
            _dpaDone = true;
        }
    }

    private static void DpaDump(Type analyzer, string what)
    {
        object sync = AccessTools.Property(analyzer, "LogicLock").GetValue(null);
        List<object> logs;
        lock (sync)
        {
            logs = ((IList)AccessTools.Property(analyzer, "Logs").GetValue(null)).Cast<object>().ToList();
        }
        TestAutomation.Note($"dpa: {what}: {logs.Count} rows (top 30 by share of the frame/tick)");
        foreach (object log in logs.Take(30))
        {
            Type t = log.GetType();
            string label = (string)AccessTools.Field(t, "label").GetValue(log);
            double avg = (double)AccessTools.Field(t, "average").GetValue(log);
            float pct = (float)AccessTools.Field(t, "percent").GetValue(log);
            float max = (float)AccessTools.Field(t, "max").GetValue(log);
            float calls = (float)AccessTools.Field(t, "calls").GetValue(log);
            TestAutomation.Note($"dpa:   {pct,7:0.00}% avg={avg:0.000}ms max={max:0.00}ms calls={calls:0} {label}");
        }
    }

    private static bool _langNoted;

    internal static void Frame()
    {
        if (!_langNoted && RWMLWC.Client.World.CaravanSelfTest.ArmKey("langtest=1"))
        {
            _langNoted = true;
            TestAutomation.Note($"lang: {LanguageDatabase.activeLanguage?.folderName}, worker={Find.ActiveLanguageWorker.GetType().Name}, " +
                $"PeriodDays(5)='{"PeriodDays".Translate(5)}', PeriodDays(1)='{"PeriodDays".Translate(1)}'");
        }
        // perflog=1 и вне сессии (одиночный прогон run-offline.ps1): точка сравнения для скорости в сессии.
        if (!LockstepClient.InSession && Find.TickManager != null && Current.ProgramState == ProgramState.Playing && TestAutomation.AutomationActive)
        {
            PerfLog(Time.realtimeSinceStartup);
        }
        if (!LockstepClient.InSession || Find.TickManager == null)
        {
            _sessionStart = -1f;
            return;
        }
        float now = Time.realtimeSinceStartup;
        if (_sessionStart < 0f) _sessionStart = now;
        float inSession = now - _sessionStart;

        PerfLog(now);
        // Только в автопрогоне теста: забытая метка dpa=1 в обычной игре (01.12) открывала анализатор в каждой сессии.
        if (TestAutomation.AutomationActive && RWMLWC.Client.World.CaravanSelfTest.ArmKey("dpa=1")) DpaStep(inSession);
        // Остальное — когда в сессии есть ещё кто-то: время отсчитывается от его появления.
        int online = RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count() ?? 1;
        if (online < 2) { _togetherSince = -1f; return; }
        if (_togetherSince < 0f) _togetherSince = now;
        float together = now - _togetherSince;
        if (LockstepClient.PlayerId == 1 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("pingtest=1") && together - _lastPing >= 20f)
        {
            _lastPing = together;
            for (int i = 0; i < 3; i++) RWMLWC.Client.Maps.MapPings.TestPing(i * 6f);
        }
        // esctest=1: игрок 2 через 20 с открывает меню по Esc на 20 с — у игрока 1 игра не должна вставать.
        if (LockstepClient.PlayerId == 2 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("esctest=1"))
        {
            if (!_escOpened && together > 20f) { _escOpened = true; TestAutomation.Note("esctest: open Esc menu"); Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Menu); }
            if (_escOpened && !_escClosed && together > 40f) { _escClosed = true; TestAutomation.Note($"esctest: close Esc menu (paused here={Find.TickManager.Paused})"); Find.MainTabsRoot.EscapeCurrentTab(false); }
        }
        // pausetest=1: игрок 1 через 60 с ставит паузу на 30 с — замер кадров у игрока 2 на паузе хоста.
        if (LockstepClient.PlayerId == 1 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("pausetest=1"))
        {
            if (!_paused && together > 60f) { _paused = true; HoldPause = true; TestAutomation.Note("pausetest: pause"); LockstepClient.RequestSpeed(0); }
            if (_paused && !_resumed && together > 90f) { _resumed = true; HoldPause = false; TestAutomation.Note("pausetest: resume"); LockstepClient.RequestSpeed(3); }
        }
    }
}

internal static partial class TestPerfDpa { }

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate))]
internal static class Patch_MapInterface_TestPerf
{
    private static void Postfix() => TestPerf.Frame();
}
