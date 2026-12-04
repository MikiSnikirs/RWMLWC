using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Net;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Окно «Сетевая игра» главного меню: одно окно с вкладками вместо цепочки окон.
/// «Друзья в Steam» — список друзей в сети, у открывших сессию кнопка «Подключиться» (без ввода SteamID);
/// «Сервер» — код подключения, имя, пароль; «Создать игру» — сейв или новая колония и настройки сессии хоста.
/// </summary>
public class Dialog_NetworkGame : RWMLWC.Client.SessionView.ModWindow
{
    private enum Tab { Friends, Server, Host }

    private Tab _tab;
    private Vector2 _scroll;
    private float _friendsAt = -10f;
    private List<FriendRow> _friends = new List<FriendRow>();
    private readonly HashSet<ulong> _richRequested = new HashSet<ulong>();

    // «Друзья»: ручной ввод SteamID и пароль.
    private string _steamInput = "";
    private string _steamPassword = "";

    // «Сервер».
    private string _code;
    private string _name;
    private string _password;

    // «Создать игру»: настройки хоста (RWMLWC/host.txt).
    private string _hostPassword;
    private string _hostMaxPlayers;
    private string _hostPort;
    private bool _hostDirty;

    private sealed class FriendRow
    {
        public ulong Id;
        public string Name = "";
        public bool InRimWorld;
        public ulong HostId; // 0 — сессию не открыл
    }

    public override Vector2 InitialSize => new Vector2(760f, 520f);

