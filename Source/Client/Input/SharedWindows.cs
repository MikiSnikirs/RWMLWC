using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Общие окна (решение владельца 15.11). Окно, которое открывается при исполнении команды (кнопка «Разделить
/// караван», «Переформировать», «Сформировать караван», подтверждения, ползунок количества), создаётся у всех
/// клиентов под одним номером «автор, номер». Автор его видит; остальным предлагается «Присоединиться» —
/// и окно показывается и у них. Дальше оба меняют и оба могут нажать:
///  - количества в окнах со списком (поле <c>transferables</c>) расходятся командой с точным значением
///    по номеру вещи — порядок не важен, у всех одно и то же;
///  - кнопки подтверждения и ползунка — командой: у всех исполняется действие кнопки их собственного окна;
///  - «Принять» в окнах со списком уже идёт командой (разделить, переформировать, сформировать караван);
///  - закрыл автор — окно закрывается у всех; закрыл присоединившийся — только у него (можно вернуться).
/// Окно торговли (жалоба 05.12 «второй игрок не может присоединиться к торговле») тоже общее: присоединившийся видит
/// тот же склад торговца, количества расходятся командой по номеру вещи, «Принять» у любого уходит командой сделки
/// (TradeCommands), после сделки окно закрывается у всех.
/// </summary>
public static class SharedWindows
{
    internal const byte OpCount = 9;
    internal const byte OpButton = 10;
    internal const byte OpClose = 11;
    internal const byte OpSlider = 12;

    public sealed class Entry
    {
        public int author;
        public int serial;
        public Window window = null!;
        public int mapId = -1;
        public FieldInfo? transferablesField;
        public Action?[] buttons = new Action?[5]; // A, B, C, принять (Enter), отмена (Esc)
        public Action<int>? slider;
        /// <summary>Окно торговли: с кем торгуют (TradeSession.trader на момент открытия).</summary>
        public ITrader? trader;
        public bool closed;
        public bool shownHere;
        /// <summary>Этот игрок видел приглашение и закрыл его (или окно) — колокольчик ради этой записи больше не зовёт.</summary>
        public bool dismissed;
        /// <summary>Звать ли других игроков присоединиться. Окно количества (Dialog_Slider: «сколько взять», «сколько выбросить»)
        /// — личный выбор того, кто отдал приказ: у остальных оно не показывается и не приглашает (жалоба 06.12, стрелы).
        /// Выбранное число по-прежнему уходит командой и исполняется у всех.</summary>
        public bool invitable = true;
        public readonly Dictionary<int, int> counts = new Dictionary<int, int>(); // номер вещи → количество

        public string Title => window is Dialog_MessageBox box && !box.title.NullOrEmpty() ? box.title : WindowName(window);

        public List<TransferableOneWay>? Transferables => transferablesField?.GetValue(window) as List<TransferableOneWay>;
    }

    private static readonly Dictionary<(int, int), Entry> entries = new Dictionary<(int, int), Entry>();
    private static readonly Dictionary<int, int> nextSerial = new Dictionary<int, int>();
    private static readonly FieldInfo SliderAction = AccessTools.Field(typeof(Dialog_Slider), "confirmAction");
    private static readonly FieldInfo SliderValue = AccessTools.Field(typeof(Dialog_Slider), "curValue");
    private static bool applying;
    private static Game? game;

    // Номера окон у всех одинаковы, пока все исполняют одни и те же команды одной игры. Новая игра (загрузка
    // общего снимка — у всех сразу) — реестр с нуля.
    private static void EnsureGame()
    {
        if (!ReferenceEquals(game, Current.Game))
        {
            game = Current.Game;
            entries.Clear();
            nextSerial.Clear();
        }
    }

    public static IEnumerable<Entry> Open => entries.Values.Where(e => !e.closed);

    private static FieldInfo? TransferablesFieldOf(Window window)
    {
        for (Type? t = window.GetType(); t != null && t != typeof(Window); t = t.BaseType)
        {
            FieldInfo? f = t.GetField("transferables", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null && f.FieldType == typeof(List<TransferableOneWay>))
            {
                return f;
            }
        }
        return null;
    }

    /// <summary>
    /// Окно-сообщение без действий (только «OK», например примечание «постройка поверх руды») синхронизировать нечем.
    /// Раньше оно становилось общим у остальных, а у автора (открывшего его из интерфейса, мимо команды) — нет:
    /// автор не присылал «закрыто», и приглашение «в общее окно» висело у остальных до перезагрузки (жалоба 03.12).
    /// </summary>
    private static bool Supported(Window window) =>
        (window is Dialog_MessageBox box && HasAnyAction(box)) || window is Dialog_Slider || window is Dialog_Trade || TransferablesFieldOf(window) != null;

    private static bool HasAnyAction(Dialog_MessageBox box) =>
        box.buttonAAction != null || box.buttonBAction != null || box.buttonCAction != null || box.acceptAction != null || box.cancelAction != null;

    /// <summary>
    /// Из VirtualUi.OnWindowAdd при исполнении команды. null — окно не из общих (как раньше); иначе — показывать ли его здесь.
    /// </summary>
    public static bool? Register(Window window)
    {
        if (!CommandBus.Executing || !LockstepClient.InSession || !Supported(window))
        {
            return null;
        }
        return Add(window, CommandBus.CurrentPlayerId);
    }

    /// <summary>
    /// Окно торговли, открытое в тике (колонист дошёл до торговца): у всех под одним номером. Автор — кто отдал
    /// приказ (0 — неизвестно, тогда окно видно всем). Возвращает, показывать ли окно здесь.
    /// </summary>
    public static bool RegisterTickTrade(Window window, int author)
    {
        if (!LockstepClient.InSession)
        {
            return true;
        }
        return Add(window, author) || author == 0;
    }

    private static bool Add(Window window, int author)
    {
        EnsureGame();
        int serial = (nextSerial.TryGetValue(author, out int s) ? s : 0) + 1;
        nextSerial[author] = serial;
        Entry e = new Entry
        {
            author = author,
            serial = serial,
            window = window,
            mapId = MapRandContext.Current?.uniqueID ?? -1,
            transferablesField = TransferablesFieldOf(window),
            trader = window is Dialog_Trade ? TradeSession.trader : null,
            invitable = !(window is Dialog_Slider),
        };
        if (window is Dialog_MessageBox box)
        {
            e.buttons[0] = box.buttonAAction;
            e.buttons[1] = box.buttonBAction;
            e.buttons[2] = box.buttonCAction;
            e.buttons[3] = box.acceptAction;
            e.buttons[4] = box.cancelAction;
            // Кнопка у любого, кто видит окно, уходит командой; у всех исполняется действие кнопки своего окна.
            if (box.buttonAAction != null) box.buttonAAction = () => SendButton(e, 0);
            if (box.buttonBAction != null) box.buttonBAction = () => SendButton(e, 1);
            if (box.buttonCAction != null) box.buttonCAction = () => SendButton(e, 2);
            if (box.acceptAction != null) box.acceptAction = () => SendButton(e, 3);
            if (box.cancelAction != null) box.cancelAction = () => SendButton(e, 4);
        }
        else if (window is Dialog_Slider slider)
        {
            e.slider = (Action<int>?)SliderAction.GetValue(slider);
            SliderAction.SetValue(slider, (Action<int>)(v => SendSlider(e, v)));
        }
        entries[(author, serial)] = e;
        bool own = author == LockstepClient.PlayerId || author == 0;
        e.shownHere = own;
        TestAutomation.Note($"shared window: {WindowName(window)} #{author}.{serial} opened by player {author}{(own ? " (here)" : e.invitable ? ", can join" : ", author only")}");
        return own;
    }

    /// <summary>Присоединиться: показать окно здесь, с уже выбранными количествами.</summary>
    public static void Join(Entry e)
    {
        if (e.closed || e.shownHere)
        {
            return;
        }
        if (e.window is Dialog_Trade && (TradeSession.deal == null || !ReferenceEquals(TradeSession.trader, e.trader)))
        {
            // Торговая сессия у клиента одна: её заняла другая торговля (своя) — к этой уже не присоединиться.
            Messages.Message("RWMLWC: эта торговля уже недоступна здесь — откройте торговлю сами", MessageTypeDefOf.RejectInput, false);
            e.dismissed = true;
            return;
        }
        e.shownHere = true;
        Find.WindowStack.Add(e.window);
        ApplyCounts(e);
        TestAutomation.Note($"shared window: joined {WindowName(e.window)} #{e.author}.{e.serial}");
    }

    // ---------- отправка ----------

    private static PacketWriter Begin(Entry e, byte op)
    {
        Map? map = Find.CurrentMap ?? (Find.Maps.Count > 0 ? Find.Maps[0] : null); // карт может не быть (все в караванах)
        PacketWriter w = CommandBus.Begin(map);
        w.WriteByte(op);
        w.WriteInt32(e.author);
        w.WriteInt32(e.serial);
        return w;
    }

    private static void Send(PacketWriter w) =>
        LockstepClient.SendCommand(ProtocolIds.WorldMapId, CommandKinds.WorldAction, PermissionLevel.Full, w.ToArray());

    private static void SendButton(Entry e, int which)
    {
        PacketWriter w = Begin(e, OpButton);
        w.WriteInt32(which);
        Send(w);
    }

    private static void SendSlider(Entry e, int value)
    {
        PacketWriter w = Begin(e, OpSlider);
        w.WriteInt32(value);
        Send(w);
    }

    /// <summary>Из сеттера количества: окно общее и видно здесь — значение уходит всем.</summary>
    internal static void OnCountSet(TransferableOneWay t, int value)
    {
        if (applying || CommandBus.Executing || !LockstepClient.InSession || !t.HasAnyThing || value == t.CountToTransfer)
        {
            return;
        }
        foreach (Entry e in entries.Values)
        {
            if (e.closed || !e.shownHere || e.Transferables is not List<TransferableOneWay> list || !list.Contains(t))
            {
                continue;
            }
            PacketWriter w = Begin(e, OpCount);
            w.WriteInt32(t.AnyThing.thingIDNumber);
            w.WriteInt32(value);
            Send(w);
            return;
        }
    }

    /// <summary>Из сеттера количества в окне торговли: окно общее и видно здесь — значение уходит всем.</summary>
    internal static void OnTradeCountSet(Tradeable t, int value)
    {
        if (applying || CommandBus.Executing || MapRandContext.InTick || !LockstepClient.InSession || t.IsCurrency
            || !t.HasAnyThing || value == t.CountToTransfer || TradeSession.deal == null)
        {
            return;
        }
        foreach (Entry e in entries.Values)
        {
            if (e.closed || !e.shownHere || !(e.window is Dialog_Trade) || !ReferenceEquals(e.trader, TradeSession.trader)
                || !TradeSession.deal.AllTradeables.Contains(t))
            {
                continue;
            }
            PacketWriter w = Begin(e, OpCount);
            w.WriteInt32(t.AnyThing.thingIDNumber);
            w.WriteInt32(value);
            Send(w);
            return;
        }
    }

    /// <summary>Сделка с этим торговцем исполнена командой: окна этой торговли закрываются у всех.</summary>
    public static void CloseTrade(ITrader trader)
    {
        CloseMatching(w => w is Dialog_Trade && entries.Values.Any(e => ReferenceEquals(e.window, w) && ReferenceEquals(e.trader, trader)));
    }

    /// <summary>Из Window.PostClose: автор закрыл — у всех; присоединившийся — только у себя.</summary>
    internal static void OnClosed(Window window)
    {
        if (CommandBus.Executing)
        {
            return;
        }
        foreach (Entry e in entries.Values)
        {
            if (!ReferenceEquals(e.window, window) || e.closed)
            {
                continue;
            }
            e.shownHere = false;
            e.dismissed = true;
            if (e.author == LockstepClient.PlayerId)
            {
                Send(Begin(e, OpClose));
            }
            return;
        }
    }

    // ---------- исполнение (у всех, в общем порядке) ----------

    public static void Execute(byte op, ref PacketReader r)
    {
        EnsureGame();
        int author = r.ReadInt32();
        int serial = r.ReadInt32();
        entries.TryGetValue((author, serial), out Entry? e);
        switch (op)
        {
            case OpCount:
                {
                    int thingId = r.ReadInt32();
                    int value = r.ReadInt32();
                    if (e == null || e.closed) return;
                    e.counts[thingId] = value;
                    ApplyCounts(e);
                    break;
                }
            case OpButton:
                {
                    int which = r.ReadInt32();
                    if (e == null || e.closed || which < 0 || which >= e.buttons.Length) return;
                    Close(e);
                    Run(e, () => e.buttons[which]?.Invoke());
                    TestAutomation.Note($"shared window: button {which} of #{author}.{serial} pressed by player {CommandBus.CurrentPlayerId}");
                    break;
                }
            case OpSlider:
                {
                    int value = r.ReadInt32();
                    if (e == null || e.closed) return;
                    Close(e);
                    Run(e, () => e.slider?.Invoke(value));
                    TestAutomation.Note($"shared window: slider #{author}.{serial} = {value} by player {CommandBus.CurrentPlayerId}");
                    break;
                }
            case OpClose:
                if (e == null || e.closed) return;
                Close(e);
                TestAutomation.Note($"shared window: #{author}.{serial} closed by player {CommandBus.CurrentPlayerId}");
                break;
        }
    }

    // Действие кнопки — в обстановке, где окно открылось: Rand и номера вещей карты (или глобальные).
    private static void Run(Entry e, Action action)
    {
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == e.mapId);
        MapRandContext.Enter(map);
        action();
    }

    private static void Close(Entry e)
    {
        e.closed = true;
        entries.Remove((e.author, e.serial)); // иначе запись держала бы окно со списками вещей до конца игры
        if (e.shownHere)
        {
            e.shownHere = false;
            applying = true;
            try
            {
                Find.WindowStack.TryRemove(e.window, doCloseSound: false);
            }
            finally
            {
                applying = false;
            }
        }
    }

    private static void ApplyCounts(Entry e)
    {
        if (e.window is Dialog_Trade)
        {
            ApplyTradeCounts(e);
            return;
        }
        if (e.Transferables is not List<TransferableOneWay> list)
        {
            return;
        }
        applying = true;
        try
        {
            foreach (KeyValuePair<int, int> kv in e.counts)
            {
                TransferableOneWay? t = list.FirstOrDefault(x => x.things.Any(th => th.thingIDNumber == kv.Key));
                if (t != null && t.CountToTransfer != kv.Value && t.CanAdjustTo(kv.Value).Accepted)
                {
                    t.AdjustTo(kv.Value);
                }
            }
        }
        finally
        {
            applying = false;
        }
    }

    private static void ApplyTradeCounts(Entry e)
    {
        TradeDeal? deal = TradeSession.deal;
        if (deal == null || !ReferenceEquals(TradeSession.trader, e.trader) || e.counts.Count == 0)
        {
            return;
        }
        applying = true;
        try
        {
            foreach (KeyValuePair<int, int> kv in e.counts)
            {
                Tradeable? t = deal.AllTradeables.FirstOrDefault(x => !x.IsCurrency
                    && (x.thingsColony.Any(th => th.thingIDNumber == kv.Key) || x.thingsTrader.Any(th => th.thingIDNumber == kv.Key)));
                if (t != null && t.CountToTransfer != kv.Value)
                {
                    t.ForceTo(kv.Value);
                }
            }
            deal.UpdateCurrencyCount();
        }
        finally
        {
            applying = false;
        }
    }

    internal static bool Applying => applying;

    /// <summary>
    /// Действие окна исполнено командой (караван разделён, сформирован…): окно закрывается у всех, кто его видит.
    /// Вызывается при исполнении — у всех клиентов.
    /// </summary>
    public static void CloseMatching(Func<Window, bool> match)
    {
        EnsureGame();
        foreach (Entry e in entries.Values.ToList())
        {
            if (!e.closed && match(e.window))
            {
                Close(e);
                TestAutomation.Note($"shared window: #{e.author}.{e.serial} closed — its action was executed");
            }
        }
    }

    /// <summary>Сбросить при выходе из сессии/загрузке снимка.</summary>
    public static void Reset()
    {
        entries.Clear();
        nextSerial.Clear();
    }

    public static string WindowName(Window w) => w switch
    {
        RimWorld.Planet.Dialog_SplitCaravan => "Разделить караван",
        Dialog_FormCaravan => "Караван",
        Dialog_MessageBox => "Подтверждение",
        Dialog_Slider => "Количество",
        Dialog_Trade => "Торговля",
        _ => w.GetType().Name,
    };

    /// <summary>Раз в кадр: приглашения в чужие окна.</summary>
    public static void Frame()
    {
        if (!LockstepClient.InSession || Current.Game == null)
        {
            return;
        }
        EnsureGame();
        bool any = Open.Any(e => e.invitable && !e.shownHere && !e.dismissed && e.author != LockstepClient.PlayerId);
        // Приглашение ждёт за кнопкой уведомлений RWMLWC, а не открывается само. Открыто или закрыто игроком —
        // колокольчик убирается (раньше оставался при открытом приглашении и возвращался после крестика).
        if (any && !Find.WindowStack.IsOpen<Dialog_SharedInvite>())
        {
            RWMLWC.Client.SessionView.ModNotifications.Post("shared", "Приглашение в общее окно", () => new Dialog_SharedInvite());
        }
        else
        {
            RWMLWC.Client.SessionView.ModNotifications.Remove("shared");
        }
    }
}

