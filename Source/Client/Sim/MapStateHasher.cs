using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>Хеш состояния карты, разбитый по подсистемам (T-010).</summary>
public struct MapStateHash
{
    public int thingCount;
    public int pawnCount;
    public ulong things;

    // Части хеша вещей по отдельным свойствам: показывают, какое именно свойство разошлось.
    public ulong thingIds;
    public ulong thingDefs;
    public ulong thingPos;
    public ulong thingRot;
    public ulong thingStack;
    public ulong thingHp;

    public ulong pawns;
    public ulong rand;
    public ulong total;

    public override string ToString() =>
        $"things={things:X16};pawns={pawns:X16};rand={rand:X16};total={total:X16};nThings={thingCount};nPawns={pawnCount}"
        + $";tId={thingIds:X16};tDef={thingDefs:X16};tPos={thingPos:X16};tRot={thingRot:X16};tStack={thingStack:X16};tHp={thingHp:X16}";
}

/// <summary>
/// Считает хеш состояния карты. Первая версия: вещи, пешки, состояние Rand.
/// Не входят: письма и сообщения (зависят от реального времени, см. docs/research/sim.md, 6а),
/// сетки (температура, газ, загрязнение), задания пешек целиком, лорды. Добавлять по мере надобности:
/// хеш по подсистемам для того и нужен, чтобы видеть, где началось расхождение.
/// </summary>
public static class MapStateHasher
{
    private static readonly List<Thing> tmpThings = new List<Thing>();
    private static readonly List<Pawn> tmpPawns = new List<Pawn>();

    private static readonly System.Predicate<Thing> IsPresentationOnly = thing => thing is Mote;

    // Хеши вещей последнего Compute (по возрастанию номера): номер, хеш строки, shortHash типа.
    internal static readonly List<int> lastRowIds = new List<int>();
    internal static readonly List<ulong> lastRowHashes = new List<ulong>();
    internal static readonly List<int> lastRowDefs = new List<int>();

    // Таблицы вещей на последних тиках проверки (по карте): отчёт кладёт таблицу за тик из уведомления о расхождении,
    // и по двум отчётам видно, какие именно вещи разошлись (как дампы кадра в Photon Quantum).
    private static readonly Dictionary<int, List<(int tick, int[] ids, ulong[] rows, int[] defs)>> thingHistory = new();
    private const int ThingHistoryDepth = 12;

    /// <summary>Запомнить таблицу вещей карты (из только что выполненного Compute этой карты) на тике проверки.</summary>
    public static void RecordThings(Map map, int tick)
    {
        if (!thingHistory.TryGetValue(map.uniqueID, out var list)) thingHistory[map.uniqueID] = list = new();
        list.Add((tick, lastRowIds.ToArray(), lastRowHashes.ToArray(), lastRowDefs.ToArray()));
        if (list.Count > ThingHistoryDepth) list.RemoveAt(0);
    }

    /// <summary>Таблица вещей «номер;тип;хеш» на тике проверки; null — нет такого тика.</summary>
    public static string? ThingsAt(int mapId, int tick)
    {
        if (!thingHistory.TryGetValue(mapId, out var list)) return null;
        foreach (var e in list)
        {
            if (e.tick != tick) continue;
            var sb = new StringBuilder(e.ids.Length * 28);
            for (int i = 0; i < e.ids.Length; i++)
            {
                ThingDef? d = DefDatabase<ThingDef>.GetByShortHash((ushort)e.defs[i]);
                sb.Append(e.ids[i]).Append(';').Append(d?.defName ?? e.defs[i].ToString()).Append(';').Append(e.rows[i].ToString("X16")).Append('\n');
            }
            return sb.ToString();
        }
        return null;
    }

