using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Операции (вкладка «Здоровье» → «Добавить счёт»): HealthCardUtility.CreateSurgeryBill создаёт Bill_Medical, добавляет
/// его в счета пешки и только потом ставит часть тела — общий перехват AddBill операцию передать не мог (часть тела
/// ещё не известна), и она шла только у нажавшего. Теперь вызов из интерфейса — команда мира (операция 63: пешка,
/// рецепт, номер части тела в теле пешки, уникальные ингредиенты), у всех — тот же CreateSurgeryBill.
/// </summary>
[HarmonyPatch(typeof(HealthCardUtility), nameof(HealthCardUtility.CreateSurgeryBill))]
public static class SurgerySync
{
    public const byte OpSurgery = 63;
    internal static bool Executing;

    private static bool Prefix(Pawn medPawn, RecipeDef recipe, BodyPartRecord part, List<Thing> uniqueIngredients, bool sendMessages, ref Bill_Medical __result)
    {
        if (!LockstepClient.InSession || Executing || !CommandBus.CaptureActive || medPawn == null || recipe == null)
        {
            return true;
        }
        WorldCommands.SendOp(OpSurgery, w =>
        {
            w.WriteInt32(medPawn.thingIDNumber);
            w.WriteString(recipe.defName);
            w.WriteInt32(part?.Index ?? -1);
            List<Thing> ing = uniqueIngredients ?? new List<Thing>();
            w.WriteInt32(ing.Count);
            foreach (Thing t in ing)
            {
                w.WriteInt32(t.thingIDNumber);
            }
            w.WriteBool(sendMessages);
        });
        __result = null!; // счёт появится у всех по команде
        return false;
    }

    public static void Execute(ref PacketReader r)
    {
        int pawnId = r.ReadInt32();
        string recipeName = r.ReadString();
        int partIndex = r.ReadInt32();
        int n = r.ReadCount(64, 4);
        List<int> ingIds = new List<int>();
        for (int i = 0; i < n; i++)
        {
            ingIds.Add(r.ReadInt32());
        }
        bool messages = r.ReadBool();
        Pawn? pawn = ValueCodec.FindPawnAnywhere(pawnId);
        RecipeDef? recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(recipeName);
        if (pawn == null || recipe == null)
        {
            TestAutomation.Note($"surgery: pawn {pawnId} or recipe {recipeName} not found, dropped");
            return;
        }
        List<BodyPartRecord> parts = pawn.RaceProps.body.AllParts;
        BodyPartRecord? part = partIndex >= 0 && partIndex < parts.Count ? parts[partIndex] : null;
        Map? map = pawn.MapHeld;
        List<Thing>? ing = null;
        if (ingIds.Count > 0 && map != null)
        {
            ing = ingIds.Select(id => ValueCodec.FindThing(map, id)).Where(t => t != null).Select(t => t!).ToList();
        }
        if (map != null)
        {
            MapRandContext.Enter(map);
        }
        Executing = true;
        try
        {
            HealthCardUtility.CreateSurgeryBill(pawn, recipe, part, ing, messages && CommandBus.CurrentPlayerId == LockstepClient.PlayerId);
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"surgery: {recipe.defName} on {pawn.LabelShort} part {part?.def.defName ?? "-"} by player {CommandBus.CurrentPlayerId}");
    }
}
