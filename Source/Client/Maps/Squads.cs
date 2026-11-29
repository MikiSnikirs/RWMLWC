using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RWMLWC.Client.Input;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Maps;

/// <summary>Отряд: имя, игроки-участники, пешки (по номеру вещи). docs/ARCHITECTURE.md, раздел 12.</summary>
public sealed class Squad : IExposable
{
    public int id;
    public string name = "";
    /// <summary>Цвет отряда, 0xRRGGBB (T-062).</summary>
    public int color;
    public List<int> players = new List<int>();
    public List<int> pawnIds = new List<int>();

    public void ExposeData()
    {
        Scribe_Values.Look(ref id, "id");
        Scribe_Values.Look(ref name, "name", "");
        Scribe_Values.Look(ref color, "color", 0);
        Scribe_Collections.Look(ref players, "players", LookMode.Value);
        Scribe_Collections.Look(ref pawnIds, "pawns", LookMode.Value);
        players ??= new List<int>();
        pawnIds ??= new List<int>();
    }
}

/// <summary>
/// Отряды игры (T-060). Хранятся в сейве, меняются только командами из общего порядка, поэтому
/// одинаковы у всех игроков. Пешка состоит не больше чем в одном отряде.
/// </summary>
public sealed class SquadsComponent : GameComponent
{
    public List<Squad> squads = new List<Squad>();
    public int nextId = 1;

    public SquadsComponent(Game game)
    {
    }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref squads, "rwmlwcSquads", LookMode.Deep);
        Scribe_Values.Look(ref nextId, "rwmlwcNextSquadId", 1);
        squads ??= new List<Squad>();
    }

    public Squad? Get(int id) => squads.FirstOrDefault(s => s.id == id);

    public Squad? SquadOf(int pawnId) => squads.FirstOrDefault(s => s.pawnIds.Contains(pawnId));

    /// <summary>Короткая сводка для сравнения у игроков: «1:Имя[игроки|пешки]; …».</summary>
    public string Digest()
    {
        return string.Join("; ", squads.Select(s =>
            $"{s.id}:{s.name}#{s.color:X6}[{string.Join(",", s.players)}|{string.Join(",", s.pawnIds)}]"));
    }
}

/// <summary>Изменения отрядов: отправка командой и исполнение (у всех клиентов в одной точке общего порядка).</summary>
public static class Squads
{
    private const byte OpCreate = 1;
    private const byte OpRename = 2;
    private const byte OpDelete = 3;
    private const byte OpSetMember = 4;
    private const byte OpAssignPawn = 5;
    private const byte OpSetColor = 6;

    /// <summary>Палитра отрядов: хорошо различимые цвета (0xRRGGBB).</summary>
    public static readonly int[] Palette =
    {
        0xE53935, 0x1E88E5, 0x43A047, 0xFDD835, 0x8E24AA, 0xFB8C00, 0x00ACC1, 0xD81B60, 0x6D4C41, 0xEEEEEE,
    };

    public static Color ToColor(int rgb) => new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    /// <summary>
    /// Имя и цвет отряда меняет его участник; у отряда без участников — любой, кто может отдавать команды на карте.
    /// Правило зависит только от сейва и номера автора — одинаково у всех клиентов.
    /// </summary>
    public static bool CanEditLook(Squad squad, int playerId) => squad.players.Count == 0 || squad.players.Contains(playerId);
    private const int MaxName = 40;

    public static SquadsComponent? Component => RWMLWC.Client.Sim.GameComp<SquadsComponent>.Get();

    /// <summary>Может ли игрок приказывать пешке: она без отряда или он участник её отряда (раздел 12.1).</summary>
    public static bool CanCommand(int playerId, Pawn pawn)
    {
        Squad? squad = Component?.SquadOf(pawn.thingIDNumber);
        return squad == null || squad.players.Contains(playerId);
    }

