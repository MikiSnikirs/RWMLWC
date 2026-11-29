using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;
using Verse.AI.Group;

namespace RWMLWC.Client.Input;

/// <summary>
/// Пси-ритуалы Anomaly: кнопка «Начать» окна Dialog_BeginPsychicRitual (Start: def.MakeNewLord(assignments) и откат
/// ритуала) шла только у нажавшего. Теперь в сессии из интерфейса уходит команда мира (операция 58: ритуал, карта, цель,
/// роли с пешками, принудительные роли), окно закрывается, а у всех роли собираются заново через
/// def.BuildRoleAssignments(цель), создаётся лорд и ставится откат — как в Start.
/// </summary>
[HarmonyPatch(typeof(Dialog_BeginPsychicRitual), "Start")]
public static class PsychicRitualSync
{
    public const byte OpBegin = 58;

    private static readonly AccessTools.FieldRef<Dialog_BeginPsychicRitual, PsychicRitualDef> DefRef = AccessTools.FieldRefAccess<Dialog_BeginPsychicRitual, PsychicRitualDef>("psychicRitualDef");
    private static readonly AccessTools.FieldRef<Dialog_BeginPsychicRitual, PsychicRitualRoleAssignments> AssignmentsRef = AccessTools.FieldRefAccess<Dialog_BeginPsychicRitual, PsychicRitualRoleAssignments>("assignments");
    private static readonly AccessTools.FieldRef<Dialog_BeginPsychicRitual, Map> MapRef = AccessTools.FieldRefAccess<Dialog_BeginPsychicRitual, Map>("map");
    private static readonly AccessTools.FieldRef<PsychicRitualRoleAssignments, Dictionary<PsychicRitualRoleDef, List<Pawn>>> RolesRef = AccessTools.FieldRefAccess<PsychicRitualRoleAssignments, Dictionary<PsychicRitualRoleDef, List<Pawn>>>("roleAssignments");
    private static readonly AccessTools.FieldRef<PsychicRitualRoleAssignments, Dictionary<Pawn, PsychicRitualRoleDef>> PawnsRef = AccessTools.FieldRefAccess<PsychicRitualRoleAssignments, Dictionary<Pawn, PsychicRitualRoleDef>>("pawnAssignments");
    private static readonly AccessTools.FieldRef<PsychicRitualRoleAssignments, Dictionary<Pawn, PsychicRitualRoleDef>> ForcedRef = AccessTools.FieldRefAccess<PsychicRitualRoleAssignments, Dictionary<Pawn, PsychicRitualRoleDef>>("forcedAssignments");

    private static bool Prefix(Dialog_BeginPsychicRitual __instance)
    {
        if (!RitualSync.ShouldSend())
        {
            return true;
        }
        PsychicRitualDef def = DefRef(__instance);
        PsychicRitualRoleAssignments a = AssignmentsRef(__instance);
        Map map = MapRef(__instance);
        if (def == null || a == null || map == null)
        {
            return true;
        }
        TargetInfo target = a.Target;
        Dictionary<PsychicRitualRoleDef, List<Pawn>> roles = RolesRef(a) ?? new Dictionary<PsychicRitualRoleDef, List<Pawn>>();
        Dictionary<Pawn, PsychicRitualRoleDef> forced = ForcedRef(a) ?? new Dictionary<Pawn, PsychicRitualRoleDef>();
        WorldCommands.SendOp(OpBegin, w =>
        {
            w.WriteString(def.defName);
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(target.HasThing ? target.Thing.thingIDNumber : -1);
            ValueCodec.WriteCell(w, target.Cell);
            List<KeyValuePair<PsychicRitualRoleDef, List<Pawn>>> list = roles.Where(kv => kv.Value.Count > 0).ToList();
            w.WriteInt32(list.Count);
            foreach (KeyValuePair<PsychicRitualRoleDef, List<Pawn>> kv in list)
            {
                w.WriteString(kv.Key.defName);
                w.WriteInt32(kv.Value.Count);
                foreach (Pawn p in kv.Value)
                {
                    w.WriteInt32(p.thingIDNumber);
                }
            }
            w.WriteInt32(forced.Count);
            foreach (KeyValuePair<Pawn, PsychicRitualRoleDef> kv in forced.OrderBy(kv => kv.Key.thingIDNumber))
            {
                w.WriteInt32(kv.Key.thingIDNumber);
                w.WriteString(kv.Value.defName);
            }
        });
        TestAutomation.Note($"psychic ritual: begin '{def.defName}' sent: pawns {roles.Sum(kv => kv.Value.Count)}");
        __instance.Close();
        return false;
    }