    public static MapStateHash Compute(Map map)
    {
        MapStateHash result = default;

        // Вещи: порядок в списках игры зависит от истории, поэтому сортируем по номеру.
        tmpThings.Clear();
        tmpThings.AddRange(map.listerThings.AllThings);
        // Мошки (Mote) — вещи только для показа: есть они или нет, зависит от камеры и реального времени.
        tmpThings.RemoveAll(IsPresentationOnly);
        tmpThings.Sort(CompareThings);
        Fnv64 th = Fnv64.Create();
        Fnv64 hId = Fnv64.Create();
        Fnv64 hDef = Fnv64.Create();
        Fnv64 hPos = Fnv64.Create();
        Fnv64 hRot = Fnv64.Create();
        Fnv64 hStack = Fnv64.Create();
        Fnv64 hHp = Fnv64.Create();
        lastRowIds.Clear();
        lastRowHashes.Clear();
        lastRowDefs.Clear();
        for (int i = 0; i < tmpThings.Count; i++)
        {
            Thing t = tmpThings[i];
            IntVec3 pos = t.Position;
            int def = t.def.shortHash;
            int rot = StableRotation(t);
            int hp = t.HitPoints;
            // v14: хеш каждой вещи (те же свойства + фракция) — для таблицы на тиках проверки, в общий хеш не входит.
            Fnv64 row = Fnv64.Create();
            row.Add(def); row.Add(pos.x); row.Add(pos.z); row.Add(rot); row.Add(t.stackCount); row.Add(hp); row.Add(t.Faction?.loadID ?? -1);
            lastRowIds.Add(t.thingIDNumber);
            lastRowHashes.Add(row.Value);
            lastRowDefs.Add(def);
            th.Add(t.thingIDNumber);
            th.Add(def);
            th.Add(pos.x);
            th.Add(pos.z);
            th.Add(rot);
            th.Add(t.stackCount);
            th.Add(hp);
            hId.Add(t.thingIDNumber);
            hDef.Add(def);
            hPos.Add(pos.x);
            hPos.Add(pos.z);
            hRot.Add(rot);
            hStack.Add(t.stackCount);
            hHp.Add(hp);
        }
        result.thingCount = tmpThings.Count;
        result.things = th.Value;
        result.thingIds = hId.Value;
        result.thingDefs = hDef.Value;
        result.thingPos = hPos.Value;
        result.thingRot = hRot.Value;
        result.thingStack = hStack.Value;
        result.thingHp = hHp.Value;
        tmpThings.Clear();

        // Пешки: дополнительно то, что меняется каждый тик.
        tmpPawns.Clear();
        IReadOnlyList<Pawn> spawned = map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < spawned.Count; i++)
        {
            tmpPawns.Add(spawned[i]);
        }
        tmpPawns.Sort(ComparePawns);
        Fnv64 ph = Fnv64.Create();
        for (int i = 0; i < tmpPawns.Count; i++)
        {
            Pawn p = tmpPawns[i];
            ph.Add(p.thingIDNumber);
            IntVec3 pos = p.Position;
            ph.Add(pos.x);
            ph.Add(pos.z);
            ph.Add(p.Dead);
            ph.Add(p.Downed);
            ph.Add(p.CurJobDef != null ? (int)p.CurJobDef.shortHash : 0);
            if (p.health != null)
            {
                ph.Add(p.health.hediffSet.hediffs.Count);
                ph.Add(p.health.summaryHealth.SummaryHealthPercent);
            }
            if (p.needs != null)
            {
                ph.Add(p.needs.food != null ? p.needs.food.CurLevel : -1f);
                ph.Add(p.needs.rest != null ? p.needs.rest.CurLevel : -1f);
                ph.Add(p.needs.mood != null ? p.needs.mood.CurLevel : -1f);
            }
        }
        result.pawnCount = tmpPawns.Count;
        result.pawns = ph.Value;
        tmpPawns.Clear();

        // Rand: своё состояние карты, если раздельная симуляция включена; иначе общее.
        MapSimState? sim = MapSimState.For(map);
        if (PerMapSim.Enabled && sim != null && sim.randInitialized)
        {
            result.rand = ReferenceEquals(MapRandContext.Current, map) ? MapRandContext.CurrentRawState : sim.randState;
        }
        else if (PerMapSim.Enabled && sim != null)
        {
            // Карта ещё ни разу не тикала (например, заморожена с рождения): её Rand — начальный.
            result.rand = sim.InitialRandState();
        }
        else
        {
            result.rand = MapRandContext.GlobalState;
        }

