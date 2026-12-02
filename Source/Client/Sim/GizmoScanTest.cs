using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Input;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Поиск кнопок (гизмо), которые меняют игру без синхронизации (метка gizmoscan=1; gizmolimit=N — секунд на обход).
/// Через 120 тиков после начала оба клиента в тике ставят по одной постройке каждого строимого вида из модов
/// (gizmomods=0 — и из игры). Игрок 1 по очереди выделяет объекты и нажимает каждую ещё не проверенную кнопку
/// (вид кнопки + надпись) прямо с нарисованной панели — тем же путём, что щелчок (GizmoCommands берёт кнопку из
/// панели этого кадра). Меню — первая строка, прицеливание — цель рядом.
/// Проверка 1 (у нажавшего): сохранение объекта (Scribe), хеш карты и мира сразу после нажатия. Синхронная кнопка
/// у себя ничего не меняет — только отправляет команду; изменилось — «LOCAL-CHANGE».
/// Проверка 2 (у обоих): раз в 2500 тиков в тике — слепок сохранений всех объектов обхода (gizmoscan-digest.txt):
/// расхождение после исполнения команд.
/// </summary>
internal static class GizmoScanTest
{
    private static int armed = -1;
    private static bool Armed
    {
        get
        {
            if (armed < 0) armed = RWMLWC.Client.World.CaravanSelfTest.ArmKey("gizmoscan=1") || ReplayPlayer.HasKey("gizmoscan=1") ? 1 : 0;
            return armed == 1;
        }
    }

    private static int baseTick = -1, builtTick = -1;
    private static bool built;
    private static readonly List<int> scanIds = new List<int>();
    private static int spawnedCount, spawnFailed, digestCount;
    private static readonly Dictionary<int, ulong> lastHashes = new Dictionary<int, ulong>();

    private static Map Map => Find.Maps[0];

    // ---------- сборка и слепки (в тике, у обоих) ----------

    public static void SimTick()
    {
        if (!Armed || !LockstepClient.InSession || Find.Maps.Count == 0) return;
        int now = Find.TickManager.TicksGame;
        if (baseTick < 0) baseTick = now;
        if (!built && now >= baseTick + 120)
        {
            try { BuildStep(); }
            catch (Exception ex) { TestAutomation.Note("gizmoscan: build FAILED: " + ex); built = true; builtTick = now; }
        }
        if (built && now > builtTick && (now - builtTick) % 2500 == 0) Digest(now);
    }

    private static bool ModDef(ThingDef d) => d.modContentPack != null && !d.modContentPack.IsOfficialMod;

    private static List<ThingDef>? buildDefs;
    private static int buildIndex;
    private static HashSet<IntVec3> buildUsed = new HashSet<IntVec3>();
    private static IntVec3 buildCursor = new IntVec3(2, 0, 2);
    private static readonly System.Diagnostics.Stopwatch buildWatch = new System.Diagnostics.Stopwatch();
    private const int PerTick = 15;

