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
/// Окна и вкладки (T-023). Окно с собственным содержимым (приоритеты работ, расписание, политики)
/// меняет игру не кнопкой с адресом, а прямым вызовом метода из кода отрисовки. Здесь такие методы
/// перечислены поимённо: в сессии вызов из интерфейса уходит командой «метод M у объекта X с такими
/// аргументами» и исполняется у всех.
///
/// Это единственное место, где мод знает конкретные методы игры. Окна модов, которых в списке нет,
/// меняют игру только у одного игрока — расхождение ловит сверка хешей и лечит общий снимок (T-034).
///
/// Список растёт по мере разбора окон; чего в нём ещё нет — см. docs/INPUT.md.
/// </summary>
public static class MethodCommands
{
    private sealed class Entry
    {
        public MethodBase method = null!;
        public PermissionLevel required;
        public string key = "";

        /// <summary>Для свойств: чтение текущего значения (запись того же значения командой не шлём).</summary>
        public MethodInfo? getter;

        /// <summary>Объект, который не удалось опознать, — временный объект интерфейса: вызов исполняется на месте.</summary>
        public bool localIfUnknown;

        /// <summary>
        /// Командой — только вызов из отрисовки интерфейса (Event.current есть). Метод зовёт и сама игра вне тика
        /// (долгие события, генерация карты) — там он исполняется на месте, как раньше.
        /// </summary>
        public bool uiOnly;
    }

    private static readonly List<Entry> entries = new List<Entry>();
    private static readonly Dictionary<MethodBase, int> indexByMethod = new Dictionary<MethodBase, int>();

    public static int Captured { get; private set; }

    private static void Method(Type type, string name, PermissionLevel required = PermissionLevel.Full, Type[]? parameters = null)
    {
        MethodInfo? method = parameters == null ? AccessTools.Method(type, name) : AccessTools.Method(type, name, parameters);
        Add(method, type.FullName + "." + name, required);
    }

    private static void Setter(Type type, string property, PermissionLevel required = PermissionLevel.Full, bool localIfUnknown = false)
    {
        Add(AccessTools.PropertySetter(type, property), type.FullName + ".set_" + property, required, AccessTools.PropertyGetter(type, property), localIfUnknown);
    }

    // Метод временного объекта интерфейса (фильтр без владельца) исполняется на месте.
    private static void FilterMethod(string name, params Type[] parameters)
    {
        string key = typeof(ThingFilter).FullName + "." + name + "(" + parameters.Length + ")";
        Add(AccessTools.Method(typeof(ThingFilter), name, parameters), key, PermissionLevel.Build, null, true);
    }

    // Вызов из интерфейса (см. Entry.uiOnly). Тестовые сценарии ставят ForceUi: они зовут методы из кадра, а не из OnGUI.
    internal static bool ForceUi;

    private static void UiMethod(Type type, string name, PermissionLevel required = PermissionLevel.Full, Type[]? parameters = null)
    {
        MethodInfo? method = parameters == null ? AccessTools.Method(type, name) : AccessTools.Method(type, name, parameters);
        Add(method, type.FullName + "." + name + (parameters == null ? "" : "(" + parameters.Length + ")"), required);
        if (method != null) entries[entries.Count - 1].uiOnly = true;
    }

    private static void Add(MethodBase? method, string key, PermissionLevel required, MethodInfo? getter = null, bool localIfUnknown = false)
    {
        if (method == null)
        {
            Log.Warning("[RWMLWC] окна: не найден метод " + key);
            return;
        }
        indexByMethod[method] = entries.Count;
        entries.Add(new Entry { method = method, required = required, key = key, getter = getter, localIfUnknown = localIfUnknown });
    }

