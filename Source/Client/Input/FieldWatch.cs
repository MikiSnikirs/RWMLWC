using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Поля, которые интерфейс меняет напрямую (T-023). Часть окон не вызывает метод, а пишет прямо
/// в поле объекта: «приостановить счёт», число повторов, «лечиться самому», уровень медпомощи.
/// Перехватить запись в поле нельзя, поэтому для перечисленных здесь методов отрисовки делается так:
/// до вызова запоминаются поля объекта, после — сравниваются; что изменилось, возвращается назад
/// и уходит командой «поле F объекта X = значение».
///
/// То же для выпадающих меню, открытых из такого метода: действие строки меню исполняется
/// под тем же наблюдением.
/// </summary>
public static class FieldWatch
{
    private sealed class Watch
    {
        public string key = "";
        public Func<object?, object[], object?> target = (_, _) => null;

        /// <summary>Наблюдать только за этими полями (остальные — личные настройки вида, их не передаём).</summary>
        public HashSet<string>? only;

        /// <summary>
        /// Поля ползунка: их изменение отправляется, только пока ползунок тянут (dragging). Ползунок на кнопке
        /// (Gizmo_Slider) каждый кадр пишет своё значение назад в объект — у закэшированной кнопки это старое
        /// значение автора, и без этого условия оно перетирало бы изменение другого игрока.
        /// </summary>
        public HashSet<string>? dragOnly;
        public Func<object?, bool>? dragging;
    }

    public struct State
    {
        public object? target;
        public object?[]? before;
        public HashSet<string>? only;
        public object? previousAmbient;
        public bool active;
        public object? instance;
        public HashSet<string>? dragOnly;
        public Func<object?, bool>? dragging;
    }

    private static readonly Dictionary<MethodBase, Watch> watches = new Dictionary<MethodBase, Watch>();
    private static readonly Dictionary<Type, List<(byte depth, FieldInfo field)>> fieldsByType = new Dictionary<Type, List<(byte, FieldInfo)>>();
    private static object? ambientTarget;

    public static int Captured { get; private set; }

    /// <summary>Объект, за которым сейчас наблюдает метод отрисовки (для меню, открытых из него).</summary>
    public static object? AmbientTarget => ambientTarget;

    private static Watch? Add(Type type, string method, Func<object?, object[], object?> target, params string[] only) =>
        AddExact(type, method, null, target, only);

    private static Watch? AddExact(Type type, string method, Type[]? parameters, Func<object?, object[], object?> target, params string[] only)
    {
        MethodInfo? found = parameters != null ? AccessTools.DeclaredMethod(type, method, parameters) : AccessTools.DeclaredMethod(type, method) ?? AccessTools.Method(type, method);
        if (found == null)
        {
            Log.Warning($"[RWMLWC] поля: не найден метод {type.FullName}.{method}");
            return null;
        }
        Watch watch = new Watch
        {
            key = type.FullName + "." + method,
            target = target,
            only = only.Length > 0 ? new HashSet<string>(only) : null,
        };
        watches[found] = watch;
        return watch;
    }

    // Сущность на платформе: вкладки показывают её, а выделена платформа.
    private static Thing? HeldOrSelected()
    {
        Thing? selected = Find.Selector.SingleSelectedThing;
        return (selected as Building_HoldingPlatform)?.HeldPawn ?? selected;
    }

    // ---------- ползунки на кнопках ----------

    private static readonly MethodInfo? SliderDraggingGetter = AccessTools.PropertyGetter(typeof(Gizmo_Slider), "DraggingBar");
    private static readonly AccessTools.FieldRef<Gizmo_SetFuelLevel, CompRefuelable> FuelComp = AccessTools.FieldRefAccess<Gizmo_SetFuelLevel, CompRefuelable>("refuelable");
    private static readonly AccessTools.FieldRef<ActivityGizmo, Thing> ActivityThing = AccessTools.FieldRefAccess<ActivityGizmo, Thing>("thing");
    private static readonly AccessTools.FieldRef<GeneGizmo_Resource, Gene_Resource> ResourceGene = AccessTools.FieldRefAccess<GeneGizmo_Resource, Gene_Resource>("gene");
    private static readonly AccessTools.FieldRef<MechCarrierGizmo, CompMechCarrier> CarrierComp = AccessTools.FieldRefAccess<MechCarrierGizmo, CompMechCarrier>("carrier");
    private static readonly AccessTools.FieldRef<PsychicEntropyGizmo, Pawn_PsychicEntropyTracker> EntropyTracker = AccessTools.FieldRefAccess<PsychicEntropyGizmo, Pawn_PsychicEntropyTracker>("tracker");

