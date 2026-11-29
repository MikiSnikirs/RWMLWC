using System.Linq;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка описаний при запуске: ThingDef без класса вещи (thingClass = null — мод указал класс, которого нет,
/// или не загрузилась его сборка). Игра падает на таком при создании мира или загрузке сейва (NullReference в
/// ReadingPolicyDatabase.GenerateStartingPolicies — «ошибка при генерации карты»), не называя виновника.
/// Здесь — список таких описаний с модом, в журнал игры.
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
    }
}
