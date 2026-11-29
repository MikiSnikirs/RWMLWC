using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Maps;

/// <summary>
/// Владельцы карт и права игроков (T-033, клиентская часть T-031). Таблицу ведёт сервер и присылает
/// целиком (Permissions); здесь она хранится для интерфейса и для предварительной проверки:
/// команду без прав клиент не отправляет, а сразу говорит игроку. Решает всё равно сервер.
///
/// Все карты загружены у всех игроков, поэтому «перейти в поселение друга» — это просто
/// переключить вид на его карту; управлять на ней можно в пределах выданных прав.
/// </summary>
public static class MapAccess
{
    private sealed class MapEntry
    {
        public int owner;
        public Dictionary<int, PermissionLevel> grants = new Dictionary<int, PermissionLevel>();
        /// <summary>Права «управляющего» (v7): действуют, только пока владельца нет в сети.</summary>
        public HashSet<int> untilReturn = new HashSet<int>();
    }

    private static readonly Dictionary<int, MapEntry> table = new Dictionary<int, MapEntry>();
    private static readonly SortedSet<int> knownPlayers = new SortedSet<int>();

    /// <summary>Таблица получена хотя бы раз (сервер с протоколом v2).</summary>
    public static bool HasTable { get; private set; }

    public static IEnumerable<int> KnownPlayers => knownPlayers;

    public static void Reset()
    {
        table.Clear();
        knownPlayers.Clear();
        HasTable = false;
    }

    /// <summary>Запомнить игрока, о котором стало известно (списка игроков сервер пока не шлёт).</summary>
    public static void NotePlayer(int playerId)
    {
        if (playerId > 0)
        {
            knownPlayers.Add(playerId);
        }
    }

    public static void OnPermissions(PermissionsMessage message)
    {
        table.Clear();
        foreach (MapPermissions map in message.Maps)
        {
            MapEntry entry = new MapEntry { owner = map.OwnerPlayerId };
            NotePlayer(map.OwnerPlayerId);
            foreach (PermissionGrant grant in map.Grants)
            {
                entry.grants[grant.PlayerId] = grant.Level;
                if (grant.UntilReturn)
                {
                    entry.untilReturn.Add(grant.PlayerId);
                }
                NotePlayer(grant.PlayerId);
            }
            table[map.MapId] = entry;
        }
        HasTable = true;
    }

    /// <summary>Владелец карты; 0 — карта свободна.</summary>
    public static int OwnerOf(int mapId)
    {
        return table.TryGetValue(mapId, out MapEntry? entry) ? entry.owner : 0;
    }

    /// <summary>Уровень игрока на карте по правилам сервера: мир и свободная карта открыты всем.</summary>
    public static PermissionLevel LevelOf(int mapId, int playerId)
    {
        if (mapId == ProtocolIds.WorldMapId || !table.TryGetValue(mapId, out MapEntry? entry) || entry.owner <= 0)
        {
            return PermissionLevel.Full;
        }
        if (entry.owner == playerId)
        {
            return PermissionLevel.Full;
        }
        if (!entry.grants.TryGetValue(playerId, out PermissionLevel level))
        {
            return PermissionLevel.None;
        }
        // Управляющий (v7): права «пока меня нет» действуют, только пока владелец не в сети.
        if (entry.untilReturn.Contains(playerId) && SessionView.SessionUi.Players.Any(p => p.PlayerId == entry.owner && p.Online))
        {
            return PermissionLevel.None;
        }
        return level;
    }

    /// <summary>Выданный уровень, как в таблице, без учёта «пока меня нет» (для окна владельца).</summary>
    public static PermissionLevel GrantedLevel(int mapId, int playerId) =>
        table.TryGetValue(mapId, out MapEntry? entry) && entry.grants.TryGetValue(playerId, out PermissionLevel level) ? level : PermissionLevel.None;

    public static PermissionLevel MyLevel(int mapId) => LevelOf(mapId, LockstepClient.PlayerId);

    public static void Claim(Map map)
    {
        LockstepClient.SendRaw(new MapClaimMessage { MapId = map.uniqueID });
    }

    public static void Grant(int mapId, int playerId, PermissionLevel level, bool untilReturn = false)
    {
        LockstepClient.SendRaw(new GrantPermissionMessage { MapId = mapId, PlayerId = playerId, Level = level, UntilReturn = untilReturn });
    }

