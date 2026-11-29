using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// «Момент роста» ребёнка (Biotech): письмо ChoiceLetter_GrowthMoment со своим окном выбора увлечений и черты.
/// Кнопка «OK» окна зовёт letter.MakeChoices (увлечения, черта) и убирает письмо — только у нажавшего (синхронизация
/// писем покрывала варианты DiaOption). Варианты выбора письмо тянет случайно при открытии (TrySetChoices в OpenLetter,
/// у каждого игрока своё), поэтому передаются сами выбор: навыки и черта (def + степень). Команда мира (операция 64):
/// у всех MakeChoices, письмо убирается, такие же окна закрываются.
/// </summary>
public static class GrowthMomentSync
{
    public const byte OpChoose = 64;
    internal static bool Executing;
    private static Letter? suppressRemove;

    internal static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    internal static bool OnMakeChoices(ChoiceLetter_GrowthMoment letter, List<SkillDef> skills, Trait trait)
    {
        if (!ShouldSend() || letter.ArchiveView)
        {
            return true;
        }
        List<SkillDef> s = skills ?? new List<SkillDef>();
        bool hasTrait = trait != null && trait != ChoiceLetter_GrowthMoment.NoTrait;
        WorldCommands.SendOp(OpChoose, w =>
        {
            w.WriteInt32(letter.ID);
            w.WriteInt32(s.Count);
            foreach (SkillDef d in s)
            {
                w.WriteString(d.defName);
            }
            w.WriteString(hasTrait ? trait!.def.defName : "");
            w.WriteInt32(hasTrait ? trait!.Degree : 0);
            w.WriteBool(trait == ChoiceLetter_GrowthMoment.NoTrait);
        });
        suppressRemove = letter; // окно сразу уберёт письмо — уберёт команда, у всех
        return false;
    }

    internal static bool OnRemoveLetter(Letter let)
    {
        if (suppressRemove != null && ReferenceEquals(let, suppressRemove) && CommandBus.CaptureActive)
        {
            suppressRemove = null;
            return false;
        }
        return true;
    }

    public static void Execute(ref PacketReader r)
    {
        int letterId = r.ReadInt32();
        int n = r.ReadCount(16, 2);
        List<SkillDef> skills = new List<SkillDef>();
        for (int i = 0; i < n; i++)
        {
            SkillDef? d = DefDatabase<SkillDef>.GetNamedSilentFail(r.ReadString());
            if (d != null)
            {
                skills.Add(d);
            }
        }
        string traitName = r.ReadString();
        int degree = r.ReadInt32();
        bool noTrait = r.ReadBool();
        ChoiceLetter_GrowthMoment? letter = Find.LetterStack.LettersListForReading.OfType<ChoiceLetter_GrowthMoment>().FirstOrDefault(l => l.ID == letterId);
        if (letter == null || letter.choiceMade)
        {
            TestAutomation.Note($"growth moment: letter {letterId} gone or already chosen, dropped");
            return;
        }
        TraitDef? td = traitName.Length > 0 ? DefDatabase<TraitDef>.GetNamedSilentFail(traitName) : null;
        Trait? trait = td != null ? new Trait(td, degree) : noTrait ? ChoiceLetter_GrowthMoment.NoTrait : null;
        Map? map = letter.pawn?.MapHeld;
        if (map != null)
        {
            MapRandContext.Enter(map);
        }
        Executing = true;
        try
        {
            letter.MakeChoices(skills, trait!);
            Find.LetterStack.RemoveLetter(letter);
            if (Find.WindowStack != null)
            {
                for (int i = Find.WindowStack.Windows.Count - 1; i >= 0; i--)
                {
                    if (Find.WindowStack.Windows[i] is Dialog_GrowthMomentChoices dlg && Traverse.Create(dlg).Field("letter").GetValue<ChoiceLetter_GrowthMoment>() == letter)
                    {
                        Find.WindowStack.TryRemove(dlg, doCloseSound: false);
                    }
                }
            }
        }
        finally
        {
            Executing = false;
        }
        TestAutomation.Note($"growth moment: {letter.pawn?.LabelShort} chose [{string.Join(",", skills.Select(x => x.defName))}] trait {td?.defName ?? (noTrait ? "none" : "-")} by player {CommandBus.CurrentPlayerId}");
    }
}

[HarmonyPatch(typeof(ChoiceLetter_GrowthMoment), nameof(ChoiceLetter_GrowthMoment.MakeChoices))]
internal static class Patch_GrowthMoment_MakeChoices
{
    private static bool Prefix(ChoiceLetter_GrowthMoment __instance, List<SkillDef> skills, Trait trait) => GrowthMomentSync.OnMakeChoices(__instance, skills, trait);
}

[HarmonyPatch(typeof(LetterStack), nameof(LetterStack.RemoveLetter))]
internal static class Patch_LetterStack_RemoveLetter_Growth
{
    private static bool Prefix(Letter let) => GrowthMomentSync.OnRemoveLetter(let);
}
