using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Вкладки содержимого (ITab_ContentsBase и наследники: капсула и шаттл, портал, саркофаг, хранилище генов, книжная
/// полка, манекен, а также вкладки модов): кнопка «выбросить» (OnDropThing) и «убрать из погрузки»
/// (OnDropToLoadThing) шли только у нажавшего — issue Multiplayer #221 «Dropping items contained in transport
/// pod/shuttle is not synced». Теперь — команда мира (операция 70): вещь-хранилище, тип вкладки, вещь (или номер
/// строки погрузки), количество; у всех вкладка исполняет то же при выделенном хранилище.
/// </summary>
public static class ContentsDropSync
{
    public const byte OpDrop = 70;
    private const byte DoDrop = 0, DoUnload = 1;
    internal static bool Executing;

    private static readonly Type[] DropArgs = { typeof(Thing), typeof(int) };
    private static readonly Type[] UnloadArgs = { typeof(TransferableOneWay), typeof(int) };

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static void PatchAll(Harmony harmony)
    {
        int n = 0;
        foreach (Type type in new[] { typeof(ITab_ContentsBase) }.Concat(GenTypes.AllSubclasses(typeof(ITab_ContentsBase))))
        {
            MethodInfo? drop = AccessTools.DeclaredMethod(type, "OnDropThing", DropArgs);
            if (drop != null && !drop.IsAbstract)
            {
                harmony.Patch(drop, prefix: new HarmonyMethod(typeof(ContentsDropSync), nameof(DropPrefix)));
                n++;
            }
            MethodInfo? unload = AccessTools.DeclaredMethod(type, "OnDropToLoadThing", UnloadArgs);
            if (unload != null && !unload.IsAbstract)
            {
                harmony.Patch(unload, prefix: new HarmonyMethod(typeof(ContentsDropSync), nameof(UnloadPrefix)));
                n++;
            }
        }
        Log.Message("[RWMLWC] вкладки содержимого: «выбросить» — командой (методов " + n + ")");
    }

    private static bool DropPrefix(ITab_ContentsBase __instance, Thing t, int count)
    {
        if (!ShouldSend() || t == null)
        {
            return true;
        }
        return !Send(__instance, DoDrop, t.thingIDNumber, t.def.defName, count);
    }

    private static bool UnloadPrefix(ITab_ContentsBase __instance, TransferableOneWay t, int count)
    {
        if (!ShouldSend() || t == null)
        {
            return true;
        }
        Thing? holder = Find.Selector.SingleSelectedThing;
        int index = holder == null ? -1 : LeftToLoad(holder)?.IndexOf(t) ?? -1;
        return index < 0 || !Send(__instance, DoUnload, index, t.ThingDef?.defName ?? "", count);
    }

    private static List<TransferableOneWay>? LeftToLoad(Thing holder) =>
        holder.TryGetComp<CompTransporter>()?.leftToLoad ?? (holder as MapPortal)?.leftToLoad;

    private static bool Send(ITab_ContentsBase tab, byte what, int id, string defName, int count)
    {
        Thing? holder = Find.Selector.SingleSelectedThing;
        Map? map = holder?.MapHeld;
        if (holder == null || map == null)
        {
            return false; // не понять, чья это вкладка — пусть идёт как есть
        }
        WorldCommands.SendOp(OpDrop, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(holder.thingIDNumber);
            w.WriteString(tab.GetType().FullName ?? "");
            w.WriteByte(what);
            w.WriteInt32(id);
            w.WriteString(defName);
            w.WriteInt32(count);
        });
        return true;
    }

    private static Thing? FindContained(ITab_ContentsBase tab, Thing holder, int id)
    {
        foreach (Thing t in tab.container ?? (IList<Thing>)Array.Empty<Thing>())
        {
            if (t != null && t.thingIDNumber == id)
            {
                return t;
            }
        }
        List<Thing> held = new List<Thing>();
        if (holder is IThingHolder th)
        {
            ThingOwnerUtility.GetAllThingsRecursively(th, held, allowUnreal: true);
        }
        if (holder is ThingWithComps twc)
        {
            foreach (ThingComp comp in twc.AllComps)
            {
                if (comp is IThingHolder ch)
                {
                    ThingOwnerUtility.GetAllThingsRecursively(ch, held, allowUnreal: true);
                }
            }
        }
        return held.FirstOrDefault(t => t.thingIDNumber == id);
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int holderId = r.ReadInt32();
        string tabName = r.ReadString();
        byte what = r.ReadByte();
        int id = r.ReadInt32();
        string defName = r.ReadString();
        int count = r.ReadInt32();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        Thing? holder = map == null ? null : ValueCodec.FindThing(map, holderId);
        Type? tabType = GenTypes.GetTypeInAnyAssembly(tabName);
        ITab_ContentsBase? tab = tabType == null || !typeof(ITab_ContentsBase).IsAssignableFrom(tabType) ? null : InspectTabManager.GetSharedInstance(tabType) as ITab_ContentsBase;
        if (map == null || holder == null || tab == null || count <= 0)
        {
            TestAutomation.Note($"contents: holder {holderId} or tab {tabName} not found, dropped");
            return;
        }
        List<object> selection = Find.Selector.SelectedObjects;
        List<object> saved = new List<object>(selection);
        selection.Clear();
        selection.Add(holder); // вкладка работает с выделенной вещью (ITab.SelThing)
        MapRandContext.Enter(map);
        Executing = true;
        string done = "dropped";
        try
        {
            if (what == DoDrop)
            {
                Thing? t = FindContained(tab, holder, id);
                if (t == null || t.def.defName != defName)
                {
                    done = "thing not found";
                }
                else
                {
                    AccessTools.Method(tabType, "OnDropThing", DropArgs).Invoke(tab, new object[] { t, Math.Min(count, t.stackCount) });
                }
            }
            else
            {
                List<TransferableOneWay>? list = LeftToLoad(holder);
                TransferableOneWay? t = list != null && id >= 0 && id < list.Count ? list[id] : null;
                if (t == null || (t.ThingDef?.defName ?? "") != defName)
                {
                    done = "load row not found";
                }
                else
                {
                    AccessTools.Method(tabType, "OnDropToLoadThing", UnloadArgs).Invoke(tab, new object[] { t, Math.Min(count, t.CountToTransfer) });
                }
            }
        }
        finally
        {
            Executing = false;
            selection.Clear();
            selection.AddRange(saved);
        }
        TestAutomation.Note($"contents: {(what == DoDrop ? "drop" : "unload")} {defName} x{count} from {holder.def.defName} ({holderId}): {done}, player {CommandBus.CurrentPlayerId}");
    }
}

[StaticConstructorOnStartup]
internal static class ContentsDropSyncStartup
{
    static ContentsDropSyncStartup()
    {
        try
        {
            ContentsDropSync.PatchAll(RwmlwcMod.HarmonyInstance);
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] вкладки содержимого: патч не поставлен: " + ex);
        }
    }
}