    public Dialog_NetworkGame()
    {
        doCloseX = true;
        closeOnClickedOutside = true;
        absorbInputAroundWindow = true;
        _tab = SteamNet.Available ? Tab.Friends : Tab.Server;

        _code = JoinMemory.ServerCode;
        _password = JoinMemory.ServerPassword;
        _name = JoinMemory.ServerName.Length > 0 ? JoinMemory.ServerName
            : SteamNet.Available ? Steamworks.SteamFriends.GetPersonaName() : "Игрок";
        try
        {
            string clip = GUIUtility.systemCopyBuffer;
            if (ConnectionCode.TryParse(clip, out _, out _, out _) && clip.Trim() != _code)
            {
                _code = clip.Trim();
                _password = "";
                _tab = Tab.Server; // скопирован код сервера — сразу на его вкладку
            }
        }
        catch (Exception)
        {
        }

        HostSettingsFile.Read(out _hostPassword, out int max, out int port);
        _hostMaxPlayers = max.ToString();
        _hostPort = port.ToString();
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width - 30f, 34f), "Сетевая игра");
        Text.Font = GameFont.Small;

        // Вкладки слева.
        float top = inRect.y + 42f;
        var side = new Rect(inRect.x, top, 190f, inRect.height - 42f);
        float y = side.y;
        TabButton(ref y, side, Tab.Friends, "Друзья в Steam", "Подключиться к другу, который открыл игру");
        TabButton(ref y, side, Tab.Server, "Сервер", "Выделенный сервер или игра по коду подключения");
        TabButton(ref y, side, Tab.Host, "Создать игру", "Открыть свою игру для друзей");

        var body = new Rect(side.xMax + 14f, top, inRect.width - side.width - 14f, inRect.height - 42f);
        Widgets.DrawBoxSolid(new Rect(side.xMax + 6f, top, 1f, body.height), new Color(1f, 1f, 1f, 0.15f));
        switch (_tab)
        {
            case Tab.Friends: DrawFriends(body); break;
            case Tab.Server: DrawServer(body); break;
            default: DrawHost(body); break;
        }
    }

    private void TabButton(ref float y, Rect side, Tab tab, string label, string hint)
    {
        var r = new Rect(side.x, y, side.width, 52f);
        bool sel = _tab == tab;
        if (sel) Widgets.DrawBoxSolid(r, new Color(1f, 1f, 1f, 0.10f));
        else if (Mouse.IsOver(r)) Widgets.DrawBoxSolid(r, new Color(1f, 1f, 1f, 0.05f));
        if (sel) Widgets.DrawBoxSolid(new Rect(r.x, r.y, 3f, r.height), new Color(0.55f, 0.8f, 1f));
        Widgets.Label(new Rect(r.x + 10f, r.y + 4f, r.width - 12f, 24f), label);
        GUI.color = Color.gray;
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(r.x + 10f, r.y + 26f, r.width - 12f, 24f), hint);
        Text.Font = GameFont.Small;
        GUI.color = Color.white;
        if (Widgets.ButtonInvisible(r)) _tab = tab;
        y += r.height + 4f;
    }

    // ── Друзья в Steam ──────────────────────────────────────────────

    private void DrawFriends(Rect body)
    {
        if (!SteamNet.Available)
        {
            Widgets.Label(body, "Steam недоступен: игра запущена не через Steam. Подключиться можно по коду — вкладка «Сервер».");
            return;
        }
        RefreshFriends();

        float y = body.y;
        GUI.color = Color.gray;
        Widgets.Label(new Rect(body.x, y, body.width, 40f), "Друг открывает свою игру («Создать игру» или «Открыть сессию для друзей» в меню паузы) — у него здесь появится «Подключиться». Мир загрузится от него.");
        GUI.color = Color.white;
        y += 44f;

        float bottomH = 92f;
        var listRect = new Rect(body.x, y, body.width, body.yMax - y - bottomH);
        Widgets.DrawBoxSolid(listRect, new Color(0f, 0f, 0f, 0.18f));
        const float rowH = 30f;
        var view = new Rect(0f, 0f, listRect.width - 16f, Mathf.Max(_friends.Count * rowH, listRect.height - 4f));
        Widgets.BeginScrollView(listRect.ContractedBy(2f), ref _scroll, view);
        if (_friends.Count == 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(new Rect(8f, 6f, view.width - 16f, 24f), "Нет друзей в сети.");
            GUI.color = Color.white;
        }
        for (int i = 0; i < _friends.Count; i++)
        {
            FriendRow f = _friends[i];
            var row = new Rect(0f, i * rowH, view.width, rowH);
            if (i % 2 == 1) Widgets.DrawBoxSolid(row, new Color(1f, 1f, 1f, 0.03f));
            Color dot = f.HostId != 0 ? new Color(0.45f, 0.9f, 0.45f) : f.InRimWorld ? new Color(0.55f, 0.8f, 1f) : Color.gray;
            Widgets.DrawBoxSolid(new Rect(row.x + 8f, row.y + 11f, 8f, 8f), dot);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(row.x + 24f, row.y, row.width * 0.45f, rowH), f.Name);
            GUI.color = Color.gray;
            Widgets.Label(new Rect(row.x + 24f + row.width * 0.45f, row.y, row.width * 0.3f, rowH),
                f.HostId != 0 ? "открыл игру" : f.InRimWorld ? "в RimWorld" : "в сети");
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            if (f.HostId != 0 && Widgets.ButtonText(new Rect(row.xMax - 130f, row.y + 3f, 124f, rowH - 6f), "Подключиться"))
                JoinSteam(f.HostId, _steamPassword);
        }
        Widgets.EndScrollView();

        // По SteamID вручную и пароль.
        y = body.yMax - bottomH + 8f;
        Widgets.Label(new Rect(body.x, y, 210f, 24f), "SteamID64 или ссылка на профиль:");
        _steamInput = Widgets.TextField(new Rect(body.x + 214f, y, body.width - 214f - 134f, 24f), _steamInput);
        bool valid = SteamJoin.TryParseSteamId(_steamInput, out ulong id);
        if (Widgets.ButtonText(new Rect(body.xMax - 128f, y, 128f, 24f), "Подключиться", active: valid) && valid)
            JoinSteam(id, _steamPassword);
        y += 30f;
        Widgets.Label(new Rect(body.x, y, 210f, 24f), "Пароль (если хост задал):");
        _steamPassword = Widgets.TextField(new Rect(body.x + 214f, y, body.width - 214f - 134f, 24f), _steamPassword);
        if (_steamInput.Length > 0 && !valid)
        {
            GUI.color = new Color(1f, 0.6f, 0.5f);
            Widgets.Label(new Rect(body.x, y + 28f, body.width, 24f), "Это не похоже на SteamID64 (17 цифр).");
            GUI.color = Color.white;
        }
    }

    private void RefreshFriends()
    {
        if (Time.realtimeSinceStartup - _friendsAt < 2f) return;
        _friendsAt = Time.realtimeSinceStartup;
        var rows = new List<FriendRow>();
        foreach (var (sid, name, inRim) in SteamInvite.OnlineFriends())
        {
            ulong fid = sid.m_SteamID;
            if (inRim && _richRequested.Add(fid)) Steamworks.SteamFriends.RequestFriendRichPresence(sid);
            ulong host = inRim ? SteamInvite.HostOf(Steamworks.SteamFriends.GetFriendRichPresence(sid, "connect")) : 0;
            rows.Add(new FriendRow { Id = fid, Name = name, InRimWorld = inRim, HostId = host });
        }
        // Открывшие игру — первыми, потом в RimWorld, потом остальные (внутри — как дал OnlineFriends, по имени).
        _friends = rows.OrderBy(r => r.HostId != 0 ? 0 : r.InRimWorld ? 1 : 2).ToList();
    }

    private void JoinSteam(ulong host, string password)
    {
        if (LockstepClient.CurrentState != LockstepClient.State.Off) return;
        Close();
        Find.WindowStack.Add(new Dialog_SteamJoin(host, autoStart: true, password: password));
    }

    // ── Сервер ──────────────────────────────────────────────────────

    private void DrawServer(Rect body)
    {
        var list = new Listing_Standard();
        list.Begin(body);
        GUI.color = Color.gray;
        list.Label("Код подключения показывает консоль выделенного сервера или окно «Игроки и чат» у хоста с прямым подключением. Скопированный код подставляется сам.");
        GUI.color = Color.white;
        list.Gap(6f);
        list.Label("Код подключения (rwmlwc://...):");
        _code = list.TextEntry(_code);
        bool valid = ConnectionCode.TryParse(_code, out _, out _, out _);
        if (_code.Length > 0 && !valid)
        {
            GUI.color = new Color(1f, 0.6f, 0.5f);
            list.Label("Это не похоже на код подключения.");
            GUI.color = Color.white;
        }
        list.Label("Ваше имя в игре:");
        _name = list.TextEntry(_name);
        list.Label("Пароль (если сервер его требует):");
        _password = list.TextEntry(_password);
        list.Gap(10f);
        bool ready = valid && _name.Trim().Length > 0 && LockstepClient.CurrentState == LockstepClient.State.Off;
        Rect b = list.GetRect(34f);
        if (Widgets.ButtonText(new Rect(b.x, b.y, 200f, b.height), "Подключиться", active: ready) && ready)
        {
            Close();
            Find.WindowStack.Add(Dialog_ServerJoin.StartNow(_code, _name, _password));
        }
        list.End();
    }

    // ── Создать игру ────────────────────────────────────────────────

    private void DrawHost(Rect body)
    {
        var list = new Listing_Standard();
        list.Begin(body);
        GUI.color = Color.gray;
        list.Label("Вы — хост: игра идёт, пока вы в ней. Друзья подключаются через Steam (вкладка «Друзья в Steam» у них) или по коду.");
        GUI.color = Color.white;
        list.Gap(6f);
        Rect r = list.GetRect(34f);
        if (Widgets.ButtonText(new Rect(r.x, r.y, r.width / 2f - 4f, r.height), "Загрузить сейв"))
        {
            SaveHostSettings();
            Close();
            Find.WindowStack.Add(new Dialog_HostSaveList());
        }
        if (Widgets.ButtonText(new Rect(r.x + r.width / 2f + 4f, r.y, r.width / 2f - 4f, r.height), "Новая колония"))
        {
            SaveHostSettings();
            Close();
            NetworkGameMenu.HostAfterLoad = true;
            Find.WindowStack.Add(new Page_SelectScenario());
        }
        list.Gap(14f);
        Widgets.DrawLineHorizontal(body.x, body.y + list.CurHeight, body.width);
        list.Gap(8f);
        list.Label("Настройки сессии");
        HostField(list, "Пароль (пусто — без пароля):", ref _hostPassword);
        HostField(list, "Игроков одновременно:", ref _hostMaxPlayers);
        HostField(list, "Порт для подключения по коду (0 — только Steam):", ref _hostPort);
        GUI.color = Color.gray;
        Text.Font = GameFont.Tiny;
        list.Label("Порт нужен для игры в локальной сети или без Steam; через интернет — с пробросом этого порта (UDP и TCP) на роутере. Остальные настройки — в файле RWMLWC/host.txt.");
        Text.Font = GameFont.Small;
        GUI.color = Color.white;
        if (_hostDirty)
        {
            Rect s = list.GetRect(28f);
            if (Widgets.ButtonText(new Rect(s.x, s.y, 160f, s.height), "Сохранить")) SaveHostSettings();
        }
        list.End();
    }

    private void HostField(Listing_Standard list, string label, ref string value)
    {
        Rect r = list.GetRect(26f);
        Widgets.Label(new Rect(r.x, r.y + 2f, r.width * 0.6f, r.height), label);
        string next = Widgets.TextField(new Rect(r.x + r.width * 0.6f, r.y, r.width * 0.4f, 24f), value);
        if (next != value)
        {
            value = next;
            _hostDirty = true;
        }
        list.Gap(2f);
    }

    private void SaveHostSettings()
    {
        if (!_hostDirty) return;
        _hostDirty = false;
        int max = int.TryParse(_hostMaxPlayers.Trim(), out int m) ? Mathf.Clamp(m, 1, 64) : 8;
        int port = int.TryParse(_hostPort.Trim(), out int p) ? Mathf.Clamp(p, 0, 65535) : 0;
        _hostMaxPlayers = max.ToString();
        _hostPort = port.ToString();
        HostSettingsFile.Write(_hostPassword.Trim(), max, port);
        Messages.Message("RWMLWC: настройки сессии сохранены", MessageTypeDefOf.NeutralEvent, false);
    }

    public override void PreClose()
    {
        base.PreClose();
        SaveHostSettings();
    }
}