    // Расстановка по PerTick построек за тик (у обоих одинаково): с модами их сотни, в одном тике игра вставала на минуты.
    private static void BuildStep()
    {
        Map map = Map;
        if (buildDefs == null)
        {
            bool onlyMods = !RWMLWC.Client.World.CaravanSelfTest.ArmKey("gizmomods=0");
            buildDefs = DefDatabase<ThingDef>.AllDefsListForReading
                .Where(d => d.category == ThingCategory.Building && d.BuildableByPlayer && !d.IsFrame && !d.IsBlueprint
                    && d.size.x <= 5 && d.size.z <= 5 && (!onlyMods || ModDef(d)))
                .OrderBy(d => d.defName, StringComparer.Ordinal).ToList();
            TestAutomation.Note($"gizmoscan: building {buildDefs.Count} defs, {PerTick} per tick, from tick {Find.TickManager.TicksGame}");
        }
        buildWatch.Start();
        int end = Math.Min(buildDefs.Count, buildIndex + PerTick);
        for (; buildIndex < end; buildIndex++)
        {
            ThingDef def = buildDefs[buildIndex];
            try
            {
                IntVec3? at = FindSpot(map, def, buildUsed, ref buildCursor);
                if (at == null) { IntVec3 again = new IntVec3(2, 0, 2); at = FindSpot(map, def, buildUsed, ref again); }
                if (at == null) { spawnFailed++; continue; }
                ThingDef? stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                Thing t = ThingMaker.MakeThing(def, stuff);
                if (def.CanHaveFaction) t.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(t, at.Value, map, Rot4.North, WipeMode.Vanish);
                foreach (IntVec3 c in GenAdj.OccupiedRect(at.Value, Rot4.North, def.size).ExpandedBy(1)) { buildUsed.Add(c); if (c.InBounds(map)) map.fogGrid.Unfog(c); }
                spawnedCount++;
            }
            catch (Exception ex)
            {
                spawnFailed++;
                TestAutomation.Note($"gizmoscan: spawn {def.defName} FAILED: {ex.GetType().Name}: {ex.Message}");
            }
            if ((buildIndex + 1) % 100 == 0) TestAutomation.Note($"gizmoscan: placed {buildIndex + 1}/{buildDefs.Count}, {buildWatch.ElapsedMilliseconds} ms so far");
        }
        buildWatch.Stop();
        if (buildIndex < buildDefs.Count) return;
        built = true;
        builtTick = Find.TickManager.TicksGame;
        // Объекты обхода: свои пешки, животные, механоиды и постройки игрока (номера — одинаковые у обоих).
        scanIds.Clear();
        scanIds.AddRange(map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer).Select(p => p.thingIDNumber));
        scanIds.AddRange(map.listerBuildings.allBuildingsColonist.Select(b => b.thingIDNumber));
        scanIds.Sort();
        TestAutomation.Note($"gizmoscan: built in {buildWatch.ElapsedMilliseconds} ms (placing) at tick {builtTick}: defs {buildDefs.Count}, spawned {spawnedCount}, no room/failed {spawnFailed}, scan objects {scanIds.Count}");
        var dw = System.Diagnostics.Stopwatch.StartNew();
        Digest(builtTick);
        TestAutomation.Note($"gizmoscan: first digest {dw.ElapsedMilliseconds} ms");
    }

    private static IntVec3? FindSpot(Map map, ThingDef def, HashSet<IntVec3> used, ref IntVec3 cursor)
    {
        for (int guard = 0; guard < map.Size.x * map.Size.z; guard++)
        {
            IntVec3 c = cursor;
            cursor.x += 1;
            if (cursor.x >= map.Size.x - 6) { cursor.x = 2; cursor.z += 1; }
            if (cursor.z >= map.Size.z - 6) return null;
            CellRect r = GenAdj.OccupiedRect(c, Rot4.North, def.size);
            bool ok = true;
            foreach (IntVec3 x in r.ExpandedBy(1))
            {
                if (!x.InBounds(map) || used.Contains(x) || x.GetEdifice(map) != null || !x.Standable(map) || x.GetFirstPawn(map) != null) { ok = false; break; }
            }
            if (ok && GenConstruct.CanBuildOnTerrain(def, c, map, Rot4.North)) return c;
        }
        return null;
    }

    private static ulong Fnv(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in s) { h ^= ch; h *= 1099511628211UL; }
        return h;
    }

    private static string StateOf(Thing t)
    {
        try { return Scribe.saver.DebugOutputFor(t); }
        catch (Exception ex) { return "error " + ex.GetType().Name; }
    }

    private static void Digest(int tick)
    {
        var sb = new StringBuilder();
        ulong all = 14695981039346656037UL;
        foreach (int id in scanIds)
        {
            Thing? t = ValueCodec.FindThingAnywhere(id);
            ulong h = t == null ? 0UL : Fnv(StateOf(t));
            all = (all ^ h) * 1099511628211UL;
            sb.Append(tick).Append(';').Append(id).Append(';').Append(t?.def.defName ?? "-").Append(';').Append(h.ToString("X16")).Append('\n');
        }
        // Первые слепки: полное сохранение пешек и изменившихся с прошлого слепка вещей — сравнить у игроков по полям.
        if (digestCount++ < 60)
        {
            var xml = new StringBuilder();
            foreach (int id in scanIds)
            {
                Thing? t = ValueCodec.FindThingAnywhere(id);
                if (t == null) continue;
                string s = StateOf(t);
                ulong h = Fnv(s);
                bool changed = !lastHashes.TryGetValue(id, out ulong prev) || prev != h;
                lastHashes[id] = h;
                if (t is Pawn || (changed && digestCount > 1)) xml.Append("=== ").Append(tick).Append(' ').Append(id).Append(' ').Append(t.def.defName).Append('\n').Append(s).Append('\n');
            }
            try { File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", $"gizmoscan-xml-{tick}.txt"), xml.ToString()); } catch (Exception) { }
        }
        try { File.AppendAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "gizmoscan-digest.txt"), sb.ToString()); }
        catch (Exception ex) { TestAutomation.Note("gizmoscan: digest write FAILED: " + ex.Message); }
        TestAutomation.Note($"gizmoscan-digest tick {tick}: {all:X16} ({scanIds.Count})");
    }

    // ---------- обход (игрок 1, в кадре) ----------

    private enum Stage { Next, Wait, Click, After, Done }
    private static Stage stage = Stage.Next;
    private static float start = -1f, stageAt;
    private static int targetIdx = -1;
    private static Thing? target;
    private static readonly HashSet<string> tested = new HashSet<string>();
    private static HashSet<Window>? baseline;
    private static int lastTick = -1;
    private static float lastTickAt, lastStallNote;
    private static bool viewNoted;

    // Окна, открытые после начала обхода (в том числе общие окна, открывшиеся с опозданием), — закрыть.
    private static string CloseStrays()
    {
        if (baseline == null) return "";
        var sb = new StringBuilder();
        foreach (Window w in Find.WindowStack.Windows.ToList())
        {
            if (baseline.Contains(w) || w is ImmediateWindow || w is MainTabWindow) continue; // панель осмотра — от выделения
            sb.Append(' ').Append(w.GetType().Name);
            w.Close(false);
        }
        if (Find.Targeter.IsTargeting) Find.Targeter.StopTargeting();
        // Выбор клетки на карте мира (караван, путь): держит общую паузу (LockstepClient.ForcePausedInSession).
        if (Find.TilePicker.Active) { Find.TilePicker.StopTargeting(); sb.Append(" TilePicker"); }
        if (Find.WorldRoutePlanner.Active) { Find.WorldRoutePlanner.Stop(); sb.Append(" WorldRoutePlanner"); }
        return sb.ToString();
    }

    /// <summary>У обоих клиентов: вид ушёл с карты (кнопка, исполненная командой, не должна менять камеру у других).</summary>
    public static void ViewCheck()
    {
        if (!Armed || !built || !LockstepClient.InSession || Find.Maps.Count == 0) return;
        bool off = RimWorld.Planet.WorldRendererUtility.WorldSelected || Find.CurrentMap != Map;
        if (off && !viewNoted)
        {
            viewNoted = true;
            TestAutomation.Note($"gizmoscan: VIEW-CHANGED on player {LockstepClient.PlayerId} at tick {Find.TickManager.TicksGame}: world={RimWorld.Planet.WorldRendererUtility.WorldSelected}, map={Find.CurrentMap?.uniqueID}");
        }
        if (!off) viewNoted = false;
        if (off && LockstepClient.PlayerId != 1) { Current.Game.CurrentMap = Map; CameraJumper.TryHideWorld(); }
    }
    private static int clicks, localChanges, captured, menus, targets, windows, sliderDrags;
    private static (string key, string label, string owner, int capturedBefore, string state, ulong map, ulong world, int windows)? pending;

    private static readonly AccessTools.FieldRef<List<Gizmo>> gridFirst =
        AccessTools.StaticFieldRefAccess<List<Gizmo>>(AccessTools.Field(typeof(GizmoGridDrawer), "firstGizmos"));
    private static readonly FieldInfo? targeterAction = AccessTools.Field(typeof(Targeter), "action");
    private static readonly FieldInfo? floatMenuOptions = AccessTools.Field(typeof(FloatMenu), "options");

    private static float limit = -1f;
    private static float Limit
    {
        get
        {
            if (limit >= 0f) return limit;
            limit = 540f;
            try
            {
                string arm = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
                foreach (string line in File.ReadAllLines(arm))
                {
                    if (line.Trim().StartsWith("gizmolimit=", StringComparison.Ordinal) && float.TryParse(line.Trim().Substring(11), out float v)) limit = v;
                }
            }
            catch (Exception) { }
            return limit;
        }
    }

    public static void Frame()
    {
        if (!Armed || !built || LockstepClient.PlayerId != 1 || !LockstepClient.InSession || ReplayPlayer.Active) return;
        if (stage == Stage.Done) { MenuFrame(); return; }
        int online = RWMLWC.Client.Maps.PlayerPresence.Component?.OnlinePlayers().Count() ?? 1;
        if (online < 2) return;
        float now = Time.realtimeSinceStartup;
        if (start < 0f) { start = now; baseline = new HashSet<Window>(Find.WindowStack.Windows); }
        if (now - start > Limit) { Finish("time limit"); return; }
        int tickNow = Find.TickManager.TicksGame;
        if (tickNow != lastTick) { lastTick = tickNow; lastTickAt = now; }
        else if (now - lastTickAt > 3f && now - lastStallNote > 10f)
        {
            lastStallNote = now;
            TestAutomation.Note($"gizmoscan: STALL at tick {tickNow} for {now - lastTickAt:0}s, paused={Find.TickManager.Paused}, forcePause={LockstepClient.ForcePausedInSession()} tilePicker={Find.TilePicker.Active}, windows: {string.Join(", ", Find.WindowStack.Windows.Where(w => !(w is ImmediateWindow)).Select(w => w.GetType().Name))}; closing:{CloseStrays()}");
        }
        switch (stage)
        {
            case Stage.Next:
                string strays = CloseStrays();
                if (strays != "") TestAutomation.Note("gizmoscan: closed late windows:" + strays);
                target = null;
                while (target == null)
                {
                    targetIdx++;
                    if (targetIdx >= scanIds.Count) { Finish("all objects"); return; }
                    Thing? t = ValueCodec.FindThingAnywhere(scanIds[targetIdx]);
                    if (t != null && t.Spawned && t.Map == Map && !t.Destroyed) target = t;
                }
                if (RimWorld.Planet.WorldRendererUtility.WorldSelected || Find.CurrentMap != Map) { Current.Game.CurrentMap = Map; CameraJumper.TryHideWorld(); }
                Find.Selector.ClearSelection();
                Find.Selector.Select(target, playSound: false, forceDesignatorDeselect: false);
                stage = Stage.Wait; stageAt = now;
                break;
            case Stage.Wait:
                if (now - stageAt > 0.15f) stage = Stage.Click;
                break;
            case Stage.Click:
                if (pending == null && chosen == null) { string late = CloseStrays(); if (late != "") TestAutomation.Note("gizmoscan: closed late windows:" + late); }
                // нажатие — в DrawGizmoGrid (OnClick); здесь: панели нет больше секунды — объект без кнопок
                if (now - stageAt > 1.5f)
                {
                    if (targetIdx < 5) TestAutomation.Note($"gizmoscan diag: no click for {target?.def.defName}, grid draws {drawCalls}, selected {(target != null && Find.Selector.IsSelected(target))}, sel count {Find.Selector.NumSelected}");
                    stage = Stage.Next;
                }
                break;
            case Stage.After:
                if (now - stageAt < 0.35f) return;
                AfterClick();
                stage = Stage.Click; stageAt = now;
                break;
        }
    }

    private static string GizmoKey(Gizmo g) => g.GetType().FullName + "|" + ((g as Command)?.defaultLabel ?? "");

    /// <summary>Из постфикса GizmoGridDrawer.DrawGizmoGrid: в этом кадре панель нарисована — нажать следующую кнопку.</summary>
    private static int drawCalls;
    private static bool clickThisDraw;
    private static Gizmo? chosen;
    private static (string state, ulong map, ulong world, int captured, int windows) beforeClick;
    private static HashSet<Window> windowsBefore = new HashSet<Window>();
    private static Event? savedEvent;

    /// <summary>Префикс GizmoGridDrawer.DrawGizmoGrid: в этой отрисовке нажать следующую непроверенную кнопку.</summary>
    internal static void BeforeGridDraw()
    {
        drawCalls++;
        clickThisDraw = false;
        chosen = null;
        if (!Armed || stage != Stage.Click || target == null || pending != null || Event.current == null || Event.current.type != EventType.Repaint) return;
        if (!Find.Selector.IsSelected(target)) { stage = Stage.Next; return; }
        clickThisDraw = true;
        // Щелчок игра обрабатывает в событии мыши: на эту отрисовку — событие «кнопка мыши отпущена».
        savedEvent = Event.current;
        Event.current = new Event { type = EventType.MouseUp, button = 0, mousePosition = new Vector2(-1000f, -1000f) };
    }

    /// <summary>Префикс ProcessGizmoState (локальная функция DrawGizmoGrid): отметить выбранную кнопку нажатой — дальше игра сама.</summary>
    internal static void OnGizmoState(Gizmo giz, ref GizmoResult gizmoResult)
    {
        if (!clickThisDraw || chosen != null || giz == null || giz is Designator || giz.Disabled || !giz.Visible) return;
        string label = (giz as Command)?.defaultLabel ?? "";
        if (label.StartsWith("DEV", StringComparison.OrdinalIgnoreCase)) return;
        if (tested.Contains(GizmoKey(giz))) return;
        chosen = giz;
        tested.Add(GizmoKey(giz));
        beforeClick = (StateOf(target!), MapStateHasher.Compute(Map).total, WorldStateHasher.Compute(), GizmoCommands.Captured, Find.WindowStack.Count);
        windowsBefore = new HashSet<Window>(Find.WindowStack.Windows);
        gizmoResult = new GizmoResult(GizmoState.Interacted, new Event { type = EventType.MouseUp, button = 0 });
        // Ползунок: «перетащить» на 37% — как Gizmo_Slider.GizmoOnGUI (запись Target во время отрисовки кнопки).
        if (giz is Gizmo_Slider slider && !SliderSync.HandledElsewhere(slider))
        {
            MethodInfo? set = AccessTools.PropertySetter(slider.GetType(), "Target");
            Gizmo_Slider? prev = SliderSync.Drawing;
            SliderSync.Drawing = slider;
            try { set?.Invoke(slider, new object[] { 0.37f }); sliderDrags++; }
            catch (Exception ex) { TestAutomation.Note($"gizmoscan: slider {GizmoKey(giz)} set threw {ex.GetType().Name}"); }
            finally { SliderSync.Drawing = prev; }
        }
    }

    /// <summary>Финализатор DrawGizmoGrid: вернуть событие, записать итог нажатия.</summary>
    internal static void AfterGridDraw()
    {
        if (!clickThisDraw) return;
        clickThisDraw = false;
        if (savedEvent != null) { Event.current = savedEvent; savedEvent = null; }
        if (chosen == null)
        {
            stage = Stage.Next; // непроверенных кнопок у объекта нет
            return;
        }
        Gizmo giz = chosen;
        chosen = null;
        Thing owner = target!;
        string key = GizmoKey(giz);
        string ownerText = owner.def.defName + "#" + owner.thingIDNumber;
        clicks++;
        bool wasCaptured = GizmoCommands.Captured > beforeClick.captured;
        if (wasCaptured) captured++;
        string change = ChangeText(owner, beforeClick.state, beforeClick.map, beforeClick.world);
        if (change != "") localChanges++;
        TestAutomation.Note($"gizmoscan: click {ownerText} [{key}] tick {Find.TickManager.TicksGame} {(wasCaptured ? "command" : "local")}{(change != "" ? " LOCAL-CHANGE " + change : "")}");
        pending = (key, (giz as Command)?.defaultLabel ?? "", ownerText, beforeClick.captured, "", 0UL, 0UL, beforeClick.windows);
        stage = Stage.After; stageAt = Time.realtimeSinceStartup;
    }

    private static string ChangeText(Thing owner, string before, ulong mapBefore, ulong worldBefore)
    {
        var parts = new List<string>();
        if (StateOf(owner) != before) parts.Add("object");
        if (MapStateHasher.Compute(Map).total != mapBefore) parts.Add("map");
        if (WorldStateHasher.Compute() != worldBefore) parts.Add("world");
        return string.Join("+", parts);
    }

    // Через 0,35 с после нажатия: команда исполнилась — меню, прицеливание, окно.
    private static void AfterClick()
    {
        if (pending is not { } p || target == null) { pending = null; return; }
        pending = null;
        Thing owner = target;
        string before = StateOf(owner);
        ulong mapBefore = MapStateHasher.Compute(Map).total, worldBefore = WorldStateHasher.Compute();
        string what = "";
        if (VirtualUi.TestChooseFirstOption(Map)) { menus++; what = "menu(command)"; }
        else if (Find.WindowStack.Windows.OfType<FloatMenu>().FirstOrDefault() is FloatMenu fm)
        {
            menus++;
            var options = floatMenuOptions?.GetValue(fm) as List<FloatMenuOption>;
            FloatMenuOption? first = options?.FirstOrDefault(o => !o.Disabled && o.action != null);
            what = "menu(local) " + (first?.Label ?? "-");
            try { first?.Chosen(true, fm); } catch (Exception ex) { what += " threw " + ex.GetType().Name; }
            fm.Close(false);
        }
        else if (Find.Targeter.IsTargeting)
        {
            targets++;
            what = "target";
            LocalTargetInfo cell = new LocalTargetInfo(owner.Position + new IntVec3(2, 0, 0));
            try
            {
                ITargetingSource? src = Find.Targeter.targetingSource;
                if (targeterAction?.GetValue(Find.Targeter) is Action<LocalTargetInfo> act) { what += "(action)"; act(cell); }
                else if (src != null)
                {
                    // Как настоящий прицел: только цель, которую разрешают параметры источника (сначала колонисты).
                    var candidates = Map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Select(p => new LocalTargetInfo(p))
                        .Concat(new[] { new LocalTargetInfo(owner), cell });
                    LocalTargetInfo t = candidates.FirstOrDefault(c => src.targetParams.CanTarget(c.ToTargetInfo(Map)) && src.ValidateTarget(c, false));
                    if (!t.IsValid) { what += "(no valid target)"; if (Find.Targeter.IsTargeting) Find.Targeter.StopTargeting(); goto doneTarget; }
                    // Как Targeter: у турели — OrderAttack, у пешки — OrderForceTarget.
                    if (src.Caster is Building_Turret turret) { what += "(turret)"; turret.OrderAttack(t); }
                    else { what += "(source)"; src.OrderForceTarget(t); }
                }
            }
            catch (Exception ex) { what += " threw " + ex.GetType().Name; }
            doneTarget:
            if (Find.Targeter.IsTargeting) Find.Targeter.StopTargeting();
        }
        // Окна, открытые нажатием (в том числе окна RWMLWC), — закрыть; служебные ImmediateWindow (сообщения) не трогать.
        foreach (Window w in Find.WindowStack.Windows.ToList())
        {
            if (windowsBefore.Contains(w) || w is FloatMenu || w is ImmediateWindow) continue;
            windows++;
            what += " window " + w.GetType().Name;
            w.Close(false);
        }
        // Кнопка могла увести вид на карту мира или другую карту («посмотреть орбиту», «перейти к месту»).
        if (RimWorld.Planet.WorldRendererUtility.WorldSelected || Find.CurrentMap != Map)
        {
            what += " view-back";
            if (Find.CurrentMap != Map) Current.Game.CurrentMap = Map;
            CameraJumper.TryHideWorld();
        }
        if (what == "") return;
        string change = what.StartsWith("menu(command)", StringComparison.Ordinal) || what.StartsWith("target", StringComparison.Ordinal) || what.StartsWith("menu(local)", StringComparison.Ordinal)
            ? ChangeText(owner, before, mapBefore, worldBefore) : "";
        if (change != "") localChanges++;
        TestAutomation.Note($"gizmoscan: after {p.owner} [{p.key}] {what}{(change != "" ? " LOCAL-CHANGE " + change : "")}");
    }

    // ---------- фаза 2: правый щелчок колонистом по объектам (меню приказов, gizmoscan_menus=1) ----------

    private static int menuIdx = -1, menuClicks, menuChosen;
    private static float menuAt, menuStart = -1f;
    private static bool menuSent;

    private static float MenuLimit
    {
        get
        {
            try
            {
                string arm = Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt");
                foreach (string raw in File.ReadAllLines(arm))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("menulimit=", StringComparison.Ordinal) && float.TryParse(line.Substring(10), out float v)) return v;
                }
            }
            catch (Exception) { }
            return 240f;
        }
    }

    /// <summary>Как игрок: выделен колонист, правый щелчок по объекту — команда (меню открывается у автора), первая строка.</summary>
    private static void MenuFrame()
    {
        if (!RWMLWC.Client.World.CaravanSelfTest.ArmKey("gizmoscan_menus=1")) return;
        float now = Time.realtimeSinceStartup;
        if (menuStart < 0f)
        {
            menuStart = now;
            try
            {
                foreach (string raw in File.ReadAllLines(Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "arm-determinism-run.txt")))
                    if (raw.Trim().StartsWith("menufrom=", StringComparison.Ordinal) && int.TryParse(raw.Trim().Substring(9), out int from)) menuIdx = from - 1;
            }
            catch (Exception) { }
            TestAutomation.Note($"gizmoscan: menus phase start from object {menuIdx + 1}");
        }
        if (now - menuStart > MenuLimit || menuIdx >= scanIds.Count)
        {
            if (menuIdx != int.MaxValue)
            {
                CloseStrays();
                TestAutomation.Note($"gizmoscan: menus done: right clicks {menuClicks}, options chosen {menuChosen}, objects {Math.Min(menuIdx, scanIds.Count)}/{scanIds.Count}");
                menuIdx = int.MaxValue;
            }
            return;
        }
        if (menuSent)
        {
            if (now - menuAt < 0.4f) return;
            if (VirtualUi.TestChooseFirstOption(Map)) menuChosen++;
            menuSent = false;
            menuAt = now;
            return;
        }
        if (now - menuAt < 0.25f) return;
        string strays = CloseStrays();
        if (strays != "") TestAutomation.Note("gizmoscan: closed late windows:" + strays);
        Pawn? colonist = Map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault(p => !p.Drafted && !p.Downed);
        if (colonist == null) { menuIdx = scanIds.Count; return; }
        Thing? t = null;
        while (t == null && ++menuIdx < scanIds.Count)
        {
            Thing? c = ValueCodec.FindThingAnywhere(scanIds[menuIdx]);
            if (c != null && c.Spawned && c.Map == Map && c != colonist && !(c is Pawn)) t = c;
        }
        if (t == null) return;
        Find.Selector.ClearSelection();
        Find.Selector.Select(colonist, playSound: false, forceDesignatorDeselect: false);
        MapClickCommands.Send(Map, t.DrawPos);
        menuClicks++;
        menuSent = true;
        menuAt = now;
    }

    private static void Finish(string why)
    {
        stage = Stage.Done;
        string left = CloseStrays();
        if (left != "") TestAutomation.Note("gizmoscan: closed at end:" + left);
        Find.Selector.ClearSelection();
        TestAutomation.Note($"gizmoscan: done ({why}): objects {Math.Min(targetIdx + 1, scanIds.Count)}/{scanIds.Count}, gizmo kinds {tested.Count}, clicks {clicks}, commands {captured}, menus {menus}, targets {targets}, windows {windows}, slider drags {sliderDrags}, LOCAL-CHANGE {localChanges}");
    }
}

[HarmonyPatch(typeof(GizmoGridDrawer), nameof(GizmoGridDrawer.DrawGizmoGrid))]
internal static class Patch_GizmoGridDrawer_GizmoScan
{
    private static void Prefix() => GizmoScanTest.BeforeGridDraw();
    private static void Finalizer() => GizmoScanTest.AfterGridDraw();
}

// Локальная функция ProcessGizmoState внутри DrawGizmoGrid (имя компилятора) — по ней игра узнаёт нажатую кнопку.
[HarmonyPatch]
internal static class Patch_GizmoGridDrawer_ProcessGizmoState_GizmoScan
{
    private static MethodBase? TargetMethod() =>
        AccessTools.GetDeclaredMethods(typeof(GizmoGridDrawer)).FirstOrDefault(m => m.Name.Contains("ProcessGizmoState"));

    private static bool Prepare() => TargetMethod() != null;

    private static void Prefix(object[] __args)
    {
        if (__args.Length < 2 || __args[0] is not Gizmo giz || __args[1] is not GizmoResult result) return;
        GizmoResult r = result;
        GizmoScanTest.OnGizmoState(giz, ref r);
        __args[1] = r;
    }
}