    // Порядок записей — часть формата команды: новые добавлять только в конец.
    private static void RegisterAll()
    {
        // Вкладка «Работа».
        Method(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.SetPriority));
        // Вкладка «Расписание».
        Method(typeof(Pawn_TimetableTracker), nameof(Pawn_TimetableTracker.SetAssignment));
        // Вкладка «Назначения»: политики одежды, препаратов, еды, чтения.
        Setter(typeof(Pawn_OutfitTracker), nameof(Pawn_OutfitTracker.CurrentApparelPolicy));
        Setter(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.CurrentPolicy));
        Setter(typeof(Pawn_FoodRestrictionTracker), nameof(Pawn_FoodRestrictionTracker.CurrentFoodPolicy));
        Setter(typeof(Pawn_ReadingTracker), nameof(Pawn_ReadingTracker.CurrentPolicy));
        // Разрешённая область пешки.
        Setter(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.AreaRestrictionInPawnCurrentMap));
        // Исследования.
        Method(typeof(ResearchManager), nameof(ResearchManager.SetCurrentProject));
        Method(typeof(ResearchManager), nameof(ResearchManager.StopProject));
        // Счета верстака: добавить, удалить, переставить. Поля самого счёта — FieldWatch.
        Method(typeof(BillStack), nameof(BillStack.AddBill));
        Method(typeof(BillStack), nameof(BillStack.Delete));
        Method(typeof(BillStack), nameof(BillStack.Reorder));
        // Фильтры вещей: склады, счета, политики (вкладка «Хранение», окно счёта, окна политик).
        FilterMethod(nameof(ThingFilter.SetAllow), typeof(ThingDef), typeof(bool));
        FilterMethod(nameof(ThingFilter.SetAllow), typeof(SpecialThingFilterDef), typeof(bool));
        FilterMethod(nameof(ThingFilter.SetAllow), typeof(ThingCategoryDef), typeof(bool), typeof(IEnumerable<ThingDef>), typeof(IEnumerable<SpecialThingFilterDef>));
        FilterMethod(nameof(ThingFilter.SetDisallowAll), typeof(IEnumerable<ThingDef>), typeof(IEnumerable<SpecialThingFilterDef>));
        FilterMethod(nameof(ThingFilter.SetAllowAll), typeof(ThingFilter), typeof(bool));
        Setter(typeof(ThingFilter), nameof(ThingFilter.AllowedHitPointsPercents), PermissionLevel.Build, true);
        Setter(typeof(ThingFilter), nameof(ThingFilter.AllowedQualityLevels), PermissionLevel.Build, true);
        // Приоритет склада.
        Setter(typeof(StorageSettings), nameof(StorageSettings.Priority), PermissionLevel.Build, true);
        // Вкладка «Животные»: чему учить, хозяин.
        Method(typeof(Pawn_TrainingTracker), nameof(Pawn_TrainingTracker.SetWantedRecursive));
        Setter(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.Master));
        // Переименование (T-089): имя гравикорабля, зоны, области, счёта, политики и всего, что переименовывается
        // окнами игры и модов (IRenameable.RenamableLabel). Объект, который не умеем передать, переименовывается на месте.
        RenameSetters();
        // Счёт производства: «Хранить в…» и «Учитывать склад…» (агент B, 30.11). Склад, который ValueCodec не умеет
        // передать, — действие блокируется с сообщением, а не исполняется у одного.
        Method(typeof(Bill_Production), nameof(Bill_Production.SetStoreMode));
        Method(typeof(Bill_Production), nameof(Bill_Production.SetIncludeGroup));
        // Вкладка пленника: режим взаимодействия (один из) и дополнительные (флажки) — агент B, 30.11.
        Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetExclusiveInteraction));
        Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.ToggleNonExclusiveInteraction));
        // Агент B, 02.12 — пробелы относительно RimWorld Multiplayer (окна, вкладки, колонки таблиц):
        // пометки разметки не через инструмент разметки: колонки «Животные» (забить, приручить), «срезать сейчас» загона.
        // «Срезать сейчас» загона и ветряка — одной командой (иначе — по команде на каждое растение).
        UiMethod(typeof(CompAutoCut), nameof(CompAutoCut.DesignatePlantsToCut), PermissionLevel.Build);
        UiMethod(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), PermissionLevel.Build);
        UiMethod(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation), PermissionLevel.Build);
        // Колонка «Носить с собой» вкладки «Снаряжение».
        Method(typeof(Pawn_InventoryStockTracker), nameof(Pawn_InventoryStockTracker.SetCountForGroup));
        Method(typeof(Pawn_InventoryStockTracker), nameof(Pawn_InventoryStockTracker.SetThingForGroup));
        // Роялти: разрешения титула, отказ от титула (карточка персонажа).
        UiMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.AddPermit));
        UiMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.RefundPermits));
        UiMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.SetTitle));
        UiMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.ResetPermitsAndPoints));
        // Изгнание колониста (кнопка карточки персонажа).
        UiMethod(typeof(PawnBanishUtility), nameof(PawnBanishUtility.Banish), PermissionLevel.Full, new[] { typeof(Pawn), typeof(bool) });
        // Группа управления механоида (колонка вкладки «Механоиды»).
        UiMethod(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.Assign));
        // Режим группы (кнопка группы на панели механитора: работа, подзарядка, сопровождение…). Игра 04.12: менялся
        // только у нажавшего — у другого игрока транспортные дроны шли работать или стояли, десинки с Mech_Lifter.
        // Сам SetWorkMode(def) JIT встраивает в лямбду меню — меню подменено на UiGapSync.SetMechWorkMode (ниже).
        // Свои действия RWMLWC для окон, где игра меняет состояние прямо в интерфейсе (UiGapSync).
        Method(typeof(UiGapSync), nameof(UiGapSync.SetRewardPrefs));
        Method(typeof(UiGapSync), nameof(UiGapSync.SetMechWorkMode));
        Method(typeof(UiGapSync), nameof(UiGapSync.SetStoryteller));
        Method(typeof(UiGapSync), nameof(UiGapSync.CaravanEquip));
        Method(typeof(UiGapSync), nameof(UiGapSync.CaravanToInventory));
        Method(typeof(UiGapSync), nameof(UiGapSync.PortalAccept));
        Method(typeof(UiGapSync), nameof(UiGapSync.SetDisplayOrders));
        Method(typeof(UiGapSync), nameof(UiGapSync.SetQuestDismissed));
        Method(typeof(UiGapSync), nameof(UiGapSync.SetMechColor));
        Method(typeof(UiGapSync), nameof(UiGapSync.ReformIdeo));
        Method(typeof(SliderSync), nameof(SliderSync.SetSliderTarget));
        // Adaptive Storage (необязательный мод; на нём полки Neat Storage и др.): ползунок «сколько стопок» во вкладке
        // содержимого пишет свойство прямо из отрисовки (ContentsITab.TryDrawSlider). Менялся только у двигавшего —
        // у него повар не мог положить еду на полку и брал другую работу (десинки 06.12, полка sbz_OpenShelf).
        OptionalSetter("AdaptiveStorage.ThingClass", "CurrentSlotLimit", PermissionLevel.Build);
    }

    // Свойство из мода, которого может не быть: без мода запись не добавляется (набор модов у игроков один).
    private static void OptionalSetter(string typeName, string property, PermissionLevel required)
    {
        Type? type = GenTypes.GetTypeInAnyAssembly(typeName);
        if (type == null || AccessTools.DeclaredPropertySetter(type, property) == null)
        {
            return;
        }
        Setter(type, property, required);
    }

    // Все типы игры и модов с собственной записью IRenameable.RenamableLabel — в порядке полного имени типа:
    // порядок одинаков у игроков с одним набором модов (набор и так должен совпадать).
    private static void RenameSetters()
    {
        List<(string key, MethodInfo setter, MethodInfo getter)> found = new List<(string, MethodInfo, MethodInfo)>();
        HashSet<MethodInfo> seen = new HashSet<MethodInfo>();
        foreach (Type type in GenTypes.AllTypes)
        {
            if (type.IsInterface || type.IsGenericTypeDefinition || !typeof(IRenameable).IsAssignableFrom(type))
            {
                continue;
            }
            InterfaceMapping mapping;
            try
            {
                mapping = type.GetInterfaceMap(typeof(IRenameable));
            }
            catch (Exception)
            {
                continue;
            }
            MethodInfo? setter = null;
            MethodInfo? getter = null;
            for (int i = 0; i < mapping.InterfaceMethods.Length; i++)
            {
                if (mapping.InterfaceMethods[i].Name == "set_RenamableLabel")
                {
                    setter = mapping.TargetMethods[i];
                }
                else if (mapping.InterfaceMethods[i].Name == "get_RenamableLabel")
                {
                    getter = mapping.TargetMethods[i];
                }
            }
            // Карта интерфейса у наследника отдаёт метод базового класса «глазами» наследника; Harmony патчит
            // только метод, взятый у класса, где он объявлен.
            setter = Declared(setter);
            getter = Declared(getter);
            if (setter == null || getter == null || setter.IsAbstract || setter.GetMethodBody() == null || !seen.Add(setter))
            {
                continue;
            }
            found.Add(((setter.DeclaringType?.FullName ?? type.FullName ?? "?") + ".set_RenamableLabel", setter, getter));
        }
        found.Sort((a, b) => string.CompareOrdinal(a.key, b.key));

        static MethodInfo? Declared(MethodInfo? method)
        {
            if (method?.DeclaringType == null)
            {
                return method;
            }
            foreach (MethodInfo m in method.DeclaringType.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.MetadataToken == method.MetadataToken && m.Module == method.Module)
                {
                    return m;
                }
            }
            return method;
        }
        foreach ((string key, MethodInfo setter, MethodInfo getter) in found)
        {
            Add(setter, key, PermissionLevel.Build, getter, localIfUnknown: true);
        }
    }

    // ---------- перехват ----------

    private static bool Prefix(MethodBase __originalMethod, object __instance, object[] __args)
    {
        if (!CommandBus.CaptureActive || !indexByMethod.TryGetValue(__originalMethod, out int index))
        {
            return true;
        }
        Entry entry = entries[index];
        if (entry.uiOnly && UnityEngine.Event.current == null && !ForceUi)
        {
            return true; // не из интерфейса: игра сама (долгое событие, генерация) — на месте, как раньше
        }
        if (entry.getter != null && __args.Length == 1 && Equals(entry.getter.Invoke(__instance, null), __args[0]))
        {
            return true; // интерфейс каждый кадр записывает то же значение: не команда
        }
        if (entry.localIfUnknown && !ValueCodec.TryWriteAny(new PacketWriter(64), __instance))
        {
            return true; // временный объект интерфейса (фильтр нового счёта, буфер копирования)
        }
        // Статический метод: карта и права — по первому аргументу-вещи (пешке).
        object? subject = __instance ?? Array.Find(__args, a => a is Thing);
        Map? map = subject == null ? (Find.CurrentMap ?? (Find.Maps.Count > 0 ? Find.Maps[0] : null)) : MapFor(subject);
        if (map == null)
        {
            return true; // игры с картами нет (не должно случаться в сессии)
        }
        if (subject != null && !RWMLWC.Client.Maps.SquadRules.LocalMay(RWMLWC.Client.Maps.SquadRules.PawnOf(subject)))
        {
            return false; // отряды (T-061): настройку чужой пешки не меняем и не отправляем
        }
        PacketWriter w = CommandBus.Begin(map);
        w.WriteInt32(index);
        w.WriteString(entry.key);
        bool ok = ValueCodec.TryWriteAny(w, __instance);
        w.WriteInt32(__args.Length);
        for (int i = 0; i < __args.Length && ok; i++)
        {
            ok = ValueCodec.TryWriteAny(w, __args[i]);
        }
        if (!ok)
        {
            Messages.Message("RWMLWC: это действие пока не работает в сетевой игре (" + entry.key + ")", MessageTypeDefOf.RejectInput, false);
            return false;
        }
        CommandBus.Send(map, CommandKinds.MethodCall, entry.required, w);
        Captured++;
        return false;
    }

    // Карта команды: где находится пешка-владелец; если она не на карте (караван) — любая карта игрока.
    internal static Map? MapFor(object instance)
    {
        Pawn? pawn = instance as Pawn;
        if (pawn == null)
        {
            ValueCodec.TryPawnPart(instance, out pawn, out _);
        }
        Map? map = pawn?.MapHeld ?? (instance as BillStack)?.billGiver?.Map ?? (instance as Bill)?.Map
            ?? (instance as Thing)?.MapHeld ?? (instance as ThingComp)?.parent?.MapHeld ?? (instance as Zone)?.Map ?? (instance as Area)?.Map
            ?? (instance is AutoSlaughterConfig slaughter ? Find.Maps.Find(m => m.autoSlaughterManager?.configs?.Contains(slaughter) == true) : null)
            ?? ((instance as StorageSettings)?.owner as Zone)?.Map ?? ((instance as StorageSettings)?.owner as Thing)?.MapHeld
            ?? (instance as DesignationManager)?.map ?? (instance as MechanitorControlGroup)?.Tracker?.Pawn?.MapHeld ?? Find.CurrentMap;
        if (map == null && Find.Maps.Count > 0)
        {
            map = Find.Maps[0];
        }
        return map;
    }

    // ---------- исполнение ----------

    public static void Execute(Map map, ref PacketReader r)
    {
        int index = r.ReadInt32();
        string key = r.ReadString();
        if (index < 0 || index >= entries.Count || entries[index].key != key)
        {
            throw new InvalidOperationException($"окна: метод {index} «{key}» не совпадает со списком этого клиента");
        }
        Entry entry = entries[index];
        object? instance = ValueCodec.Read(ref r, map);
        int count = r.ReadCount(16, 1);
        object?[] args = new object?[count];
        for (int i = 0; i < count; i++)
        {
            args[i] = ValueCodec.Read(ref r, map);
        }
        if (instance == null && !entry.method.IsStatic)
        {
            TestAutomation.Note("method: " + key + ": object is gone, dropped");
            return;
        }
        if (RWMLWC.Client.Maps.SquadRules.RejectAtExecution(
                RWMLWC.Client.Maps.SquadRules.Forbidden(RWMLWC.Client.Maps.SquadRules.PawnOf(instance), CommandBus.CurrentPlayerId), CommandBus.CurrentSeq))
        {
            return; // отряды (T-061): настройка чужой пешки
        }
        ParameterInfo[] parameters = entry.method.GetParameters();
        if (parameters.Length != count)
        {
            throw new InvalidOperationException("окна: " + key + ": число аргументов " + count);
        }
        for (int i = 0; i < count; i++)
        {
            // Ссылка, которая здесь не нашлась, допустима только там, где метод принимает null («без области»).
            if (args[i] is List<Def> defs && parameters[i].ParameterType.IsGenericType)
            {
                // Список определений пришёл общим списком; метод ждёт список своего типа.
                Type item = parameters[i].ParameterType.GetGenericArguments()[0];
                System.Collections.IList typed = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(item))!;
                foreach (Def def in defs)
                {
                    if (item.IsInstanceOfType(def))
                    {
                        typed.Add(def);
                    }
                }
                args[i] = typed;
            }
            if (args[i] != null && !parameters[i].ParameterType.IsInstanceOfType(args[i]))
            {
                throw new InvalidOperationException("окна: " + key + ": аргумент " + i + " не того типа");
            }
        }
        entry.method.Invoke(entry.method.IsStatic ? null : instance, args);
    }

    public static void PatchAll(Harmony harmony)
    {
        RegisterAll();
        HarmonyMethod prefix = new HarmonyMethod(typeof(MethodCommands), nameof(Prefix));
        int failed = 0;
        foreach (Entry entry in entries)
        {
            try
            {
                harmony.Patch(entry.method, prefix: prefix);
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warning($"[RWMLWC] окна: не удалось перехватить {entry.key}: {ex.Message}");
            }
        }
        Log.Message($"[RWMLWC] окна: перехвачено методов {entries.Count - failed}, не удалось {failed}");
    }
}

[StaticConstructorOnStartup]
internal static class MethodCommandsStartup
{
    static MethodCommandsStartup()
    {
        try
        {
            MethodCommands.PatchAll(RwmlwcMod.HarmonyInstance);
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] окна: установка перехвата упала: " + ex);
        }
    }
}
