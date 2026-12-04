using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Окна, где игра меняет состояние прямо в интерфейсе, и чего не было в RWMLWC (сравнение с RimWorld Multiplayer 1.6,
/// агент B, 02.12): предпочтения наград, рассказчик и сложность посреди игры, снаряжение в караване, вход в портал карты.
/// Действия — статические методы ниже: из интерфейса их вызов уходит командой (MethodCommands), у всех исполняется тело.
/// </summary>
public static class UiGapSync
{
    private static bool IsAuthor => CommandBus.CurrentPlayerId == LockstepClient.PlayerId;

    // ---------- режим группы механоидов (меню кнопки группы) ----------

    /// <summary>
    /// Режим группы. Меню кнопки группы (MechanitorControlGroupGizmo.GetWorkModeOptions) зовёт короткую
    /// SetWorkMode(def), которую JIT встраивает в лямбду меню — перехват на ней не срабатывает (прогон 04.12). Поэтому
    /// действия меню подменяются вызовом этого метода (Patch_MechWorkModeOptions), а он уходит командой.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void SetMechWorkMode(MechanitorControlGroup group, MechWorkModeDef mode)
    {
        group.SetWorkMode(mode);
        TestAutomation.Note($"uigap: mech group {group.Index} mode {mode.defName}");
    }

    // ---------- предпочтения наград (Dialog_RewardPrefsConfig) ----------

    public static void SetRewardPrefs(Faction faction, bool royalFavor, bool goodwill)
    {
        faction.allowRoyalFavorRewards = royalFavor;
        faction.allowGoodwillRewards = goodwill;
        TestAutomation.Note($"uigap: reward prefs {faction.loadID} royal={royalFavor} goodwill={goodwill}");
    }

    private static Dictionary<Faction, (bool royal, bool goodwill)>? rewardBefore;

    internal static void RewardPrefsOpened()
    {
        rewardBefore = Find.FactionManager.AllFactionsListForReading.ToDictionary(f => f, f => (f.allowRoyalFavorRewards, f.allowGoodwillRewards));
    }

    // Окно ставит общую паузу (forcePause): пока оно открыто, тиков нет; изменения уходят командами при закрытии,
    // а у себя возвращаются к прежним до исполнения команды.
    internal static void RewardPrefsClosed()
    {
        if (rewardBefore == null || !CommandBus.CaptureActive) return;
        foreach (var kv in rewardBefore)
        {
            Faction f = kv.Key;
            if (f.allowRoyalFavorRewards == kv.Value.royal && f.allowGoodwillRewards == kv.Value.goodwill) continue;
            bool royal = f.allowRoyalFavorRewards, goodwill = f.allowGoodwillRewards;
            f.allowRoyalFavorRewards = kv.Value.royal;
            f.allowGoodwillRewards = kv.Value.goodwill;
            SetRewardPrefs(f, royal, goodwill); // перехват MethodCommands: команда
        }
        rewardBefore = null;
    }

    // ---------- рассказчик и сложность (Page_SelectStorytellerInGame) ----------

    private static readonly FieldInfo[] DifficultyFields = typeof(Difficulty).GetFields(BindingFlags.Instance | BindingFlags.Public)
        .Where(f => f.FieldType == typeof(float) || f.FieldType == typeof(bool) || f.FieldType == typeof(int)).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();

    internal static string DifficultyText(Difficulty? d)
    {
        if (d == null) return "";
        var sb = new StringBuilder();
        foreach (FieldInfo f in DifficultyFields) sb.Append(f.Name).Append('=').Append(Convert.ToString(f.GetValue(d), CultureInfo.InvariantCulture)).Append(';');
        return sb.ToString();
    }

    private static void ApplyDifficultyText(Difficulty d, string text)
    {
        foreach (string part in text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            FieldInfo? f = eq > 0 ? Array.Find(DifficultyFields, x => x.Name == part.Substring(0, eq)) : null;
            if (f == null) continue;
            string v = part.Substring(eq + 1);
            object value = f.FieldType == typeof(float) ? float.Parse(v, CultureInfo.InvariantCulture)
                : f.FieldType == typeof(int) ? int.Parse(v, CultureInfo.InvariantCulture) : (object)bool.Parse(v);
            f.SetValue(d, value);
        }
    }

    public static void SetStoryteller(StorytellerDef def, DifficultyDef difficultyDef, string difficulty)
    {
        Storyteller st = Current.Game.storyteller;
        bool defChanged = st.def != def;
        st.def = def;
        st.difficultyDef = difficultyDef;
        st.difficulty ??= new Difficulty(difficultyDef);
        ApplyDifficultyText(st.difficulty, difficulty);
        if (defChanged) st.Notify_DefChanged();
        TestAutomation.Note($"uigap: storyteller {def.defName}, {difficultyDef.defName}");
    }

    private static (StorytellerDef def, DifficultyDef diff, Difficulty? obj, string values)? storyBefore;

    internal static void StorytellerOpened()
    {
        Storyteller st = Current.Game.storyteller;
        storyBefore = (st.def, st.difficultyDef, st.difficulty, DifficultyText(st.difficulty));
    }

    internal static void StorytellerClosed()
    {
        if (storyBefore is not { } before || !CommandBus.CaptureActive) return;
        storyBefore = null;
        Storyteller st = Current.Game.storyteller;
        string now = DifficultyText(st.difficulty);
        if (st.def == before.def && st.difficultyDef == before.diff && now == before.values) return;
        StorytellerDef def = st.def;
        DifficultyDef diff = st.difficultyDef;
        bool defChanged = st.def != before.def;
        st.def = before.def;
        st.difficultyDef = before.diff;
        st.difficulty = before.obj ?? st.difficulty;
        if (before.obj != null) ApplyDifficultyText(before.obj, before.values);
        if (defChanged) st.Notify_DefChanged();
        SetStoryteller(def, diff, now); // перехват MethodCommands: команда
    }

    // ---------- снаряжение каравана (WITab_Caravan_Gear) ----------

    private static readonly AccessTools.FieldRef<WITab_Caravan_Gear, Thing> DraggedItem = AccessTools.FieldRefAccess<WITab_Caravan_Gear, Thing>("draggedItem");
    private static readonly AccessTools.FieldRef<WITab_Caravan_Gear, bool> DroppedDraggedItem = AccessTools.FieldRefAccess<WITab_Caravan_Gear, bool>("droppedDraggedItem");

    private static Pawn? WearerOf(Thing thing) => (thing.ParentHolder as Pawn_ApparelTracker)?.pawn ?? (thing.ParentHolder as Pawn_EquipmentTracker)?.pawn;

    private static Caravan? CaravanOf(Thing thing) => WearerOf(thing)?.GetCaravan() ?? (thing.ParentHolder as Pawn_InventoryTracker)?.pawn?.GetCaravan();

    private static void Reject(string text, Pawn p)
    {
        if (IsAuthor) Messages.Message(text, p, MessageTypeDefOf.RejectInput, historical: false);
    }

    /// <summary>Надеть или взять в руки вещь каравана (как WITab_Caravan_Gear.TryEquipDraggedItem, без вкладки и выделения).</summary>
    public static void CaravanEquip(Thing item, Pawn p)
    {
        Caravan? caravan = p.GetCaravan();
        if (caravan == null || item.Destroyed) return;
        List<Pawn> pawns = caravan.PawnsListForReading;
        if (!EquipmentUtility.CanEquip(item, p, out string cantReason)) { Reject("MessageCantEquipCustom".Translate(cantReason.CapitalizeFirst()), p); return; }
        if (item.def.IsWeapon)
        {
            if (p.guest != null && p.guest.IsPrisoner) { Reject("MessageCantEquipCustom".Translate("MessagePrisonerCannotEquipWeapon".Translate(p.Named("PAWN"))), p); return; }
            if (p.WorkTagIsDisabled(WorkTags.Violent)) { Reject("MessageCantEquipIncapableOfViolence".Translate(p.LabelShort, p), p); return; }
            if (p.WorkTagIsDisabled(WorkTags.Shooting) && item.def.IsRangedWeapon) { Reject("MessageCantEquipIncapableOfShooting".Translate(p.LabelShort, p), p); return; }
            if (!p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)) { Reject("MessageCantEquipIncapableOfManipulation".Translate(), p); return; }
        }
        if (item is Apparel apparel && p.apparel != null)
        {
            if (!ApparelUtility.HasPartsToWear(p, apparel.def)) { Reject("MessageCantWearApparelMissingBodyParts".Translate(p.LabelShort, p), p); return; }
            Pawn? wearer = WearerOf(apparel);
            if (wearer != null && wearer.apparel.IsLocked(apparel)) { Reject("MessageCantUnequipLockedApparel".Translate(), p); return; }
            if (p.apparel.WouldReplaceLockedApparel(apparel)) { Reject("MessageWouldReplaceLockedApparel".Translate(p.LabelShort, p), p); return; }
            foreach (Apparel existing in p.apparel.WornApparel.ToList())
            {
                if (ApparelUtility.CanWearTogether(apparel.def, existing.def, p.RaceProps.body)) continue;
                p.apparel.Remove(existing);
                Pawn? to = CaravanInventoryUtility.FindPawnToMoveInventoryTo(existing, pawns, null);
                if (to != null) to.inventory.innerContainer.TryAdd(existing);
                else existing.Destroy();
            }
            p.apparel.Wear((Apparel)apparel.SplitOff(1), dropReplacedApparel: false);
            p.outfits?.forcedHandler.SetForced(apparel, forced: true);
        }
        else if (item is ThingWithComps weapon && p.equipment != null)
        {
            foreach (ThingWithComps existing in p.equipment.AllEquipmentListForReading.ToList())
            {
                p.equipment.Remove(existing);
                Pawn? to = CaravanInventoryUtility.FindPawnToMoveInventoryTo(existing, pawns, null);
                if (to != null) to.inventory.innerContainer.TryAdd(existing);
                else existing.Destroy();
            }
            p.equipment.AddEquipment((ThingWithComps)weapon.SplitOff(1));
        }
        TestAutomation.Note($"uigap: caravan equip {item.def.defName} on {p.thingIDNumber}");
    }

    /// <summary>Снять вещь в инвентарь каравана (как WITab_Caravan_Gear.MoveDraggedItemToInventory).</summary>
    public static void CaravanToInventory(Thing item)
    {
        Caravan? caravan = CaravanOf(item);
        if (caravan == null || item.Destroyed) return;
        Pawn? wearer = WearerOf(item);
        if (item is Apparel apparel && wearer != null && wearer.apparel.IsLocked(apparel)) { Reject("MessageCantUnequipLockedApparel".Translate(), wearer); return; }
        Pawn? to = CaravanInventoryUtility.FindPawnToMoveInventoryTo(item, caravan.PawnsListForReading, null);
        if (to != null) item.holdingOwner.TryTransferToContainer(item, to.inventory.innerContainer, 1);
        TestAutomation.Note($"uigap: caravan to inventory {item.def.defName}");
    }

    internal static bool CaptureEquip(WITab_Caravan_Gear tab, Pawn p)
    {
        Thing item = DraggedItem(tab);
        DroppedDraggedItem(tab) = false;
        DraggedItem(tab) = null!;
        if (item == null) return false;
        string confirm = EquipmentUtility.GetPersonaWeaponConfirmationText(item, p);
        if (!confirm.NullOrEmpty())
        {
            Find.WindowStack.Add(new Dialog_MessageBox(confirm, "Yes".Translate(), () => CaravanEquip(item, p), "No".Translate()));
            return false;
        }
        CaravanEquip(item, p); // перехват MethodCommands: команда
        return false;
    }

    internal static bool CaptureToInventory(WITab_Caravan_Gear tab)
    {
        Thing item = DraggedItem(tab);
        DroppedDraggedItem(tab) = false;
        DraggedItem(tab) = null!;
        if (item != null) CaravanToInventory(item); // перехват MethodCommands: команда
        return false;
    }

    // ---------- вход в портал карты (Dialog_EnterPortal) ----------

    private static readonly FieldInfo PortalField = AccessTools.Field(typeof(Dialog_EnterPortal), "portal");
    private static readonly FieldInfo PortalTransferables = AccessTools.Field(typeof(Dialog_EnterPortal), "transferables");
    private static readonly MethodInfo PortalRecache = AccessTools.Method(typeof(Dialog_EnterPortal), "CalculateAndRecacheTransferables");
    private static readonly MethodInfo PortalTryAccept = AccessTools.Method(typeof(Dialog_EnterPortal), "TryAccept");

    /// <summary>«Принять» в окне входа в портал: груз по номерам вещей — «количество:номер,номер|…».</summary>
    public static void PortalAccept(Thing portalThing, string spec)
    {
        if (portalThing is not MapPortal portal || !portal.Spawned) return;
        var dialog = new Dialog_EnterPortal(portal);
        PortalRecache.Invoke(dialog, null);
        var transferables = (List<TransferableOneWay>)PortalTransferables.GetValue(dialog)!;
        foreach (TransferableOneWay t in transferables) t.AdjustTo(0);
        foreach (string group in spec.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = group.IndexOf(':');
            if (colon <= 0 || !int.TryParse(group.Substring(0, colon), out int count)) continue;
            var ids = new HashSet<int>(group.Substring(colon + 1).Split(',').Select(s => int.TryParse(s, out int v) ? v : -1));
            TransferableOneWay? t = transferables.FirstOrDefault(x => x.things.Any(th => ids.Contains(th.thingIDNumber)));
            t?.AdjustTo(Math.Min(count, t.MaxCount));
        }
        PortalTryAccept.Invoke(dialog, null);
        SharedWindows.CloseMatching(w => w is Dialog_EnterPortal d && ReferenceEquals(PortalField.GetValue(d), portal));
        TestAutomation.Note($"uigap: portal {portal.thingIDNumber} loading by player {CommandBus.CurrentPlayerId}");
    }

    internal static bool CapturePortal(Dialog_EnterPortal dialog, ref bool result)
    {
        var portal = (MapPortal)PortalField.GetValue(dialog)!;
        var transferables = (List<TransferableOneWay>)PortalTransferables.GetValue(dialog)!;
        string spec = string.Join("|", transferables.Where(t => t.CountToTransfer > 0 && t.HasAnyThing)
            .Select(t => t.CountToTransfer + ":" + string.Join(",", t.things.Select(th => th.thingIDNumber))));
        PortalAccept(portal, spec); // перехват MethodCommands: команда
        result = true;
        return false;
    }

    // ---------- порядок колонистов на панели (ColonistBar.Reorder) ----------

    /// <summary>Номера порядка колонистов: "id:порядок,id:порядок".</summary>
    public static void SetDisplayOrders(string spec)
    {
        foreach (string part in spec.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int c = part.IndexOf(':');
            if (c <= 0) continue;
            int id = int.Parse(part.Substring(0, c), CultureInfo.InvariantCulture);
            int order = int.Parse(part.Substring(c + 1), CultureInfo.InvariantCulture);
            if (ValueCodec.FindThingAnywhere(id) is Pawn p && p.playerSettings != null) p.playerSettings.displayOrder = order;
        }
        Find.ColonistBar?.MarkColonistsDirty();
        TestAutomation.Note("uigap: display order " + spec);
    }

    internal static Dictionary<Pawn, int> DisplayOrders() =>
        (Find.ColonistBar?.Entries ?? new List<ColonistBar.Entry>()).Where(e => e.pawn?.playerSettings != null)
            .Select(e => e.pawn).Distinct().ToDictionary(p => p, p => p.playerSettings.displayOrder);

    // Перестановка уже сделана у себя: изменённые номера — командой, у себя вернуть прежние.
    internal static void CaptureReorder(Dictionary<Pawn, int> before)
    {
        var changed = before.Where(kv => kv.Key.playerSettings.displayOrder != kv.Value).ToList();
        if (changed.Count == 0) return;
        string spec = string.Join(",", changed.Select(kv => kv.Key.thingIDNumber + ":" + kv.Key.playerSettings.displayOrder));
        foreach (var kv in changed) kv.Key.playerSettings.displayOrder = kv.Value;
        SetDisplayOrders(spec); // перехват MethodCommands: команда
    }

    // ---------- «скрыть задание» (MainTabWindow_Quests.DoDismissButton) ----------

    public static void SetQuestDismissed(int questId, bool dismissed, bool hidden)
    {
        Quest? q = Find.QuestManager.QuestsListForReading.Find(x => x.id == questId);
        if (q == null) return;
        q.dismissed = dismissed;
        foreach (Quest sub in q.GetSubquests()) sub.dismissed = dismissed;
        q.hiddenInUI = hidden;
        TestAutomation.Note($"uigap: quest {questId} dismissed={dismissed} hidden={hidden}");
    }

    internal static void CaptureQuestDismiss(Quest q, bool dismissed, bool hidden)
    {
        if (q.dismissed == dismissed && q.hiddenInUI == hidden) return;
        bool nowDismissed = q.dismissed, nowHidden = q.hiddenInUI;
        q.dismissed = dismissed;
        foreach (Quest sub in q.GetSubquests()) sub.dismissed = dismissed;
        q.hiddenInUI = hidden;
        SetQuestDismissed(q.id, nowDismissed, nowHidden); // перехват MethodCommands: команда
    }

    // ---------- цвет механоидов (MainTabWindow_Mechs → Faction.AllegianceColor) ----------

    public static void SetMechColor(float r, float g, float b)
    {
        Find.FactionManager.OfPlayer.AllegianceColor = new UnityEngine.Color(r, g, b);
        foreach (Pawn mech in MechanitorUtility.MechsInPlayerFaction()) PortraitsCache.SetDirty(mech);
        TestAutomation.Note($"uigap: mech color {r:0.###},{g:0.###},{b:0.###}");
    }

    // ---------- реформа идеологии (Dialog_ReformIdeo → IdeoDevelopmentUtility.ApplyChangesToIdeo) ----------

    /// <summary>Новая идеология из окна реформы — XML (Scribe), у всех загружается и применяется к прежней.</summary>
    public static void ReformIdeo(Ideo ideo, string packedXml)
    {
        string xml = Unpack(packedXml);
        TestAutomation.Note($"uigap: ideo reform xml {xml.Length} chars, packed {packedXml.Length}");
        Ideo? newIdeo = RWMLWC.Client.Sim.MapEvents.LoadExposable<Ideo>(xml, "идеология реформы");
        if (newIdeo == null) return;
        IdeoDevelopmentUtility.ApplyChangesToIdeo(ideo, newIdeo);
        SharedWindows.CloseMatching(w => w is Dialog_ReformIdeo);
        TestAutomation.Note($"uigap: ideo {ideo.id} reformed, name {ideo.name}, precepts {ideo.PreceptsListForReading.Count}");
    }

    // Идеология с модами в XML — больше 64 КБ (предел строки команды): сжатие и base64.
    private static string Pack(string text)
    {
        using var ms = new System.IO.MemoryStream();
        using (var z = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal))
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            z.Write(b, 0, b.Length);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    private static string Unpack(string packed)
    {
        using var z = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(Convert.FromBase64String(packed)), System.IO.Compression.CompressionMode.Decompress);
        using var rd = new System.IO.StreamReader(z, Encoding.UTF8);
        return rd.ReadToEnd();
    }

    internal static bool CaptureReform(Ideo ideo, Ideo newIdeo)
    {
        ReformIdeo(ideo, Pack(Scribe.saver.DebugOutputFor(newIdeo))); // перехват MethodCommands: команда
        return false;
    }
}

