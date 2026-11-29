using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Принятие задания во вкладке «Задания» (<c>MainTabWindow_Quests.AcceptQuestByInterface</c> → <c>Quest.Accept</c>)
/// шло только у нажавшего — мир расходился (сценарий players, pl2: задание принято у c1, у c2 — нет, расхождение
/// мира через ~30 тиков). Теперь вызов из интерфейса уходит командой мира (операция 56: номер задания, номер
/// принимающей пешки или -1) и исполняется у всех. Принятие через письмо идёт своей командой (LetterChoices).
/// </summary>
public static class QuestAcceptSync
{
    public const byte OpAccept = 56;

    internal static bool Executing;

    public static void Execute(ref PacketReader r)
    {
        int questId = r.ReadInt32();
        int pawnId = r.ReadInt32();
        Quest? quest = Find.QuestManager.QuestsListForReading.FirstOrDefault(q => q.id == questId);
        Pawn? pawn = pawnId >= 0 ? ValueCodec.FindPawnAnywhere(pawnId) : null;
        if (quest == null || quest.State != QuestState.NotYetAccepted)
        {
            TestAutomation.Note($"quest accept: quest {questId} is {(quest == null ? "gone" : quest.State.ToString())}, dropped");
            return;
        }
        Executing = true;
        try
        {
            quest.Accept(pawn);
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"quest accept: quest {questId} accepted by player {CommandBus.CurrentPlayerId}, accepter {pawnId}, state {quest.State}");
    }

    internal static bool ShouldSend() =>
        LockstepClient.InSession && !Executing && !CommandBus.Executing && !MapRandContext.InTick;
}

[HarmonyPatch(typeof(Quest), nameof(Quest.Accept))]
internal static class Patch_Quest_Accept_Sync
{
    private static bool Prefix(Quest __instance, Pawn by)
    {
        if (!QuestAcceptSync.ShouldSend())
        {
            return true;
        }
        int questId = __instance.id;
        int pawnId = by?.thingIDNumber ?? -1;
        WorldCommands.SendOp(QuestAcceptSync.OpAccept, w =>
        {
            w.WriteInt32(questId);
            w.WriteInt32(pawnId);
        });
        return false;
    }
}