    private static object? SliderTarget(object? gizmo) => gizmo switch
    {
        Gizmo_SetFuelLevel fuel => FuelComp(fuel),
        ActivityGizmo activity => ActivityThing(activity)?.TryGetComp<CompActivity>(),
        GeneGizmo_Resource resource => ResourceGene(resource),
        _ => null, // ползунки модов — пока не наблюдаются
    };

    private static bool SliderDragging(object? gizmo)
    {
        try
        {
            return gizmo != null && SliderDraggingGetter != null && (bool)SliderDraggingGetter.Invoke(gizmo, null);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Последнее отправленное значение поля ползунка: пока его тянут, кнопка пишет значение каждый кадр,
    // а команда исполнится через несколько тиков — одно и то же значение отправляется один раз.
    private static readonly Dictionary<(object target, string field), object?> dragSent = new Dictionary<(object, string), object?>();

    private static readonly FieldInfo? RechargeGroupField = AccessTools.Field(typeof(Dialog_RechargeSettings), "controlGroup");

    private static void RegisterAll()
    {
        // Строка счёта в списке верстака: «приостановить», число повторов; меню режима повтора.
        Add(typeof(Bill), nameof(Bill.DoInterface), (instance, _) => instance);
        // Окно настройки счёта.
        Add(typeof(Dialog_BillConfig), nameof(Dialog_BillConfig.DoWindowContents),
            (instance, _) => instance == null ? null : AccessTools.Field(typeof(Dialog_BillConfig), "bill")?.GetValue(instance));
        // Вкладка «Здоровье»: «лечиться самому», уровень медпомощи.
        Add(typeof(HealthCardUtility), "DrawOverviewTab", (_, args) => (args[1] as Pawn)?.playerSettings);
        Add(typeof(MedicalCareUtility), nameof(MedicalCareUtility.MedicalCareSelectButton), (_, args) => (args[1] as Pawn)?.playerSettings);
        // Реакция на угрозу.
        Add(typeof(HostilityResponseModeUtility), nameof(HostilityResponseModeUtility.DrawResponseButton), (_, args) => (args[1] as Pawn)?.playerSettings);
        // Вкладка пленника/гостя: уровень медпомощи.
        Add(typeof(ITab_Pawn_Visitor), "FillTab", (_, _) => (Find.Selector.SingleSelectedThing as Pawn)?.playerSettings);
        // Вкладка раба: режим обращения (поле пишется переключателем напрямую) — агент B, 30.11.
        Add(typeof(ITab_Pawn_Visitor), "DoSlaveTab", (_, _) => (Find.Selector.SingleSelectedThing as Pawn)?.guest, "slaveInteractionMode");
        // Вкладка «Животные»: флажки «следовать за призванным хозяином», «…в поле», «искать еду», «копать».
        Add(typeof(PawnColumnWorker_Checkbox), nameof(PawnColumnWorker_Checkbox.DoCell), (_, args) => (args[1] as Pawn)?.playerSettings);
        // Общие переключатели, от которых зависит симуляция. Остальные поля PlaySettings — что показывать
        // на экране; это личное дело каждого игрока, хотя и лежит в сейве.
        Add(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls), (_, _) => Find.PlaySettings, "autoHomeArea", "autoRebuild");
        Add(typeof(MainTabWindow_Work), "DoManualPrioritiesCheckbox", (_, _) => Find.PlaySettings, "useWorkPriorities");
        // Окно автозабоя (T-089): строка животного — пределы и флажки «беременных», «связанных».
        // Текстовые буферы полей ввода (uiMax…Buffer) — личное дело окна, их не передаём.
        Add(typeof(Dialog_AutoSlaughter), "DoAnimalRow", (_, args) => args[1] as AutoSlaughterConfig,
            "maxTotal", "maxMales", "maxMalesYoung", "maxFemales", "maxFemalesYoung", "allowSlaughterPregnant", "allowSlaughterBonded");
        // Вкладки зданий и сущностей с собственными флажками (агент B, 30.11; issues Multiplayer #340, #447/#466):
        // «разрешить все генпаки» хранилища генов, «изучать» (Anomaly), автострижка загона и автовырубка ветряка,
        // «авторемонт» меха во вкладке мехов. Режим содержания сущности и вкладка «Рыбалка» выбираются ещё и из
        // меню — там объект наблюдается целиком (действия меню идут под тем же наблюдением).
        Add(typeof(ITab_ContentsGenepackHolder), "DoItemsLists", (_, _) => Find.Selector.SingleSelectedThing?.TryGetComp<CompGenepackContainer>(), "autoLoad");
        Add(typeof(ITab_StudyNotes), "DrawTitle", (_, _) => HeldOrSelected()?.TryGetComp<CompStudiable>(), "studyEnabled");
        Add(typeof(ITab_Entity), "FillTab", (_, _) => HeldOrSelected()?.TryGetComp<CompHoldingPlatformTarget>());
        Add(typeof(ITab_Fishing), "FillTab", (_, _) => Find.Selector.SingleSelectedObject as Zone_Fishing);
        Add(typeof(ITab_PenAutoCut), "DrawAutoCutOptions", (_, args) => args.Length > 2 ? args[2] as ThingComp : null, "autoCut");
        Add(typeof(ITab_WindTurbineAutoCut), "DrawAutoCutOptions", (_, args) => args.Length > 2 ? args[2] as ThingComp : null, "autoCut");
        Add(typeof(PawnColumnWorker_AutoRepair), nameof(PawnColumnWorker_AutoRepair.DoCell), (_, args) => (args[1] as Pawn)?.GetComp<CompMechRepairable>(), "autoRepair");
        // Строка политики препаратов: флажки «зависимость», «развлечение», «по расписанию», поля «брать с собой»,
        // «раз в N дней», ползунки «если настроение/отдых ниже» — пишутся прямо в DrugPolicyEntry (агент B, 30.11).
        // Буфер текстового поля (takeToInventoryTempBuffer) — личное дело окна.
        Add(typeof(Dialog_ManageDrugPolicies), "DoEntryRow", (_, args) => args[1] as DrugPolicyEntry,
            "takeToInventory", "allowedForAddiction", "allowedForJoy", "allowScheduled", "daysFrequency", "onlyIfMoodBelow", "onlyIfJoyBelow");
        // Ползунки и переключатели на кнопках (агент B, 30.11; issue Multiplayer #798 «Target fuel level not synced»):
        // уровень топлива и «автозаправка», порог и «подавление» активности (Anomaly), целевой запас ресурса гена
        // (гемоген и т. п.) — пишутся прямо из GizmoOnGUI, мимо нажатия кнопки.
        Watch? slider = Add(typeof(Gizmo_Slider), nameof(Gizmo_Slider.GizmoOnGUI), (instance, _) => SliderTarget(instance),
            "configuredTargetFuelLevel", "allowAutoRefuel", "suppressIfAbove", "suppressionEnabled", "targetValue", "hemogenPacksAllowed");
        if (slider != null)
        {
            slider.dragOnly = new HashSet<string> { "configuredTargetFuelLevel", "suppressIfAbove", "targetValue" };
            slider.dragging = SliderDragging;
        }
        // Горячая клавиша «автозаправка» — в переопределении GizmoOnGUI до вызова базового.
        Add(typeof(Gizmo_SetFuelLevel), nameof(Gizmo_SetFuelLevel.GizmoOnGUI), (instance, _) => instance is Gizmo_SetFuelLevel fuel ? FuelComp(fuel) : null, "allowAutoRefuel");
        // Запас носителя мехов (Biotech) и целевой пси-фокус с ограничителем энтропии (Royalty).
        Add(typeof(MechCarrierGizmo), nameof(MechCarrierGizmo.GizmoOnGUI), (instance, _) => instance is MechCarrierGizmo carrier ? CarrierComp(carrier) : null, "maxToFill");
        Add(typeof(PsychicEntropyGizmo), nameof(PsychicEntropyGizmo.GizmoOnGUI), (instance, _) => instance is PsychicEntropyGizmo entropy ? EntropyTracker(entropy) : null,
            "targetPsyfocus", "limitEntropyAmount");
        // Агент B, 02.12 — пробелы относительно RimWorld Multiplayer:
        // «казнить виновного» на карточке персонажа (Ideology), идеология для обращения пленника, «нести больного» в караване.
        Add(typeof(CharacterCardUtility), nameof(CharacterCardUtility.DrawCharacterCard), (_, args) => (args[1] as Pawn)?.guilt, "awaitingExecution");
        Add(typeof(ITab_Pawn_Visitor), "DoPrisonerTab", (_, _) => (Find.Selector.SingleSelectedThing as Pawn)?.guest, "ideoForConversion");
        // Пороги подзарядки группы механоидов (окно Dialog_RechargeSettings, кнопка OK пишет поле группы напрямую).
        Add(typeof(Dialog_RechargeSettings), nameof(Dialog_RechargeSettings.DoWindowContents),
            (instance, _) => RechargeGroupField?.GetValue(instance), "mechRechargeThresholds");
        AddExact(typeof(RimWorld.Planet.WITab_Caravan_Health), "DoRow", new[] { typeof(UnityEngine.Rect), typeof(Pawn) }, (_, args) => (args[1] as Pawn)?.health, "beCarriedByCaravanIfSick");
    }

    // ---------- наблюдение ----------

    private static List<(byte depth, FieldInfo field)> FieldsOf(Type type)
    {
        if (fieldsByType.TryGetValue(type, out List<(byte, FieldInfo)>? cached))
        {
            return cached;
        }
        List<(byte depth, FieldInfo field)> list = new List<(byte, FieldInfo)>();
        byte depth = 0;
        for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            FieldInfo[] fields = t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (FieldInfo field in fields)
            {
                if (!field.IsInitOnly && ValueCodec.Supports(field.FieldType))
                {
                    list.Add((depth, field));
                }
            }
            depth++;
        }
        fieldsByType[type] = list;
        return list;
    }

