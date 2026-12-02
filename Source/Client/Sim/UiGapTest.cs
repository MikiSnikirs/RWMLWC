using System;
using System.Linq;
using RimWorld;
using RWMLWC.Client.Input;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Проверка (метка uigaptest=1): игрок 1 делает действия окон, которых не было в RWMLWC (UiGapSync, новые записи
/// MethodCommands/FieldWatch), тем же вызовом, что окно игры; через 40 с после начала оба клиента пишут сводку
/// состояния (uigap-state) — она должна совпасть, и хеши тоже.
/// </summary>
internal static class UiGapTest
{
    private static int armed = -1;
    private static float start = -1f;
    private static int step;
    private static bool summarized;
    private static Pawn? slaughtered;

    private static bool Armed
    {
        get
        {
            if (armed < 0) armed = RWMLWC.Client.World.CaravanSelfTest.ArmKey("uigaptest=1") ? 1 : 0;
            return armed == 1;
        }
    }

    public static void Frame()
    {
        if (!Armed || !LockstepClient.InSession || Find.CurrentMap == null) return;
        int online = RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count() ?? 1;
        if (online < 2) return;
        float now = Time.realtimeSinceStartup;
        if (start < 0f) start = now;
        float t = now - start;
        if (LockstepClient.PlayerId == 1 && step < 10 && t > 8f + step * 3f && Ready(step)) Do(step++);
        if (!summarized && t > 40f)
        {
            summarized = true;
            TestAutomation.Note("uigap-state: " + Summary());
        }
    }

    private static Map Map => Find.Maps[0];
    private static Pawn? Colonist(int i) => Map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ElementAtOrDefault(i);

    private static void Ui(Action a)
    {
        MethodCommands.ForceUi = true;
        try { a(); }
        catch (Exception ex) { TestAutomation.Note("uigaptest: step FAILED: " + ex.Message); }
        finally { MethodCommands.ForceUi = false; }
    }

    // Снять пометку можно, когда команда постановки уже исполнилась.
    private static bool Ready(int s) => s != 1 || slaughtered == null || Map.designationManager.DesignationOn(slaughtered, DesignationDefOf.Slaughter) != null;

    private static void Do(int s)
    {
        TestAutomation.Note("uigaptest: step " + s);
        switch (s)
        {
            case 0: // колонка «Животные»: забить своё животное, приручить дикое
                Ui(() =>
                {
                    Pawn? own = Map.mapPawns.SpawnedColonyAnimals.OrderBy(p => p.thingIDNumber).FirstOrDefault();
                    if (own != null) { slaughtered = own; Map.designationManager.AddDesignation(new Designation(own, DesignationDefOf.Slaughter)); }
                    Pawn? wild = Map.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal && p.Faction == null).OrderBy(p => p.thingIDNumber).FirstOrDefault();
                    if (wild != null) Map.designationManager.AddDesignation(new Designation(wild, DesignationDefOf.Tame));
                    TestAutomation.Note($"uigaptest: slaughter {own?.thingIDNumber}, tame {wild?.thingIDNumber}");
                });
                break;
            case 1: // снять пометку «забить»
                Ui(() =>
                {
                    Designation? d = slaughtered == null ? null : Map.designationManager.DesignationOn(slaughtered, DesignationDefOf.Slaughter);
                    if (d != null) Map.designationManager.RemoveDesignation(d);
                });
                break;
            case 2: // колонка «Носить с собой»
                Ui(() => Colonist(0)?.inventoryStock.SetCountForGroup(InventoryStockGroupDefOf.Medicine, 2));
                break;
            case 3: // предпочтения наград
                Ui(() =>
                {
                    UiGapSync.RewardPrefsOpened();
                    Faction? f = Find.FactionManager.AllFactionsListForReading.Where(x => !x.IsPlayer && x.CanEverGiveGoodwillRewards).OrderBy(x => x.loadID).FirstOrDefault();
                    if (f != null) f.allowGoodwillRewards = !f.allowGoodwillRewards;
                    UiGapSync.RewardPrefsClosed();
                });
                break;
            case 4: // сложность посреди игры
                Ui(() =>
                {
                    UiGapSync.StorytellerOpened();
                    Current.Game.storyteller.difficulty.threatScale += 0.25f;
                    UiGapSync.StorytellerClosed();
                });
                break;
            case 5: // «казнить виновного» на карточке
                Ui(() =>
                {
                    Pawn? p = Colonist(1);
                    if (p?.guilt == null) return;
                    var method = HarmonyLib.AccessTools.Method(typeof(CharacterCardUtility), nameof(CharacterCardUtility.DrawCharacterCard));
                    FieldWatch.RunAsDrawnArgs(method, null, new object[] { default(Rect), p, null!, default(Rect), true }, () => p.guilt.awaitingExecution = !p.guilt.awaitingExecution);
                });
                break;
            case 6: // роялти: титул и разрешение
                Ui(() =>
                {
                    Pawn? p = Colonist(0);
                    Faction? empire = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Empire);
                    RoyalTitleDef? title = DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Knight");
                    if (p?.royalty == null || empire == null || title == null) { TestAutomation.Note("uigaptest: no royalty"); return; }
                    p.royalty.SetTitle(empire, title, grantRewards: false);
                });
                break;
            case 7:
                Ui(() =>
                {
                    Pawn? p = Colonist(0);
                    Faction? empire = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Empire);
                    if (p?.royalty == null || empire == null) return;
                    RoyalTitlePermitDef? permit = DefDatabase<RoyalTitlePermitDef>.AllDefs.OrderBy(d => d.defName).FirstOrDefault(d => d.AvailableForPawn(p, empire));
                    if (permit != null) p.royalty.AddPermit(permit, empire);
                    TestAutomation.Note("uigaptest: permit " + permit?.defName);
                });
                break;
            case 8: // изгнание
                Ui(() => { Pawn? p = Colonist(2); if (p != null) PawnBanishUtility.Banish(p, true); });
                break;
        }
    }

    private static string Summary()
    {
        Pawn? c0 = Colonist(0), c1 = Colonist(1);
        Faction? empire = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Empire);
        string factions = string.Join(",", Find.FactionManager.AllFactionsListForReading.OrderBy(f => f.loadID).Select(f => (f.allowGoodwillRewards ? "g" : "-") + (f.allowRoyalFavorRewards ? "r" : "-")));
        return $"slaughter={Map.designationManager.SpawnedDesignationsOfDef(DesignationDefOf.Slaughter).Count()} tame={Map.designationManager.SpawnedDesignationsOfDef(DesignationDefOf.Tame).Count()}"
            + $" stock={c0?.inventoryStock.GetDesiredCountForGroup(InventoryStockGroupDefOf.Medicine)} rewards={factions}"
            + $" threat={Current.Game.storyteller.difficulty.threatScale:0.00} guilt={c1?.guilt?.awaitingExecution}"
            + $" title={(empire == null ? "-" : c0?.royalty?.GetCurrentTitle(empire)?.defName ?? "none")} permits={c0?.royalty?.AllFactionPermits.Count ?? -1}"
            + $" colonists={Map.mapPawns.FreeColonistsSpawnedCount}";
    }
}
