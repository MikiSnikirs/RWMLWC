using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Совместимость модов с RWMLWC (просьба владельца 29.11): уровни 0–5 и отметка первичной проверки из
/// <c>Mod/ModRatings.tsv</c>. Кнопка — на экране модов игры, рядом с «Сохранить изменения».
/// 0 не проверен; 1 ломает мультиплеер / нельзя починить; 2 вызывает десинк / сложно починить;
/// 3 может быть пофикшен / десинк при определённых условиях; 4 в основном работает / случайный десинк;
/// 5 идеально работает / починенный.
/// </summary>
public static class ModRatings
{
    public sealed class Entry
    {
        public int Level;
        public bool Primary;
        public string Note = "";
    }

    public static readonly string[] LevelNames =
    {
        "не проверен",
        "ломает мультиплеер / нельзя починить",
        "вызывает десинк / сложно починить",
        "может быть пофикшен / десинк при определённых условиях",
        "в основном работает / случайный десинк",
        "идеально работает / починенный",
    };

    public static readonly Color[] LevelColors =
    {
        new Color(0.55f, 0.55f, 0.55f),
        new Color(0.85f, 0.2f, 0.2f),
        new Color(0.95f, 0.45f, 0.15f),
        new Color(0.95f, 0.8f, 0.2f),
        new Color(0.55f, 0.8f, 0.3f),
        new Color(0.25f, 0.75f, 0.95f),
    };

    private static Dictionary<string, Entry>? table;

    public static Dictionary<string, Entry> Table => table ??= Load();

    /// <summary>Встроенные части игры и сам RWMLWC в таблице не оцениваются.</summary>
    public static bool IsBase(string packageId) =>
        packageId == "brrainz.harmony" || packageId == "mikisnikirs.rwmlwc" || packageId.StartsWith("ludeon.rimworld", StringComparison.Ordinal);

    public static Entry For(string packageId) =>
        Table.TryGetValue(packageId.ToLowerInvariant(), out Entry? e) ? e : new Entry();

    private static Dictionary<string, Entry> Load()
    {
        Dictionary<string, Entry> d = new Dictionary<string, Entry>();
        try
        {
            ModContentPack? us = LoadedModManager.RunningModsListForReading.FirstOrDefault(m => m.PackageId == "mikisnikirs.rwmlwc");
            string? path = us == null ? null : Path.Combine(us.RootDir, "ModRatings.tsv");
            if (path == null || !File.Exists(path))
            {
                return d;
            }
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }
                string[] p = line.Split('\t');
                if (p.Length < 3 || !int.TryParse(p[1], out int level))
                {
                    continue;
                }
                d[p[0].Trim().ToLowerInvariant()] = new Entry { Level = Mathf.Clamp(level, 0, 5), Primary = p[2].Trim() == "1", Note = p.Length > 3 ? p[3] : "" };
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] таблица совместимости модов не прочитана: " + ex.Message);
        }
        return d;
    }
}

/// <summary>Окно «Совместимость модов с RWMLWC»: включённые моды с уровнем, первичной проверкой и примечанием.</summary>
public sealed class Dialog_ModRatings : ModWindow
{
    private Vector2 scroll;
    private int filter = -1;

    // Список, отбор и высоты строк считаются один раз (и при смене фильтра или ширины), а не на каждом событии
    // интерфейса: со сборкой в сотни модов окно иначе тормозило.
    private readonly List<(ModMetaData mod, ModRatings.Entry e)> rated;
    private readonly int[] countByLevel = new int[6];
    private readonly int primaryCount;
    private List<(ModMetaData mod, ModRatings.Entry e)>? shownCache;
    private List<float>? heightCache;
    private int cacheFilter = int.MinValue;
    private float cacheWidth = -1f;

    // Не больше экрана; фон плотный — окно справочное, поверх списка модов полупрозрачность мешает читать.
    public override Vector2 InitialSize => new Vector2(Mathf.Min(860f, UI.screenWidth - 40f), Mathf.Min(640f, UI.screenHeight - 40f));

    public override float? BackgroundOpacity => Mathf.Max(0.92f, ModStyle.Opacity);