    private static object?[] Snapshot(object target)
    {
        List<(byte depth, FieldInfo field)> fields = FieldsOf(target.GetType());
        object?[] values = new object?[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            values[i] = fields[i].field.GetValue(target);
        }
        return values;
    }

    // Сравнить с запомненным; изменения вернуть назад и отправить командами.
    // Все изменения одного объекта уходят вместе или не уходят вовсе: поля бывают связаны
    // (способ хранения в счёте и склад для него).
    private static void SendChanges(object target, object?[] before, HashSet<string>? only = null, HashSet<string>? silent = null, HashSet<string>? deduplicate = null)
    {
        List<(byte depth, FieldInfo field)> fields = FieldsOf(target.GetType());
        List<PacketWriter>? commands = null;
        Map? map = null;
        string? failed = null;
        for (int i = 0; i < fields.Count && i < before.Length; i++)
        {
            (byte depth, FieldInfo field) = fields[i];
            if (only != null && !only.Contains(field.Name))
            {
                continue;
            }
            object? now = field.GetValue(target);
            if (Equals(now, before[i]))
            {
                continue;
            }
            field.SetValue(target, before[i]); // игру меняет только команда
            if (failed != null || (silent != null && silent.Contains(field.Name)))
            {
                continue; // поле ползунка, который не тянут: кнопка лишь повторила своё значение
            }
            if (deduplicate != null && deduplicate.Contains(field.Name))
            {
                if (dragSent.TryGetValue((target, field.Name), out object? sent) && Equals(sent, now))
                {
                    continue;
                }
                dragSent[(target, field.Name)] = now;
            }
            map ??= MethodCommands.MapFor(target);
            if (map == null)
            {
                failed = field.Name;
                continue;
            }
            PacketWriter w = CommandBus.Begin(map);
            try
            {
                if (!ValueCodec.TryWriteAny(w, target))
                {
                    failed = field.Name;
                    continue;
                }
                w.WriteByte(depth);
                w.WriteString(field.Name);
                ValueCodec.Write(w, now);
            }
            catch (NotSupportedException)
            {
                failed = field.Name; // значение, которое не умеем передавать (например, группа складов)
                continue;
            }
            (commands ??= new List<PacketWriter>()).Add(w);
        }
        if (failed != null)
        {
            Messages.Message("RWMLWC: эта настройка пока не работает в сетевой игре (" + target.GetType().Name + "." + failed + ")", MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (commands == null || map == null)
        {
            return;
        }
        if (!RWMLWC.Client.Maps.SquadRules.LocalMay(RWMLWC.Client.Maps.SquadRules.PawnOf(target)))
        {
            return; // отряды (T-061): изменения уже откачены выше, команду не шлём
        }
        foreach (PacketWriter w in commands)
        {
            CommandBus.Send(map, CommandKinds.FieldSet, PermissionLevel.Full, w);
            Captured++;
        }
    }

    private static void Prefix(MethodBase __originalMethod, object __instance, object[] __args, out State __state)
    {
        __state = default;
        if (!CommandBus.CaptureActive || !watches.TryGetValue(__originalMethod, out Watch? watch))
        {
            return;
        }
        object? target;
        try
        {
            target = watch.target(__instance, __args);
        }
        catch (Exception)
        {
            target = null;
        }
        if (target == null)
        {
            return;
        }
        __state.active = true;
        __state.target = target;
        __state.before = Snapshot(target);
        __state.only = watch.only;
        __state.instance = __instance;
        __state.dragOnly = watch.dragOnly;
        __state.dragging = watch.dragging;
        __state.previousAmbient = ambientTarget;
        ambientTarget = watch.only == null ? target : ambientTarget; // меню под наблюдением — только для объектов целиком
    }

    private static void Finalizer(State __state)
    {
        if (!__state.active || __state.target == null || __state.before == null)
        {
            return;
        }
        ambientTarget = __state.previousAmbient;
        try
        {
            if (__state.dragOnly == null)
            {
                SendChanges(__state.target, __state.before, __state.only);
            }
            else if (__state.dragging != null && __state.dragging(__state.instance))
            {
                SendChanges(__state.target, __state.before, __state.only, deduplicate: __state.dragOnly);
            }
            else
            {
                dragSent.Clear();
                SendChanges(__state.target, __state.before, __state.only, silent: __state.dragOnly);
            }
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] поля: " + ex);
        }
    }

    /// <summary>Действие строки меню, открытого из наблюдаемого метода: исполнить под тем же наблюдением.</summary>
    public static Action WrapMenuAction(object target, Action original)
    {
        return () =>
        {
            if (!CommandBus.CaptureActive)
            {
                original();
                return;
            }
            object?[] before = Snapshot(target);
            try
            {
                original();
            }
            finally
            {
                SendChanges(target, before);
            }
        };
    }

    /// <summary>Для тестовых сценариев: выполнить body так, как его выполнил бы метод отрисовки method объекта instance (с теми же правилами наблюдения).</summary>
    public static void RunAsDrawn(MethodBase method, object instance, Action body) => RunAsDrawnArgs(method, instance, Array.Empty<object>(), body);

    /// <summary>То же с аргументами метода отрисовки (для наблюдений, которые берут объект из аргументов).</summary>
    public static void RunAsDrawnArgs(MethodBase method, object? instance, object[] args, Action body)
    {
        Prefix(method, instance!, args, out State state);
        try
        {
            body();
        }
        finally
        {
            Finalizer(state);
        }
    }

    /// <summary>Для тестовых сценариев: выполнить действие так, как его выполнил бы наблюдаемый метод отрисовки.</summary>
    public static void RunWatched(object target, Action body)
    {
        WrapMenuAction(target, body)();
    }

    // ---------- исполнение ----------

    public static void Execute(Map map, ref PacketReader r)
    {
        object? target = ValueCodec.Read(ref r, map);
        byte depth = r.ReadByte();
        string name = r.ReadString();
        object? value = ValueCodec.Read(ref r, map);
        if (target == null)
        {
            TestAutomation.Note("field: " + name + ": object is gone, dropped");
            return;
        }
        if (RWMLWC.Client.Maps.SquadRules.RejectAtExecution(
                RWMLWC.Client.Maps.SquadRules.Forbidden(RWMLWC.Client.Maps.SquadRules.PawnOf(target), CommandBus.CurrentPlayerId), CommandBus.CurrentSeq))
        {
            return; // отряды (T-061): настройка чужой пешки
        }
        Type? declaring = target.GetType();
        for (int i = 0; i < depth && declaring != null; i++)
        {
            declaring = declaring.BaseType;
        }
        FieldInfo? field = declaring?.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field == null || field.IsInitOnly || !ValueCodec.Supports(field.FieldType))
        {
            throw new InvalidOperationException("поля: нет поля " + name + " у " + target.GetType().FullName);
        }
        Type underlying = Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
        if (value == null ? (field.FieldType.IsValueType && Nullable.GetUnderlyingType(field.FieldType) == null) : !underlying.IsInstanceOfType(value))
        {
            throw new InvalidOperationException("поля: значение не того типа для " + name);
        }
        field.SetValue(target, value);
        AfterSet(map, target, name);
    }