/// <summary>Небольшое окно-приглашение: «Игрок X открыл окно … — Присоединиться».</summary>
public sealed class Dialog_SharedInvite : RWMLWC.Client.SessionView.ModWindow
{
    public override Vector2 InitialSize => new Vector2(420f, 120f);

    public Dialog_SharedInvite()
    {
        layer = WindowLayer.GameUI;
        preventCameraMotion = false;
        absorbInputAroundWindow = false;
        closeOnClickedOutside = false;
        doCloseX = true;
        draggable = true;
    }

    protected override void SetInitialSizeAndPosition()
    {
        windowRect = new Rect((UI.screenWidth - InitialSize.x) / 2f, 60f, InitialSize.x, InitialSize.y);
    }

    public override void PostClose()
    {
        base.PostClose();
        // Закрыл приглашение — эти окна больше не зовут (новые — позовут).
        foreach (SharedWindows.Entry e in SharedWindows.Open.Where(e => e.invitable && !e.shownHere && e.author != LockstepClient.PlayerId)) e.dismissed = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        List<SharedWindows.Entry> invites = SharedWindows.Open.Where(e => e.invitable && !e.shownHere && e.author != LockstepClient.PlayerId).ToList();
        if (invites.Count == 0)
        {
            Close(false);
            return;
        }
        float y = inRect.y;
        foreach (SharedWindows.Entry e in invites.Take(3))
        {
            Widgets.Label(new Rect(inRect.x, y + 4f, inRect.width - 150f, 26f),
                $"{RWMLWC.Client.SessionView.SessionUi.NameOf(e.author)}: «{e.Title}»");
            if (Widgets.ButtonText(new Rect(inRect.xMax - 140f, y, 140f, 28f), "Присоединиться"))
            {
                SharedWindows.Join(e);
            }
            y += 32f;
        }
    }
}

[HarmonyPatch(typeof(TransferableOneWay), nameof(TransferableOneWay.CountToTransfer), MethodType.Setter)]
internal static class Patch_TransferableOneWay_CountToTransfer
{
    private static void Prefix(TransferableOneWay __instance, int value)
    {
        SharedWindows.OnCountSet(__instance, value);
    }
}

[HarmonyPatch(typeof(Tradeable), nameof(Tradeable.CountToTransfer), MethodType.Setter)]
internal static class Patch_Tradeable_CountToTransfer
{
    private static void Prefix(Tradeable __instance, int value)
    {
        SharedWindows.OnTradeCountSet(__instance, value);
    }
}

[HarmonyPatch(typeof(WindowStack), nameof(WindowStack.TryRemove), new[] { typeof(Window), typeof(bool) })]
internal static class Patch_WindowStack_TryRemove_Shared
{
    private static void Postfix(Window window, bool __result)
    {
        if (__result && !SharedWindows.Applying)
        {
            SharedWindows.OnClosed(window);
        }
    }
}
