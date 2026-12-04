using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка описаний при запуске: ThingDef без класса вещи (thingClass = null). Игра падает на таком при создании
/// мира или загрузке сейва (NullReference в ReadingPolicyDatabase.GenerateStartingPolicies — «ошибка при генерации
/// карты»), не называя виновника. Частая причина — мод стоит в списке выше Core/DLC: его описания наследуют
/// BuildingBase и т. п. из Core, а родитель из мода ниже по списку не находится («Could not find parent node»).
/// Другая — мод указал класс, которого нет (не загрузилась его сборка).
/// Журнал игры и окно в главном меню: список модов, проблемные выделены, куда их переставить; кнопка переставляет.
/// </summary>
[StaticConstructorOnStartup]
internal static class DefSanity
{
    internal sealed class Problem
    {
        public ModContentPack Mod = null!;
        public List<string> Defs = new List<string>();
        public bool AboveOfficial;
    }

    private static List<Problem>? pending;

    static DefSanity()
    {
        var bad = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.thingClass == null).ToList();
        if (bad.Count == 0)
        {
            return;
        }
        Log.Error($"[RWMLWC] описания вещей без класса ({bad.Count}) — игра упадёт при создании или загрузке мира: " +
                  string.Join("; ", bad.Take(40).Select(d => $"{d.defName} ({d.modContentPack?.Name ?? "?"} / {d.modContentPack?.PackageIdPlayerFacing ?? "?"})")));
        int lastOfficial = LastOfficialLoadOrder();
        pending = bad.Where(d => d.modContentPack != null).GroupBy(d => d.modContentPack).Select(g => new Problem
        {
            Mod = g.Key,
            Defs = g.Select(d => d.defName).ToList(),
            AboveOfficial = !g.Key.IsOfficialMod && g.Key.loadOrder < lastOfficial,
        }).ToList();
        if (pending.Count == 0) pending = null;
    }

    internal static int LastOfficialLoadOrder() =>
        LoadedModManager.RunningModsListForReading.Where(m => m.IsOfficialMod).Select(m => m.loadOrder).DefaultIfEmpty(-1).Max();

    /// <summary>Раз в кадр главного меню (список пунктов меню): показать окно, если есть что показать.</summary>
    internal static void EntryFrame()
    {
        // Окно — с первого кадра меню: добавленное при загрузке терялось (меню открывается позже).
        if (pending == null || LongEventHandler.AnyEventNowOrWaiting) return;
        List<Problem> problems = pending;
        pending = null;
        Find.WindowStack.Add(new Dialog_BrokenMods(problems));
    }
}

/// <summary>Окно «моды сломают загрузку мира»: список модов по порядку загрузки, проблемные — красным, место для них.</summary>
internal sealed class Dialog_BrokenMods : RWMLWC.Client.SessionView.ModWindow
{
    private readonly List<DefSanity.Problem> problems;
    private readonly List<ModContentPack> mods;
    private readonly int lastOfficialIndex;
    private readonly bool anyAbove;
    private Vector2 scroll;
    private bool scrolled;

    private static readonly Color Bad = new Color(1f, 0.45f, 0.4f);
    private static readonly Color Official = new Color(0.55f, 0.8f, 1f);
    private static readonly Color Target = new Color(0.45f, 0.9f, 0.45f);

    public override Vector2 InitialSize => new Vector2(Mathf.Min(760f, UI.screenWidth - 20f), Mathf.Min(640f, UI.screenHeight - 20f));