    // То, что интерфейс делает сразу после записи поля.
    private static void AfterSet(Map map, object target, string fieldName)
    {
        if (target is AutoSlaughterConfig)
        {
            // Как Dialog_AutoSlaughter после изменения строки: список «кого забивать» пересчитать.
            map.autoSlaughterManager?.Notify_ConfigChanged();
        }
        if (target is PlaySettings && fieldName == "useWorkPriorities")
        {
            // Как MainTabWindow_Work.DoManualPrioritiesCheckbox.
            foreach (Pawn pawn in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            {
                if (pawn.Faction == Faction.OfPlayer && pawn.workSettings != null)
                {
                    pawn.workSettings.Notify_UseWorkPrioritiesChanged();
                }
            }
        }
    }

    public static void PatchAll(Harmony harmony)
    {
        RegisterAll();
        HarmonyMethod prefix = new HarmonyMethod(typeof(FieldWatch), nameof(Prefix));
        HarmonyMethod finalizer = new HarmonyMethod(typeof(FieldWatch), nameof(Finalizer));
        int failed = 0;
        foreach (KeyValuePair<MethodBase, Watch> pair in watches)
        {
            try
            {
                harmony.Patch(pair.Key, prefix: prefix, finalizer: finalizer);
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warning($"[RWMLWC] поля: не удалось перехватить {pair.Value.key}: {ex.Message}");
            }
        }
        Log.Message($"[RWMLWC] поля: под наблюдением методов {watches.Count - failed}, не удалось {failed}");
    }
}

[StaticConstructorOnStartup]
internal static class FieldWatchStartup
{
    static FieldWatchStartup()
    {
        try
        {
            FieldWatch.PatchAll(RwmlwcMod.HarmonyInstance);
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] поля: установка наблюдения упала: " + ex);
        }
    }
}

