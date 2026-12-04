using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using Steamworks;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Пункты сетевой игры в меню игры (без режима разработчика):
/// главное меню — «Сетевая игра» (окно выбора, T-058); меню паузы — «Открыть сессию для друзей»,
/// «Остановить сессию» у хоста, «Отключиться» у гостя.
/// </summary>
internal static class SessionMenu
{
    internal static void AddOptions(List<ListableOption> list)
    {
        int at = list.FindIndex(o => o.label == "Options".Translate());
        if (at < 0) at = list.Count;
        foreach (ListableOption o in Options()) list.Insert(at++, o);
    }

    private static IEnumerable<ListableOption> Options()
    {
        LockstepClient.State st = LockstepClient.CurrentState;
        if (Current.ProgramState == ProgramState.Entry)
        {
            if (st == LockstepClient.State.Off)
                yield return new ListableOption("Сетевая игра", () => Find.WindowStack.Add(new Dialog_NetworkGame()));
            else // идёт подключение (вручную или автопрогоном): кнопку не прячем, показываем состояние и «Отменить»
                yield return new ListableOption("Сетевая игра (подключение…)", () => Find.WindowStack.Add(new Dialog_Connecting()));
            yield break;
        }
        if (Current.ProgramState != ProgramState.Playing) yield break;

        // Отчёт об ошибке: текст игрока + журналы и состояние сессии — у себя и на сервер (v8).
        yield return new ListableOption("Сообщить об ошибке", () => Find.WindowStack.Add(new RWMLWC.Client.SessionView.Dialog_BugReport()));

        if (st == LockstepClient.State.InSession)
        {
            bool on = SplitColonies.ModeOn;
            yield return new ListableOption(on ? "Раздельный счёт колоний: выключить" : "Раздельный счёт колоний: включить", () => Confirm(on
                ? "Выключить раздельный счёт? Каждый компьютер снова будет считать все колонии. Игра у всех ненадолго остановится."
                : "Включить раздельный счёт колоний? Каждый компьютер будет считать только свою колонию (и те, куда зашёл гостем); колонии игроков не в сети считают все. Игра у всех ненадолго остановится.",
                () => SplitColonies.SendMode(!on)));
        }
        if (HostedSession.Running)
            yield return new ListableOption("Остановить сессию", () => Confirm("Остановить сессию? Друзья будут отключены.", HostedSession.StopAndLeave));
        else if (st != LockstepClient.State.Off)
            yield return new ListableOption("Отключиться от сессии", () => Confirm("Отключиться от сессии? Игра останется открытой, но дальше пойдёт без друга.", () => { Reconnect.UserLeaving(); LockstepClient.Disconnect("игрок отключился"); }));
        else
            yield return new ListableOption("Открыть сессию для друзей", HostedSession.HostAndJoin);
    }

    private static void Confirm(string text, Action action)
    {
        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(text, action, destructive: true, null, WindowLayer.Super));
    }
}

// Список пунктов главного меню и меню паузы рисует OptionListingUtility.DrawOptionListing.
// Меню отличаем по пункту «Настройки» (второй список той же функции — ссылки на сайт).
[HarmonyPatch(typeof(OptionListingUtility), nameof(OptionListingUtility.DrawOptionListing))]
internal static class Patch_OptionListing_SessionMenu
{
    private static void Prefix(List<ListableOption> optList)
    {
        if (optList == null || !optList.Exists(o => o.label == "Options".Translate())) return;
        SteamInvite.Init();
        if (Current.ProgramState == ProgramState.Entry)
        {
            NetworkGameMenu.EntryFrame();
            JoinMemory.EntryFrame();
            RWMLWC.Client.Sim.DefSanity.EntryFrame();
        }
        SessionMenu.AddOptions(optList);
    }
}

/// <summary>
/// Приглашение через Steam: хост объявляет «можно присоединиться» (rich presence <c>connect</c>),
/// у друга в списке друзей появляется «Присоединиться к игре». Нажатие приходит либо событием
/// <see cref="GameRichPresenceJoinRequested_t"/> (игра запущена), либо аргументом командной строки (игра запускается).
/// </summary>
internal static class SteamInvite
{
    private const string Prefix = "+rwmlwc_join";
    private static Callback<GameRichPresenceJoinRequested_t>? _joinRequested;
    private static bool _commandLineChecked;
    private static ulong _pendingHost;

    /// <summary>Вызывать из главного потока (из меню — каждый кадр, дёшево).</summary>
    internal static void Init()
    {
        if (!SteamNet.Available) return;
        _joinRequested ??= Callback<GameRichPresenceJoinRequested_t>.Create(OnJoinRequested);
        if (!_commandLineChecked)
        {
            _commandLineChecked = true;
            ulong host = Parse(string.Join(" ", Environment.GetCommandLineArgs()));
            if (host != 0)
            {
                Log.Message("[RWMLWC] запуск по приглашению Steam");
                _pendingHost = host;
            }
        }
        if (_pendingHost != 0 && Current.ProgramState == ProgramState.Entry && LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            ulong h = _pendingHost;
            _pendingHost = 0;
            Find.WindowStack.Add(new Dialog_SteamJoin(h, autoStart: true));
        }
    }

