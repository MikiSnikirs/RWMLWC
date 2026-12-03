using System;
using RimWorld;
using RWMLWC.Client.Sim;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Переподключение при обрыве (T-070). Окна подключения запоминают, как подключались (<see cref="Remember"/>).
/// Если сессия оборвалась не по воле игрока, показывается окно «Связь потеряна» с кнопкой «Переподключиться»:
/// то же подключение ещё раз. Мир, ушедший вперёд, клиент догрузит снимком (тик игры не совпадёт с тиком сервера).
/// </summary>
public static class Reconnect
{
    private static Action? _again;

    // ---- автоматическое переподключение после обрыва (не по воле игрока и не по отказу сервера) ----
    private static readonly float[] AutoDelays = { 2f, 5f, 10f, 20f, 30f };
    private static int _autoAttempt = -1;     // номер следующей попытки; -1 — не идёт
    private static float _autoAt;
    private static bool _autoConnecting;

    /// <summary>Сервер сообщил, что отключает игрока (kick): переподключаться самим нельзя.</summary>
    public static bool Kicked;

    /// <summary>Идёт автоматическое переподключение: номер попытки (с 1) и сколько секунд до неё; null — не идёт.</summary>
    public static (int attempt, int total, float inSeconds, bool connecting)? AutoState =>
        _autoAttempt < 0 ? null : (_autoAttempt + 1, AutoDelays.Length, Math.Max(0f, _autoAt - Time.realtimeSinceStartup), _autoConnecting);

    public static void StopAuto() => _autoAttempt = -1;

    private static void StartAuto()
    {
        _autoAttempt = 0;
        _autoAt = Time.realtimeSinceStartup + AutoDelays[0];
        _autoConnecting = false;
    }

    // Раз в кадр: попытки по расписанию, пока не вошли, не получили отказ и не кончились попытки.
    private static void AutoFrame()
    {
        if (_autoAttempt < 0) return;
        LockstepClient.State st = LockstepClient.CurrentState;
        if (_autoConnecting)
        {
            if (st == LockstepClient.State.Off)
            {
                _autoConnecting = false;
                if (LockstepClient.LastReject.Length > 0 || Kicked)
                {
                    Log.Message("[RWMLWC] переподключение остановлено: " + (Kicked ? "отключён сервером" : LockstepClient.LastReject));
                    StopAuto();
                    return;
                }
                _autoAttempt++;
                if (_autoAttempt >= AutoDelays.Length)
                {
                    Log.Message("[RWMLWC] переподключение: попытки кончились");
                    TestAutomation.Note("reconnect: auto attempts exhausted");
                    StopAuto();
                    return;
                }
                _autoAt = Time.realtimeSinceStartup + AutoDelays[_autoAttempt];
            }
            else if (st == LockstepClient.State.InSession)
            {
                TestAutomation.Note("reconnect: back in session after auto attempt " + (_autoAttempt + 1));
                StopAuto();
            }
            return;
        }
        if (Time.realtimeSinceStartup < _autoAt || st != LockstepClient.State.Off || _again == null) return;
        _autoConnecting = true;
        Log.Message($"[RWMLWC] переподключаюсь сам, попытка {_autoAttempt + 1} из {AutoDelays.Length}: {_target}");
        TestAutomation.Note($"reconnect: auto attempt {_autoAttempt + 1} to {_target}");
        _again();
    }
    private static string _target = "";
    private static bool _wasInSession;
    private static bool _userLeft;

    /// <summary>Запомнить способ подключения (вызывают окна подключения перед <c>LockstepClient.Connect</c>).</summary>
    public static void Remember(string target, Action connect)
    {
        _target = target;
        _again = connect;
    }

    /// <summary>Игрок сам отключается или останавливает сессию — окно не показывать.</summary>
    public static void UserLeaving() => _userLeft = true;

    public static string Target => _target;

    private static float _selfTestAt = -1f;
    private static (string host, int port, string thumb, string name)? _selfTestArm;