// Номера объектов вне симуляции. Интерфейс создаёт объекты до того, как действие уйдёт командой
// (счёт создаётся при выборе рецепта, потом вызывается AddBill), и каждый такой объект берёт номер
// из общего счётчика игры — только у автора. В сессии вне тика и вне исполнения команды номера
// выдаются из отдельного, отрицательного ряда: общий счётчик у всех остаётся одинаковым, а объект,
// созданный интерфейсом, всё равно пересоздаётся при исполнении команды.
[HarmonyPatch(typeof(UniqueIDsManager), "GetNextID")]
internal static class Patch_UniqueIDsManager_GetNextID
{
    private static int presentationId = -1000;

    private static int outsideTickNotes;

    private static bool Prefix(ref int __result)
    {
        if (!LockstepClient.InSession || MapRandContext.InTick)
        {
            // Диагностика T-076 (m2/m8/s6): до подключения к сессии одна из копий выдаёт лишний
            // номер из общего счётчика — записать, кто его берёт (только в автопрогоне).
            if (!MapRandContext.InTick && TestAutomation.AutomationActive && outsideTickNotes < 8
                && Current.ProgramState == ProgramState.Playing)
            {
                outsideTickNotes++;
                TestAutomation.Note("ids diag: id outside tick, inSession=" + LockstepClient.InSession
                    + ", tick=" + Find.TickManager.TicksGame + "\n" + System.Environment.StackTrace);
            }
            return true;
        }
        __result = presentationId--;
        return false;
    }
}

