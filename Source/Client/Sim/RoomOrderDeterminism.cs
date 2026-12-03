using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Порядок списка комнат карты — детерминированный (T-076, второй механизм).
///
/// <c>RegionGrid.AllRooms</c> хранит комнаты в порядке создания. Перестройка регионов/комнат
/// (<c>RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms</c>) зовётся и в тике (наш BeforeTick),
/// и в кадре (<c>Map.MapUpdate</c> рисующей карты); при разном темпе кадров клиенты перестраивают
/// в разные моменты → порядок создания комнат разный. Симуляция обходит AllRooms и читает соседей,
/// обновлённых в том же проходе (температура — <c>MapTemperature.MapTemperatureTick</c>,
/// <c>GenTemperature</c>, вакуум, ИИ рейдов, медитация): разный порядок → разное накопление float
/// → расхождение (данные ab2: кэши крыш identical, температура комнаты 14.282 против 14.278).
///
/// После каждой перестройки сортируем список по минимальному индексу клетки комнаты — ключ не
/// зависит от порядка обхода районов/регионов и одинаков у клиентов с одинаковым миром.
/// Вне сессии — ванильный порядок.
///
/// Третий механизм (m2, открыт): <c>Map.MapUpdate</c> (кадр) перестраивает регионы у всех карт;
/// при разном темпе кадров клиенты перестраивают в разные моменты → комнаты пересоздаются в разные
/// тики → сброс температуры комнат в разное время → расхождение (кэши крыш identical, температура
/// 13.556/13.555). Попытка пропускать кадровые перестройки в сессии откачена (m5/m6: систематическое
/// расхождение) — кадровый код, видимо, меняет состояние по свежим регионам. Нужен другой подход.
/// </summary>
// Попытка синхронизировать момент перестройки (пропуск кадровых перестроек в сессии, m5/m6)
// ОТКАЧЕНА: m6 дал систематическое расхождение каждые 60 тиков — пропуск кадровых перестроек
// ломает что-то ещё (кадровый код читает регионы и меняет состояние). Третий механизм
// (момент пересоздания комнат → сброс температуры) остаётся открытым; данные m5/m6 в репозитории.
/// <summary>
/// Общее для наших патчей на перестройку регионов. Игра зовёт TryRebuildDirtyRegionsAndRooms и изнутри уже идущей
/// перестройки (GetValidRegionAt при регистрации вещей нового региона — тысячи раз) и сразу выходит по полю working;
/// наши префиксы обязаны выходить так же — иначе они работают на каждый вложенный вызов (рывки в десятки секунд при
/// падении метеорита) и вмешиваются посреди перестройки.
/// </summary>
internal static class RegionRebuildGate
{
    private static readonly AccessTools.FieldRef<RegionAndRoomUpdater, bool> Working =
        AccessTools.FieldRefAccess<RegionAndRoomUpdater, bool>("working");
    internal static readonly AccessTools.FieldRef<RegionGrid, Region[]> GridArray =
        AccessTools.FieldRefAccess<RegionGrid, Region[]>("regionGrid");

    /// <summary>Этот вызов действительно перестроит регионы (как проверяет сама игра).</summary>
    internal static bool WillRebuild(RegionAndRoomUpdater updater) =>
        !Working(updater) && updater.Enabled && updater.AnythingToRebuild;

    /// <summary>Индексы клеток комнаты — то же множество, что Room.Cells, но по сетке регионов, без перечислителей.</summary>
    internal static void CellIndices(Room room, Region[] grid, int sizeX, List<int> into)
    {
        into.Clear();
        List<District> districts = room.Districts;
        for (int d = 0; d < districts.Count; d++)
        {
            List<Region> regions = districts[d].Regions;
            for (int i = 0; i < regions.Count; i++)
            {
                Region region = regions[i];
                CellRect rect = region.extentsClose;
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    int row = z * sizeX;
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        if (grid[row + x] == region)
                        {
                            into.Add(row + x);
                        }
                    }
                }
            }
        }
    }
}

[HarmonyPatch(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms))]
internal static class Patch_RegionAndRoomUpdater_RoomOrder
{
    private static readonly AccessTools.FieldRef<RegionAndRoomUpdater, Map> UpdaterMap =
        AccessTools.FieldRefAccess<RegionAndRoomUpdater, Map>("map");
    private static readonly AccessTools.FieldRef<RegionGrid, List<Room>> AllRoomsList =
        AccessTools.FieldRefAccess<RegionGrid, List<Room>>("allRooms");

    private static bool Prefix(RegionAndRoomUpdater __instance, ref bool __state)
    {
        __state = LockstepClient.InSession && RegionRebuildGate.WillRebuild(__instance);
        return true;
    }

    /// <summary>Только для проверки (TestAutomation): сверять быстрый ключ с полным обходом клеток.</summary>
    internal static bool VerifyKeys;
    internal static int VerifyMismatches;
    internal static int VerifyChecked;

    private static void Postfix(RegionAndRoomUpdater __instance, bool __state)
    {
        if (!__state)
        {
            return;
        }
        Map map = UpdaterMap(__instance);
        List<Room> rooms = AllRoomsList(map.regionGrid);
        if (rooms.Count < 2)
        {
            return;
        }
        Region[] grid = RegionRebuildGate.GridArray(map.regionGrid);
        int sizeX = map.Size.x;
        var keyed = new List<(int key, Room room)>(rooms.Count);
        foreach (Room r in rooms)
        {
            int min = MinCellIndex(r, grid, sizeX);
            if (VerifyKeys)
            {
                int slow = int.MaxValue;
                foreach (IntVec3 c in r.Cells)
                {
                    slow = System.Math.Min(slow, map.cellIndices.CellToIndex(c));
                }
                VerifyChecked++;
                if (slow != min) VerifyMismatches++;
            }
            keyed.Add((min, r));
        }
        keyed.Sort((a, b) => a.key.CompareTo(b.key));
        for (int i = 0; i < rooms.Count; i++)
        {
            rooms[i] = keyed[i].room;
        }
    }

    /// <summary>
    /// Наименьший индекс клетки комнаты (z * ширина + x) — тот же ключ, что полный обход Room.Cells, но без него:
    /// регион, чей прямоугольник не может дать индекс меньше найденного, пропускается, а в регионе строки
    /// читаются снизу до первой своей клетки. Полный обход (вся «улица» — почти вся карта, через перечислители)
    /// после каждой перестройки регионов давал рывки в десятки секунд: при падении метеорита поиск места для
    /// обломков перестраивает регионы сотни раз (сборка 3848446320, сценарий modevents: тик 20–55 с).
    /// </summary>
    private static int MinCellIndex(Room room, Region[] grid, int sizeX)
    {
        int best = int.MaxValue;
        List<District> districts = room.Districts;
        for (int d = 0; d < districts.Count; d++)
        {
            List<Region> regions = districts[d].Regions;
            for (int i = 0; i < regions.Count; i++)
            {
                Region region = regions[i];
                CellRect rect = region.extentsClose;
                if (rect.minZ * sizeX + rect.minX >= best)
                {
                    continue;
                }
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    int rowStart = z * sizeX;
                    if (rowStart + rect.minX >= best)
                    {
                        break;
                    }
                    bool found = false;
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        int idx = rowStart + x;
                        if (idx >= best)
                        {
                            break;
                        }
                        if (grid[idx] == region)
                        {
                            best = idx;
                            found = true;
                            break;
                        }
                    }
                    if (found)
                    {
                        break;
                    }
                }
            }
        }
        return best;
    }
}
