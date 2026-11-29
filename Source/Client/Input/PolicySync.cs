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
/// Окна политик (одежда, препараты, еда, чтение): «Новая политика», «Копировать», «Удалить», «По умолчанию» меняли
/// базу политик только у нажавшего (Dialog_ManagePolicies: CreateNewPolicy / TryDeletePolicy / SetDefaultPolicy).
/// Теперь в сессии это команда мира (операция 61). «Новая» и «Копировать» в окне сразу дают временную политику вне базы
/// (окно с ней работает, как раньше), а команда уходит в конце события интерфейса — с номером политики-образца, если
/// окно её скопировало (CopyFrom). У всех политика создаётся в базе; у автора окно выбирает созданную.
/// </summary>
[StaticConstructorOnStartup]
public static class PolicySync
{
    public const byte OpPolicy = 61;
    private const byte DoCreate = 0, DoDelete = 1, DoDefault = 2;

    private sealed class Kind
    {
        public byte id;
        public Type dialog = null!;
        public Type policy = null!;
        public Func<Policy> make = null!;
        public Func<Policy, AcceptanceReport> delete = null!;
        public Action<Policy> setDefault = null!;
        public Func<IEnumerable<Policy>> all = null!;
    }

    private sealed class Pending
    {
        public Kind kind = null!;
        public Policy temp = null!;
        public int copyFrom = -1;
    }

    private static readonly List<Kind> Kinds = new List<Kind>();
    private static readonly List<Pending> pending = new List<Pending>();
    internal static bool Executing;

    static PolicySync()
    {
        Kinds.Add(new Kind { id = 0, dialog = typeof(Dialog_ManageApparelPolicies), policy = typeof(ApparelPolicy), make = () => Current.Game.outfitDatabase.MakeNewOutfit(), delete = p => Current.Game.outfitDatabase.TryDelete((ApparelPolicy)p), setDefault = p => Current.Game.outfitDatabase.SetDefault((ApparelPolicy)p), all = () => Current.Game.outfitDatabase.AllOutfits.Cast<Policy>() });
        Kinds.Add(new Kind { id = 1, dialog = typeof(Dialog_ManageDrugPolicies), policy = typeof(DrugPolicy), make = () => Current.Game.drugPolicyDatabase.MakeNewDrugPolicy(), delete = p => Current.Game.drugPolicyDatabase.TryDelete((DrugPolicy)p), setDefault = p => Current.Game.drugPolicyDatabase.SetDefault((DrugPolicy)p), all = () => Current.Game.drugPolicyDatabase.AllPolicies.Cast<Policy>() });
        Kinds.Add(new Kind { id = 2, dialog = typeof(Dialog_ManageFoodPolicies), policy = typeof(FoodPolicy), make = () => Current.Game.foodRestrictionDatabase.MakeNewFoodRestriction(), delete = p => Current.Game.foodRestrictionDatabase.TryDelete((FoodPolicy)p), setDefault = p => Current.Game.foodRestrictionDatabase.SetDefault((FoodPolicy)p), all = () => Current.Game.foodRestrictionDatabase.AllFoodRestrictions.Cast<Policy>() });
        Kinds.Add(new Kind { id = 3, dialog = typeof(Dialog_ManageReadingPolicies), policy = typeof(ReadingPolicy), make = () => Current.Game.readingPolicyDatabase.MakeNewReadingPolicy(), delete = p => Current.Game.readingPolicyDatabase.TryDelete((ReadingPolicy)p), setDefault = p => Current.Game.readingPolicyDatabase.SetDefault((ReadingPolicy)p), all = () => Current.Game.readingPolicyDatabase.AllReadingPolicies.Cast<Policy>() });
        Harmony h = RwmlwcMod.HarmonyInstance;
        int patched = 0;
        foreach (Kind k in Kinds)
        {
            // ref __result должен совпадать с типом результата точно — свой префикс на каждый тип политики.
            string create = k.id switch { 0 => nameof(CreateApparel), 1 => nameof(CreateDrug), 2 => nameof(CreateFood), _ => nameof(CreateReading) };
            patched += Patch(h, AccessTools.DeclaredMethod(k.dialog, "CreateNewPolicy"), create);
            patched += Patch(h, AccessTools.DeclaredMethod(k.dialog, "TryDeletePolicy"), nameof(DeletePrefix));
            patched += Patch(h, AccessTools.DeclaredMethod(k.dialog, "SetDefaultPolicy"), nameof(DefaultPrefix));
            patched += Patch(h, AccessTools.DeclaredMethod(k.policy, "CopyFrom"), nameof(CopyFromPrefix));
        }
        patched += Patch(h, AccessTools.Method(typeof(WindowStack), nameof(WindowStack.WindowStackOnGUI)), nameof(Flush), postfix: true);
        if (patched != Kinds.Count * 4 + 1)
        {
            Log.Warning($"[RWMLWC] политики: поставлено {patched} патчей из {Kinds.Count * 4 + 1}");
        }
    }