// Диагностика T-076 (id6/id7): в первом тике сессии одна копия выдаёт на один номер вещи больше.
// В автопрогоне записать каждую вещь, получившую номер в первые тики, со стеком — сравнить c1 и c2.
[HarmonyPatch(typeof(ThingIDMaker), nameof(ThingIDMaker.GiveIDTo))]
internal static class Patch_ThingIDMaker_GiveIDTo_Diag
{
    private static int notes;

    private static void Postfix(Thing t)
    {
        if (!TestAutomation.AutomationActive || !LockstepClient.InSession || notes >= 120
            || Current.ProgramState != ProgramState.Playing || Find.TickManager.TicksGame > 15001)
        {
            return;
        }
        notes++;
        string[] frames = System.Environment.StackTrace.Split('\n');
        var sb = new System.Text.StringBuilder();
        for (int i = 3; i < frames.Length && i < 16; i++)
        {
            sb.Append(" <").Append(frames[i].Trim());
        }
        TestAutomation.Note("idgive: tick=" + Find.TickManager.TicksGame + " inTick=" + MapRandContext.InTick
            + " map=" + (MapRandContext.Current?.uniqueID.ToString() ?? "-") + " def=" + t.def.defName
            + " id=" + t.thingIDNumber + sb);
    }
}
