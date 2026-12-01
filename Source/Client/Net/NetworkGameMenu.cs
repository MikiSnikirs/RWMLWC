using System;
using System.Linq;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Net;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Окно «Сетевая игра» главного меню (T-058): создать игру из сейва, подключиться к другу по Steam,
/// подключиться к выделенному серверу по коду.
/// </summary>
public class Dialog_NetworkGame : RWMLWC.Client.SessionView.ModWindow
{
    public override Vector2 InitialSize => new Vector2(460f, 290f);

    public Dialog_NetworkGame()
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
        list.Gap(6f);

        if (Option(list, "Создать игру", "Загрузить сейв и открыть его для друзей. Вы — хост: игра идёт, пока вы в ней."))
        {
            Close();
            Find.WindowStack.Add(new Dialog_HostSaveList());
        }
        bool steam = SteamNet.Available;
        if (Option(list, "Подключиться к другу (Steam)", steam ? "К игре друга по его SteamID или через «Присоединиться» в списке друзей Steam." : "Steam недоступен: игра запущена не через Steam.", steam))
        {
            Close();
            Find.WindowStack.Add(new Dialog_SteamJoin());
        }
        if (Option(list, "Подключиться к серверу", "К выделенному серверу по коду подключения, который показывает его консоль."))
        {
            Close();
            Find.WindowStack.Add(new Dialog_ServerJoin());
        }
        list.End();
    }

    private static bool Option(Listing_Standard list, string label, string description, bool active = true)
    {
        Rect r = list.GetRect(32f);
        bool clicked = Widgets.ButtonText(r, label, active: active);
        GUI.color = Color.gray;
        Text.Font = GameFont.Tiny;
        list.Label(description);
        Text.Font = GameFont.Small;
        GUI.color = Color.white;
        list.Gap(4f);
        return clicked && active;
    }
}

/// <summary>Выбор сейва для «Создать игру»: тот же список, что «Загрузить игру», но после загрузки открывается сессия.</summary>
public class Dialog_HostSaveList : Dialog_SaveFileList_Load
{
    public Dialog_HostSaveList()
    {
        interactButLabel = "Создать игру";
    }

    protected override void DoFileInteraction(string saveFileName)
    {
        NetworkGameMenu.HostAfterLoad = true;
        base.DoFileInteraction(saveFileName);
    }
}

/// <summary>Окно «Подключиться к серверу»: код подключения и имя игрока.</summary>
public class Dialog_ServerJoin : RWMLWC.Client.SessionView.ModWindow
{
    private string _code = "";
    private string _name;
    private bool _started;

    public override Vector2 InitialSize => new Vector2(560f, 370f);
    private string _password = "";

    /// <summary>Окно сразу в состоянии «подключаюсь» (подключение уже запущено — после создания мира).</summary>
    public Dialog_ServerJoin(string code, string name, string password) : this()
    {
        _code = code;
        _name = name;
        _password = password;
        _started = true;
    }