    private static (string host, int port, string thumb, string name)? SelfTestArm()
    {
        try
        {
            string path = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
            if (!System.IO.File.Exists(path)) return null;
            var kv = new System.Collections.Generic.Dictionary<string, string>();
            foreach (string l in System.IO.File.ReadAllLines(path))
            {
                int eq = l.IndexOf('=');
                if (eq > 0) kv[l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
            }
            bool self = kv.TryGetValue("reconnecttest", out string? on) && on == "1";
            bool auto = kv.TryGetValue("autoreconnect", out string? au) && au == "1";
            if (!self && !auto) return null;
            string[] hp = kv["server"].Split(':');
            return (hp[0], int.Parse(hp[1]), kv["thumbprint"], kv.TryGetValue("name", out string? n) ? n : "player");
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Раз в кадр в загруженной игре.</summary>
    private static bool _worldProfChecked;

    public static void Frame()
    {
        HostedSession.Frame();
        if (!_worldProfChecked) { _worldProfChecked = true; if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("worldprof=1")) RWMLWC.Client.Sim.WorldFrameProfiler.Arm(); }
        RWMLWC.Client.Sim.WorldFrameProfiler.Frame();
        JoinMemory.RetryFrame();
        AutoFrame();
        if (_selfTestAt > 0 && Time.realtimeSinceStartup >= _selfTestAt && _selfTestArm is { } a)
        {
            _selfTestAt = -1f;
            Log.Message("[RWMLWC] самопроверка: переподключаюсь к " + a.host + ":" + a.port);
            TestAutomation.Note("reconnect: connecting again to " + a.host + ":" + a.port);
            DirectConnect.Start(a.host, a.port, a.thumb, a.name);
        }
        bool inSession = LockstepClient.InSession;
        if (inSession)
        {
            _wasInSession = true;
            _userLeft = false;
            Kicked = false;
            return;
        }
        if (!_wasInSession || LockstepClient.CurrentState != LockstepClient.State.Off) return;
        _wasInSession = false;
        if (TestAutomation.AutomationActive && !_userLeft && SelfTestArm() is { } a2 && RWMLWC.Client.World.CaravanSelfTest.ArmKey("autoreconnect=1"))
        {
            // Проверка автоматического переподключения в автопрогоне: тот же путь, что у игрока, но без окна.
            Remember(a2.host + ":" + a2.port, () => DirectConnect.Start(a2.host, a2.port, a2.thumb, a2.name));
            TestAutomation.Note("reconnect: connection lost (" + LockstepClient.LastCloseReason + "), auto reconnect");
            StartAuto();
            return;
        }
        if (TestAutomation.AutomationActive && !_userLeft && SelfTestArm() is { } arm)
        {
            // Автопрогон (ключ reconnecttest=1): переподключиться самому через 3 с по адресу из метки.
            Log.Message("[RWMLWC] связь потеряна, самопроверка: переподключение через 3 с");
            _selfTestAt = Time.realtimeSinceStartup + 3f;
            _selfTestArm = arm;
            return;
        }
        if (_userLeft || HostedSession.Running || _again == null || TestAutomation.AutomationActive)
        {
            _userLeft = false;
            return;
        }
        Log.Message("[RWMLWC] связь с сессией потеряна: " + _target);
        if (!Kicked && LockstepClient.LastReject.Length == 0) StartAuto();
        if (Find.WindowStack.WindowOfType<Dialog_Reconnect>() == null)
            Find.WindowStack.Add(new Dialog_Reconnect());
    }

    internal static bool TryAgain()
    {
        if (_again == null || LockstepClient.CurrentState != LockstepClient.State.Off) return false;
        Log.Message("[RWMLWC] переподключаюсь: " + _target);
        _again();
        return true;
    }
}

/// <summary>Окно «Связь с сессией потеряна».</summary>
public class Dialog_Reconnect : RWMLWC.Client.SessionView.ModWindow
{
    private bool _started;

    public override Vector2 InitialSize => new Vector2(480f, 220f);

    public Dialog_Reconnect()
    {
        doCloseX = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = true;
        forcePause = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);
        Text.Font = GameFont.Medium;
        list.Label("Связь с сессией потеряна");
        Text.Font = GameFont.Small;
        LockstepClient.State st = LockstepClient.CurrentState;
        if (!_started && Reconnect.AutoState is { } auto)
        {
            list.Label(auto.connecting
                ? $"Переподключаюсь к {Reconnect.Target} (попытка {auto.attempt} из {auto.total})..."
                : $"Переподключусь к {Reconnect.Target} через {Mathf.CeilToInt(auto.inSeconds)} с (попытка {auto.attempt} из {auto.total}). Игра у вас стоит, у остальных идёт.");
            if (list.ButtonText("Отменить")) Reconnect.StopAuto();
            if (list.ButtonText("Играть одному")) { Reconnect.StopAuto(); Close(); }
            list.End();
            return;
        }
        if (!_started && LockstepClient.InSession)
        {
            list.Label("Снова в сессии.");
            if (list.ButtonText("Закрыть")) Close();
            list.End();
            return;
        }
        if (!_started)
        {
            list.Label("Игра остановлена у вас; у остальных она идёт дальше. Переподключиться к " + Reconnect.Target + "?");
            if (list.ButtonText("Переподключиться") && Reconnect.TryAgain()) _started = true;
            if (list.ButtonText("Играть одному")) Close();
        }
        else
        {
            list.Label(st switch
            {
                LockstepClient.State.InSession => "Снова в сессии. Окно можно закрыть.",
                LockstepClient.State.Off => LockstepClient.LastReject.Length > 0
                    ? "Отказ: " + LockstepClient.LastReject + "."
                    : "Не получилось. Сервер или друг недоступен — попробуйте ещё раз позже.",
                _ => "Подключаюсь и догружаю мир...",
            });
            if (st == LockstepClient.State.InSession && list.ButtonText("Закрыть")) Close();
            if (st == LockstepClient.State.Off && list.ButtonText("Ещё раз")) _started = Reconnect.TryAgain();
        }
        list.End();
    }
}
