using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Имя пешки и её титул (окно Dialog_NamePawn: «Переименовать» колониста, животного, меха) записывались в Pawn.Name и
/// Pawn_StoryTracker.Title прямо из окна — только у нажавшего. Теперь запись из интерфейса — команда мира (операция 68):
/// пешка, вид (имя из трёх частей / одиночное / титул), строки; у всех та же запись.
/// </summary>
public static class PawnNameSync
{
    public const byte OpName = 68;
    private const byte KTriple = 0, KSingle = 1, KTitle = 2;
    internal static bool Executing;

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static bool OnName(Pawn pawn, Name value)
    {
        if (!ShouldSend() || pawn == null || value == null || Equals(pawn.Name, value))
        {
            return true;
        }
        if (value is NameTriple t)
        {
            Send(pawn, KTriple, t.First ?? "", t.Nick ?? "", t.Last ?? "");
        }
        else if (value is NameSingle s)
        {
            Send(pawn, KSingle, s.Name ?? "", "", "");
        }
        else
        {
            return true; // имя другого вида (мод) — как раньше
        }
        return false;
    }

    internal static bool OnTitle(Pawn pawn, string value)
    {
        if (!ShouldSend() || pawn?.story == null || pawn.story.title == value)
        {
            return true;
        }
        Send(pawn, KTitle, value ?? "", "", "");
        return false;
    }

    private static void Send(Pawn pawn, byte kind, string a, string b, string c) => WorldCommands.SendOp(OpName, w =>
    {
        w.WriteInt32(pawn.thingIDNumber);
        w.WriteByte(kind);
        w.WriteString(a);
        w.WriteString(b);
        w.WriteString(c);
    });

    public static void Execute(ref PacketReader r)
    {
        int pawnId = r.ReadInt32();
        byte kind = r.ReadByte();
        string a = r.ReadString(), b = r.ReadString(), c = r.ReadString();
        Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
        if (pawn == null || a.Length > 64 || b.Length > 64 || c.Length > 64)
        {
            return;
        }
        Executing = true;
        try
        {
            switch (kind)
            {
                case KTriple:
                    pawn.Name = new NameTriple(a, b, c);
                    break;
                case KSingle:
                    pawn.Name = new NameSingle(a);
                    break;
                case KTitle:
                    if (pawn.story != null)
                    {
                        pawn.story.Title = a.Length > 0 ? a : null;
                    }
                    break;
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"pawn name: {pawnId} {(kind == KTitle ? "title" : "name")} -> '{a}|{b}|{c}' by player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.Name), MethodType.Setter)]
internal static class Patch_Pawn_Name_Set
{
    private static bool Prefix(Pawn __instance, Name value) => PawnNameSync.OnName(__instance, value);
}

[HarmonyPatch(typeof(Pawn_StoryTracker), nameof(Pawn_StoryTracker.Title), MethodType.Setter)]
internal static class Patch_Story_Title_Set
{
    private static bool Prefix(Pawn_StoryTracker __instance, string value) => PawnNameSync.OnTitle(Traverse.Create(__instance).Field("pawn").GetValue<Pawn>(), value);
}
