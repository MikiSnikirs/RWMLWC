using System.Collections.Generic;
using System.Linq;
using System.Text;
using Verse;
using Verse.AI;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Резервирования карты (кто какую вещь/клетку занял под работу) — для разбора расхождений. Десинк 03.12 21:18:
/// колонистка понесла еду в разные клетки склада у двух игроков (Rand и вещи совпадали) — клетку выбирает
/// StoreUtility с учётом резервирований, а в отчётах их не было. Часть хеша «resv» в общий хеш не входит
/// (только подсказка, что разошлось раньше), список — в отчёте об ошибке.
/// </summary>
internal static class ReservationDigest
{
    private static IEnumerable<string> Lines(Map map)
    {
        List<ReservationManager.Reservation>? list = map.reservationManager?.ReservationsReadOnly;
        if (list == null) yield break;
        foreach (string s in list
            .Select(r => $"{r.Claimant?.thingIDNumber ?? -1};{Target(r.Target)};{r.Job?.def?.defName ?? "-"};{r.Layer?.defName ?? "-"};{r.StackCount};{r.MaxPawns}")
            .OrderBy(s => s, System.StringComparer.Ordinal))
            yield return s;
    }

    private static string Target(LocalTargetInfo t) =>
        t.HasThing ? "#" + t.Thing.thingIDNumber : t.Cell.x + "," + t.Cell.z;

    internal static ulong Hash(Map map)
    {
        ulong h = 14695981039346656037UL;
        foreach (string s in Lines(map))
            foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
        return h;
    }

    internal static string Dump(Map map)
    {
        var sb = new StringBuilder("# claimant;target;job;layer;stackCount;maxPawns\n");
        foreach (string s in Lines(map)) sb.Append(s).Append('\n');
        return sb.ToString();
    }
}
