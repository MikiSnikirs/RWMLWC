using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Имена фракции игрока и поселения (окна Dialog_NamePlayerFaction/Settlement/FactionAndSettlement — игра открывает их
/// сама, у всех игроков). Итог окна — NamePlayerFactionDialogUtility.Named / NamePlayerSettlementDialogUtility.Named —
/// шёл только у нажавшего. Теперь из интерфейса уходит команда мира (операция 60), у всех ставится имя, а такие же
/// окна у остальных закрываются: имя уже дал кто-то один.
/// </summary>
public static class NamingSync
{
    public const byte OpName = 60;
    private const byte KindFaction = 0;
    private const byte KindSettlement = 1;

    internal static bool Executing;

    internal static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static void SendFaction(string name) => WorldCommands.SendOp(OpName, w =>
    {
        w.WriteByte(KindFaction);
        w.WriteInt32(-1);
        w.WriteString(name);
    });

    internal static void SendSettlement(Settlement s, string name) => WorldCommands.SendOp(OpName, w =>
    {
        w.WriteByte(KindSettlement);
        w.WriteInt32(s.ID);
        w.WriteString(name);
    });

    public static void Execute(ref PacketReader r)
    {
        byte kind = r.ReadByte();
        int id = r.ReadInt32();
        string name = r.ReadString();
        if (name.Length == 0 || name.Length > 64)
        {
            return;
        }
        Executing = true;
        try
        {
            if (kind == KindFaction)
            {
                NamePlayerFactionDialogUtility.Named(name);
                CloseDialogs(w => w is Dialog_NamePlayerFaction || w is Dialog_NamePlayerFactionAndSettlement);
            }
            else if (Find.WorldObjects.AllWorldObjects.FirstOrDefault(o => o.ID == id) is Settlement s)
            {
                NamePlayerSettlementDialogUtility.Named(s, name);
                CloseDialogs(w => (w is Dialog_NamePlayerSettlement || w is Dialog_NamePlayerFactionAndSettlement)
                    && Traverse.Create(w).Field("settlement").GetValue<Settlement>() == s);
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"naming: {(kind == KindFaction ? "faction" : "settlement " + id)} named '{name}' by player {CommandBus.CurrentPlayerId}");
    }

    private static void CloseDialogs(System.Func<Window, bool> match)
    {
        if (Find.WindowStack == null)
        {
            return;
        }
        for (int i = Find.WindowStack.Windows.Count - 1; i >= 0; i--)
        {
            Window w = Find.WindowStack.Windows[i];
            if (match(w))
            {
                Find.WindowStack.TryRemove(w, doCloseSound: false);
            }
        }
    }
}

[HarmonyPatch(typeof(NamePlayerFactionDialogUtility), nameof(NamePlayerFactionDialogUtility.Named))]
internal static class Patch_NamePlayerFaction_Named
{
    private static bool Prefix(string s)
    {
        if (!NamingSync.ShouldSend())
        {
            return true;
        }
        NamingSync.SendFaction(s);
        return false;
    }
}

[HarmonyPatch(typeof(NamePlayerSettlementDialogUtility), nameof(NamePlayerSettlementDialogUtility.Named))]
internal static class Patch_NamePlayerSettlement_Named
{
    private static bool Prefix(Settlement factionBase, string s)
    {
        if (!NamingSync.ShouldSend())
        {
            return true;
        }
        NamingSync.SendSettlement(factionBase, s);
        return false;
    }
}