    /// <summary>Этот игрок может создавать отряды и переводить пешек на карте (интерфейс; сервер проверяет уровень Full).</summary>
    public static bool CanManage(Map map)
    {
        if (!LockstepClient.InSession)
        {
            return true;
        }
        int owner = MapAccess.OwnerOf(map.uniqueID);
        return MapAccess.MyLevel(map.uniqueID) >= PermissionLevel.Full && (owner <= 0 || owner == LockstepClient.PlayerId);
    }

    public static void Create(Map map, string name) => Send(map, OpCreate, w => w.WriteString(Clip(name)));

    public static void Rename(Map map, int squadId, string name) =>
        Send(map, OpRename, w => { w.WriteInt32(squadId); w.WriteString(Clip(name)); }, PermissionLevel.Observer);

    public static void SetColor(Map map, int squadId, int rgb) =>
        Send(map, OpSetColor, w => { w.WriteInt32(squadId); w.WriteInt32(rgb & 0xFFFFFF); }, PermissionLevel.Observer);

    public static void Delete(Map map, int squadId) => Send(map, OpDelete, w => w.WriteInt32(squadId));

    public static void SetMember(Map map, int squadId, int playerId, bool member) =>
        Send(map, OpSetMember, w => { w.WriteInt32(squadId); w.WriteInt32(playerId); w.WriteBool(member); });

    /// <summary>Перевести пешек в отряд; squadId = 0 — убрать из отряда (пешка становится общей).</summary>
    public static void AssignPawns(Map map, int squadId, IEnumerable<Pawn> pawns)
    {
        List<int> ids = pawns.Select(p => p.thingIDNumber).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }
        Send(map, OpAssignPawn, w =>
        {
            w.WriteInt32(squadId);
            w.WriteInt32(ids.Count);
            foreach (int id in ids)
            {
                w.WriteInt32(id);
            }
        });
    }

    private static string Clip(string name)
    {
        name = (name ?? "").Trim();
        return name.Length > MaxName ? name.Substring(0, MaxName) : name;
    }

    private static void Send(Map map, byte op, Action<PacketWriter> body, PermissionLevel required = PermissionLevel.Full)
    {
        PacketWriter w = CommandBus.Begin(map);
        w.WriteByte(op);
        body(w);
        if (LockstepClient.InSession)
        {
            CommandBus.Send(map, CommandKinds.SquadEdit, required, w);
            return;
        }
        // Одиночная игра: сразу, тем же кодом.
        PacketReader r = new PacketReader(w.ToArray());
        CommandContext.Read(ref r);
        Execute(map, ref r);
    }

    /// <summary>Исполнение команды SquadEdit. Только состояние отрядов; Rand не трогает.</summary>
    public static void Execute(Map map, ref PacketReader r)
    {
        SquadsComponent? comp = Component;
        if (comp == null)
        {
            TestAutomation.Note("squads: no component in this game");
            return;
        }
        byte op = r.ReadByte();
        switch (op)
        {
            case OpCreate:
                {
                    string name = Clip(r.ReadString());
                    Squad squad = new Squad { id = comp.nextId++ };
                    squad.color = Palette[(squad.id - 1) % Palette.Length];
                    squad.name = name.Length > 0 ? name : "Отряд " + squad.id;
                    comp.squads.Add(squad);
                    TestAutomation.Note($"squads: created {squad.id} '{squad.name}' by player {CommandBus.CurrentPlayerId}");
                    break;
                }
            case OpRename:
                {
                    int id = r.ReadInt32();
                    string name = Clip(r.ReadString());
                    Squad? squad = comp.Get(id);
                    if (squad != null && name.Length > 0 && LookAllowed(squad))
                    {
                        squad.name = name;
                    }
                    break;
                }
            case OpDelete:
                {
                    int id = r.ReadInt32();
                    comp.squads.RemoveAll(s => s.id == id); // пешки отряда становятся общими
                    break;
                }
            case OpSetMember:
                {
                    int id = r.ReadInt32();
                    int playerId = r.ReadInt32();
                    bool member = r.ReadBool();
                    Squad? squad = comp.Get(id);
                    if (squad == null || playerId <= 0)
                    {
                        break;
                    }
                    if (member && !squad.players.Contains(playerId))
                    {
                        squad.players.Add(playerId);
                        squad.players.Sort();
                    }
                    else if (!member)
                    {
                        squad.players.Remove(playerId);
                    }
                    break;
                }
            case OpAssignPawn:
                {
                    int id = r.ReadInt32();
                    int count = r.ReadCount(1024, 4);
                    Squad? target = id > 0 ? comp.Get(id) : null;
                    if (id > 0 && target == null)
                    {
                        TestAutomation.Note($"squads: assign to missing squad {id} skipped");
                        for (int i = 0; i < count; i++)
                        {
                            r.ReadInt32();
                        }
                        break;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        int pawnId = r.ReadInt32();
                        // Пешка не больше чем в одном отряде: сначала убрать отовсюду.
                        foreach (Squad s in comp.squads)
                        {
                            s.pawnIds.Remove(pawnId);
                        }
                        if (target != null)
                        {
                            target.pawnIds.Add(pawnId);
                        }
                    }
                    target?.pawnIds.Sort();
                    break;
                }
            case OpSetColor:
                {
                    int id = r.ReadInt32();
                    int rgb = r.ReadInt32() & 0xFFFFFF;
                    Squad? squad = comp.Get(id);
                    if (squad != null && LookAllowed(squad))
                    {
                        squad.color = rgb;
                    }
                    break;
                }
            default:
                TestAutomation.Note($"squads: unknown op {op}");
                break;
        }
    }

    private static bool LookAllowed(Squad squad)
    {
        // Одиночная игра: ограничений нет.
        if (!LockstepClient.InSession || CanEditLook(squad, CommandBus.CurrentPlayerId))
        {
            return true;
        }
        SquadRules.RejectAtExecution($"имя и цвет отряда «{squad.name}» меняют его участники", CommandBus.CurrentSeq);
        return false;
    }

    public static string PawnLabel(int pawnId)
    {
        Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
        return pawn != null ? pawn.LabelShortCap : "#" + pawnId;
    }
}