        Fnv64 total = Fnv64.Create();
        total.Add(result.things);
        total.Add(result.pawns);
        total.Add(result.rand);
        result.total = total.Value;
        return result;
    }

    /// <summary>
    /// Построчный список вещей карты для сравнения двух запусков: номер;тип;x;z;поворот;стопка;прочность.
    /// </summary>
    /// <summary>
    /// Пешки карты по одной строке: то же, что входит в хеш `pawns` (позиция, задание, ранения, здоровье, еда, сон,
    /// настроение — числа точно, R), плюс ранения и мысли настроения с их значениями. По двум отчётам одного
    /// расхождения видно, у какой пешки и в каком поле разница (раньше было видно только «различаются pawns»).
    /// </summary>
    // Разбивка по пешкам на последних тиках проверки хешей (по карте): отчёт об ошибке кладёт её за тик из уведомления
    // о расхождении — у обоих игроков за один и тот же тик (сам отчёт каждый пишет на своём, позже).
    private static readonly Dictionary<int, List<(int tick, string dump)>> pawnHistory = new Dictionary<int, List<(int, string)>>();
    private const int PawnHistoryDepth = 12;

    /// <summary>Запомнить разбивку пешек карты на тике проверки хешей (раз в 60 тиков).</summary>
    public static void RecordPawns(Map map, int tick)
    {
        try
        {
            var sb = new StringBuilder();
            DumpPawns(map, sb);
            if (!pawnHistory.TryGetValue(map.uniqueID, out List<(int, string)>? list))
                pawnHistory[map.uniqueID] = list = new List<(int, string)>();
            list.Add((tick, sb.ToString()));
            if (list.Count > PawnHistoryDepth) list.RemoveAt(0);
        }
        catch (Exception)
        {
            // только диагностика
        }
    }

    /// <summary>Разбивка пешек карты на тике проверки; null — такого тика уже (или ещё) нет.</summary>
    public static string? PawnsAt(int mapId, int tick)
    {
        if (!pawnHistory.TryGetValue(mapId, out List<(int tick, string dump)>? list)) return null;
        foreach ((int t, string d) in list)
            if (t == tick) return d;
        return null;
    }

    public static void DumpPawns(Map map, StringBuilder sb)
    {
        var list = new List<Pawn>(map.mapPawns.AllPawnsSpawned);
        list.Sort(ComparePawns);
        var thoughts = new List<RimWorld.Thought>();
        foreach (Pawn p in list)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            sb.Append(p.thingIDNumber).Append(';').Append(p.def.defName).Append(';').Append(p.Position.x).Append(',').Append(p.Position.z)
              .Append(";dead=").Append(p.Dead).Append(";downed=").Append(p.Downed).Append(";job=").Append(p.CurJobDef?.defName ?? "-");
            // v14: больше полей — чтобы по двум отчётам видеть, чем именно пешки различаются (в хеш не входят).
            try
            {
                Verse.AI.Job? job = p.CurJob;
                sb.Append(";target=").Append(job == null ? "-" : job.targetA.HasThing ? "#" + job.targetA.Thing.thingIDNumber : job.targetA.Cell.x + "," + job.targetA.Cell.z);
                sb.Append(";dest=").Append(p.pather != null && p.pather.Moving ? p.pather.Destination.Cell.x + "," + p.pather.Destination.Cell.z : "-");
                sb.Append(";faction=").Append(p.Faction?.loadID ?? -1).Append(";drafted=").Append(p.Drafted);
                sb.Append(";mental=").Append(p.MentalStateDef?.defName ?? "-");
                sb.Append(";carry=").Append(p.carryTracker?.CarriedThing != null ? p.carryTracker.CarriedThing.def.defName + "x" + p.carryTracker.CarriedThing.stackCount : "-");
                sb.Append(";inv=").Append(p.inventory?.innerContainer?.Count ?? 0);
            }
            catch (Exception)
            {
                sb.Append(";extra=?");
            }
            if (p.health != null)
            {
                sb.Append(";hp=").Append(p.health.summaryHealth.SummaryHealthPercent.ToString("R", inv)).Append(";hediffs=");
                sb.Append(string.Join(",", p.health.hediffSet.hediffs.Select(h => h.def.defName + ":" + h.Severity.ToString("R", inv))));
            }
            if (p.needs != null)
            {
                sb.Append(";food=").Append(p.needs.food != null ? p.needs.food.CurLevel.ToString("R", inv) : "-");
                sb.Append(";rest=").Append(p.needs.rest != null ? p.needs.rest.CurLevel.ToString("R", inv) : "-");
                sb.Append(";mood=").Append(p.needs.mood != null ? p.needs.mood.CurLevel.ToString("R", inv) : "-");
                if (p.needs.mood != null)
                {
                    thoughts.Clear();
                    try
                    {
                        p.needs.mood.thoughts.memories.Memories.ForEach(m => thoughts.Add(m));
                    }
                    catch (Exception)
                    {
                    }
                    sb.Append(";memories=").Append(string.Join(",", thoughts.Select(t => t.def.defName + ":" + t.MoodOffset().ToString("R", inv))));
                    try
                    {
                        // Ситуативные мысли из кэша (без пересчёта) — для поиска причины разного настроения.
                        List<RimWorld.Thought_Situational> cached = situationalCache(p.needs.mood.thoughts.situational);
                        sb.Append(";situational=").Append(string.Join(",", cached.Where(t => t.Active).Select(t => t.def.defName + ":" + t.MoodOffset().ToString("R", inv))));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            sb.AppendLine();
        }
    }

    private static readonly HarmonyLib.AccessTools.FieldRef<RimWorld.SituationalThoughtHandler, List<RimWorld.Thought_Situational>> situationalCache =
        HarmonyLib.AccessTools.FieldRefAccess<RimWorld.SituationalThoughtHandler, List<RimWorld.Thought_Situational>>("cachedThoughts");

    public static void DumpThings(Map map, System.Text.StringBuilder sb)
    {
        tmpThings.Clear();
        tmpThings.AddRange(map.listerThings.AllThings);
        // Мошки (Mote) — вещи только для показа: есть они или нет, зависит от камеры и реального времени.
        tmpThings.RemoveAll(IsPresentationOnly);
        tmpThings.Sort(CompareThings);
        for (int i = 0; i < tmpThings.Count; i++)
        {
            Thing t = tmpThings[i];
            IntVec3 pos = t.Position;
            sb.Append(t.thingIDNumber).Append(';')
              .Append(t.def.defName).Append(';')
              .Append(pos.x).Append(';')
              .Append(pos.z).Append(';')
              .Append(StableRotation(t)).Append(';')
              .Append(t.stackCount).Append(';')
              .Append(t.HitPoints).Append('\n');
        }
        tmpThings.Clear();
    }

    // У типов с randomizeRotationOnSpawn (обломки камня и шлака) игра заново выбирает случайный поворот
    // при каждом появлении вещи, включая загрузку сейва, причём из Rand, засеянного системными часами.
    // Поворот таких вещей не является состоянием симуляции и в хеш не входит.
    //
    // Поворот пешек входит: при включённой раздельной симуляции он обновляется по тикам
    // (см. TickDrivenRotation), а не по кадрам, как в игре.
    //
    // У двери 1×1 поворот ставит отрисовка (Building_Door.DoorPreDraw), то есть он меняется в тот кадр,
    // когда дверь впервые попала в камеру игрока. На симуляцию он не влияет (стены вокруг двери
    // проверяются только у больших дверей), поэтому в хеш идёт 0. Найдено агентом B (TST-018 с камерой).
    private static bool IsSmallDoor(BuildableDef? def) =>
        def is ThingDef td && td.size == IntVec2.One && td.thingClass != null && typeof(RimWorld.Building_Door).IsAssignableFrom(td.thingClass);

    internal static int StableRotation(Thing t)
    {
        if (t.def.randomizeRotationOnSpawn)
        {
            return 0;
        }
        if (t is RimWorld.Building_Door && t.def.size == IntVec2.One)
        {
            return 0;
        }
        // Чертёж двери 1×1 тоже ставит себе поворот при отрисовке (Blueprint_Door.DrawAt), каркас его наследует.
        // Расхождения 03.12 (игра пользователя с Miki): «различаются things» на Blueprint_Door, после общего снимка
        // повторялись каждые 600 тиков — у того, кто видел чертёж, поворот менялся.
        if ((t is RimWorld.Blueprint || t is RimWorld.Frame) && IsSmallDoor(t.def.entityDefToBuild))
        {
            return 0;
        }
        return t.Rotation.AsInt;
    }

    /// <summary>
    /// Диагностика: дописывает строки о вещах, у которых поворот изменился с прошлого вызова.
    /// Формат: тик;номер;тип;было;стало. Первый вызов только запоминает повороты.
    /// </summary>
    public static void LogRotationChanges(Map map, int tick, Dictionary<int, int> lastRot, System.Text.StringBuilder sb)
    {
        bool first = lastRot.Count == 0;
        tmpThings.Clear();
        tmpThings.AddRange(map.listerThings.AllThings);
        // Мошки (Mote) — вещи только для показа: есть они или нет, зависит от камеры и реального времени.
        tmpThings.RemoveAll(IsPresentationOnly);
        tmpThings.Sort(CompareThings);
        for (int i = 0; i < tmpThings.Count; i++)
        {
            Thing t = tmpThings[i];
            int rot = StableRotation(t);
            if (lastRot.TryGetValue(t.thingIDNumber, out int old))
            {
                if (old != rot)
                {
                    sb.Append(tick).Append(';').Append(t.thingIDNumber).Append(';').Append(t.def.defName)
                      .Append(';').Append(old).Append(';').Append(rot).Append('\n');
                }
            }
            else if (!first)
            {
                sb.Append(tick).Append(';').Append(t.thingIDNumber).Append(';').Append(t.def.defName)
                  .Append(";new;").Append(rot).Append('\n');
            }
            lastRot[t.thingIDNumber] = rot;
        }
        tmpThings.Clear();
    }

    private static int CompareThings(Thing a, Thing b) => a.thingIDNumber.CompareTo(b.thingIDNumber);

    private static int ComparePawns(Pawn a, Pawn b) => a.thingIDNumber.CompareTo(b.thingIDNumber);
}