/// <summary>Чтение и правка трёх настроек хоста в RWMLWC/host.txt: строки «ключ = значение», комментарии остаются.</summary>
internal static class HostSettingsFile
{
    internal static void Read(out string password, out int maxPlayers, out int directPort)
    {
        password = "";
        maxPlayers = 8;
        directPort = 0;
        try
        {
            if (!System.IO.File.Exists(HostedSession.SettingsPath)) return;
            RWMLWC.Server.SettingsFile f = RWMLWC.Server.SettingsFile.LoadOrCreate(HostedSession.SettingsPath, "");
            password = f.GetString("password") ?? "";
            maxPlayers = f.GetInt("max_players", 8, 1, 64);
            directPort = f.GetInt("direct_port", 0, 0, 65535);
        }
        catch (Exception e)
        {
            Log.Warning("[RWMLWC] host.txt не прочитан: " + e.Message);
        }
    }

    internal static void Write(string password, int maxPlayers, int directPort)
    {
        try
        {
            string path = HostedSession.SettingsPath;
            var lines = System.IO.File.Exists(path) ? System.IO.File.ReadAllLines(path).ToList() : new List<string>();
            Set(lines, "password", password);
            Set(lines, "max_players", maxPlayers.ToString());
            Set(lines, "direct_port", directPort.ToString());
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllLines(path, lines);
        }
        catch (Exception e)
        {
            Log.Warning("[RWMLWC] host.txt не записан: " + e.Message);
        }
    }

    private static void Set(List<string> lines, string key, string value)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            string t = lines[i].TrimStart();
            if (t.StartsWith("#")) continue;
            int eq = t.IndexOf('=');
            if (eq > 0 && t.Substring(0, eq).Trim() == key)
            {
                lines[i] = key + " = " + value;
                return;
            }
        }
        lines.Add(key + " = " + value);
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

    /// <summary>Окно с заполненными полями, подключение начинается сразу (кнопка окна «Сетевая игра»).</summary>
    public static Dialog_ServerJoin StartNow(string code, string name, string password)
    {
        var d = new Dialog_ServerJoin { _code = code.Trim(), _name = name.Trim(), _password = password };
        d.TryStart();
        return d;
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
        // «Создать игру» начата, но окно сейвов или создания колонии закрыто без игры — сессию не открывать
        // (иначе она открылась бы при следующей обычной загрузке).
        if (HostAfterLoad && !LongEventHandler.AnyEventNowOrWaiting
            && !Find.WindowStack.Windows.Any(w => w is Page || w is Dialog_SaveFileList))
        {
            HostAfterLoad = false;
        }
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
