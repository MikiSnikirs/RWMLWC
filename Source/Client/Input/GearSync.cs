using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;
using Verse.AI;

namespace RWMLWC.Client.Input;

/// <summary>
/// Вкладка «Снаряжение»: «Выбросить» (ITab_Pawn_Gear.InterfaceDrop — снять одежду, бросить оружие, выложить из
/// инвентаря) и «Съесть» (FoodUtility.IngestFromInventoryNow) шли только у нажавшего. Теперь — команда мира
/// (операция 67): пешка, вещь (ищется среди её одежды, снаряжения и инвентаря), действие; у всех то же, что делает вкладка.
/// </summary>
public static class GearSync
{
    public const byte OpGear = 67;
    private const byte DoDrop = 0, DoIngest = 1, DoUnforce = 2;
    internal static bool Executing;

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static bool OnDrop(object tab, Thing t)
    {
        if (!ShouldSend() || t == null)
        {
            return true;
        }
        Pawn? pawn = Traverse.Create(tab).Property("SelPawnForGear").GetValue<Pawn>();
        return pawn == null || !Send(pawn, t, DoDrop);
    }

    internal static bool OnIngest(Pawn pawn, Thing t) => !ShouldSend() || pawn == null || t == null || !Send(pawn, t, DoIngest);

    /// <summary>«Снять принудительное» во вкладке «Назначения» (OutfitForcedHandler.Reset).</summary>
    internal static bool OnUnforceAll(OutfitForcedHandler handler)
    {
        if (!ShouldSend())
        {
            return true;
        }
        Pawn? pawn = Find.Maps.SelectMany(m => m.mapPawns.AllPawns).FirstOrDefault(p => p.outfits?.forcedHandler == handler);
        return pawn == null || !Send(pawn, null, DoUnforce);
    }

    private static bool Send(Pawn pawn, Thing? t, byte what)
    {
        Map? map = pawn.MapHeld;
        if (map == null)
        {
            return false;
        }
        WorldCommands.SendOp(OpGear, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(pawn.thingIDNumber);
            w.WriteInt32(t?.thingIDNumber ?? -1);
            w.WriteByte(what);
        });
        return true;
    }

    private static Thing? FindOn(Pawn pawn, int id) =>
        (Thing?)pawn.apparel?.WornApparel.FirstOrDefault(a => a.thingIDNumber == id)
        ?? (Thing?)pawn.equipment?.AllEquipmentListForReading.FirstOrDefault(e => e.thingIDNumber == id)
        ?? pawn.inventory?.innerContainer.FirstOrDefault(x => x.thingIDNumber == id);

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int pawnId = r.ReadInt32();
        int thingId = r.ReadInt32();
        byte what = r.ReadByte();
        Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
        if (what == DoUnforce)
        {
            if (pawn?.outfits != null)
            {
                Executing = true;
                try
                {
                    pawn.outfits.forcedHandler.Reset();
                }
                finally
                {
                    Executing = false;
                }
                TestAutomation.Note($"gear: unforce all of {pawn.LabelShort}, player {CommandBus.CurrentPlayerId}");
            }
            return;
        }
        Thing? t = pawn == null ? null : FindOn(pawn, thingId);
        if (pawn == null || t == null || pawn.MapHeld == null)
        {
            TestAutomation.Note($"gear: pawn {pawnId} or thing {thingId} not found, dropped");
            return;
        }
        MapRandContext.Enter(pawn.MapHeld);
        Executing = true;
        try
        {
            if (what == DoIngest)
            {
                FoodUtility.IngestFromInventoryNow(pawn, t);
            }
            else if (t is Apparel ap && pawn.apparel != null && pawn.apparel.WornApparel.Contains(ap))
            {
                pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.RemoveApparel, ap), JobTag.Misc);
            }
            else if (t is ThingWithComps eq && pawn.equipment != null && pawn.equipment.AllEquipmentListForReading.Contains(eq))
            {
                pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.DropEquipment, eq), JobTag.Misc);
            }
            else if (!t.def.destroyOnDrop && pawn.Spawned)
            {
                pawn.inventory.innerContainer.TryDrop(t, pawn.Position, pawn.Map, ThingPlaceMode.Near, out Thing _);
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"gear: {(what == DoIngest ? "ingest" : "drop")} {t.def.defName} ({thingId}) by {pawn.LabelShort}, player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(ITab_Pawn_Gear), "InterfaceDrop")]
internal static class Patch_ITab_Pawn_Gear_InterfaceDrop
{
    private static bool Prefix(ITab_Pawn_Gear __instance, Thing t) => GearSync.OnDrop(__instance, t);
}

[HarmonyPatch(typeof(FoodUtility), nameof(FoodUtility.IngestFromInventoryNow))]
internal static class Patch_FoodUtility_IngestFromInventoryNow
{
    private static bool Prefix(Pawn pawn, Thing inv) => GearSync.OnIngest(pawn, inv);
}

[HarmonyPatch(typeof(OutfitForcedHandler), nameof(OutfitForcedHandler.Reset))]
internal static class Patch_OutfitForcedHandler_Reset
{
    private static bool Prefix(OutfitForcedHandler __instance) => GearSync.OnUnforceAll(__instance);
}