/// <summary>Окно «Отряды»: список отрядов карты, участники, пешки; перевод выделенных пешек.</summary>
public sealed class Dialog_Squads : RWMLWC.Client.SessionView.ModWindow
{
    private Vector2 scroll;

    public override Vector2 InitialSize => new Vector2(520f, 560f);

    public Dialog_Squads()
    {
        doCloseX = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = false;
        preventCameraMotion = false;
        draggable = true;
    }

    private static List<int> PlayerIds()
    {
        List<int> ids = SessionView.SessionUi.Players.Select(p => p.PlayerId).ToList();
        foreach (int id in MapAccess.KnownPlayers)
        {
            if (!ids.Contains(id))
            {
                ids.Add(id);
            }
        }
        if (LockstepClient.PlayerId > 0 && !ids.Contains(LockstepClient.PlayerId))
        {
            ids.Add(LockstepClient.PlayerId);
        }
        ids.Sort();
        return ids;
    }

    private const float Line = 24f, ChipH = 22f, Gap = 6f;

    public override void DoWindowContents(Rect inRect)
    {
        Map? map = Find.CurrentMap;
        SquadsComponent? comp = Squads.Component;
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0f, 0f, 200f, 30f), "Отряды");
        Text.Font = GameFont.Small;
        if (map == null || comp == null)
        {
            Widgets.Label(new Rect(0f, 34f, inRect.width, Line), "Нет открытой карты.");
            FitHeight(34f + Line);
            return;
        }
        bool manage = Squads.CanManage(map);
        List<Pawn> selected = Find.Selector.SelectedPawns.Where(p => p.IsColonist).ToList();
        float y = 34f;
        float hintX = 0f;
        if (manage)
        {
            if (Widgets.ButtonText(new Rect(0f, y, 120f, Line), "Новый отряд"))
            {
                Squads.Create(map, "");
            }
            hintX = 128f;
        }
        Text.Font = GameFont.Tiny;
        GUI.color = new Color(1f, 1f, 1f, 0.7f);
        Widgets.Label(new Rect(hintX, y + 4f, inRect.width - hintX, 20f),
            manage ? $"Выделено колонистов: {selected.Count}. Пешка — не больше чем в одном отряде."
                   : "Создавать отряды и переводить пешек может владелец карты.");
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
        y += Line + 8f;

        List<int> players = PlayerIds();
        float viewW = inRect.width - 16f;
        float contentH = Content(map, comp, players, selected, manage, viewW, false);
        float maxList = InitialSize.y - Margin * 2f - y;
        float listH = Mathf.Min(contentH, maxList);
        Rect outRect = new Rect(0f, y, inRect.width, listH);
        Rect view = new Rect(0f, 0f, viewW, contentH);
        Widgets.BeginScrollView(outRect, ref scroll, view);
        Content(map, comp, players, selected, manage, viewW, true);
        Widgets.EndScrollView();
        FitHeight(y + listH);
    }

    /// <summary>Раскладка отрядов: draw=false — только посчитать высоту.</summary>
    private float Content(Map map, SquadsComponent comp, List<int> players, List<Pawn> selected, bool manage, float w, bool draw)
    {
        float cy = 0f;
        foreach (Squad s in comp.squads.ToList())
        {
            float start = cy;
            bool look = !LockstepClient.InSession || Squads.CanEditLook(s, LockstepClient.PlayerId);
            // Заголовок: цвет (щелчок — сменить), имя (щелчок — переименовать), справа — добавить и удалить.
            if (draw)
            {
                Rect swatch = new Rect(6f, cy + 5f, 16f, 16f);
                Widgets.DrawBoxSolid(swatch, Squads.ToColor(s.color));
                if (look)
                {
                    TooltipHandler.TipRegion(swatch, "Цвет отряда — щелчок, чтобы сменить");
                    if (Widgets.ButtonInvisible(swatch.ExpandedBy(2f)))
                    {
                        int squadId = s.id;
                        List<FloatMenuOption> colors = new List<FloatMenuOption>();
                        foreach (int rgb in Squads.Palette)
                        {
                            int chosen = rgb;
                            colors.Add(new FloatMenuOption("■■■", () => Squads.SetColor(map, squadId, chosen), BaseContent.WhiteTex, Squads.ToColor(rgb)));
                        }
                        Find.WindowStack.Add(new FloatMenu(colors));
                    }
                }
                float right = w - 4f;
                if (manage)
                {
                    Rect del = new Rect(right - 24f, cy + 1f, 24f, Line - 2f);
                    TooltipHandler.TipRegion(del, "Удалить отряд (пешки станут общими)");
                    if (Widgets.ButtonText(del, "✕"))
                    {
                        Squads.Delete(map, s.id);
                    }
                    right -= 28f;
                    string addLabel = $"Добавить ({selected.Count})";
                    float addW = Text.CalcSize(addLabel).x + 20f;
                    Rect add = new Rect(right - addW, cy + 1f, addW, Line - 2f);
                    TooltipHandler.TipRegion(add, "Перевести выделенных колонистов в этот отряд (из прежнего отряда они уйдут)");
                    if (Widgets.ButtonText(add, addLabel) && selected.Count > 0)
                    {
                        Squads.AssignPawns(map, s.id, selected);
                    }
                    right -= addW + 4f;
                }
                Rect name = new Rect(28f, cy, right - 32f, Line);
                Widgets.Label(new Rect(name.x, name.y + 2f, name.width, name.height), s.name);
                if (look)
                {
                    if (Mouse.IsOver(name))
                    {
                        Widgets.DrawHighlight(name);
                    }
                    TooltipHandler.TipRegion(name, "Имя отряда — щелчок, чтобы переименовать");
                    if (Widgets.ButtonInvisible(name))
                    {
                        Find.WindowStack.Add(new Dialog_SquadName(map, s.id, s.name));
                    }
                }
            }
            cy += Line + 2f;

            // Игроки отряда — флажки в строку, с переносом.
            float x = 6f;
            Text.Font = GameFont.Tiny;
            if (draw)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.7f);
                Widgets.Label(new Rect(x, cy + 4f, 60f, 18f), "Игроки:");
                GUI.color = Color.white;
            }
            Text.Font = GameFont.Small;
            x = 64f;
            foreach (int playerId in players)
            {
                string label = SessionView.SessionUi.NameOf(playerId);
                float cw = Math.Min(170f, Text.CalcSize(label).x + 26f);
                if (x + cw > w && x > 64f)
                {
                    x = 64f;
                    cy += ChipH + 2f;
                }
                if (draw)
                {
                    bool member = s.players.Contains(playerId);
                    // Флажок как в панели RWMLWC: не в отряде — пустая рамка, а не красный крестик.
                    Rect box = new Rect(x, cy + 2f, 18f, 18f);
                    if (!member)
                    {
                        GUI.color = new Color(1f, 1f, 1f, 0.35f);
                        Widgets.DrawBox(box.ContractedBy(2f));
                        GUI.color = Color.white;
                    }
                    else
                    {
                        GUI.DrawTexture(box, Widgets.CheckboxOnTex);
                    }
                    Widgets.Label(new Rect(x + 22f, cy + 1f, cw - 22f, ChipH), label);
                    Rect hit = new Rect(x, cy, cw, ChipH);
                    if (manage)
                    {
                        if (Mouse.IsOver(hit))
                        {
                            Widgets.DrawHighlight(hit);
                        }
                        TooltipHandler.TipRegion(hit, member ? "В отряде — щелчок, чтобы убрать" : "Не в отряде — щелчок, чтобы добавить");
                        if (Widgets.ButtonInvisible(hit))
                        {
                            Squads.SetMember(map, s.id, playerId, !member);
                        }
                    }
                }
                x += cw + 10f;
            }
            cy += ChipH + 4f;

            // Пешки — плашками в строку; у владельца на плашке «↩» — сделать пешку общей.
            x = 6f;
            if (s.pawnIds.Count == 0)
            {
                if (draw)
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.6f);
                    Widgets.Label(new Rect(x, cy, 200f, ChipH), "пешек нет");
                    GUI.color = Color.white;
                }
                cy += ChipH;
            }
            else
            {
                foreach (int pawnId in s.pawnIds.ToList())
                {
                    string label = Squads.PawnLabel(pawnId);
                    Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
                    bool canFree = manage && pawn != null;
                    float cw = Text.CalcSize(label).x + 12f + (canFree ? 22f : 0f);
                    if (x + cw > w && x > 6f)
                    {
                        x = 6f;
                        cy += ChipH + 3f;
                    }
                    if (draw)
                    {
                        Rect chip = new Rect(x, cy, cw, ChipH);
                        Widgets.DrawBoxSolid(chip, new Color(1f, 1f, 1f, 0.08f));
                        Widgets.Label(new Rect(chip.x + 6f, chip.y + 1f, cw - 6f, ChipH), label);
                        if (canFree)
                        {
                            Rect free = new Rect(chip.xMax - 21f, chip.y + 1f, 20f, ChipH - 2f);
                            TooltipHandler.TipRegion(free, "Сделать общей (убрать из отряда)");
                            if (Widgets.ButtonText(free, "↩", drawBackground: false))
                            {
                                Squads.AssignPawns(map, 0, new[] { pawn! });
                            }
                        }
                    }
                    x += cw + 4f;
                }
                cy += ChipH;
            }
            cy += 6f;
            if (draw)
            {
                Rect block = new Rect(0f, start - 2f, w, cy - start);
                Widgets.DrawBoxSolid(block, new Color(1f, 1f, 1f, 0.03f));
                GUI.color = new Color(1f, 1f, 1f, 0.15f);
                Widgets.DrawBox(block);
                GUI.color = Color.white;
            }
            cy += Gap;
        }

        // Общие пешки — одной строкой через запятую.
        string shared = string.Join(", ", map.mapPawns.FreeColonists.Where(p => comp.SquadOf(p.thingIDNumber) == null).Select(p => p.LabelShortCap));
        Text.Font = GameFont.Tiny;
        if (draw)
        {
            GUI.color = new Color(1f, 1f, 1f, 0.7f);
            Widgets.Label(new Rect(0f, cy, w, 18f), "Общие пешки (без отряда) — им приказывает любой игрок с полными правами на карту:");
            GUI.color = Color.white;
        }
        cy += 18f;
        Text.Font = GameFont.Small;
        string sharedText = shared.Length > 0 ? shared : "нет";
        float sh = Text.CalcHeight(sharedText, w - 6f);
        if (draw)
        {
            Widgets.Label(new Rect(6f, cy, w - 6f, sh), sharedText);
        }
        cy += sh;
        return cy;
    }
}