    /// <summary>Права игрока на карте выданы «только пока владельца нет» (управляющий, v7).</summary>
    // T-075 (задача B, взята с разрешения владельца 24.11): соавторы колонии получают полный доступ к её карте сами.
    // Выдаёт хозяин карты своим клиентом (сервер принимает выдачу только от хозяина), пока он в сети; повторно —
    // не раньше, чем через 300 кадров, если сервер ещё не прислал новую таблицу.
    private static readonly Dictionary<(int map, int player), int> autoGrantFrame = new Dictionary<(int, int), int>();

    public static void AutoGrantCoauthors()
    {
        if (!LockstepClient.InSession || !HasTable || Current.Game == null)
        {
            return;
        }
        RWMLWC.Client.World.ColoniesComponent? colonies = RWMLWC.Client.World.Colonies.Component;
        if (colonies == null)
        {
            return;
        }
        int me = LockstepClient.PlayerId;
        int frame = Time.frameCount;
        foreach (Map map in Find.Maps)
        {
            if (OwnerOf(map.uniqueID) != me || !(map.Parent is RimWorld.Planet.Settlement settlement))
            {
                continue;
            }
            foreach (int member in colonies.MembersOf(settlement))
            {
                if (member == me || GrantedLevel(map.uniqueID, member) >= PermissionLevel.Full)
                {
                    continue;
                }
                if (autoGrantFrame.TryGetValue((map.uniqueID, member), out int last) && frame - last < 300)
                {
                    continue;
                }
                autoGrantFrame[(map.uniqueID, member)] = frame;
                Grant(map.uniqueID, member, PermissionLevel.Full);
                RWMLWC.Client.Sim.TestAutomation.Note($"access: co-author {member} of colony {settlement.ID} gets Full on map {map.uniqueID} automatically");
            }
        }
    }

    public static bool IsUntilReturn(int mapId, int playerId) =>
        table.TryGetValue(mapId, out MapEntry? entry) && entry.untilReturn.Contains(playerId);

    public static string LevelLabel(PermissionLevel level)
    {
        switch (level)
        {
            case PermissionLevel.None: return "нет доступа";
            case PermissionLevel.Observer: return "наблюдатель";
            case PermissionLevel.Build: return "стройка";
            default: return "полный";
        }
    }
}

/// <summary>Окно «Карты и права»: чья карта, мой уровень, переход на карту, заявка, выдача прав.</summary>
public sealed class Dialog_MapAccess : RWMLWC.Client.SessionView.ModWindow
{
    private Vector2 scroll;

    public override Vector2 InitialSize => new Vector2(560f, 480f);

    private static readonly PermissionLevel[] Levels = { PermissionLevel.None, PermissionLevel.Observer, PermissionLevel.Build, PermissionLevel.Full };

    // Короткие подписи для кнопок уровня; полное название — в подсказке.
    private static string ShortLevel(PermissionLevel level) => level switch
    {
        PermissionLevel.None => "нет",
        PermissionLevel.Observer => "смотрит",
        PermissionLevel.Build => "стройка",
        _ => "полный",
    };

    public Dialog_MapAccess()
    {
        doCloseX = true;
        draggable = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = false;
        preventCameraMotion = false;
    }

