using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Input;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка (метка uigaptest=2) действий, для которых в обычном тестовом сейве нечего трогать. Через 120 тиков после
/// начала сессии оба клиента в тике (одинаково) строят: пленника, механитора с механоидом, караван с одним колонистом
/// и револьвером в инвентаре, ветряк с травой под лопастями, люк (портал карты), задание; идеологию игрока делают
/// изменяемой. Потом игрок 1 по одному делает действия окон тем же вызовом, что окно; через 42 с оба пишут сводку
/// (uigap2-state) — она должна совпасть, и хеши тоже.
/// </summary>
internal static class UiGapTest2
{
    private static int armed = -1;
    private static int baseTick = -1;
    private static bool built;
    private static float start = -1f;
    private static int step;
    private static bool summarized;
    private static int midNotes;

    // Объекты сборки — по номерам (у обоих одинаковые: созданы в тике).
    private static int prisonerId = -1, mechId = -1, caravanPawnId = -1, revolverId = -1, turbineId = -1, portalId = -1;

    private static bool Armed
    {
        get
        {
            if (armed < 0) armed = RWMLWC.Client.World.CaravanSelfTest.ArmKey("uigaptest=2") ? 1 : 0;
            return armed == 1;
        }
    }

    private static Map Map => Find.Maps[0];
    private static List<Pawn> Colonists => Map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
    private static Thing? ById(int id) => id < 0 ? null : ValueCodec.FindThingAnywhere(id);

    /// <summary>В тике у всех клиентов.</summary>
    public static void SimTick()
    {
        if (!Armed || !LockstepClient.InSession || built || Find.Maps.Count == 0) return;
        int now = Find.TickManager.TicksGame;
        if (baseTick < 0) baseTick = now;
        if (now < baseTick + 120) return;
        built = true;
        try { Build(); }
        catch (Exception ex) { TestAutomation.Note("uigaptest2: build FAILED: " + ex); }
    }

    private static IntVec3 FreeSpot(IntVec3 near, IntVec2 size)
    {
        foreach (IntVec3 c in GenRadial.RadialCellsAround(near, 30f, true))
        {
            CellRect r = GenAdj.OccupiedRect(c, Rot4.North, size).ExpandedBy(1);
            if (r.Cells.All(x => x.InBounds(Map) && x.Standable(Map) && x.GetEdifice(Map) == null && x.GetFirstPawn(Map) == null)) return c;
        }
        return near;
    }