    public Dialog_ModRatings()
    {
        doCloseX = true;
        closeOnClickedOutside = true;
        absorbInputAroundWindow = true;
        forcePause = true;
        draggable = true;
        rated = ModsConfig.ActiveModsInLoadOrder.Where(m => !ModRatings.IsBase(m.PackageIdPlayerFacing.ToLowerInvariant()))
            .Select(m => (mod: m, e: ModRatings.For(m.PackageIdPlayerFacing))).ToList();
        foreach (var r in rated)
        {
            countByLevel[r.e.Level]++;
        }
        primaryCount = rated.Count(r => r.e.Primary);
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width - 30f, 30f), "Совместимость включённых модов с RWMLWC");
        Text.Font = GameFont.Small;
        float y = inRect.y + 34f;

        // Шкала и фильтр: щелчок по уровню — показать только его, ещё раз — все.
        float bx = inRect.x;
        for (int l = 5; l >= 0; l--)
        {
            int count = countByLevel[l];
            string label = $"{l} — {ModRatings.LevelNames[l]} ({count})";
            float w = Text.CalcSize(label).x + 30f;
            if (bx + w > inRect.xMax)
            {
                bx = inRect.x;
                y += 26f;
            }
            Rect b = new Rect(bx, y, w, 24f);
            if (filter == l)
            {
                Widgets.DrawBoxSolid(b, new Color(1f, 1f, 1f, 0.12f));
            }
            Widgets.DrawBoxSolid(new Rect(b.x + 4f, b.y + 5f, 14f, 14f), ModRatings.LevelColors[l]);
            Widgets.Label(new Rect(b.x + 22f, b.y + 2f, w - 22f, 24f), label);
            if (Mouse.IsOver(b))
            {
                Widgets.DrawHighlight(b);
            }
            if (Widgets.ButtonInvisible(b))
            {
                filter = filter == l ? -1 : l;
            }
            bx += w + 6f;
        }
        y += 28f;
        int primary = primaryCount;
        Text.Font = GameFont.Tiny;
        GUI.color = new Color(1f, 1f, 1f, 0.75f);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, 34f),
            $"Включено модов: {rated.Count}. Первичную проверку прошли {primary} (✓ — загружался в сессии двух игроков без расхождений). " +
            "Уровень 1–5 — по проверке механик мода (журнал агента B). Щелчок по уровню — фильтр.");
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
        y += 36f;

        Rect outRect = new Rect(inRect.x, y, inRect.width, inRect.yMax - y);
        float rowW = outRect.width - 16f;
        float noteW = rowW - 300f - 60f;
        if (shownCache == null || heightCache == null || cacheFilter != filter || Mathf.Abs(cacheWidth - noteW) > 0.5f)
        {
            cacheFilter = filter;
            cacheWidth = noteW;
            shownCache = rated.Where(r => filter < 0 || r.e.Level == filter)
                .OrderByDescending(r => r.e.Level).ThenByDescending(r => r.e.Primary).ThenBy(r => r.mod.Name).ToList();
            heightCache = shownCache.Select(r => Mathf.Max(24f, Text.CalcHeight(r.e.Note, noteW) + 4f)).ToList();
        }
        var shown = shownCache;
        float h = heightCache.Sum();
        Rect view = new Rect(0f, 0f, rowW, h);
        Widgets.BeginScrollView(outRect, ref scroll, view);
        float cy = 0f;
        int i = 0;
        for (int k = 0; k < shown.Count; k++)
        {
            var r = shown[k];
            float rh = heightCache[k];
            // Рисуются только видимые строки.
            if (cy + rh < scroll.y || cy > scroll.y + outRect.height)
            {
                cy += rh;
                i++;
                continue;
            }
            Rect row = new Rect(0f, cy, rowW, rh);
            if (i++ % 2 == 0)
            {
                Widgets.DrawBoxSolid(row, new Color(1f, 1f, 1f, 0.03f));
            }
            Rect badge = new Rect(2f, cy + 3f, 22f, 18f);
            Widgets.DrawBoxSolid(badge, ModRatings.LevelColors[r.e.Level]);
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.black;
            Widgets.Label(badge, r.e.Level.ToString());
            GUI.color = Color.white;
            Widgets.Label(new Rect(28f, cy, 22f, 24f), r.e.Primary ? "✓" : "");
            Text.Anchor = TextAnchor.UpperLeft;
            Widgets.Label(new Rect(54f, cy + 2f, 300f, rh), r.mod.Name);
            TooltipHandler.TipRegion(new Rect(0f, cy, 354f, rh), $"{r.mod.Name}\n{r.mod.PackageIdPlayerFacing}\nУровень {r.e.Level}: {ModRatings.LevelNames[r.e.Level]}" + (r.e.Primary ? "\nПервичная проверка пройдена" : "\nПервичная проверка не проводилась"));
            GUI.color = new Color(1f, 1f, 1f, 0.8f);
            Widgets.Label(new Rect(360f, cy + 2f, noteW, rh), r.e.Note);
            GUI.color = Color.white;
            cy += rh;
        }
        Widgets.EndScrollView();
    }
}

/// <summary>
/// Кнопка «Совместимость с RWMLWC» на экране модов — слева от «Сохранить изменения». Обрабатывается до окна:
/// в конце DoWindowContents игра ставит невидимую кнопку на всё окно (снять выделение мода), и щелчок до кнопки,
/// нарисованной после, не доходил — работала только подсказка. Ничего другого окно в этом месте не рисует.
/// </summary>
[HarmonyPatch(typeof(Page_ModsConfig), nameof(Page_ModsConfig.DoWindowContents))]
internal static class Patch_PageModsConfig_RatingsButton
{
    private static void Prefix(Rect rect)
    {
        Rect b = new Rect(rect.x + rect.width - 200f - 10f - 230f, rect.y + rect.height - 30f, 230f, 30f);
        if (Widgets.ButtonText(b, "Совместимость с RWMLWC"))
        {
            Find.WindowStack.Add(new Dialog_ModRatings());
        }
        TooltipHandler.TipRegion(b, "Какие из включённых модов проверены с сетевой игрой RWMLWC: уровни 0–5 и первичная проверка.");
    }
}