    public Dialog_ServerJoin()
    {
        doCloseX = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = true;
        // Код и имя прошлого подключения — чтобы не вводить их каждый раз.
        _code = JoinMemory.ServerCode;
        _password = JoinMemory.ServerPassword;
        _name = JoinMemory.ServerName.Length > 0 ? JoinMemory.ServerName
            : SteamNet.Available ? Steamworks.SteamFriends.GetPersonaName() : "Игрок";
        try
        {
            string clip = GUIUtility.systemCopyBuffer;
            if (ConnectionCode.TryParse(clip, out _, out _, out _) && clip.Trim() != _code)
            {
                _code = clip.Trim(); // код уже скопирован — подставим
                _password = "";      // другой сервер: пароль прежнего не подходит
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Окно с запомненным кодом; <paramref name="autoStart"/> — сразу подключиться (после перезапуска со списком модов сервера).</summary>
    public Dialog_ServerJoin(bool autoStart) : this()
    {
        _code = JoinMemory.ServerCode; // не код из буфера обмена: переподключаемся туда же
        if (autoStart) TryStart();
    }

    private void TryStart()
    {
        if (!ConnectionCode.TryParse(_code, out string host, out int port, out string thumb) || _name.Trim().Length == 0
            || LockstepClient.CurrentState != LockstepClient.State.Off) return;
        _started = true;
        string code = _code.Trim(), name = _name.Trim(), password = _password;
        JoinMemory.RememberServer(code, name, password);
        void Go()
        {
            LockstepClient.ConnectPassword = password;
            DirectConnect.Start(host, port, thumb, name);
        }
        Reconnect.Remember($"серверу {host}:{port}", Go);
        Go();
    }

    public override void DoWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);
        Text.Font = GameFont.Medium;
        list.Label("Подключиться к серверу");
        Text.Font = GameFont.Small;
        list.Label("Код подключения (rwmlwc://адрес:порт/...) — его показывает консоль сервера:");
        _code = list.TextEntry(_code);
        list.Label("Ваше имя в игре:");
        _name = list.TextEntry(_name);
        list.Label("Пароль (если сервер его требует):");
        _password = list.TextEntry(_password);

        bool valid = ConnectionCode.TryParse(_code, out string host, out int port, out string thumb);
        LockstepClient.State st = LockstepClient.CurrentState;
        if (!_started)
        {
            if (!valid && _code.Length > 0) list.Label("Это не похоже на код подключения.");
            bool ready = valid && _name.Trim().Length > 0;
            if (Widgets.ButtonText(list.GetRect(32f), "Подключиться", active: ready) && ready && st == LockstepClient.State.Off)
                TryStart();
        }
        else
        {
            list.Label(st switch
            {
                LockstepClient.State.InSession => "В сессии, игрок " + LockstepClient.PlayerId + ". Окно можно закрыть.",
                LockstepClient.State.Off => LockstepClient.LastReject.Length > 0
                    ? "Сервер отказал: " + LockstepClient.LastReject + "."
                    : "Подключение не состоялось: сервер недоступен (адрес, порт, проброс порта). Подробности — в логе игры (строки RWMLWC).",
                LockstepClient.State.Connecting => "Подключаюсь...",
                _ => "Сервер ответил, загружаю мир...",
            });
            if (st == LockstepClient.State.WaitingSnapshot || st == LockstepClient.State.Loading)
                RWMLWC.Client.SessionView.SnapshotProgressBar.Draw(list.GetRect(48f));
            if (st == LockstepClient.State.Off && LockstepClient.LastRejectReason == RWMLWC.Shared.Protocol.RejectReason.NoWorld
                && Current.ProgramState == ProgramState.Entry && valid)
            {
                // Пустой сервер без мира: первый игрок приносит свой — новая колония или сейв. Когда игра
                // начнётся, подключение к этому же серверу запустится само, и мир станет миром сервера.
                list.Label("Создайте колонию или загрузите сейв — когда игра начнётся, подключение к серверу произойдёт само, и этот мир станет миром сервера.");
                string code = _code, name = _name.Trim(), password = _password;
                if (list.ButtonText("Создать новый мир"))
                {
                    NetworkGameMenu.JoinServerAfterLoad(code, name, password, host, port, thumb);
                    Close();
                    Find.WindowStack.Add(new Page_SelectScenario());
                }
                if (list.ButtonText("Загрузить сейв"))
                {
                    NetworkGameMenu.JoinServerAfterLoad(code, name, password, host, port, thumb);
                    Close();
                    Find.WindowStack.Add(new Dialog_SaveFileList_Load());
                }
            }
            if (st == LockstepClient.State.Off && list.ButtonText("Ещё раз")) _started = false;
        }
        list.End();
    }
}

internal static class NetworkGameMenu
{
    /// <summary>Сейв выбран через «Создать игру»: когда он загрузится, открыть сессию.</summary>
    internal static bool HostAfterLoad;

    /// <summary>Сервер без мира: когда игра (новая колония или сейв) начнётся — подключиться к нему.</summary>
    private static Action? joinAfterLoad;

    internal static void JoinServerAfterLoad(string code, string name, string password, string host, int port, string thumb)
    {
        JoinMemory.RememberServer(code, name, password);
        joinAfterLoad = () =>
        {
            void Go()
            {
                LockstepClient.ConnectPassword = password;
                DirectConnect.Start(host, port, thumb, name);
            }
            Reconnect.Remember($"серверу {host}:{port}", Go);
            Go();
            Find.WindowStack.Add(new Dialog_ServerJoin(code, name, password));
        };
        Log.Message($"[RWMLWC] на сервере {host}:{port} нет мира: подключение — когда начнётся игра");
    }

    /// <summary>Раз в кадр в загруженной игре.</summary>
    /// <summary>Раз в кадр в главном меню: окно создания или загрузки закрыто без игры — подключение отменяется.</summary>
    internal static void EntryFrame()
    {
        if (joinAfterLoad != null && !LongEventHandler.AnyEventNowOrWaiting
            && !Find.WindowStack.Windows.Any(w => w is Page || w is Dialog_SaveFileList))
        {
            joinAfterLoad = null;
            Log.Message("[RWMLWC] создание мира для сервера отменено");
        }
    }

    internal static void Frame()
    {
        if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting) return;
        if (joinAfterLoad != null && LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            Action go = joinAfterLoad;
            joinAfterLoad = null;
            go();
            return;
        }
        if (!HostAfterLoad) return;
        HostAfterLoad = false;
        HostedSession.HostAndJoin();
    }
}