// PreOpen/PostClose этих окон не переопределены (или переопределены с вызовом базового) — патч на Window, с проверкой типа.
[HarmonyPatch(typeof(Window), nameof(Window.PreOpen))]
internal static class Patch_RewardPrefs_Open
{
    // PreOpen/PostClose могут быть объявлены только в Window: тогда патч стоит на всех окнах — проверяем тип.
    private static void Postfix(Window __instance) { if (__instance is Dialog_RewardPrefsConfig && LockstepClient.InSession) UiGapSync.RewardPrefsOpened(); }
}

[HarmonyPatch(typeof(Window), nameof(Window.PostClose))]
internal static class Patch_RewardPrefs_Close
{
    private static void Postfix(Window __instance) { if (__instance is Dialog_RewardPrefsConfig && LockstepClient.InSession) UiGapSync.RewardPrefsClosed(); }
}

[HarmonyPatch(typeof(Window), nameof(Window.PreOpen))]
internal static class Patch_Storyteller_Open
{
    private static void Postfix(Window __instance) { if (__instance is Page_SelectStorytellerInGame && LockstepClient.InSession) UiGapSync.StorytellerOpened(); }
}

[HarmonyPatch(typeof(Window), nameof(Window.PostClose))]
internal static class Patch_Storyteller_Close
{
    private static void Postfix(Window __instance) { if (__instance is Page_SelectStorytellerInGame && LockstepClient.InSession) UiGapSync.StorytellerClosed(); }
}

