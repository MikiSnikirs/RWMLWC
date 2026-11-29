using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// T-087: дешёвая запись каждого вызова Rand в кольцевой буфер — для поиска первого места расхождения без
/// замедления игры (трассировка со стеками замедляла её, и плавающее расхождение пропадало: T-076, t101c).
/// Идея — как DeferredStackTracing в Multiplayer (rwmt, MIT): писать мало на каждый вызов и выгружать только при
/// расхождении. Код свой; вместо стека пишется контекст: тик, карта, этап тика, какая вещь тикает, счётчик Rand.
/// Выгрузка (<see cref="DumpText"/>) уходит в отчёт об ошибке; два отчёта сравнивает tools/compare_randring.py.
/// </summary>
public static class RandRing
{
    public const int Size = 1 << 21; // ~2 млн вызовов, 4 массива — около 32 МБ
    private const int Mask = Size - 1;

    public static bool Enabled = true;

    private static int[]? ticks;
    private static int[]? things;
    private static int[]? metas;
    private static uint[]? iters;
    private static ushort[]? defs;

    /// <summary>ThingDef.index тикающей вещи (ushort.MaxValue — нет).</summary>
    internal static ushort CurDef = ushort.MaxValue;
    private static long count;

    private static int curTick;

    /// <summary>Вещь, чей тик сейчас идёт (thingIDNumber), иначе -1.</summary>
    internal static int CurThing = -1;

    /// <summary>Этап тика: 0 — прочее (команды, рассказчик…), 1 — MapPreTick, 2 — MapPostTick, 3 — WorldTick.</summary>
    internal static byte Phase;

    public static long Count => count;

    public static void OnTick(int tick)
    {
        curTick = tick;
        CurThing = -1;
        CurDef = ushort.MaxValue;
        Phase = 0;
    }

    /// <summary>Из префиксов Rand.Value / Rand.Int: только тик симуляции, без изолированного показа.</summary>
    public static void Record()
    {
        if (!Enabled || !MapRandContext.InTick || VisualRandIsolation.Depth > 0 || !UnityData.IsInMainThread)
        {
            return;
        }
        if (ticks == null)
        {
            ticks = new int[Size];
            things = new int[Size];
            metas = new int[Size];
            iters = new uint[Size];
            defs = new ushort[Size];
        }
        int i = (int)(count & Mask);
        count++;
        Map? map = MapRandContext.Current;
        ticks[i] = curTick;
        things![i] = CurThing;
        metas![i] = (((map?.uniqueID ?? -1) + 1) << 8) | Phase;
        iters![i] = (uint)(MapRandContext.CurrentRawState >> 32);
        defs![i] = CurDef;
    }

    /// <summary>
    /// Записи начиная с тика <paramref name="sinceTick"/>: «тик;карта;этап;вещь;счётчик», затем легенда вещей
    /// (номер → def, подпись). Карта -1 — глобальный контекст.
    /// </summary>
    public static string DumpText(int sinceTick)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# RWMLWC randring v1; tick;map;phase;thing;iter; phase: 0 other, 1 map pre, 2 map post, 3 world");
        if (ticks == null || count == 0)
        {
            sb.AppendLine("# empty");
            return sb.ToString();
        }
        long n = Math.Min(count, Size);
        long start = count - n;
        Dictionary<int, ushort> seen = new Dictionary<int, ushort>();
        int written = 0;
        for (long k = start; k < count; k++)
        {
            int i = (int)(k & Mask);
            if (ticks[i] < sinceTick)
            {
                continue;
            }
            int meta = metas![i];
            sb.Append(ticks[i]).Append(';').Append((meta >> 8) - 1).Append(';').Append(meta & 0xFF).Append(';')
              .Append(things![i]).Append(';').Append(iters![i].ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (things[i] != -1)
            {
                seen[things[i]] = defs![i];
            }
            written++;
        }
        sb.AppendLine("# legend thing;def;label");
        Dictionary<int, Thing> byId = new Dictionary<int, Thing>();
        try
        {
            foreach (Map map in Find.Maps)
            {
                foreach (Thing t in map.listerThings.AllThings)
                {
                    byId[t.thingIDNumber] = t;
                }
            }
            foreach (Pawn p in Find.WorldPawns.AllPawnsAliveOrDead)
            {
                byId[p.thingIDNumber] = p;
            }
        }
        catch (Exception)
        {
        }
        List<ThingDef> allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        foreach (KeyValuePair<int, ushort> pair in seen.OrderBy(x => x.Key))
        {
            int id = pair.Key;
            sb.Append("# ").Append(id).Append(';');
            if (byId.TryGetValue(id, out Thing? t))
            {
                sb.Append(t.def.defName).Append(';').Append(t.LabelShort.Replace(';', ','));
            }
            else
            {
                ThingDef? d = pair.Value < allDefs.Count ? allDefs[pair.Value] : null;
                sb.Append(d?.defName ?? "?").Append(';').Append("(нет на картах; ").Append(d?.thingClass?.FullName ?? "?").Append(", ").Append(d?.modContentPack?.Name ?? "?").Append(')');
            }
            sb.Append('\n');
        }
        sb.Insert(0, $"# since tick {sinceTick}, entries {written}, total recorded {count}\n");
        return sb.ToString();
    }
}

// Контекст для RandRing: какая вещь тикает (вложенные тики — вещь в контейнере — восстанавливают внешнюю).
[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
internal static class Patch_Thing_DoTick_RandRing
{
    [HarmonyPriority(Priority.Last)]
    private static void Prefix(Thing __instance, out long __state)
    {
        __state = ((long)RandRing.CurDef << 32) | (uint)RandRing.CurThing;
        RandRing.CurThing = __instance.thingIDNumber;
        RandRing.CurDef = __instance.def?.index ?? ushort.MaxValue;
    }

    private static void Finalizer(long __state)
    {
        RandRing.CurThing = (int)(uint)(__state & 0xFFFFFFFF);
        RandRing.CurDef = (ushort)(__state >> 32);
    }
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
internal static class Patch_Map_MapPreTick_RandRing
{
    private static void Prefix(out byte __state)
    {
        __state = RandRing.Phase;
        RandRing.Phase = 1;
    }

    private static void Finalizer(byte __state) => RandRing.Phase = __state;
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
internal static class Patch_Map_MapPostTick_RandRing
{
    private static void Prefix(out byte __state)
    {
        __state = RandRing.Phase;
        RandRing.Phase = 2;
    }

    private static void Finalizer(byte __state) => RandRing.Phase = __state;
}

[HarmonyPatch(typeof(RimWorld.Planet.World), nameof(RimWorld.Planet.World.WorldTick))]
internal static class Patch_World_WorldTick_RandRing
{
    private static void Prefix(out byte __state)
    {
        __state = RandRing.Phase;
        RandRing.Phase = 3;
    }

    private static void Finalizer(byte __state) => RandRing.Phase = __state;
}
