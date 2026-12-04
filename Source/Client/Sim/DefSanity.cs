using System.Collections.Generic;
using System.Linq;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка описаний при запуске: ThingDef без класса вещи (thingClass = null). Игра падает на таком при создании
/// мира или загрузке сейва (NullReference в ReadingPolicyDatabase.GenerateStartingPolicies — «ошибка при генерации
/// карты»), не называя виновника. Частая причина — мод стоит в списке выше Core/DLC: его описания наследуют
/// BuildingBase и т. п. из Core, а родитель из мода ниже по списку не находится («Could not find parent node»).
/// Другая — мод указал класс, которого нет (не загрузилась его сборка).
/// Здесь — журнал игры и окно в главном меню с модом и советом.
/// </summary>
[StaticConstructorOnStartup]
internal static class DefSanity
{
    static DefSanity()
    {
        var bad = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.thingClass == null).ToList();
        if (bad.Count == 0)
        {
            return;
        }
        Log.Error($"[RWMLWC] описания вещей без класса ({bad.Count}) — игра упадёт при создании или загрузке мира: " +
                  string.Join("; ", bad.Take(40).Select(d => $"{d.defName} ({d.modContentPack?.Name ?? "?"} / {d.modContentPack?.PackageIdPlayerFacing ?? "?"})")));

        // Последний из официальных (Core и DLC) в списке модов: мод выше него не видит их базовых описаний.
        int lastOfficial = LoadedModManager.RunningModsListForReading.Where(m => m.IsOfficialMod).Select(m => m.loadOrder).DefaultIfEmpty(-1).Max();
        var lines = new List<string>();
        bool anyAbove = false;
        foreach (var group in bad.GroupBy(d => d.modContentPack))
        {
            ModContentPack? mod = group.Key;
            bool above = mod != null && !mod.IsOfficialMod && mod.loadOrder < lastOfficial;
            anyAbove |= above;
            string defs = string.Join(", ", group.Take(5).Select(d => d.defName)) + (group.Count() > 5 ? $" и ещё {group.Count() - 5}" : "");
            lines.Add($"• {mod?.Name ?? "?"}{(above ? " — стоит в списке ВЫШЕ Core/DLC" : "")}: {defs}");
        }
        string text = "У некоторых вещей из модов нет класса. С ними игра упадёт при создании или загрузке мира.\n\n" +
                      string.Join("\n", lines) + "\n\n" +
                      (anyAbove
                          ? "Переместите эти моды в списке модов ниже Core и всех DLC (или нажмите автосортировку) и перезапустите игру."
                          : "Вероятно, мод сломан или не подходит к этой версии игры: обновите или отключите его.") +
                      "\n\nПодробности — в журнале игры, строка [RWMLWC].";
        // Окно — с первого кадра главного меню: добавленное при загрузке (ExecuteWhenFinished) терялось — меню
        // открывается уже после, и окна не было видно (проверка 04.12).
        pendingText = text;
    }

    private static string? pendingText;

    /// <summary>Раз в кадр главного меню (список пунктов меню): показать окно, если есть что показать.</summary>
    internal static void EntryFrame()
    {
        if (pendingText == null || LongEventHandler.AnyEventNowOrWaiting) return;
        string text = pendingText;
        pendingText = null;
        Find.WindowStack.Add(new Dialog_MessageBox(text, title: "RWMLWC: моды сломают загрузку мира"));
    }
}