    private const float Row = 24f;

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, 240f, 30f), "Карты и права");
        Text.Font = GameFont.Small;
        if (Widgets.ButtonText(new Rect(inRect.xMax - 120f, inRect.y + 2f, 90f, Row), "Отряды"))
        {
            Find.WindowStack.Add(new Dialog_Squads());
        }
        float y = inRect.y + 34f;
        if (!LockstepClient.InSession)
        {
            Widgets.Label(new Rect(inRect.x, y, inRect.width, Row), "Сетевая игра не идёт.");
            FitHeight(y + Row);
            return;
        }
        Text.Font = GameFont.Tiny;
        GUI.color = new Color(1f, 1f, 1f, 0.7f);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, 18f), "Вы — " + SessionView.SessionUi.NameOf(LockstepClient.PlayerId) + " (игрок " + LockstepClient.PlayerId + ")" + (MapAccess.HasTable ? "" : " · таблица прав от сервера ещё не получена"));
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
        y += 22f;

        List<Map> maps = Find.Maps;
        List<int> others = MapAccess.KnownPlayers.Concat(SessionView.SessionUi.Players.Select(p => p.PlayerId)).Distinct().Where(p => p != LockstepClient.PlayerId).OrderBy(p => p).ToList();
        float viewW = inRect.width - 16f;
        float contentH = 0f;
        foreach (Map map in maps)
        {
            contentH += Row + 4f + (MapAccess.OwnerOf(map.uniqueID) == LockstepClient.PlayerId ? others.Count * (Row + 2f) : 0f) + 6f;
        }
        float listH = Mathf.Min(contentH, InitialSize.y - Margin * 2f - y);
        Rect outRect = new Rect(inRect.x, y, inRect.width, listH);
        Rect viewRect = new Rect(0f, 0f, viewW, contentH);
        Widgets.BeginScrollView(outRect, ref scroll, viewRect);
        float cy = 0f;
        foreach (Map map in maps)
        {
            int owner = MapAccess.OwnerOf(map.uniqueID);
            bool mine = owner == LockstepClient.PlayerId;
            string ownerText = owner <= 0 ? "свободна" : (mine ? "моя" : SessionView.SessionUi.NameOf(owner));
            string name = map.Parent != null ? map.Parent.LabelCap : ("Карта " + map.uniqueID);
            Rect head = new Rect(0f, cy, viewW, Row);
            Widgets.DrawBoxSolid(head, new Color(1f, 1f, 1f, map == Find.CurrentMap ? 0.08f : 0.04f));
            Widgets.Label(new Rect(6f, cy + 2f, 200f, Row), name + (map == Find.CurrentMap ? "  ◄" : ""));
            GUI.color = new Color(1f, 1f, 1f, 0.75f);
            Widgets.Label(new Rect(210f, cy + 2f, 200f, Row), ownerText + " · вы: " + MapAccess.LevelLabel(MapAccess.MyLevel(map.uniqueID)));
            GUI.color = Color.white;
            float bx = viewW - 4f;
            if (owner <= 0)
            {
                bx -= 70f;
                if (Widgets.ButtonText(new Rect(bx, cy + 1f, 70f, Row - 2f), "Занять"))
                {
                    MapAccess.Claim(map);
                }
                bx -= 4f;
            }
            if (map != Find.CurrentMap)
            {
                bx -= 74f;
                if (Widgets.ButtonText(new Rect(bx, cy + 1f, 74f, Row - 2f), "Перейти"))
                {
                    // Переключение вида — только интерфейс этого игрока, на симуляцию не влияет.
                    Current.Game.CurrentMap = map;
                    Find.CameraDriver.JumpToCurrentMapLoc(map.Center);
                }
            }
            cy += Row + 4f;
            if (mine)
            {
                foreach (int player in others)
                {
                    PermissionLevel level = MapAccess.GrantedLevel(map.uniqueID, player);
                    Widgets.Label(new Rect(14f, cy + 2f, 130f, Row), SessionView.SessionUi.NameOf(player));
                    // Уровень — переключатель из четырёх кнопок; выбранная подсвечена.
                    for (int i = 0; i < Levels.Length; i++)
                    {
                        Rect button = new Rect(146f + i * 72f, cy, 70f, Row);
                        if (Levels[i] == level)
                        {
                            Widgets.DrawBoxSolid(button, new Color(0.95f, 0.75f, 0.3f, 0.35f));
                        }
                        TooltipHandler.TipRegion(button, "Права: " + MapAccess.LevelLabel(Levels[i]));
                        if (Widgets.ButtonText(button, ShortLevel(Levels[i])) && Levels[i] != level)
                        {
                            MapAccess.Grant(map.uniqueID, player, Levels[i], MapAccess.IsUntilReturn(map.uniqueID, player));
                        }
                    }
                    // Управляющий: права действуют, только пока меня нет; сервер снимет их, когда я вернусь.
                    if (level != PermissionLevel.None)
                    {
                        bool until = MapAccess.IsUntilReturn(map.uniqueID, player);
                        bool now = until;
                        Rect untilRect = new Rect(146f + Levels.Length * 72f + 6f, cy, viewW - (146f + Levels.Length * 72f + 6f), Row);
                        Widgets.CheckboxLabeled(untilRect, "пока нет", ref now);
                        TooltipHandler.TipRegion(untilRect, "Права действуют, только пока вас нет в игре; когда вернётесь, сервер их снимет (режим «управляющий»)");
                        if (now != until)
                        {
                            MapAccess.Grant(map.uniqueID, player, level, now);
                        }
                    }
                    cy += Row + 2f;
                }
            }
            cy += 6f;
        }
        Widgets.EndScrollView();
        FitHeight(y + listH);
    }
}
