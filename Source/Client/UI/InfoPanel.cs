using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Панель RWMLWC слева: вся информация мода в сетевой игре (производительность, сессия, игроки, синхронизация,
/// карты). Открывается кнопкой в ряду справа внизу или клавишей (KeyBindingDef RWMLWC_ToggleInfoPanel, по умолчанию \\).
/// Каждый пункт можно закрепить флажком: закреплённые видны блоком и при закрытой панели; блок перетаскивается
/// мышью. Что закреплено, где блок и открыта ли панель — личная настройка в RWMLWC/ui.txt (не сейв).
/// </summary>
internal static class InfoPanel
{
    private sealed class Item
    {
        public Item(string id, string group, string label, Func<string?> value, string tip)
        {
            Id = id;
            Group = group;
            Label = label;
            Value = value;
            Tip = tip;
        }

        public string Id { get; }
        public string Group { get; }
        public string Label { get; }
        /// <summary>null — пункт сейчас не к месту (например, код подключения не у хоста): не показывается.</summary>
        public Func<string?> Value { get; }
        public string Tip { get; }
    }

    private const float PanelW = 300f, RowH = 20f, LabelW = 128f;

    /// <summary>По умолчанию закреплено то, что показывала прежняя строка состояния.</summary>
    private static readonly string[] DefaultPinned = { "me", "online", "ping", "chat", "alarm" };

    private static readonly List<Item> Items = new List<Item>
    {
        new Item("fps", "Производительность", "FPS", () => Perf.Fps.ToString("0"), "Кадров в секунду."),
        new Item("tps", "Производительность", "TPS", () => Perf.TpsText(), "Игровых тиков в секунду: сейчас / сколько должно быть на этой скорости."),
        new Item("ticktime", "Производительность", "Время тика", () => Perf.TickMs.ToString("0.00", CultureInfo.InvariantCulture) + " мс", "Сколько в среднем длится один игровой тик (за последнюю секунду)."),
        new Item("speed", "Производительность", "Скорость", () => SpeedText(), "Скорость игры. В сессии её задаёт сервер: не выше, чем у самого медленного игрока."),

        new Item("state", "Сессия", "Подключение", () => StateText(), "Состояние подключения к серверу сессии."),
        new Item("me", "Сессия", "Вы", () => $"игрок {LockstepClient.PlayerId} «{SessionUi.NameOf(LockstepClient.PlayerId)}»", "Ваш номер и имя в сессии."),
        new Item("online", "Сессия", "В сети", () => $"{SessionUi.Players.Count(p => p.Online)} из {SessionUi.Players.Count}", "Игроков в сети из всех, кто был в этой сессии."),
        new Item("ping", "Сессия", "Пинг", () => LockstepClient.RoundTripMs >= 0 ? LockstepClient.RoundTripMs + " мс" : "—", "Время ответа сервера сессии."),
        new Item("code", "Сессия", "Код подключения", () => RWMLWC.Client.Net.HostedSession.Running && RWMLWC.Client.Net.HostedSession.DirectCode.Length > 0 ? RWMLWC.Client.Net.HostedSession.DirectCode : null, "Код, по которому друзья подключаются к вашей сессии (только у хоста)."),
        new Item("chat", "Сессия", "Чат", () => SessionUi.Unread > 0 ? SessionUi.Unread + " непрочитанных" : "нет новых", "Сообщения чата, пришедшие при закрытом окне сессии."),
        new Item("alarm", "Сессия", "Тревога", () => AlarmText(), "Тревога на рейд у отошедших игроков и ваш статус «отошёл»."),

        new Item("players", "Игроки", "Игроки", () => PlayersText(), "Все игроки сессии: номер, имя, пинг, отошёл ли, колония."),

        new Item("tick", "Синхронизация", "Тик игры", () => (Find.TickManager?.TicksGame ?? 0).ToString(CultureInfo.InvariantCulture), "Текущий игровой тик."),
        new Item("lead", "Синхронизация", "Запас от сервера", () => Math.Max(0, LockstepClient.TickUpTo - (Find.TickManager?.TicksGame ?? 0)) + " тиков", "Сколько тиков можно сыграть, не дожидаясь сервера. 0 — игра ждёт сервер или других игроков."),
        new Item("desyncs", "Синхронизация", "Расхождения", () => DesyncText(), "Сколько раз игра расходилась между игроками и лечилась общей перезагрузкой."),

        new Item("frozen", "Карты", "В стазисе", () => FrozenText(), "Карты, которые сейчас не тикают: их владельцы не в сети."),
        new Item("absence", "Карты", "Режим отсутствия", () => Find.CurrentMap == null ? null : AbsenceText(RWMLWC.Client.Maps.AbsenceModes.Get(Find.CurrentMap)), "Что происходит с текущей картой, пока её владельца нет в сети."),
        new Item("sos", "Карты", "Сигналы SOS", () => RWMLWC.Client.Absence.Sos.Received.ToString(CultureInfo.InvariantCulture), "Сколько сигналов SOS пришло за эту игру."),
    };

    private static readonly HashSet<string> Pinned = new HashSet<string>();
    private static bool _loaded;
    private static bool _open;
    private static float? _blockLeft;
    private static float? _blockTop;
    private static bool _dragging;
    private static Vector2 _grab;
    private static Vector2 _scroll;
    private static KeyBindingDef? _key;
    private static bool _opacityDirty;

    private static string PathOnDisk => System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "ui.txt");

    internal static void OnGUI()
    {
        if (SessionUi.StatusLine().Length == 0)
        {
            ModNotifications.Clear(); // уведомления — только этой сессии
            return; // только в сетевой игре
        }
        Load();
        if (Event.current.type == EventType.Repaint)
        {
            Perf.Frame();
            BlurBackdrop.Frame();
        }
        _key ??= DefDatabase<KeyBindingDef>.GetNamedSilentFail("RWMLWC_ToggleInfoPanel");
        // Явно по коду клавиши: у KeyDownEvent при неназначенной клавише (None) срабатывает любое нажатие с keyCode None
        // (ввод символов) — панель закрывалась сама.
        Event ev = Event.current;
        if (_key != null && ev.type == EventType.KeyDown && ev.keyCode != KeyCode.None && ev.keyCode == _key.MainKey)
        {
            Toggle();
            Event.current.Use();
        }
        DrawPinnedBlock();
        DrawPanel();
        DrawNotificationBell();
        UiSelfTest();
        RatingsSelfTest();
        BlurSelfTest();
    }

    private static float _blurAt = -1f;
    private static int _blurFrames;
    private static float _blurFpsSum;
    private static int _blurPhase;

    /// <summary>
    /// Замер размытия (blurtest=1): открыты панель и окно сессии; 20 с без размытия, 20 с с размытием — средние
    /// FPS и время тика в журнал. Затем снимок экрана (для глаз).
    /// </summary>
    private static void BlurSelfTest()
    {
        if (_blurPhase >= 3 || Event.current.type != EventType.Repaint || !RWMLWC.Client.World.CaravanSelfTest.ArmKey("blurtest=1"))
        {
            return;
        }
        float now = Time.realtimeSinceStartup;
        if (_blurAt < 0f)
        {
            _blurAt = now;
            if (!_open) Toggle();
            Find.WindowStack.Add(new Dialog_Session());
            ModStyle.Blur = false;
            return;
        }
        if (now - _blurAt < 5f)
        {
            return; // прогрев
        }
        _blurFrames++;
        _blurFpsSum += Perf.Fps;
        if (now - _blurAt >= 25f && _blurPhase == 0)
        {
            TestAutomation.Note($"blurtest: blur OFF avg fps {(_blurFpsSum / _blurFrames):0.0}, tick {Perf.TickMs:0.00} ms");
            _blurPhase = 1; _blurFrames = 0; _blurFpsSum = 0; ModStyle.Blur = true; _blurAt = now - 5f;
        }
        else if (now - _blurAt >= 25f && _blurPhase == 1)
        {
            TestAutomation.Note($"blurtest: blur ON avg fps {(_blurFpsSum / _blurFrames):0.0}, tick {Perf.TickMs:0.00} ms");
            _blurPhase = 2;
            TestAutomation.Note("blurtest: done");
        }
    }

    private static float _ratingsAt = -1f;
    private static int _ratingsStep;

    /// <summary>Автопрогон (ratingstest=1), для снимков: через 5 с — экран модов, через 10 с — окно совместимости.</summary>
    private static void RatingsSelfTest()
    {
        if (_ratingsStep >= 2 || Event.current.type != EventType.Repaint || !RWMLWC.Client.World.CaravanSelfTest.ArmKey("ratingstest=1"))
        {
            return;
        }
        if (_ratingsAt < 0f)
        {
            _ratingsAt = Time.realtimeSinceStartup;
        }
        float t = Time.realtimeSinceStartup - _ratingsAt;
        if (_ratingsStep == 0 && t > 5f)
        {
            Find.WindowStack.Add(new Page_ModsConfig());
            TestAutomation.Note("ratingstest: mods page");
            _ratingsStep = 1;
        }
        else if (_ratingsStep == 1 && t > 10f)
        {
            Find.WindowStack.Add(new Dialog_ModRatings());
            TestAutomation.Note("ratingstest: ratings window");
            _ratingsStep = 2;
        }
    }

    private static float _sessionSeenAt = -1f;
    private static int _uiStep;

    /// <summary>
    /// Автопрогон (uitest=1), для снимков: 3 с — пробное уведомление; 14 с — панель; 20 с — «Карты и права»;
    /// 26 с — «Отряды»; 32 с — окно первого уведомления.
    /// </summary>
    private static void UiSelfTest()
    {
        if (_uiStep >= 5 || Event.current.type != EventType.Repaint || !RWMLWC.Client.World.CaravanSelfTest.ArmKey("uitest=1"))
        {
            return;
        }
        if (_sessionSeenAt < 0f)
        {
            _sessionSeenAt = Time.realtimeSinceStartup;
        }
        float t = Time.realtimeSinceStartup - _sessionSeenAt;
        float[] at = { 3f, 14f, 20f, 26f, 32f };
        if (t < at[_uiStep])
        {
            return;
        }
        switch (_uiStep)
        {
            case 0:
                ModNotifications.Post("uitest", "Тестовое уведомление RWMLWC", () => new Dialog_ModMessage("Тестовое уведомление", "Так выглядит окно уведомления RWMLWC: полупрозрачный фон, высота по содержимому."));
                break;
            case 1:
                if (!_open) Toggle();
                break;
            case 2:
                Find.WindowStack.Add(new RWMLWC.Client.Maps.Dialog_MapAccess());
                if (LockstepClient.PlayerId == 1 && Find.CurrentMap != null && RWMLWC.Client.Maps.Squads.Component?.squads.Count == 0)
                {
                    RWMLWC.Client.Maps.Squads.Create(Find.CurrentMap, "Тестовый отряд");
                }
                break;
            case 3:
                Find.WindowStack.WindowOfType<RWMLWC.Client.Maps.Dialog_MapAccess>()?.Close(false);
                var squad = RWMLWC.Client.Maps.Squads.Component?.squads.FirstOrDefault();
                if (LockstepClient.PlayerId == 1 && squad != null && Find.CurrentMap != null)
                {
                    RWMLWC.Client.Maps.Squads.AssignPawns(Find.CurrentMap, squad.id, Find.CurrentMap.mapPawns.FreeColonists.Take(2).ToList());
                }
                Find.WindowStack.Add(new RWMLWC.Client.Maps.Dialog_Squads());
                break;
            case 4:
                Find.WindowStack.WindowOfType<RWMLWC.Client.Maps.Dialog_Squads>()?.Close(false);
                if (_open) Toggle();
                if (ModNotifications.All.Count > 0) ModNotifications.OpenEntry(ModNotifications.All[0]);
                break;
        }
        TestAutomation.Note("uitest: step " + _uiStep + " at " + t.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        _uiStep++;
    }

    internal static void Toggle()
    {
        _open = !_open;
        Save();
    }

    // ---------- панель (справа внизу, над кнопками) ----------

    /// <summary>Верх ряда кнопок справа внизу (WidgetRow.FinalY после кнопок RWMLWC); панель встаёт над ним.</summary>
    internal static float ControlsTop = -1f;

    internal static bool IsOpen => _open;

    // Значения панели пересчитываются не чаще 4 раз в секунду: панель рисуется на каждом событии интерфейса
    // (несколько раз за кадр), а часть значений — LINQ по игрокам и картам.
    private static readonly Dictionary<string, string?> valueCache = new Dictionary<string, string?>();
    private static float valueCacheAt = -1f;

    private static string? CachedValue(Item item)
    {
        float now = Time.realtimeSinceStartup;
        if (now - valueCacheAt > 0.25f)
        {
            valueCache.Clear();
            valueCacheAt = now;
        }
        if (!valueCache.TryGetValue(item.Id, out string? v))
        {
            v = SafeValue(item);
            valueCache[item.Id] = v;
        }
        return v;
    }

    private static void DrawPanel()
    {
        if (!_open)
        {
            return;
        }
        Text.Font = GameFont.Small;
        List<(string? group, Item? item, float height)> rows = new List<(string?, Item?, float)>();
        string? lastGroup = null;
        foreach (Item item in Items)
        {
            string? value = CachedValue(item);
            if (value == null)
            {
                continue;
            }
            if (item.Group != lastGroup)
            {
                rows.Add((item.Group, null, 22f));
                lastGroup = item.Group;
            }
            float h = Mathf.Max(RowH, Text.CalcHeight(value, PanelW - 12f - 24f - LabelW - 16f));
            rows.Add((null, item, h));
        }
        float contentH = rows.Sum(r => r.height) + 8f;
        // Слева: сверху — от 18% высоты экрана, снизу — не ниже кнопок «Проекты»/«Работа» и подписей местности.
        float top = Mathf.Round(UI.screenHeight * 0.18f);
        float panelH = Mathf.Min(contentH + 36f + 26f, UI.screenHeight - top - 110f);
        Rect panel = new Rect(8f, top, PanelW, panelH);

        ModStyle.DrawBackground(panel);
        Rect inner = panel.ContractedBy(6f);
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 24f), "RWMLWC");
        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        Text.Anchor = TextAnchor.UpperRight;
        string keyText = _key != null ? " · " + _key.MainKeyLabel : "";
        Widgets.Label(new Rect(inner.x, inner.y + 4f, inner.width - 22f, 20f), "флажок — закрепить" + keyText);
        Text.Anchor = TextAnchor.UpperLeft;
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
        if (Widgets.CloseButtonFor(panel))
        {
            Toggle();
        }
        // Внизу — прозрачность фона (панель, блок закреплённого и окна мода).
        Rect opacityRow = new Rect(inner.x, inner.yMax - 22f, inner.width, 22f);
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(opacityRow.x, opacityRow.y + 3f, 90f, 20f), "Фон: " + Mathf.RoundToInt(ModStyle.Opacity * 100f) + "%");
        // Размытие под фоном — флажок справа от ползунка.
        Rect blurRect = new Rect(opacityRow.xMax - 96f, opacityRow.y + 1f, 96f, 20f);
        bool blur = ModStyle.Blur;
        Widgets.CheckboxLabeled(blurRect, "Размытие", ref blur, placeCheckboxNearText: true);
        Text.Font = GameFont.Small;
        if (blur != ModStyle.Blur)
        {
            ModStyle.Blur = blur;
            Save();
        }
        TooltipHandler.TipRegion(blurRect, "Размывать карту под фоном панели и окон RWMLWC. Цена — ещё одна отрисовка карты в маленькую текстуру, пока окно открыто.");
        Rect sliderRect = new Rect(opacityRow.x + 92f, opacityRow.y + 6f, opacityRow.width - 96f - 100f, 12f);
        float slid = Widgets.HorizontalSlider(sliderRect, ModStyle.Opacity, 0.2f, 1f, roundTo: 0.05f);
        // Только когда ползунок тянут: сам по себе он возвращает чуть другое значение (0.60 → 0.62).
        if ((_opacityDirty || Mouse.IsOver(sliderRect)) && UnityEngine.Input.GetMouseButton(0) && Mathf.Abs(slid - ModStyle.Opacity) > 0.001f)
        {
            ModStyle.Opacity = slid;
            _opacityDirty = true;
        }
        if (_opacityDirty && !UnityEngine.Input.GetMouseButton(0))
        {
            _opacityDirty = false;
            Save();
        }
        TooltipHandler.TipRegion(opacityRow, "Непрозрачность фона панели, блока закреплённого и окон RWMLWC.");

        Rect outer = new Rect(inner.x, inner.y + 26f, inner.width, inner.height - 26f - 26f);
        Rect view = new Rect(0f, 0f, outer.width - 16f, contentH);
        Widgets.BeginScrollView(outer, ref _scroll, view);
        float y = 0f;
        foreach ((string? group, Item? item, float height) in rows)
        {
            if (group != null)
            {
                GUI.color = new Color(0.75f, 0.85f, 1f);
                Text.Font = GameFont.Tiny;
                Widgets.Label(new Rect(0f, y + 5f, view.width, 18f), group.ToUpperInvariant());
                Text.Font = GameFont.Small;
                GUI.color = new Color(1f, 1f, 1f, 0.25f);
                Widgets.DrawLineHorizontal(0f, y + 20f, view.width);
                GUI.color = Color.white;
            }
            else if (item != null)
            {
                Rect row = new Rect(0f, y, view.width, height);
                if (Mouse.IsOver(row))
                {
                    Widgets.DrawHighlight(row);
                }
                bool pinned = Pinned.Contains(item.Id);
                bool was = pinned;
                // Незакреплённое — пустая рамка, а не красный крестик (это не ошибка, просто не закреплено).
                Rect box = new Rect(0f, y + 1f, 18f, 18f);
                if (!pinned)
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.35f);
                    Widgets.DrawBox(box.ContractedBy(2f));
                    GUI.color = Color.white;
                }
                Widgets.Checkbox(box.position, ref pinned, 18f, texUnchecked: BaseContent.ClearTex);
                if (pinned != was)
                {
                    if (pinned) Pinned.Add(item.Id); else Pinned.Remove(item.Id);
                    Save();
                }
                GUI.color = new Color(1f, 1f, 1f, 0.75f);
                Widgets.Label(new Rect(24f, y, LabelW, height), item.Label);
                GUI.color = Color.white;
                Widgets.Label(new Rect(24f + LabelW, y, view.width - 24f - LabelW, height), CachedValue(item) ?? "");
                TooltipHandler.TipRegion(row, item.Tip + (pinned ? "\n\nЗакреплено: видно и при закрытой панели." : "\n\nФлажок слева — закрепить."));
            }
            y += height;
        }
        Widgets.EndScrollView();

        // Щелчки и колесо над панелью не уходят в карту.
        Event e = Event.current;
        if ((e.type == EventType.MouseDown || e.type == EventType.ScrollWheel) && Mouse.IsOver(panel))
        {
            e.Use();
        }
    }

    // ---------- уведомления (под полоской колонистов) ----------

    private static float _lastPostSeen = -1f;
    private static float _popStart = -100f;

    /// <summary>
    /// Кнопка уведомлений под полоской колонистов. Новое уведомление — «выскок»: кнопка увеличивается и вспыхивает;
    /// пока есть непросмотренные — мигает цветом и пульсирует размером. Щелчок — окно (несколько — список).
    /// </summary>
    private static void DrawNotificationBell()
    {
        IReadOnlyList<ModNotifications.Entry> all = ModNotifications.All;
        if (all.Count == 0)
        {
            return;
        }
        float now = Time.realtimeSinceStartup;
        float newest = all.Max(n => n.PostedAt);
        if (newest > _lastPostSeen)
        {
            _lastPostSeen = newest;
            _popStart = now;
        }
        int unseen = ModNotifications.Unseen;

        // Под полоской колонистов: нижний край портретов + подпись имени.
        float top = 8f;
        ColonistBar? bar = Find.ColonistBar;
        if (bar != null && Find.PlaySettings.showColonistBar && bar.DrawLocs != null && bar.DrawLocs.Count > 0)
        {
            top = bar.DrawLocs.Max(v => v.y) + bar.Size.y + 20f;
        }
        // Новое уведомление — подложка и значок коротко трясутся (0,6 с); непросмотренные — медленная волна
        // размера и яркости подложки (период 2,6 с), значок при этом неподвижен.
        const float baseSize = 30f;
        int grow = 0;
        float shake = 0f;
        float flash = 0f;
        float t = now - _popStart;
        if (t < 0.6f)
        {
            float k = t / 0.6f;
            shake = 4f * Mathf.Sin(t * 45f) * (1f - k);
            flash = 0.5f * (1f - k);
        }
        else if (unseen > 0)
        {
            float wave = 0.5f + 0.5f * Mathf.Sin(now * Mathf.PI * 2f / 2.6f);
            grow = Mathf.RoundToInt(3f * wave);
        }
        // Целые пиксели: дробные края округлялись каждый по-своему, и подложка «дышала» неровно относительно значка.
        // Теперь она растёт ровно на grow пикселей с каждой стороны от центра значка.
        Rect r = new Rect(Mathf.Round(UI.screenWidth / 2f - baseSize / 2f + shake), Mathf.Round(top), baseSize, baseSize);
        Rect bg = r.ExpandedBy(grow);
        if (unseen > 0)
        {
            float glow = 0.72f + 0.28f * (0.5f + 0.5f * Mathf.Sin(now * Mathf.PI * 2f / 2.6f));
            Widgets.DrawBoxSolid(bg, new Color(0.95f, 0.62f, 0.12f, glow));
        }
        else
        {
            Widgets.DrawBoxSolid(bg, new Color(0.07f, 0.08f, 0.09f, Mouse.IsOver(r) ? 0.9f : ModStyle.Opacity));
        }
        if (flash > 0f)
        {
            Widgets.DrawBoxSolid(bg, new Color(1f, 1f, 1f, flash));
        }
        // Подложка 30 (на 25% меньше прежних 40), значок 24 — того же оттенка, что подложка, только темнее (акцент на фоне).
        GUI.color = unseen > 0 ? new Color(0.55f, 0.32f, 0.04f) : new Color(1f, 1f, 1f, 0.85f);
        GUI.DrawTexture(r.ContractedBy(3f), ModTex.Bell);
        GUI.color = Color.white;
        if (Mouse.IsOver(r))
        {
            Widgets.DrawHighlight(r);
        }
        // Число уведомлений — значок в углу (тоже неподвижен).
        Rect badge = new Rect(r.xMax - 8f, r.y - 8f, 16f, 16f);
        Widgets.DrawBoxSolid(badge, new Color(0.75f, 0.1f, 0.1f, 0.95f));
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(badge, all.Count.ToString(CultureInfo.InvariantCulture));
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;

        TooltipHandler.TipRegion(r, "Уведомления RWMLWC — щелчок, чтобы открыть:\n" + string.Join("\n", all.Select(n => "• " + n.Title)));
        if (Widgets.ButtonInvisible(r))
        {
            if (all.Count == 1)
            {
                ModNotifications.OpenEntry(all[0]);
            }
            else
            {
                Find.WindowStack.Add(new FloatMenu(all.ToList().Select(n => new FloatMenuOption(n.Title, () => ModNotifications.OpenEntry(n))).ToList()));
            }
        }
        Event e = Event.current;
        if (e.type == EventType.MouseDown && Mouse.IsOver(r))
        {
            e.Use();
        }
    }

    // ---------- закреплённое ----------

    private static void DrawPinnedBlock()
    {
        List<string> lines = new List<string>();
        foreach (Item item in Items)
        {
            if (!Pinned.Contains(item.Id))
            {
                continue;
            }
            string? value = CachedValue(item);
            if (value != null)
            {
                lines.Add(value.Contains("\n") ? item.Label + ":\n  " + value.Replace("\n", "\n  ") : item.Label + ": " + value);
            }
        }
        if (lines.Count == 0)
        {
            return;
        }
        Text.Font = GameFont.Tiny;
        string text = string.Join("\n", lines);
        Vector2 size = Text.CalcSize(text);
        float w = size.x + 14f, h = size.y + 6f;
        // По умолчанию — где была строка состояния: сверху справа, левее подсказок обучения.
        float left = _blockLeft ?? UI.screenWidth - (8f + 200f + 8f) - w;
        float x = Mathf.Clamp(left, 0f, UI.screenWidth - w);
        float y = Mathf.Clamp(_blockTop ?? 8f, 0f, UI.screenHeight - h);
        Rect r = new Rect(x, y, w, h);

        Event e = Event.current;
        if (e.type == EventType.MouseDown && e.button == 0 && Mouse.IsOver(r))
        {
            _dragging = true;
            _grab = e.mousePosition - r.position;
            e.Use();
        }
        else if (_dragging && e.type == EventType.MouseDrag)
        {
            Vector2 pos = e.mousePosition - _grab;
            _blockLeft = Mathf.Clamp(pos.x, 0f, UI.screenWidth - w);
            _blockTop = Mathf.Clamp(pos.y, 0f, UI.screenHeight - h);
            e.Use();
        }
        else if (_dragging && e.rawType == EventType.MouseUp)
        {
            _dragging = false;
            Save();
            e.Use();
        }

        Widgets.DrawBoxSolid(r, new Color(0.07f, 0.08f, 0.09f, _dragging ? Mathf.Min(1f, ModStyle.Opacity + 0.2f) : ModStyle.Opacity * 0.75f));
        if (Mouse.IsOver(r))
        {
            Widgets.DrawHighlight(r);
        }
        Widgets.Label(new Rect(r.x + 7f, r.y + 3f, r.width - 10f, r.height - 4f), text);
        Text.Font = GameFont.Small;
        TooltipHandler.TipRegion(r, "Закреплённое из панели RWMLWC (кнопка справа внизу). Перетащите мышью, чтобы переместить.");
    }

    // ---------- значения ----------

    private static string? SafeValue(Item item)
    {
        try
        {
            return item.Value();
        }
        catch (Exception)
        {
            return "—";
        }
    }

    private static string StateText()
    {
        switch (LockstepClient.CurrentState)
        {
            case LockstepClient.State.Connecting: return "подключение…";
            case LockstepClient.State.WaitingWelcome: return "ожидание сервера…";
            case LockstepClient.State.InSession: return "в сессии";
            default: return LockstepClient.CurrentState.ToString();
        }
    }

    private static string SpeedText()
    {
        TimeSpeed s = Find.TickManager?.CurTimeSpeed ?? TimeSpeed.Paused;
        return s switch
        {
            TimeSpeed.Paused => "пауза",
            TimeSpeed.Normal => "×1",
            TimeSpeed.Fast => "×2",
            TimeSpeed.Superfast => "×3",
            TimeSpeed.Ultrafast => "×4",
            _ => s.ToString(),
        };
    }

    private static string AlarmText()
    {
        string s = RWMLWC.Client.Absence.IdleAlarm.StatusSuffix().TrimStart(' ', '·').Trim();
        return s.Length == 0 ? "нет" : s;
    }

    private static string PlayersText()
    {
        if (SessionUi.Players.Count == 0)
        {
            return "—";
        }
        return string.Join("\n", SessionUi.Players.Select(p =>
        {
            string state = !p.Online ? "не в сети" : (p.PingMs >= 0 ? p.PingMs + " мс" : "—") + (p.Idle ? ", отошёл" : "")
                + (p.HoldsClock ? ", игра ждёт его" + (p.BehindMs > 0 ? $" (отстаёт на {p.BehindMs} мс)" : "") : p.BehindMs >= 300 ? $", отстаёт на {p.BehindMs} мс" : "");
            string me = p.PlayerId == LockstepClient.PlayerId ? " (вы)" : "";
            string colony = "";
            var colonies = RWMLWC.Client.World.Colonies.Component;
            if (colonies != null)
            {
                RimWorld.Planet.Settlement? own = colonies.OwnedBy(p.PlayerId);
                RimWorld.Planet.Settlement? member = own == null ? colonies.MemberOf(p.PlayerId) : null;
                colony = own != null ? ", колония «" + own.LabelCap + "»" : member != null ? ", соавтор «" + member.LabelCap + "»" : "";
            }
            return $"{p.PlayerId}. {p.Name}{me} — {state}{colony}";
        }));
    }

    private static string DesyncText()
    {
        if (LockstepClient.LastDesyncTick < 0)
        {
            return "не было";
        }
        int ago = Mathf.Max(0, Mathf.RoundToInt(Time.realtimeSinceStartup - LockstepClient.LastDesyncAt));
        string agoText = ago < 60 ? ago + " с назад" : (ago / 60) + " мин назад";
        return $"{LockstepClient.ResyncsStarted}, последнее — тик {LockstepClient.LastDesyncTick} ({agoText})";
    }

    private static string FrozenText()
    {
        List<Map> frozen = Find.Maps.Where(m => MapSimState.For(m)?.frozen == true).ToList();
        if (frozen.Count == 0)
        {
            return "нет";
        }
        return string.Join(", ", frozen.Select(m => m.Parent?.LabelCap ?? ("карта " + m.uniqueID)));
    }

    private static string AbsenceText(RWMLWC.Client.Maps.AbsenceMode mode) => mode switch
    {
        RWMLWC.Client.Maps.AbsenceMode.Stasis => "стазис",
        RWMLWC.Client.Maps.AbsenceMode.Autopilot => "автопилот",
        _ => mode.ToString(),
    };

    // ---------- настройка на диске ----------

    private static void Load()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        foreach (string id in DefaultPinned)
        {
            Pinned.Add(id);
        }
        try
        {
            if (!System.IO.File.Exists(PathOnDisk))
            {
                return;
            }
            RWMLWC.Server.SettingsFile f = RWMLWC.Server.SettingsFile.LoadOrCreate(PathOnDisk, "");
            string? pinned = f.GetString("info_pinned");
            if (pinned != null)
            {
                Pinned.Clear();
                foreach (string id in pinned.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    Pinned.Add(id.Trim());
                }
            }
            if (f.GetString("info_left") != null)
            {
                _blockLeft = (float)f.GetDouble("info_left", 0, 0, 100000);
            }
            if (f.GetString("info_top") != null)
            {
                _blockTop = (float)f.GetDouble("info_top", 8, 0, 100000);
            }
            _open = f.GetInt("info_open", 0, 0, 1) == 1;
        }
        catch (Exception)
        {
        }
    }

    private static void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOnDisk)!);
            List<string> lines = new List<string>
            {
                "# Панель RWMLWC: закреплённые пункты, место их блока (пиксели интерфейса от левого и верхнего края), открыта ли панель.",
                "# Удалите файл, чтобы вернуть всё по умолчанию.",
                "info_pinned = " + string.Join(",", Items.Where(i => Pinned.Contains(i.Id)).Select(i => i.Id)),
                "info_open = " + (_open ? "1" : "0"),
                "ui_opacity = " + ModStyle.Opacity.ToString("0.00", CultureInfo.InvariantCulture),
                "ui_opacity_v = 3",
                "ui_blur = " + (ModStyle.Blur ? "1" : "0"),
            };
            if (_blockLeft.HasValue)
            {
                lines.Add("info_left = " + _blockLeft.Value.ToString("0", CultureInfo.InvariantCulture));
            }
            if (_blockTop.HasValue)
            {
                lines.Add("info_top = " + _blockTop.Value.ToString("0", CultureInfo.InvariantCulture));
            }
            System.IO.File.WriteAllLines(PathOnDisk, lines);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>Замеры для панели: FPS по кадрам интерфейса, TPS и среднее время тика — раз в секунду реального времени.</summary>