[HarmonyPatch(typeof(WITab_Caravan_Gear), "TryEquipDraggedItem")]
internal static class Patch_CaravanGear_Equip
{
    private static bool Prefix(WITab_Caravan_Gear __instance, Pawn p) => !CommandBus.CaptureActive || UiGapSync.CaptureEquip(__instance, p);
}

[HarmonyPatch(typeof(WITab_Caravan_Gear), "MoveDraggedItemToInventory")]
internal static class Patch_CaravanGear_ToInventory
{
    private static bool Prefix(WITab_Caravan_Gear __instance) => !CommandBus.CaptureActive || UiGapSync.CaptureToInventory(__instance);
}

[HarmonyPatch(typeof(Dialog_EnterPortal), "TryAccept")]
internal static class Patch_EnterPortal_TryAccept
{
    private static bool Prefix(Dialog_EnterPortal __instance, ref bool __result) => !CommandBus.CaptureActive || UiGapSync.CapturePortal(__instance, ref __result);
}


[HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.Reorder))]
internal static class Patch_ColonistBar_Reorder
{
    private static void Prefix(ref Dictionary<Pawn, int>? __state) => __state = CommandBus.CaptureActive ? UiGapSync.DisplayOrders() : null;
    private static void Postfix(Dictionary<Pawn, int>? __state) { if (__state != null) UiGapSync.CaptureReorder(__state); }
}