    private static void Build()
    {
        List<Pawn> cs = Colonists;
        TestAutomation.Note($"uigaptest2: build at tick {Find.TickManager.TicksGame}, colonists {cs.Count}");
        Pawn c0 = cs[0];
        // пленник
        Faction? enemy = Find.FactionManager.AllFactionsListForReading.Where(f => !f.IsPlayer && f.def.humanlikeFaction && !f.Hidden && !f.temporary && f.HostileTo(Faction.OfPlayer)).OrderBy(f => f.loadID).FirstOrDefault();
        Pawn prisoner = PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, enemy);
        GenSpawn.Spawn(prisoner, FreeSpot(c0.Position, IntVec2.One), Map);
        prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        prisonerId = prisoner.thingIDNumber;
        // механитор и механоид
        if (ModsConfig.BiotechActive)
        {
            c0.health.AddHediff(HediffDefOf.MechlinkImplant, c0.health.hediffSet.GetBrain());
            PawnComponentsUtility.AddAndRemoveDynamicComponents(c0);
            PawnKindDef? kind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Lifter");
            if (kind != null)
            {
                Pawn mech = PawnGenerator.GeneratePawn(kind, Faction.OfPlayer);
                GenSpawn.Spawn(mech, FreeSpot(c0.Position, IntVec2.One), Map);
                c0.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
                mechId = mech.thingIDNumber;
            }
        }
        // ветряк и трава под лопастями
        ThingDef? turbineDef = DefDatabase<ThingDef>.GetNamedSilentFail("WindTurbine");
        if (turbineDef != null)
        {
            Thing turbine = ThingMaker.MakeThing(turbineDef);
            turbine.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(turbine, FreeSpot(c0.Position + new IntVec3(8, 0, 0), turbineDef.size), Map);
            turbineId = turbine.thingIDNumber;
            CompAutoCut? cut = turbine.TryGetComp<CompAutoCut>();
            ThingDef? grass = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Grass");
            if (cut != null && grass != null)
            {
                foreach (IntVec3 c in cut.GetAutoCutCells().Where(c => c.InBounds(Map) && c.GetPlant(Map) == null && c.GetEdifice(Map) == null && grass.CanEverPlantAt(c, Map)).Take(6).ToList())
                {
                    Plant p = (Plant)ThingMaker.MakeThing(grass);
                    p.Growth = 1f;
                    GenSpawn.Spawn(p, c, Map);
                }
            }
        }
        // портал карты (люк, Odyssey) или врата ямы (Anomaly)
        ThingDef? portalDef = DefDatabase<ThingDef>.GetNamedSilentFail("AncientHatch");
        if (portalDef != null)
        {
            Thing portal = ThingMaker.MakeThing(portalDef);
            GenSpawn.Spawn(portal, FreeSpot(c0.Position + new IntVec3(-8, 0, 0), portalDef.size), Map);
            portalId = portal.thingIDNumber;
        }
        // караван: колонист 1 и револьвер в инвентаре
        if (cs.Count >= 3)
        {
            Pawn cp = cs[1];
            ThingDef? gun = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_Revolver");
            if (gun != null)
            {
                Thing rev = ThingMaker.MakeThing(gun);
                cp.inventory.innerContainer.TryAdd(rev);
                revolverId = rev.thingIDNumber;
            }
            CaravanExitMapUtility.ExitMapAndCreateCaravan(new[] { cp }, Faction.OfPlayer, Map.Tile, Map.Tile, PlanetTile.Invalid, sendMessage: false);
            caravanPawnId = cp.thingIDNumber;
        }
        // задание (для «скрыть задание»)
        if (!Find.QuestManager.QuestsListForReading.Any(x => !x.Historical))
        {
            try { QuestUtility.GenerateQuestAndMakeAvailable(QuestScriptDefOf.OpportunitySite_ItemStash, 300f); }
            catch (Exception ex) { TestAutomation.Note("uigaptest2: quest FAILED: " + ex.Message); }
        }
        // идеология игрока — изменяемая (реформа)
        Ideo? ideo = Faction.OfPlayer.ideos?.PrimaryIdeo;
        if (ideo != null && !ideo.Fluid) ideo.Fluid = true;
        TestAutomation.Note($"uigaptest2: built prisoner {prisonerId} mech {mechId} turbine {turbineId} portal {portalId} caravan {caravanPawnId} revolver {revolverId}");
    }

    public static void Frame()
    {
        if (!Armed || !LockstepClient.InSession || Find.CurrentMap == null || !built) return;
        int online = RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count() ?? 1;
        if (online < 2) return;
        float now = Time.realtimeSinceStartup;
        if (start < 0f) start = now;
        float t = now - start;
        if (LockstepClient.PlayerId == 1 && step < 16 && t > 3f + step * 2f) Do(step++);
        // Промежуточные сводки у обоих — между шагами (видно, какое действие что поменяло).
        if (midNotes < 16 && t > 4f + midNotes * 2f) TestAutomation.Note($"uigap2-mid {midNotes++}: " + Summary());
        if (!summarized && t > 42f)
        {
            summarized = true;
            TestAutomation.Note("uigap2-state: " + Summary());
        }
    }

    private static void Ui(string what, Action a)
    {
        MethodCommands.ForceUi = true;
        try { a(); TestAutomation.Note("uigaptest2: " + what); }
        catch (Exception ex) { TestAutomation.Note("uigaptest2: " + what + " FAILED: " + ex); }
        finally { MethodCommands.ForceUi = false; }
    }

    private static Faction? Empire => Find.FactionManager.FirstFactionOfDef(FactionDefOf.Empire);
    private static RoyalTitleDef? Knight => DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Knight");

    private static void Do(int s)
    {
        Pawn? cp = ById(caravanPawnId) as Pawn;
        Pawn? mech = ById(mechId) as Pawn;
        Pawn c2 = Colonists.Count > 2 ? Colonists[2] : Colonists[0];
        switch (s)
        {
            case 0:
                Ui("cut now", () =>
                {
                    CompAutoCut? cut = ById(turbineId)?.TryGetComp<CompAutoCut>();
                    var plants = cut?.GetAutoCutCells().Where(c => c.InBounds(Map)).Select(c => c.GetPlant(Map)).Where(p => p != null).ToList();
                    TestAutomation.Note($"uigaptest2: cut comp {cut?.GetType().Name} plants {plants?.Count} autocut {plants?.Count(p => p!.def.plant.allowAutoCut)} filter {plants?.Count(p => cut!.AutoCutFilter?.Allows(p!.def) ?? false)}");
                    cut?.DesignatePlantsToCut();
                });
                break;
            case 1:
                Ui("caravan equip", () => { if (ById(revolverId) is Thing rev && cp != null) UiGapSync.CaravanEquip(rev, cp); });
                break;
            case 2:
                Ui("caravan to inventory", () =>
                {
                    Apparel? a = cp?.apparel?.WornApparel.OrderBy(x => x.thingIDNumber).FirstOrDefault();
                    if (a != null) UiGapSync.CaravanToInventory(a);
                });
                break;
            case 3:
                Ui("carry if sick", () =>
                {
                    if (cp == null) return;
                    MethodBase m = AccessTools.Method(typeof(WITab_Caravan_Health), "DoRow", new[] { typeof(Rect), typeof(Pawn) });
                    FieldWatch.RunAsDrawnArgs(m, new WITab_Caravan_Health(), new object[] { default(Rect), cp }, () => cp.health.beCarriedByCaravanIfSick = !cp.health.beCarriedByCaravanIfSick);
                });
                break;
            case 4:
                Ui("prisoner ideo", () =>
                {
                    if (ById(prisonerId) is not Pawn pr || pr.guest == null) return;
                    Ideo? other = Find.IdeoManager.IdeosListForReading.Where(i => i != pr.guest.ideoForConversion).OrderBy(i => i.id).FirstOrDefault();
                    Find.Selector.ClearSelection();
                    Find.Selector.Select(pr, playSound: false, forceDesignatorDeselect: false);
                    TestAutomation.Note($"uigaptest2: prisoner ideo {pr.guest.ideoForConversion?.id} -> {other?.id}, selected {Find.Selector.SingleSelectedThing?.thingIDNumber}, ideos {Find.IdeoManager.IdeosListForReading.Count}");
                    MethodBase m = AccessTools.Method(typeof(ITab_Pawn_Visitor), "DoPrisonerTab");
                    FieldWatch.RunAsDrawnArgs(m, new ITab_Pawn_Prisoner(), new object[] { false, new Listing_Standard() }, () => pr.guest.ideoForConversion = other);
                    Find.Selector.ClearSelection();
                });
                break;
            case 5:
                Ui("mech group", () =>
                {
                    Pawn_MechanitorTracker? tr = mech?.GetOverseer()?.mechanitor;
                    if (tr == null || tr.controlGroups.Count < 2) { TestAutomation.Note("uigaptest2: no mech groups " + tr?.controlGroups.Count); return; }
                    tr.controlGroups[1].Assign(mech!);
                });
                break;
            case 6:
                Ui("portal", () =>
                {
                    if (ById(portalId) is not MapPortal portal) return;
                    var dialog = new Dialog_EnterPortal(portal);
                    AccessTools.Method(typeof(Dialog_EnterPortal), "CalculateAndRecacheTransferables").Invoke(dialog, null);
                    var trs = (List<TransferableOneWay>)AccessTools.Field(typeof(Dialog_EnterPortal), "transferables").GetValue(dialog)!;
                    TransferableOneWay? tr = trs.FirstOrDefault(x => x.AnyThing == c2);
                    if (tr == null) { TestAutomation.Note("uigaptest2: no portal transferable"); return; }
                    tr.AdjustTo(1);
                    AccessTools.Method(typeof(Dialog_EnterPortal), "TryAccept").Invoke(dialog, null);
                });
                break;
            case 7:
                Ui("title", () => { if (Empire != null && Knight != null) Colonists[0].royalty.SetTitle(Empire, Knight, grantRewards: false); });
                break;
            case 8:
                Ui("permit", () =>
                {
                    Pawn p = Colonists[0];
                    RoyalTitlePermitDef? permit = DefDatabase<RoyalTitlePermitDef>.AllDefs.OrderBy(d => d.defName).FirstOrDefault(d => d.AvailableForPawn(p, Empire));
                    if (permit != null && Empire != null) p.royalty.AddPermit(permit, Empire);
                });
                break;
            case 9:
                Ui("refund permits", () => { if (Empire != null) Colonists[0].royalty.RefundPermits(8, Empire); });
                break;
            case 10:
                Ui("renounce", () =>
                {
                    if (Empire == null || Knight == null) return;
                    Colonists[0].royalty.SetTitle(Empire, null, grantRewards: false);
                    Colonists[0].royalty.ResetPermitsAndPoints(Empire, Knight);
                });
                break;
            case 11:
                Ui("mech color", () => Find.FactionManager.OfPlayer.AllegianceColor = new Color(0.25f, 0.5f, 0.75f));
                break;
            case 12:
                Ui("quest dismiss", () =>
                {
                    Quest? q = Find.QuestManager.QuestsListForReading.Where(x => !x.Historical).OrderBy(x => x.id).FirstOrDefault();
                    if (q == null) { TestAutomation.Note("uigaptest2: no quest"); return; }
                    bool d = q.dismissed, h = q.hiddenInUI;
                    q.dismissed = !q.dismissed; // как кнопка окна заданий; перехват после неё
                    UiGapSync.CaptureQuestDismiss(q, d, h);
                });
                break;
            case 13:
                Ui("reorder", () =>
                {
                    ColonistBar bar = Find.ColonistBar;
                    var entries = bar.Entries;
                    int group = entries.FirstOrDefault(e => e.pawn != null).group;
                    bar.Reorder(0, 2, group);
                });
                break;
            case 14:
                Ui("ideo reform", () =>
                {
                    Ideo? ideo = Faction.OfPlayer.ideos?.PrimaryIdeo;
                    if (ideo == null) return;
                    Ideo n = IdeoGenerator.MakeIdeo(ideo.foundation.def);
                    ideo.CopyTo(n);
                    n.name = "Reformed " + ideo.name;
                    IdeoDevelopmentUtility.ApplyChangesToIdeo(ideo, n);
                });
                break;
        }
    }

    private static string Summary()
    {
        Pawn? cp = ById(caravanPawnId) as Pawn;
        Pawn? mech = ById(mechId) as Pawn;
        Pawn? pr = ById(prisonerId) as Pawn;
        MapPortal? portal = ById(portalId) as MapPortal;
        Pawn c0 = Colonists[0];
        Quest? q = Find.QuestManager.QuestsListForReading.Where(x => !x.Historical).OrderBy(x => x.id).FirstOrDefault();
        Ideo? ideo = Faction.OfPlayer.ideos?.PrimaryIdeo;
        Color mc = Find.FactionManager.OfPlayer.AllegianceColor;
        return $"cut={Map.designationManager.SpawnedDesignationsOfDef(DesignationDefOf.CutPlant).Count()}"
            + $" carGun={cp?.equipment?.Primary?.thingIDNumber} carApparel={cp?.apparel?.WornApparelCount} carInv={cp?.inventory?.innerContainer.Count} carry={cp?.health.beCarriedByCaravanIfSick}"
            + $" prisonerIdeo={pr?.guest?.ideoForConversion?.id} mechGroup={mech?.GetMechControlGroup()?.Index}"
            + $" portal={portal?.leftToLoad?.Count ?? -1}"
            + $" title={(Empire == null ? "-" : c0.royalty?.GetCurrentTitle(Empire)?.defName ?? "none")} permits={c0.royalty?.AllFactionPermits.Count}"
            + $" favor={(Empire == null ? -1 : c0.royalty?.GetFavor(Empire))} mechColor={mc.r:0.00},{mc.g:0.00},{mc.b:0.00}"
            + $" quest={q?.id}:{q?.dismissed}"
            + $" order={string.Join(",", Colonists.Select(p => p.playerSettings.displayOrder))}"
            + $" ideo={ideo?.name}/{ideo?.PreceptsListForReading.Count}";
    }
}