internal static class Perf
{
    private static readonly Stopwatch TickWatch = new Stopwatch();
    private static float _windowStart = -1f;
    private static int _frames;
    private static int _ticksAtStart;
    private static double _tickMsSum;
    private static int _tickCount;

    public static float Fps { get; private set; }
    public static float Tps { get; private set; }
    public static float TickMs { get; private set; }

    public static string TpsText()
    {
        TickManager? tm = Find.TickManager;
        if (tm == null || tm.Paused)
        {
            return Tps.ToString("0") + " (пауза)";
        }
        return Tps.ToString("0") + " / " + (60f * tm.TickRateMultiplier).ToString("0");
    }

    public static void Frame()
    {
        float now = Time.realtimeSinceStartup;
        int ticks = Find.TickManager?.TicksGame ?? 0;
        if (_windowStart < 0f)
        {
            _windowStart = now;
            _ticksAtStart = ticks;
            return;
        }
        _frames++;
        float span = now - _windowStart;
        if (span < 1f)
        {
            return;
        }
        Fps = _frames / span;
        Tps = Mathf.Max(0, ticks - _ticksAtStart) / span;
        TickMs = _tickCount > 0 ? (float)(_tickMsSum / _tickCount) : 0f;
        _frames = 0;
        _windowStart = now;
        _ticksAtStart = ticks;
        _tickMsSum = 0;
        _tickCount = 0;
    }