[HarmonyPatch(typeof(MainTabWindow_Quests), "DoDismissButton")]
internal static class Patch_Quests_Dismiss
{
    private static readonly AccessTools.FieldRef<MainTabWindow_Quests, Quest> Selected = AccessTools.FieldRefAccess<MainTabWindow_Quests, Quest>("selected");

    private static void Prefix(MainTabWindow_Quests __instance, ref (Quest? q, bool dismissed, bool hidden) __state)
    {
        Quest? q = CommandBus.CaptureActive ? Selected(__instance) : null;
        __state = (q, q?.dismissed ?? false, q?.hiddenInUI ?? false);
    }

    private static void Postfix((Quest? q, bool dismissed, bool hidden) __state)
    {
        if (__state.q != null) UiGapSync.CaptureQuestDismiss(__state.q, __state.dismissed, __state.hidden);
    }
}

[HarmonyPatch(typeof(Faction), nameof(Faction.AllegianceColor), MethodType.Setter)]
internal static class Patch_Faction_AllegianceColor
{
    // Только из интерфейса (окно выбора цвета на вкладке «Механоиды»); у себя цвет поменяется при исполнении команды.
    private static bool Prefix(Faction __instance, UnityEngine.Color value)
    {
        if (!CommandBus.CaptureActive || !__instance.IsPlayer || (UnityEngine.Event.current == null && !MethodCommands.ForceUi)) return true;
        UiGapSync.SetMechColor(value.r, value.g, value.b); // перехват MethodCommands: команда
        return false;
    }
}