    private static int Patch(Harmony h, MethodInfo? m, string name, bool postfix = false)
    {
        if (m == null)
        {
            return 0;
        }
        HarmonyMethod hm = new HarmonyMethod(typeof(PolicySync), name);
        h.Patch(m, prefix: postfix ? null : hm, postfix: postfix ? hm : null);
        return 1;
    }

    private static bool ShouldSend() => LockstepClient.InSession && !Executing && CommandBus.CaptureActive;

    private static Kind? KindOfDialog(object dialog) => Kinds.FirstOrDefault(k => k.dialog.IsInstanceOfType(dialog));

    private static Kind? KindOfPolicy(Policy p) => Kinds.FirstOrDefault(k => k.policy.IsInstanceOfType(p));

    private static bool CreateApparel(object __instance, ref ApparelPolicy __result) => Create(__instance, ref __result);
    private static bool CreateDrug(object __instance, ref DrugPolicy __result) => Create(__instance, ref __result);
    private static bool CreateFood(object __instance, ref FoodPolicy __result) => Create(__instance, ref __result);
    private static bool CreateReading(object __instance, ref ReadingPolicy __result) => Create(__instance, ref __result);

    private static bool Create<T>(object dialog, ref T result) where T : Policy
    {
        Kind? k = KindOfDialog(dialog);
        if (!ShouldSend() || k == null)
        {
            return true;
        }
        T temp = (T)Activator.CreateInstance(typeof(T), -1, "…")!;
        pending.Add(new Pending { kind = k, temp = temp });
        result = temp;
        return false;
    }

    private static void CopyFromPrefix(Policy __instance, Policy other)
    {
        Pending? p = pending.FirstOrDefault(x => ReferenceEquals(x.temp, __instance));
        if (p != null && other != null && other.id >= 0)
        {
            p.copyFrom = other.id;
        }
    }

    private static bool DeletePrefix(object __instance, Policy policy, ref AcceptanceReport __result)
    {
        Kind? k = KindOfDialog(__instance);
        if (!ShouldSend() || k == null || policy == null || policy.id < 0)
        {
            return true;
        }
        Send(k, DoDelete, policy.id);
        __result = AcceptanceReport.WasAccepted;
        return false;
    }

    private static bool DefaultPrefix(object __instance, Policy policy)
    {
        Kind? k = KindOfDialog(__instance);
        if (!ShouldSend() || k == null || policy == null || policy.id < 0)
        {
            return true;
        }
        Send(k, DoDefault, policy.id);
        return false;
    }

    private static void Flush()
    {
        if (pending.Count == 0)
        {
            return;
        }
        foreach (Pending p in pending)
        {
            Send(p.kind, DoCreate, p.copyFrom);
        }
        pending.Clear();
    }

    private static void Send(Kind k, byte what, int id) => WorldCommands.SendOp(OpPolicy, w =>
    {
        w.WriteByte(k.id);
        w.WriteByte(what);
        w.WriteInt32(id);
    });

    public static void Execute(ref PacketReader r)
    {
        byte kindId = r.ReadByte();
        byte what = r.ReadByte();
        int id = r.ReadInt32();
        Kind? k = Kinds.FirstOrDefault(x => x.id == kindId);
        if (k == null)
        {
            return;
        }
        Policy? target = id >= 0 ? k.all().FirstOrDefault(p => p.id == id) : null;
        Executing = true;
        try
        {
            switch (what)
            {
                case DoCreate:
                    {
                        Policy made = k.make();
                        if (target != null)
                        {
                            made.CopyFrom(target);
                        }
                        if (CommandBus.CurrentPlayerId == LockstepClient.PlayerId)
                        {
                            Window? dialog = Find.WindowStack?.Windows.FirstOrDefault(w => k.dialog.IsInstanceOfType(w));
                            if (dialog != null)
                            {
                                Traverse.Create(dialog).Property("SelectedPolicy").SetValue(made);
                            }
                        }
                        TestAutomation.Note($"policy: {k.policy.Name} {made.id} '{made.label}' created (copy of {id}) by player {CommandBus.CurrentPlayerId}");
                        break;
                    }
                case DoDelete:
                    if (target != null)
                    {
                        AcceptanceReport rep = k.delete(target);
                        TestAutomation.Note($"policy: {k.policy.Name} {id} delete: {(rep.Accepted ? "ok" : rep.Reason)}");
                    }
                    break;
                case DoDefault:
                    if (target != null)
                    {
                        k.setDefault(target);
                        TestAutomation.Note($"policy: {k.policy.Name} {id} set as default");
                    }
                    break;
            }
        }
        finally
        {
            Executing = false;
        }
    }
}
