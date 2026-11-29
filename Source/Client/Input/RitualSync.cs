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
/// Ритуалы (Ideology, взлёт гравикорабля Odyssey и ритуалы модов на Precept_Ritual). Окно «Начать ритуал»
/// (Dialog_BeginRitual и наследники) по кнопке вызывает свой обратный вызов (ActionCallback) — обычно
/// behavior.TryExecuteOn: лорд, работы участников. Шло только у нажавшего — мир расходился. Теперь обратный вызов
/// окна подменяется обёрткой: в сессии из интерфейса уходит команда мира (операция 57: ритуал, цель, организатор,
/// обязательство, роли с пешками, зрители, флажки окна взлёта), а у всех, включая автора, то же окно строится заново
/// (ritual.GetRitualBeginWindow — тот же обратный вызов, что у автора), получает роли автора и вызывается его
/// обратный вызов. Пси-ритуалы Anomaly (Dialog_BeginPsychicRitual) — отдельно, здесь не покрыты.
/// </summary>
[StaticConstructorOnStartup]
public static class RitualSync
{
    public const byte OpBegin = 57;

    internal static bool Executing;

    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, Dialog_BeginRitual.ActionCallback> ActionRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, Dialog_BeginRitual.ActionCallback>("action");
    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, RitualRoleAssignments> AssignmentsRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, RitualRoleAssignments>("assignments");
    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, Precept_Ritual> RitualRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, Precept_Ritual>("ritual");
    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, TargetInfo> TargetRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, TargetInfo>("target");
    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, RitualObligation> ObligationRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, RitualObligation>("obligation");
    private static readonly AccessTools.FieldRef<Dialog_BeginRitual, Pawn> OrganizerRef = AccessTools.FieldRefAccess<Dialog_BeginRitual, Pawn>("organizer");
    private static readonly AccessTools.FieldRef<RitualRoleAssignments, Dictionary<string, List<Pawn>>> AssignedRolesRef = AccessTools.FieldRefAccess<RitualRoleAssignments, Dictionary<string, List<Pawn>>>("assignedRoles");
    private static readonly AccessTools.FieldRef<RitualRoleAssignments, List<Pawn>> SpectatorsRef = AccessTools.FieldRefAccess<RitualRoleAssignments, List<Pawn>>("spectators");
    private static readonly string[] GravshipFlags = { "forceVisitorsToLeave", "boardColonyAnimals", "boardColonyMechs" };