/// <summary>Ввод нового имени отряда.</summary>
public sealed class Dialog_SquadName : RWMLWC.Client.SessionView.ModWindow
{
    private readonly Map map;
    private readonly int squadId;
    private string name;

    public override Vector2 InitialSize => new Vector2(360f, 150f);

    public Dialog_SquadName(Map map, int squadId, string name)
    {
        this.map = map;
        this.squadId = squadId;
        this.name = name;
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = true;
        closeOnAccept = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Widgets.Label(new Rect(0f, 0f, inRect.width, 28f), "Имя отряда");
        name = Widgets.TextField(new Rect(0f, 32f, inRect.width, 30f), name);
        if (Widgets.ButtonText(new Rect(inRect.width - 120f, inRect.height - 34f, 120f, 32f), "Готово")
            || (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)))
        {
            Squads.Rename(map, squadId, name);
            Close();
        }
    }
}

/// <summary>Кольцо цвета отряда под его пешками на открытой карте (T-062). Только отрисовка, раз в кадр.</summary>
[HarmonyLib.HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate))]
internal static class Patch_MapInterface_SquadRings
{
    private static readonly Dictionary<int, Material> materials = new Dictionary<int, Material>();
    private static readonly Dictionary<int, Pawn> spawnedById = new Dictionary<int, Pawn>();

    private static void Postfix()
    {
        Map? map = Find.CurrentMap;
        SquadsComponent? comp = Squads.Component;
        if (map == null || comp == null || comp.squads.Count == 0 || RimWorld.Planet.WorldRendererUtility.WorldSelected)
        {
            return;
        }
        // Один проход по пешкам карты вместо поиска каждой по всем вещам карты (каждый кадр).
        spawnedById.Clear();
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            spawnedById[p.thingIDNumber] = p;
        }
        foreach (Squad squad in comp.squads)
        {
            if (!materials.TryGetValue(squad.color, out Material? material))
            {
                material = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Squads.ToColor(squad.color));
                materials[squad.color] = material;
            }
            foreach (int pawnId in squad.pawnIds)
            {
                if (spawnedById.TryGetValue(pawnId, out Pawn pawn))
                {
                    Vector3 center = pawn.DrawPos;
                    center.y = AltitudeLayer.MetaOverlays.AltitudeFor();
                    GenDraw.DrawCircleOutline(center, 0.55f, material);
                }
            }
        }
    }
}
