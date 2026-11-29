using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Общий вид интерфейса RWMLWC: полупрозрачный тёмный фон с тонкой рамкой. Прозрачность — личная настройка
/// (ui_opacity в RWMLWC/ui.txt, ползунок в панели RWMLWC).
/// </summary>
public static class ModStyle
{
    public const float DefaultOpacity = 0.6f;
    private static float? _opacity;

    private static string PathOnDisk => System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "ui.txt");

    /// <summary>Непрозрачность фона окон и панели: 0.2 — почти прозрачный, 1 — сплошной.</summary>
    public static float Opacity
    {
        get
        {
            if (_opacity == null)
            {
                _opacity = DefaultOpacity;
                try
                {
                    if (System.IO.File.Exists(PathOnDisk))
                    {
                        _opacity = (float)RWMLWC.Server.SettingsFile.LoadOrCreate(PathOnDisk, "").GetDouble("ui_opacity", DefaultOpacity, 0.2, 1.0);
                    }
                }
                catch (Exception)
                {
                }
            }
            return _opacity.Value;
        }
        set => _opacity = Mathf.Clamp(value, 0.2f, 1f);
    }

    public static void DrawBackground(Rect rect, float? opacity = null)
    {
        Widgets.DrawBoxSolid(rect, new Color(0.07f, 0.08f, 0.09f, opacity ?? Opacity));
        GUI.color = new Color(1f, 1f, 1f, 0.18f);
        Widgets.DrawBox(rect);
        GUI.color = Color.white;
    }
}

/// <summary>Рисование окна RimWorld с фоном <see cref="ModStyle"/>; остальное — как у игры.</summary>
public sealed class ModWindowDrawing : IWindowDrawing
{
    public static readonly ModWindowDrawing Instance = new ModWindowDrawing();
    private readonly DefaultWindowDrawing _default = new DefaultWindowDrawing();

    public GUIStyle EmptyStyle => _default.EmptyStyle;
    public void DoWindowBackground(Rect rect) =>
        ModStyle.DrawBackground(rect, (Find.WindowStack?.currentlyDrawnWindow as ModWindow)?.BackgroundOpacity);
    public bool DoCloseButton(Rect rect, string text) => _default.DoCloseButton(rect, text);
    public bool DoClostButtonSmall(Rect rect) => _default.DoClostButtonSmall(rect);
    public void BeginGroup(Rect rect) => _default.BeginGroup(rect);
    public void EndGroup() => _default.EndGroup();
    public void DoGrayOut(Rect rect) => _default.DoGrayOut(rect);
}

/// <summary>
/// Окно RWMLWC: полупрозрачный фон без тени, поля меньше игровых. <see cref="FitHeight"/> — высота по содержимому
/// (без пустого места снизу), не больше InitialSize.
/// </summary>
public abstract class ModWindow : Window
{
    protected ModWindow() : base(ModWindowDrawing.Instance)
    {
        drawShadow = false;
    }

    protected override float Margin => 12f;

    /// <summary>Непрозрачность фона этого окна; по умолчанию — общая настройка (ползунок в панели).</summary>
    public virtual float? BackgroundOpacity => null;

    /// <summary>Вызывать в конце DoWindowContents: нижний край занятого места (в координатах inRect).</summary>
    protected void FitHeight(float usedBottom)
    {
        if (Event.current.type != EventType.Repaint)
        {
            return;
        }
        float want = Mathf.Clamp(Mathf.Ceil(usedBottom + Margin * 2f), 60f, InitialSize.y);
        if (Mathf.Abs(want - windowRect.height) > 1f)
        {
            windowRect.y += (windowRect.height - want) / 2f;
            windowRect.height = want;
        }
    }
}

/// <summary>Небольшое окно-сообщение RWMLWC вместо Dialog_MessageBox: заголовок, текст, до двух кнопок.</summary>
public sealed class Dialog_ModMessage : ModWindow
{
    private readonly string _title;
    private readonly string _text;
    private readonly string? _okLabel;
    private readonly Action? _ok;

    public override Vector2 InitialSize => new Vector2(460f, 600f);

    public Dialog_ModMessage(string title, string text, string? okLabel = null, Action? ok = null)
    {
        _title = title;
        _text = text;
        _okLabel = okLabel;
        _ok = ok;
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = false;
        closeOnClickedOutside = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width - 24f, 30f), _title);
        Text.Font = GameFont.Small;
        float y = inRect.y + 34f;
        float h = Text.CalcHeight(_text, inRect.width);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, h), _text);
        y += h + 10f;
        if (_okLabel != null && Widgets.ButtonText(new Rect(inRect.x, y, 200f, 30f), _okLabel))
        {
            Close();
            _ok?.Invoke();
        }
        if (Widgets.ButtonText(new Rect(inRect.xMax - 120f, y, 120f, 30f), _okLabel != null ? "Позже" : "Понятно"))
        {
            Close();
        }
        FitHeight(y + 30f);
    }
}

/// <summary>
/// Уведомления RWMLWC: окна, которые раньше открывались сами (выбор цвета, колонии, приглашение в общее окно,
/// перезапуск после настроек модов), теперь ждут за кнопкой у левого края; кнопка горит, пока есть непросмотренные.
/// </summary>
public static class ModNotifications
{
    public sealed class Entry
    {
        public Entry(string key, string title, Func<Window> open)
        {
            Key = key;
            Title = title;
            Open = open;
        }

        public string Key { get; }
        public string Title { get; set; }
        public Func<Window> Open { get; set; }
        public bool Seen { get; set; }
        public float PostedAt { get; set; }
    }

    private static readonly List<Entry> Items = new List<Entry>();

    public static IReadOnlyList<Entry> All => Items;
    public static int Unseen => Items.Count(e => !e.Seen);

    /// <summary>Добавить или обновить уведомление с этим ключом (повторный вызов с тем же ключом не дублирует).</summary>
    public static void Post(string key, string title, Func<Window> open)
    {
        Entry? e = Items.FirstOrDefault(x => x.Key == key);
        if (e != null)
        {
            e.Title = title;
            e.Open = open;
            return;
        }
        Items.Add(new Entry(key, title, open) { PostedAt = Time.realtimeSinceStartup });
        if (Current.ProgramState == ProgramState.Playing)
        {
            RimWorld.SoundDefOf.Tick_High.PlayOneShotOnCamera();
        }
    }

    public static bool Has(string key) => Items.Any(e => e.Key == key);

    public static void Remove(string key) => Items.RemoveAll(e => e.Key == key);

    public static void Clear() => Items.Clear();

    /// <summary>Открыть окно уведомления; уведомление уходит из списка (если нужно снова — его опубликуют заново).</summary>
    public static void OpenEntry(Entry e)
    {
        Items.Remove(e);
        try
        {
            Find.WindowStack.Add(e.Open());
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] уведомление «" + e.Title + "»: " + ex);
        }
    }
}
