using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Статические поля игры, от которых зависит симуляция, но которые не сохраняются в мир и не сбрасываются при
/// загрузке: в давно идущей игре они одни, в только что запущенной — другие. Игрок, вошедший в сессию (или
/// перезагрузивший снимок), расходился с хостом. При каждой загрузке и новой игре — сброс у всех.
/// <list type="bullet">
/// <item>ListerHaulables.groupCycleIndex / cellCycleIndices — круговая перепроверка «что перенести»: разный состав и
/// порядок списка → разная попутная переноска (Pawn_JobTracker.TryOpportunisticJob). Найдено 04.12 тестом long7
/// (стеки Rand и выбор склада Mikael: у одной копии нож, у другой бревно).</item>
/// <item>SlaveRebellionUtility — кэш шансов бунта рабов, стирается раз в 60000 тиков от разного момента.</item>
/// <item>MapGenerator.playerStartSpotInt — точка высадки, известная только сгенерировавшему карту.</item>
/// </list>
/// </summary>
internal static class StaticSimCounters
{
    private static readonly (string type, string field, object? value)[] Fields =
    {
        ("RimWorld.ListerHaulables", "groupCycleIndex", 0),
        // Living Waters (patrickschwarzer.rivers): когда пешке снова идти пить к оазису и кэш мест по картам — не
        // сохраняются; ByMap копит старые карты прошлых загрузок и при >6 чистит и NextDrink — у давно играющего раньше.
        ("RimWorldRivers.JobGiver_DrinkAtOasis", "NextDrink", null),
        ("RimWorldRivers.JobGiver_DrinkAtOasis", "ByMap", null),
        ("RimWorld.ListerHaulables", "cellCycleIndices", null),
        ("RimWorld.SlaveRebellionUtility", "pawnMtbCacheNextWipeTick", 0),
        ("RimWorld.SlaveRebellionUtility", "mapMtbCacheNextWipeTick", 0),
        ("RimWorld.SlaveRebellionUtility", "cachedSlaveRebellionMTB", null),
        ("RimWorld.SlaveRebellionUtility", "cachedCombinedSlaveRebellionMTB", null),
        // Точка высадки последней сгенерированной карты: есть только у того, кто карту генерировал. Моды берут её как
        // «центр колонии» (Control Spine: куда идёт гостья Pyla) — у хоста точка высадки, у вошедшего центр карты
        // (десинк 04.12 18:53, пешка 140492: цель 175,171 против 166,166).
        ("Verse.MapGenerator", "playerStartSpotInt", IntVec3.Invalid),
    };

    internal static void Reset()
    {
        // Новая игра: точку высадки задаст генерация карты (после этого сброса) — она одинакова у всех, кто генерирует.
        foreach ((string type, string field, object? value) in Fields)
        {
            try
            {
                Type? owner = AccessTools.TypeByName(type);
                if (owner == null && !type.StartsWith("RimWorld.") && !type.StartsWith("Verse."))
                {
                    continue; // поле мода, мод не включён
                }
                FieldInfo? f = AccessTools.Field(owner, field);
                if (f == null || !f.IsStatic)
                {
                    Log.WarningOnce($"[RWMLWC] StaticSimCounters: нет поля {type}.{field}", (type + field).GetHashCode());
                    continue;
                }
                if (value != null) f.SetValue(null, value);
                else if (f.GetValue(null) is IList list) list.Clear();
                else if (f.GetValue(null) is IDictionary dict) dict.Clear();
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RWMLWC] StaticSimCounters: {type}.{field}: {ex.Message}", (type + field + "x").GetHashCode());
            }
        }
    }
}

[HarmonyPatch(typeof(Game), nameof(Game.LoadGame))]
internal static class Patch_Game_LoadGame_StaticCounters
{
    private static void Prefix() => StaticSimCounters.Reset();
}

[HarmonyPatch(typeof(Game), nameof(Game.InitNewGame))]
internal static class Patch_Game_InitNewGame_StaticCounters
{
    private static void Prefix() => StaticSimCounters.Reset();
}
