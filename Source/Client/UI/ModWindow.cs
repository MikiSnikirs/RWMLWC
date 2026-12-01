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
    // 0.92: прозрачность 0.22 (при 0.78) уменьшена ещё на 60% — фон всё равно казался слишком прозрачным.
    public const float DefaultOpacity = 0.92f;
    private const float OldDefaultOpacity = 0.6f, PrevDefaultOpacity = 0.78f;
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
                        RWMLWC.Server.SettingsFile f = RWMLWC.Server.SettingsFile.LoadOrCreate(PathOnDisk, "");
                        _opacity = (float)f.GetDouble("ui_opacity", DefaultOpacity, 0.2, 1.0);
                        // Файл записан до смены значения по умолчанию и там прежнее значение по умолчанию — берём новое.
                        int v = f.GetInt("ui_opacity_v", 1, 1, 100);
                        if ((v < 2 && Mathf.Abs(_opacity.Value - OldDefaultOpacity) < 0.005f) || (v < 3 && Mathf.Abs(_opacity.Value - PrevDefaultOpacity) < 0.005f))
                            _opacity = DefaultOpacity;
                        _blur = f.GetInt("ui_blur", 0, 0, 1) == 1;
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

    /// <summary>Размытие под фоном (карта без интерфейса из камеры-двойника, см. <see cref="BlurBackdrop"/>).</summary>
    public static bool Blur
    {
        get { _ = Opacity; return _blur; }
        set => _blur = value;
    }

    private static bool _blur = false; // прототип: под окнами блочно (Waylith растягивает текстуру без сглаживания) — по умолчанию выключено

    /// <param name="screenRect">Где фон на экране (для окна — windowRect); null — сам rect уже экранный.</param>
    public static void DrawBackground(Rect rect, float? opacity = null, Rect? screenRect = null)
    {
        float a = opacity ?? Opacity;
        if (Blur && BlurBackdrop.TryGet(out Texture tex))
        {
            Rect s = screenRect ?? rect;
            // В текстуре камеры ось Y снизу вверх; координаты интерфейса — сверху вниз.
            Rect uv = new Rect(s.x / UI.screenWidth, 1f - s.yMax / UI.screenHeight, s.width / UI.screenWidth, s.height / UI.screenHeight);
            GUI.DrawTextureWithTexCoords(rect, tex, uv);
            a = Mathf.Min(a, 0.55f); // под размытой картой — светлее, иначе размытие не видно
        }
        Widgets.DrawBoxSolid(rect, new Color(0.07f, 0.08f, 0.09f, a));
        GUI.color = new Color(1f, 1f, 1f, 0.18f);
        Widgets.DrawBox(rect);
        GUI.color = Color.white;
    }
}

/// <summary>
/// Размытый фон: камера-двойник основной камеры рисует карту — без интерфейса — в текстуру в 1/8 размера
/// экрана; растянутая обратно с билинейной фильтрацией, она даёт мягкое размытие. Захват экрана не годится: в
/// Waylith он копирует готовый кадр вместе с интерфейсом (под окном было бы размытое само окно). Камера включена,
/// только пока фон кто-то рисует (последние 3 кадра).
/// </summary>
public static class BlurBackdrop
{
    private static Camera? cam;
    private static RenderTexture? rt;
    private static int lastUsed = -100;
    private static int renderedFrame = -1;

    public static bool TryGet(out Texture tex)
    {
        tex = null!;
        Camera? main = Find.Camera;
        if (main == null || Find.CurrentMap == null || RimWorld.Planet.WorldRendererUtility.WorldSelected)
        {
            return false;
        }
        lastUsed = Time.frameCount;
        int w = Mathf.Max(48, Screen.width / 8), h = Mathf.Max(27, Screen.height / 8);
        if (rt == null || rt.width != w || rt.height != h)
        {
            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
            }
            rt = new RenderTexture(w, h, 16) { filterMode = FilterMode.Bilinear };
        }
        if (cam == null)
        {
            GameObject go = new GameObject("RWMLWC_BlurCamera");
            UnityEngine.Object.DontDestroyOnLoad(go);
            cam = go.AddComponent<Camera>();
        }
        if (renderedFrame != Time.frameCount)
        {
            renderedFrame = Time.frameCount;
            cam.CopyFrom(main);
            cam.targetTexture = rt;
            cam.enabled = false; // автоматически Waylith камеры в текстуру не рисует — рисуем сами, раз в кадр
            cam.Render();
        }
        tex = rt;
        return true;
    }

    /// <summary>Каждый кадр: выключить камеру, если фон давно не рисовали.</summary>
    public static void Frame()
    {
        if (cam != null && cam.enabled && Time.frameCount - lastUsed > 3)
        {
            cam.enabled = false;
        }
    }
}

/// <summary>Рисование окна RimWorld с фоном <see cref="ModStyle"/>; остальное — как у игры.</summary>
public sealed class ModWindowDrawing : IWindowDrawing
{
    public static readonly ModWindowDrawing Instance = new ModWindowDrawing();
    private readonly DefaultWindowDrawing _default = new DefaultWindowDrawing();

    public GUIStyle EmptyStyle => _default.EmptyStyle;
    public void DoWindowBackground(Rect rect)
    {
        Window? w = Find.WindowStack?.currentlyDrawnWindow;
        ModStyle.DrawBackground(rect, (w as ModWindow)?.BackgroundOpacity, w?.windowRect);
    }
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