[HarmonyPatch(typeof(IdeoDevelopmentUtility), nameof(IdeoDevelopmentUtility.ApplyChangesToIdeo))]
internal static class Patch_IdeoReform_Apply
{
    private static bool Prefix(Ideo ideo, Ideo newIdeo) => !CommandBus.CaptureActive || UiGapSync.CaptureReform(ideo, newIdeo);
}

/// <summary>
/// Пункт меню кнопки группы механоидов (лямбда в MechanitorControlGroupGizmo.GetWorkModeOptions: controlGroup.SetWorkMode(wm)).
/// Перехват на самой SetWorkMode и подмена меню не срабатывали — JIT встраивает их в вызывающий код (прогоны 04.12);
/// лямбду зовут через делегат, её встроить нельзя. В сессии из интерфейса — вместо неё UiGapSync.SetMechWorkMode (команда).
/// </summary>
[HarmonyPatch]
internal static class Patch_MechWorkModeOption
{
    private static MethodBase? TargetMethod()
    {
        foreach (Type t in typeof(MechanitorControlGroupGizmo).GetNestedTypes(AccessTools.all))
        {
            if (AccessTools.Field(t, "wm") == null) continue;
            MethodInfo? m = t.GetMethods(AccessTools.all).FirstOrDefault(x => x.Name.Contains("GetWorkModeOptions") && x.GetParameters().Length == 0);
            if (m != null) return m;
        }
        Log.Warning("[RWMLWC] механоиды: не найден пункт меню режима группы — режим не синхронизируется");
        return null;
    }

    private static bool Prepare() => TargetMethod() != null;

    private static bool Prefix(object __instance)
    {
        if (!LockstepClient.InSession || !CommandBus.CaptureActive) return true;
        Traverse t = Traverse.Create(__instance);
        MechWorkModeDef? mode = t.Field("wm").GetValue<MechWorkModeDef>();
        MechanitorControlGroup? group = t.Field("CS$<>8__locals1").Field("controlGroup").GetValue<MechanitorControlGroup>();
        if (mode == null || group == null) return true;
        UiGapSync.SetMechWorkMode(group, mode);
        return false;
    }
}