    public static void TickBegin() => TickWatch.Restart();

    public static void TickEnd()
    {
        if (!TickWatch.IsRunning)
        {
            return;
        }
        TickWatch.Stop();
        _tickMsSum += TickWatch.Elapsed.TotalMilliseconds;
        _tickCount++;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
internal static class Patch_TickManager_DoSingleTick_Perf
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix() => Perf.TickBegin();

    [HarmonyPriority(Priority.Last)]
    private static void Finalizer() => Perf.TickEnd();
}

/// <summary>Значки RWMLWC (Mod/Textures/RWMLWC): белые контурные, как игровые переключатели справа внизу.</summary>
[StaticConstructorOnStartup]
internal static class ModTex
{
    public static readonly Texture2D Info = ContentFinder<Texture2D>.Get("RWMLWC/Info");
    public static readonly Texture2D Players = ContentFinder<Texture2D>.Get("RWMLWC/Players");
    public static readonly Texture2D Maps = ContentFinder<Texture2D>.Get("RWMLWC/Maps");
    public static readonly Texture2D Sos = ContentFinder<Texture2D>.Get("RWMLWC/Sos");
    public static readonly Texture2D Bell = ContentFinder<Texture2D>.Get("RWMLWC/Bell");
}

/// <summary>
/// Кнопки RWMLWC в ряду переключателей справа внизу — одним патчем, в постоянном порядке и одного вида:
/// панель, игроки и чат, карты и права, SOS. Раньше их рисовали три разных патча с игровыми картинками разного
/// размера (письмо SOS было крупнее и в рамке).
/// </summary>
[HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
internal static class Patch_PlaySettings_ModButtons
{
    private static void Postfix(WidgetRow row, bool worldView)
    {
        if (row == null || LockstepClient.CurrentState == LockstepClient.State.Off)
        {
            return;
        }
        // Кнопки RWMLWC — с новой строки: одним ровным рядом у правого края, а не в хвосте игрового ряда.
        if (row.FinalX != RowStartX(row))
        {
            NewRow(row);
        }
        if (!worldView && LockstepClient.InSession)
        {
            if (row.ButtonIcon(ModTex.Info, "RWMLWC: панель информации (FPS, TPS, игроки, синхронизация…)", InfoPanel.IsOpen ? new Color(1f, 0.85f, 0.4f) : null))
            {
                InfoPanel.Toggle();
            }
            // ButtonIcon сдвигает ряд на 24 без зазора, а игровые переключатели — на 24 + зазор: без Gap кнопки
            // не попадали в столбцы игровых.
            row.Gap(row.CellGap);
        }
        string tip = "RWMLWC: игроки и чат";
        if (SessionUi.Unread > 0) tip += $" (новых сообщений: {SessionUi.Unread})";
        // Есть непрочитанные — значок жёлтый.
        Color? chatTint = SessionUi.Unread > 0 ? new Color(1f, 0.85f, 0.3f) : null;
        if (ButtonIconTinted(row, ModTex.Players, tip, chatTint))
        {
            Dialog_Session? open = Find.WindowStack.WindowOfType<Dialog_Session>();
            if (open != null) open.Close();
            else Find.WindowStack.Add(new Dialog_Session());
        }
        row.Gap(row.CellGap);
        if (!worldView && LockstepClient.InSession)
        {
            if (row.ButtonIcon(ModTex.Maps, "RWMLWC: карты и права игроков"))
            {
                RWMLWC.Client.Maps.Dialog_MapAccess? open = Find.WindowStack.WindowOfType<RWMLWC.Client.Maps.Dialog_MapAccess>();
                if (open != null) open.Close();
                else Find.WindowStack.Add(new RWMLWC.Client.Maps.Dialog_MapAccess());
            }
            row.Gap(row.CellGap);
        }
        if (LockstepClient.InSession)
        {
            if (row.ButtonIcon(ModTex.Sos, "RWMLWC: SOS — позвать остальных игроков на помощь сюда (туда, куда смотрит камера)"))
            {
                RWMLWC.Client.Absence.Sos.Send();
            }
            row.Gap(row.CellGap);
        }
        InfoPanel.ControlsTop = row.FinalY;
    }

    private static readonly AccessTools.FieldRef<WidgetRow, float> RowStartX = AccessTools.FieldRefAccess<WidgetRow, float>("startX");
    private static readonly Action<WidgetRow> NewRow = AccessTools.MethodDelegate<Action<WidgetRow>>(AccessTools.Method(typeof(WidgetRow), "IncrementY"));

    private static bool ButtonIconTinted(WidgetRow row, Texture2D tex, string tip, Color? tint)
    {
        if (tint == null)
        {
            return row.ButtonIcon(tex, tip);
        }
        Color old = GUI.color;
        GUI.color = tint.Value;
        bool clicked = row.ButtonIcon(tex, tip, tint, null, null, true);
        GUI.color = old;
        return clicked;
    }
}
