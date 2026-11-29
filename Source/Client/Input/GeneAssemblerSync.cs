using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Сборщик генов (Biotech): окно «Создать ксенозародыш» по кнопке зовёт Building_GeneAssembler.Start(генопаки, архиты,
/// имя, значок) — только у нажавшего. Теперь вызов из интерфейса — команда мира (операция 65): сборщик, номера
/// генопаков (у всех они находятся среди генопаков, доступных этому сборщику), архиты, имя, значок; у всех — тот же Start.
/// </summary>
[HarmonyPatch(typeof(Building_GeneAssembler), nameof(Building_GeneAssembler.Start))]
public static class GeneAssemblerSync
{
    public const byte OpStart = 65;
    internal static bool Executing;

    private static bool Prefix(Building_GeneAssembler __instance, List<Genepack> packs, int architesRequired, string xenotypeName, XenotypeIconDef iconDef)
    {
        if (!LockstepClient.InSession || Executing || !CommandBus.CaptureActive || __instance.Map == null)
        {
            return true;
        }
        Map map = __instance.Map;
        List<Genepack> list = packs ?? new List<Genepack>();
        WorldCommands.SendOp(OpStart, w =>
        {
            w.WriteInt32(map.uniqueID);
            w.WriteInt32(__instance.thingIDNumber);
            w.WriteInt32(list.Count);
            foreach (Genepack g in list)
            {
                w.WriteInt32(g.thingIDNumber);
            }
            w.WriteInt32(architesRequired);
            w.WriteString(xenotypeName ?? "");
            w.WriteString(iconDef?.defName ?? "");
        });
        return false;
    }

    public static void Execute(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        int id = r.ReadInt32();
        int n = r.ReadCount(256, 4);
        List<int> ids = new List<int>();
        for (int i = 0; i < n; i++)
        {
            ids.Add(r.ReadInt32());
        }
        int arc = r.ReadInt32();
        string name = r.ReadString();
        string icon = r.ReadString();
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (map == null || !(ValueCodec.FindThing(map, id) is Building_GeneAssembler asm))
        {
            TestAutomation.Note($"gene assembler {id} on map {mapId} not found, dropped");
            return;
        }
        List<Genepack> available = asm.GetGenepacks(includePowered: true, includeUnpowered: true);
        List<Genepack> packs = ids.Select(x => available.FirstOrDefault(g => g.thingIDNumber == x)).Where(g => g != null).Select(g => g!).ToList();
        MapRandContext.Enter(map);
        Executing = true;
        try
        {
            asm.Start(packs, arc, name.Length > 0 ? name : null!, icon.Length > 0 ? DefDatabase<XenotypeIconDef>.GetNamedSilentFail(icon) : null!);
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"gene assembler {id}: started with {packs.Count}/{ids.Count} genepacks, '{name}', by player {CommandBus.CurrentPlayerId}");
    }
}