    static RitualSync()
    {
        try
        {
            ConstructorInfo? ctor = AccessTools.GetDeclaredConstructors(typeof(Dialog_BeginRitual))
                .Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(Dialog_BeginRitual.ActionCallback)))
                .OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
            if (ctor == null)
            {
                Log.Warning("[RWMLWC] ритуалы: не найден конструктор Dialog_BeginRitual — начало ритуала не синхронизировано");
                return;
            }
            RwmlwcMod.HarmonyInstance.Patch(ctor, postfix: new HarmonyMethod(typeof(RitualSync), nameof(CtorPostfix)));
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] ритуалы: патч не поставлен: " + ex.Message);
        }
    }

    internal static bool ShouldSend() =>
        LockstepClient.InSession && !Executing && !CommandBus.Executing && !MapRandContext.InTick;

    private static void CtorPostfix(Dialog_BeginRitual __instance)
    {
        Dialog_BeginRitual.ActionCallback orig = ActionRef(__instance);
        if (orig == null)
        {
            return;
        }
        Dialog_BeginRitual dialog = __instance;
        ActionRef(__instance) = assignments =>
        {
            if (!ShouldSend())
            {
                return orig(assignments);
            }
            if (!TrySend(dialog, assignments))
            {
                return orig(assignments); // не опознали ритуал/цель — как раньше (расхождение поймает сверка)
            }
            return true; // окно закрывается; ритуал начнётся у всех по команде
        };
    }

    private static bool TrySend(Dialog_BeginRitual dialog, RitualRoleAssignments a)
    {
        Precept_Ritual ritual = RitualRef(dialog);
        TargetInfo target = TargetRef(dialog);
        Map? map = target.Map;
        if (ritual == null || map == null || FindRitual(ritual.Id) != ritual)
        {
            return false;
        }
        RitualObligation obligation = ObligationRef(dialog);
        Pawn organizer = OrganizerRef(dialog);
        Dictionary<string, List<Pawn>> roles = AssignedRolesRef(a) ?? new Dictionary<string, List<Pawn>>();
        List<Pawn> spectators = SpectatorsRef(a) ?? new List<Pawn>();
        Dictionary<string, Pawn> forced = a.ForcedRolesForReading ?? new Dictionary<string, Pawn>();
        WorldCommands.SendOp(OpBegin, w =>
        {
            w.WriteInt32(ritual.Id);
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(target.HasThing ? target.Thing.thingIDNumber : -1);
            ValueCodec.WriteCell(w, target.Cell);
            w.WriteInt32(obligation?.ID ?? -1);
            w.WriteInt32(organizer?.thingIDNumber ?? -1);
            WriteRoles(w, roles.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, (IEnumerable<Pawn>)kv.Value)).ToList());
            WriteRoles(w, forced.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, (IEnumerable<Pawn>)new[] { kv.Value })).ToList());
            w.WriteInt32(spectators.Count);
            foreach (Pawn p in spectators)
            {
                w.WriteInt32(p.thingIDNumber);
            }
            w.WriteInt32(a.RoleChangeSelection?.Id ?? -1);
            object behavior = ritual.behavior;
            foreach (string f in GravshipFlags)
            {
                FieldInfo? fi = AccessTools.Field(behavior.GetType(), f);
                w.WriteByte(fi == null ? (byte)2 : (bool)fi.GetValue(behavior) ? (byte)1 : (byte)0);
            }
        });
        TestAutomation.Note($"ritual: begin '{ritual.def.defName}' (precept {ritual.Id}) sent: roles {roles.Sum(kv => kv.Value.Count)}, spectators {spectators.Count}");
        return true;
    }

    private static void WriteRoles(PacketWriter w, List<(string id, IEnumerable<Pawn> pawns)> roles)
    {
        w.WriteInt32(roles.Count);
        foreach ((string id, IEnumerable<Pawn> pawns) in roles)
        {
            w.WriteString(id);
            List<Pawn> list = pawns.Where(p => p != null).ToList();
            w.WriteInt32(list.Count);
            foreach (Pawn p in list)
            {
                w.WriteInt32(p.thingIDNumber);
            }
        }
    }

    private static Dictionary<string, List<Pawn>> ReadRoles(ref PacketReader r)
    {
        Dictionary<string, List<Pawn>> roles = new Dictionary<string, List<Pawn>>();
        int n = r.ReadCount(256, 8);
        for (int i = 0; i < n; i++)
        {
            string id = r.ReadString();
            int m = r.ReadCount(1024, 4);
            List<Pawn> pawns = new List<Pawn>();
            for (int j = 0; j < m; j++)
            {
                Pawn? p = ValueCodec.FindPawnAnywhere(r.ReadInt32());
                if (p != null)
                {
                    pawns.Add(p);
                }
            }
            roles[id] = pawns;
        }
        return roles;
    }

    private static Precept_Ritual? FindRitual(int id) =>
        Find.IdeoManager.IdeosListForReading.SelectMany(i => i.PreceptsListForReading).OfType<Precept_Ritual>().FirstOrDefault(p => p.Id == id);

    public static void Execute(ref PacketReader r)
    {
        int ritualId = r.ReadInt32();
        int mapId = r.ReadInt32();
        int thingId = r.ReadInt32();
        IntVec3 cell = ValueCodec.ReadCell(ref r);
        int obligationId = r.ReadInt32();
        int organizerId = r.ReadInt32();
        Dictionary<string, List<Pawn>> roles = ReadRoles(ref r);
        Dictionary<string, List<Pawn>> forcedLists = ReadRoles(ref r);
        int ns = r.ReadCount(1024, 4);
        List<Pawn> spectators = new List<Pawn>();
        for (int i = 0; i < ns; i++)
        {
            Pawn? p = ValueCodec.FindPawnAnywhere(r.ReadInt32());
            if (p != null)
            {
                spectators.Add(p);
            }
        }
        int roleChangeId = r.ReadInt32();
        byte[] flags = new byte[GravshipFlags.Length];
        for (int i = 0; i < flags.Length; i++)
        {
            flags[i] = r.ReadByte();
        }

        Precept_Ritual? ritual = FindRitual(ritualId);
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (ritual == null || map == null)
        {
            TestAutomation.Note($"ritual: precept {ritualId} or map {mapId} not found, dropped");
            return;
        }
        MapRandContext.Enter(map);
        TargetInfo target = thingId >= 0 && ValueCodec.FindThing(map, thingId) is Thing t ? new TargetInfo(t) : new TargetInfo(cell, map);
        if (thingId >= 0 && !target.HasThing)
        {
            TestAutomation.Note($"ritual: target thing {thingId} gone, dropped");
            return;
        }
        RitualObligation? obligation = obligationId >= 0 ? ritual.activeObligations?.FirstOrDefault(o => o.ID == obligationId) : null;
        Pawn? organizer = organizerId >= 0 ? ValueCodec.FindPawnAnywhere(organizerId) : null;
        Dictionary<string, Pawn>? forced = forcedLists.Count == 0 ? null : forcedLists.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value[0]);

        Executing = true;
        try
        {
            if (!(ritual.GetRitualBeginWindow(target, obligation, null, organizer, forced, null) is Dialog_BeginRitual dialog))
            {
                TestAutomation.Note($"ritual: '{ritual.def.defName}' gave no begin window, dropped");
                return;
            }
            RitualRoleAssignments a = AssignmentsRef(dialog);
            AssignedRolesRef(a) = roles;
            SpectatorsRef(a) = spectators;
            if (roleChangeId >= 0)
            {
                Precept_Role? role = Find.IdeoManager.IdeosListForReading.SelectMany(i => i.PreceptsListForReading).OfType<Precept_Role>().FirstOrDefault(p => p.Id == roleChangeId);
                a.SetRoleChangeSelection(role);
            }
            object behavior = ritual.behavior;
            for (int i = 0; i < GravshipFlags.Length; i++)
            {
                FieldInfo? fi = flags[i] == 2 ? null : AccessTools.Field(behavior.GetType(), GravshipFlags[i]);
                fi?.SetValue(behavior, flags[i] == 1);
            }
            if (target.HasThing && target.Thing.TryGetComp<CompPilotConsole>() != null)
            {
                RWMLWC.Client.Sim.GravshipLaunchPick.NoteStarter(target.Thing, CommandBus.CurrentPlayerId); // выбор клетки после ритуала — ему
            }
            bool ok = ActionRef(dialog)?.Invoke(a) ?? false;
            TestAutomation.Note($"ritual: '{ritual.def.defName}' begun by player {CommandBus.CurrentPlayerId}: ok={ok}, participants {a.Participants.Count}, lords on map {map.lordManager.lords.Count}");
        }
        finally
        {
            Executing = false;
        }
    }
}