    public static void Execute(ref PacketReader r)
    {
        string defName = r.ReadString();
        int mapId = r.ReadInt32();
        int thingId = r.ReadInt32();
        IntVec3 cell = ValueCodec.ReadCell(ref r);
        int nRoles = r.ReadCount(64, 8);
        List<(string role, List<int> pawns)> roles = new List<(string, List<int>)>();
        for (int i = 0; i < nRoles; i++)
        {
            string role = r.ReadString();
            int n = r.ReadCount(256, 4);
            List<int> ids = new List<int>();
            for (int j = 0; j < n; j++)
            {
                ids.Add(r.ReadInt32());
            }
            roles.Add((role, ids));
        }
        int nForced = r.ReadCount(256, 8);
        List<(int pawn, string role)> forcedIds = new List<(int, string)>();
        for (int i = 0; i < nForced; i++)
        {
            forcedIds.Add((r.ReadInt32(), r.ReadString()));
        }

        PsychicRitualDef? def = DefDatabase<PsychicRitualDef>.GetNamedSilentFail(defName);
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (def == null || map == null)
        {
            TestAutomation.Note($"psychic ritual: {defName} or map {mapId} not found, dropped");
            return;
        }
        MapRandContext.Enter(map);
        TargetInfo target = thingId >= 0 && ValueCodec.FindThing(map, thingId) is Thing t ? new TargetInfo(t) : new TargetInfo(cell, map);
        if (thingId >= 0 && !target.HasThing)
        {
            TestAutomation.Note($"psychic ritual: target {thingId} gone, dropped");
            return;
        }
        PsychicRitualRoleAssignments a = def.BuildRoleAssignments(target);
        Dictionary<PsychicRitualRoleDef, List<Pawn>> roleDict = RolesRef(a);
        Dictionary<Pawn, PsychicRitualRoleDef> pawnDict = PawnsRef(a);
        foreach (List<Pawn> l in roleDict.Values)
        {
            l.Clear();
        }
        pawnDict.Clear();
        foreach ((string roleName, List<int> ids) in roles)
        {
            PsychicRitualRoleDef? role = roleDict.Keys.FirstOrDefault(k => k.defName == roleName);
            if (role == null)
            {
                continue;
            }
            foreach (int id in ids)
            {
                if (ValueCodec.FindPawnAnywhere(id) is Pawn p && !pawnDict.ContainsKey(p))
                {
                    roleDict[role].Add(p);
                    pawnDict[p] = role;
                }
            }
        }
        if (forcedIds.Count > 0)
        {
            Dictionary<Pawn, PsychicRitualRoleDef> forced = new Dictionary<Pawn, PsychicRitualRoleDef>();
            foreach ((int id, string roleName) in forcedIds)
            {
                PsychicRitualRoleDef? role = roleDict.Keys.FirstOrDefault(k => k.defName == roleName);
                if (role != null && ValueCodec.FindPawnAnywhere(id) is Pawn p)
                {
                    forced[p] = role;
                }
            }
            ForcedRef(a) = forced;
        }
        // MakeNewLord берёт Find.CurrentMap — на время команды это карта ритуала.
        Game game = Current.Game;
        sbyte prevIndex = game.currentMapIndex;
        Map? prevMap = game.CurrentMap;
        try
        {
            game.currentMapIndex = (sbyte)Find.Maps.IndexOf(map);
            def.MakeNewLord(a);
            Find.PsychicRitualManager.RegisterCooldown(def);
        }
        finally
        {
            int back = prevMap != null ? Find.Maps.IndexOf(prevMap) : prevIndex;
            game.currentMapIndex = (sbyte)(back >= 0 && back < Find.Maps.Count ? back : prevIndex);
        }
        TestAutomation.Note($"psychic ritual: '{def.defName}' begun by player {CommandBus.CurrentPlayerId}: pawns {pawnDict.Count}, lords on map {map.lordManager.lords.Count}");
    }
}