    internal static void AdvertiseHost()
    {
        if (!SteamNet.Available) return;
        SteamFriends.SetRichPresence("connect", Prefix + " " + SteamNet.MySteamId);
        SteamFriends.SetRichPresence("status", "Сетевая игра RWMLWC");
    }

    internal static void Clear()
    {
        if (SteamNet.Available) SteamFriends.ClearRichPresence();
    }

    /// <summary>
    /// Пригласить друга из самой игры (SteamFriends.InviteUserToGame), без оверлея Steam: оверлей бывает недоступен
    /// (другой движок отрисовки, оверлей выключен), и хост не мог отправить приглашение, хотя подключение по SteamID
    /// работало. Друг получает приглашение в чате Steam; принятие приходит в его игру тем же путём, что «Присоединиться».
    /// </summary>
    internal static bool Invite(CSteamID friend)
    {
        if (!SteamNet.Available) return false;
        AdvertiseHost();
        bool ok = SteamFriends.InviteUserToGame(friend, Prefix + " " + SteamNet.MySteamId);
        Log.Message("[RWMLWC] приглашение Steam отправлено: " + (ok ? "да" : "нет"));
        return ok;
    }

    /// <summary>Друзья Steam в сети: сначала играющие в RimWorld, затем по имени.</summary>
    internal static List<(CSteamID id, string name, bool inRimWorld)> OnlineFriends()
    {
        var result = new List<(CSteamID, string, bool)>();
        if (!SteamNet.Available) return result;
        AppId_t app = SteamUtils.GetAppID();
        int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (int i = 0; i < n; i++)
        {
            CSteamID id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            if (SteamFriends.GetFriendPersonaState(id) == EPersonaState.k_EPersonaStateOffline) continue;
            bool rim = SteamFriends.GetFriendGamePlayed(id, out FriendGameInfo_t game) && game.m_gameID.AppID() == app;
            result.Add((id, SteamFriends.GetFriendPersonaName(id), rim));
        }
        result.Sort((a, b) => a.Item3 != b.Item3 ? (a.Item3 ? -1 : 1) : string.Compare(a.Item2, b.Item2, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    private static void OnJoinRequested(GameRichPresenceJoinRequested_t e)
    {
        ulong host = Parse(e.m_rgchConnect);
        if (host == 0) return;
        Log.Message("[RWMLWC] приглашение Steam: присоединиться к другу");
        if (Current.ProgramState == ProgramState.Entry)
        {
            _pendingHost = host;
            Init();
            return;
        }
        // В загруженной игре мир от хоста придёт только из главного меню.
        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
            "Присоединиться к игре друга? Текущая игра будет закрыта без сохранения.",
            () => { _pendingHost = host; GenScene.GoToMainMenu(); }, destructive: true, null, WindowLayer.Super));
    }

    /// <summary>SteamID хоста из rich presence «connect» друга (он открыл сессию); 0 — не открыл.</summary>
    internal static ulong HostOf(string? connect) => Parse(connect);

    private static ulong Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int i = text!.IndexOf(Prefix, StringComparison.Ordinal);
        if (i < 0) return 0;
        string rest = text.Substring(i + Prefix.Length).Trim();
        int space = rest.IndexOf(' ');
        if (space >= 0) rest = rest.Substring(0, space);
        return SteamJoin.TryParseSteamId(rest, out ulong id) ? id : 0;
    }
}

/// <summary>Окно «идёт подключение» из главного меню: что происходит и «Отменить».</summary>
public class Dialog_Connecting : RWMLWC.Client.SessionView.ModWindow
{
    public override Vector2 InitialSize => new Vector2(440f, 200f);

    public Dialog_Connecting()
    {
        doCloseX = true;
        closeOnClickedOutside = true;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);
        Text.Font = GameFont.Medium;
        list.Label("Сетевая игра");
        Text.Font = GameFont.Small;
        LockstepClient.State st = LockstepClient.CurrentState;
        list.Label(st switch
        {
            LockstepClient.State.Off => LockstepClient.LastReject.Length > 0 ? "Отказ: " + LockstepClient.LastReject + "." : "Подключение завершилось.",
            LockstepClient.State.Connecting => "Подключаюсь к хосту или серверу...",
            LockstepClient.State.InSession => "В сессии.",
            _ => "Сервер ответил, загружаю мир...",
        });
        if (st != LockstepClient.State.Off && list.ButtonText("Отменить"))
        {
            Reconnect.UserLeaving();
            LockstepClient.Disconnect("игрок отменил подключение");
            Close();
        }
        if (st == LockstepClient.State.Off && list.ButtonText("Закрыть")) Close();
        list.End();
    }
}