    public Dialog_BrokenMods(List<DefSanity.Problem> problems)
    {
        this.problems = problems;
        mods = LoadedModManager.RunningModsListForReading.OrderBy(m => m.loadOrder).ToList();
        lastOfficialIndex = mods.FindLastIndex(m => m.IsOfficialMod);
        anyAbove = problems.Any(p => p.AboveOfficial);
        doCloseX = true;
        absorbInputAroundWindow = true;
        closeOnClickedOutside = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        float y = inRect.y;
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, y, inRect.width - 30f, 34f), "RWMLWC: моды сломают загрузку мира");
        Text.Font = GameFont.Small;
        y += 38f;
        string officialName = lastOfficialIndex >= 0 ? mods[lastOfficialIndex].Name : "Core";
        string intro = "У вещей этих модов нет класса — игра упадёт при создании или загрузке любого мира:\n" +
                       string.Join("\n", problems.Select(p => $"  • {p.Mod.Name} — {p.Defs.Count} вещ. ({string.Join(", ", p.Defs.Take(3))}{(p.Defs.Count > 3 ? ", …" : "")})")) + "\n\n" +
                       (anyAbove
                           ? $"Красные моды стоят ВЫШЕ Core/DLC и не видят их базовых описаний. Их место — ниже «{officialName}» (зелёная строка). Кнопка ниже переставит их туда и перезапустит игру."
                           : "Моды стоят на своём месте: вероятно, мод сломан или не подходит к этой версии игры — обновите или отключите его.");
        float introH = Text.CalcHeight(intro, inRect.width);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, introH), intro);
        y += introH + 8f;

        // Список модов по порядку загрузки.
        const float rowH = 22f;
        var rows = new List<(string text, Color color, bool marker)>();
        for (int i = 0; i < mods.Count; i++)
        {
            ModContentPack m = mods[i];
            DefSanity.Problem? p = problems.FirstOrDefault(q => q.Mod == m);
            if (p != null)
                rows.Add(($"{i + 1}. {m.Name}   ← {(p.AboveOfficial ? "выше Core/DLC, переместить вниз" : "вещи без класса")}", Bad, false));
            else
                rows.Add(($"{i + 1}. {m.Name}{(m.IsOfficialMod ? "   (Core/DLC)" : "")}", m.IsOfficialMod ? Official : Color.white, false));
            if (anyAbove && i == lastOfficialIndex)
                rows.Add(($"     ▼ сюда: {string.Join(", ", problems.Where(q => q.AboveOfficial).Select(q => q.Mod.Name))}", Target, true));
        }
        float buttonsH = 40f;
        var listRect = new Rect(inRect.x, y, inRect.width, inRect.yMax - y - buttonsH - 6f);
        Widgets.DrawBoxSolid(listRect, new Color(0f, 0f, 0f, 0.2f));
        var view = new Rect(0f, 0f, listRect.width - 16f, rows.Count * rowH);
        if (!scrolled)
        {
            int first = rows.FindIndex(r => r.color == Bad);
            scroll.y = Mathf.Max(0f, first * rowH - 40f);
            scrolled = true;
        }
        Widgets.BeginScrollView(listRect.ContractedBy(2f), ref scroll, view);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = new Rect(4f, i * rowH, view.width - 8f, rowH);
            if (rows[i].color == Bad) Widgets.DrawBoxSolid(r, new Color(1f, 0.3f, 0.25f, 0.15f));
            if (rows[i].marker) Widgets.DrawBoxSolid(r, new Color(0.3f, 0.9f, 0.3f, 0.12f));
            GUI.color = rows[i].color;
            Widgets.Label(r, rows[i].text);
        }
        GUI.color = Color.white;
        Widgets.EndScrollView();

        // Кнопки.
        float by = inRect.yMax - buttonsH + 4f;
        float x = inRect.x;
        if (anyAbove)
        {
            if (Widgets.ButtonText(new Rect(x, by, 270f, 34f), "Переставить и перезапустить"))
            {
                MoveBelowOfficial();
            }
            x += 278f;
        }
        if (Widgets.ButtonText(new Rect(x, by, 200f, 34f), "Открыть список модов"))
        {
            Close();
            Find.WindowStack.Add(new Page_ModsConfig());
        }
        if (Widgets.ButtonText(new Rect(inRect.xMax - 140f, by, 140f, 34f), "Закрыть"))
        {
            Close();
        }
    }

    /// <summary>Проблемные моды, стоящие выше Core/DLC, — сразу после последнего официального; сохранить и перезапустить.</summary>
    private void MoveBelowOfficial()
    {
        List<string> order = ModsConfig.ActiveModsInLoadOrder.Select(m => m.PackageId).ToList();
        var move = problems.Where(p => p.AboveOfficial).Select(p => p.Mod.PackageId).ToList();
        order.RemoveAll(id => move.Contains(id));
        int at = order.FindLastIndex(id => ModLister.GetActiveModWithIdentifier(id, ignorePostfix: true)?.Official == true);
        order.InsertRange(at + 1, move);
        Log.Message("[RWMLWC] моды переставлены ниже Core/DLC: " + string.Join(", ", move));
        ModsConfig.SetActiveToList(order);
        ModsConfig.Save();
        ModsConfig.RestartFromChangedMods();
    }
}
