using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RWMLWC.Shared.Protocol;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Запись значений в команду и чтение их на другом клиенте. Объекты игры передаются ссылкой:
/// Def — по имени, вещь, зона, область, принцип идеологии — по номеру.
/// </summary>
public static class ValueCodec
{
    private const byte KNull = 0;
    private const byte KBool = 1;
    private const byte KInt = 2;
    private const byte KFloat = 3;
    private const byte KString = 4;
    private const byte KEnum = 5;
    private const byte KCell = 6;
    private const byte KRot = 7;
    private const byte KDef = 8;
    private const byte KThing = 9;
    private const byte KZone = 10;
    private const byte KArea = 11;
    private const byte KPrecept = 12;
    private const byte KColorInt = 13;
    private const byte KByte = 14;
    private const byte KPawnPart = 15;
    private const byte KPolicy = 16;
    private const byte KPawnAnywhere = 17;
    private const byte KIntRange = 18;
    private const byte KFloatRange = 19;
    private const byte KQualityRange = 20;
    private const byte KBill = 21;
    private const byte KBillStack = 22;
    private const byte KNewBill = 23;
    private const byte KResearchManager = 24;
    private const byte KFilter = 25;
    private const byte KStoreSettings = 26;
    private const byte KDefList = 27;
    private const byte KSlotGroup = 28;
    private const byte KPlaySettings = 29;
    private const byte KAutoSlaughter = 30;
    private const byte KThingComp = 31; // компонент вещи: номер вещи, номер компонента, тип (агент B, 30.11)
    private const byte KGene = 32; // ген пешки: номер пешки, loadID гена
    private const byte KDrugEntry = 33; // строка политики препаратов: номер политики, номер строки, препарат
    // Агент B, 02.12 (пробелы относительно RimWorld Multiplayer): фракция и идеология по номеру, пометки разметки,
    // группа управления механоидов (механитор, номер группы).
    private const byte KFaction = 34;
    private const byte KIdeo = 35;
    private const byte KDesignationManager = 36;
    private const byte KDesignation = 37;
    private const byte KControlGroup = 38;
    private const byte KPlan = 39; // план карты (1.6+): номер плана — кнопки плана, выделение автора (03.12)
    private const byte KGlobalTarget = 40; // цель на карте мира или карте (режим группы механоидов «сопровождение», 04.12)

    // Чей это фильтр: зоны-склада, вещи с настройками хранения, счёта, политики.
    private const byte OwnerZone = 1;
    private const byte OwnerThing = 2;
    private const byte OwnerBill = 3;
    private const byte OwnerPolicy = 4;

    private static readonly AccessTools.FieldRef<Bill, int> billLoadId = AccessTools.FieldRefAccess<Bill, int>("loadID");

    private static Dictionary<string, Type>? typesByName;

    /// <summary>Значения такого типа умеем передавать.</summary>
    // Настройки нового счёта (вставка скопированного счёта: Clone даёт счёт со всеми настройками образца, а раньше
    // передавался только рецепт): простые поля счёта по имени и разрешённое в фильтре ингредиентов (агент B, 30.11).
    private static readonly HashSet<string> BillSkip = new HashSet<string> { "loadID", "billStack", "recipe", "precept", "ingredientFilter", "deleted" };

    private static List<FieldInfo> BillFields(Type type)
    {
        List<FieldInfo> list = new List<FieldInfo>();
        for (Type? t = type; t != null && typeof(Bill).IsAssignableFrom(t); t = t.BaseType)
        {
            FieldInfo[] fields = t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (FieldInfo f in fields)
            {
                if (!f.IsInitOnly && !BillSkip.Contains(f.Name) && !f.Name.Contains("<") && Supports(f.FieldType))
                {
                    list.Add(f);
                }
            }
        }
        return list;
    }

    private static void WriteBillSettings(PacketWriter w, Bill bill)
    {
        List<FieldInfo> fields = BillFields(bill.GetType());
        w.WriteInt32(fields.Count);
        foreach (FieldInfo f in fields)
        {
            w.WriteString(f.Name);
            Write(w, f.GetValue(bill));
        }
        ThingFilter? filter = bill.ingredientFilter;
        List<ThingDef> allowed = filter == null ? new List<ThingDef>() : filter.AllowedThingDefs.OrderBy(d => d.shortHash).ToList();
        w.WriteBool(filter != null);
        w.WriteInt32(allowed.Count);
        foreach (ThingDef d in allowed)
        {
            w.WriteString(d.defName);
        }
    }

    private static void ReadBillSettings(ref PacketReader r, Map map, Bill? bill)
    {
        int n = r.ReadCount(256, 2);
        List<FieldInfo> fields = bill == null ? new List<FieldInfo>() : BillFields(bill.GetType());
        for (int i = 0; i < n; i++)
        {
            string name = r.ReadString();
            object? value = Read(ref r, map);
            FieldInfo? f = fields.FirstOrDefault(x => x.Name == name);
            if (bill != null && f != null && (value == null ? !f.FieldType.IsValueType : f.FieldType.IsInstanceOfType(value)))
            {
                f.SetValue(bill, value);
            }
        }
        bool hasFilter = r.ReadBool();
        int m = r.ReadCount(100000, 2);
        List<ThingDef> allowed = new List<ThingDef>();
        for (int i = 0; i < m; i++)
        {
            ThingDef? d = DefDatabase<ThingDef>.GetNamedSilentFail(r.ReadString());
            if (d != null)
            {
                allowed.Add(d);
            }
        }
        if (bill?.ingredientFilter != null && hasFilter)
        {
            bill.ingredientFilter.SetDisallowAll();
            foreach (ThingDef d in allowed)
            {
                bill.ingredientFilter.SetAllow(d, true);
            }
        }
    }

    public static bool Supports(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(bool) || type == typeof(int) || type == typeof(float) || type == typeof(byte)
            || type == typeof(string) || type.IsEnum || type == typeof(IntVec3) || type == typeof(Rot4)
            || type == typeof(ColorInt) || type == typeof(IntRange) || type == typeof(FloatRange) || type == typeof(QualityRange)
            || typeof(Def).IsAssignableFrom(type) || typeof(Thing).IsAssignableFrom(type)
            || typeof(Zone).IsAssignableFrom(type) || typeof(Area).IsAssignableFrom(type) || typeof(Plan).IsAssignableFrom(type)
            || typeof(Precept).IsAssignableFrom(type) || typeof(ISlotGroup).IsAssignableFrom(type)
            || type == typeof(Faction) || type == typeof(Ideo);
    }

    public static void Write(PacketWriter w, object? value)
    {
        switch (value)
        {
            case null:
                w.WriteByte(KNull);
                break;
            case bool b:
                w.WriteByte(KBool);
                w.WriteBool(b);
                break;
            case int i:
                w.WriteByte(KInt);
                w.WriteInt32(i);
                break;
            case float f:
                w.WriteByte(KFloat);
                w.WriteInt32(BitConverter.SingleToInt32Bits(f));
                break;
            case byte bt:
                w.WriteByte(KByte);
                w.WriteByte(bt);
                break;
            case string s:
                w.WriteByte(KString);
                w.WriteString(s);
                break;
            case IntVec3 cell:
                w.WriteByte(KCell);
                WriteCell(w, cell);
                break;
            case Rot4 rot:
                w.WriteByte(KRot);
                w.WriteByte((byte)rot.AsInt);
                break;
            case IntRange intRange:
                w.WriteByte(KIntRange);
                w.WriteInt32(intRange.min);
                w.WriteInt32(intRange.max);
                break;
            case RimWorld.Planet.GlobalTargetInfo gt:
                w.WriteByte(KGlobalTarget);
                if (!gt.IsValid) { w.WriteByte(0); break; }
                if (gt.HasThing) { w.WriteByte(1); Write(w, gt.Thing); break; }
                if (gt.HasWorldObject) { w.WriteByte(2); w.WriteInt32(gt.WorldObject.ID); break; }
                if (gt.Map != null) { w.WriteByte(3); w.WriteInt32(gt.Map.uniqueID); w.WriteInt32(gt.Cell.x); w.WriteInt32(gt.Cell.z); break; }
                w.WriteByte(4); w.WriteInt32(gt.Tile.tileId); w.WriteInt32(gt.Tile.Layer?.LayerID ?? 0);
                break;
            case FloatRange floatRange:
                w.WriteByte(KFloatRange);
                w.WriteInt32(BitConverter.SingleToInt32Bits(floatRange.min));
                w.WriteInt32(BitConverter.SingleToInt32Bits(floatRange.max));
                break;
            case QualityRange qualityRange:
                w.WriteByte(KQualityRange);
                w.WriteByte((byte)qualityRange.min);
                w.WriteByte((byte)qualityRange.max);
                break;
            case ColorInt color:
                w.WriteByte(KColorInt);
                w.WriteInt32(color.r);
                w.WriteInt32(color.g);
                w.WriteInt32(color.b);
                w.WriteInt32(color.a);
                break;
            case Def def:
                w.WriteByte(KDef);
                w.WriteString(def.GetType().FullName ?? "");
                w.WriteString(def.defName ?? "");
                break;
            case Thing thing:
                w.WriteByte(KThing);
                w.WriteInt32(thing.thingIDNumber);
                break;
            case Zone zone:
                w.WriteByte(KZone);
                w.WriteInt32(zone.ID);
                break;
            case Plan plan:
                w.WriteByte(KPlan);
                w.WriteInt32(PlanId(plan));
                break;
            case Area area:
                w.WriteByte(KArea);
                w.WriteInt32(area.ID);
                break;
            case Precept precept:
                w.WriteByte(KPrecept);
                w.WriteInt32(precept.Id);
                break;
            case Faction faction:
                w.WriteByte(KFaction);
                w.WriteInt32(faction.loadID);
                break;
            case Ideo ideo:
                w.WriteByte(KIdeo);
                w.WriteInt32(ideo.id);
                break;
            case SlotGroup slotGroup when slotGroup.parent is Zone || slotGroup.parent is Thing:
                // Место хранения (склад-зона или стеллаж) — по его владельцу.
                w.WriteByte(KSlotGroup);
                w.WriteBool(slotGroup.parent is Zone);
                w.WriteInt32(slotGroup.parent is Zone slotZone ? slotZone.ID : ((Thing)slotGroup.parent).thingIDNumber);
                break;
            case Enum e:
                w.WriteByte(KEnum);
                w.WriteString(e.GetType().FullName ?? "");
                w.WriteInt64(Convert.ToInt64(e));
                break;
            default:
                throw new NotSupportedException("ValueCodec: тип " + value.GetType().FullName);
        }
    }

    /// <summary>Читает значение. Ссылка на объект, которого здесь нет, даёт null.</summary>
    public static object? Read(ref PacketReader r, Map map)
    {
        byte kind = r.ReadByte();
        switch (kind)
        {
            case KNull:
                return null;
            case KBool:
                return r.ReadBool();
            case KInt:
                return r.ReadInt32();
            case KFloat:
                return BitConverter.Int32BitsToSingle(r.ReadInt32());
            case KByte:
                return r.ReadByte();
            case KString:
                return r.ReadString();
            case KCell:
                return ReadCell(ref r);
            case KRot:
                return new Rot4(r.ReadByte());
            case KColorInt:
            {
                int red = r.ReadInt32();
                int green = r.ReadInt32();
                int blue = r.ReadInt32();
                int alpha = r.ReadInt32();
                return new ColorInt(red, green, blue, alpha);
            }
            case KDef:
            {
                Type? type = FindType(r.ReadString());
                string defName = r.ReadString();
                return type == null ? null : GenDefDatabase.GetDef(type, defName, false);
            }
            case KThing:
            {
                int thingId = r.ReadInt32();
                return FindThing(map, thingId) ?? FindThingAnywhere(thingId);
            }
            case KFaction:
            {
                int loadId = r.ReadInt32();
                return Find.FactionManager.AllFactionsListForReading.Find(f => f.loadID == loadId);
            }
            case KIdeo:
            {
                int ideoId = r.ReadInt32();
                return Find.IdeoManager.IdeosListForReading.Find(i => i.id == ideoId);
            }
            case KDesignationManager:
            {
                int mapId = r.ReadInt32();
                return Find.Maps.Find(m => m.uniqueID == mapId)?.designationManager;
            }
            case KDesignation:
                return ReadDesignation(ref r);
            case KControlGroup:
            {
                Pawn? overseer = FindPawnAnywhere(r.ReadInt32());
                int index = r.ReadInt32();
                List<MechanitorControlGroup>? groups = overseer?.mechanitor?.controlGroups;
                return groups != null && index >= 0 && index < groups.Count ? groups[index] : null;
            }
            case KZone:
                return FindZone(map, r.ReadInt32());
            case KPlan:
                return FindPlan(map, r.ReadInt32());
            case KArea:
            {
                int id = r.ReadInt32();
                List<Area> areas = map.areaManager.AllAreas;
                for (int i = 0; i < areas.Count; i++)
                {
                    if (areas[i].ID == id)
                    {
                        return areas[i];
                    }
                }
                return null;
            }
            case KPrecept:
            {
                int id = r.ReadInt32();
                foreach (Ideo ideo in Find.IdeoManager.IdeosListForReading)
                {
                    foreach (Precept precept in ideo.PreceptsListForReading)
                    {
                        if (precept.Id == id)
                        {
                            return precept;
                        }
                    }
                }
                return null;
            }
            case KIntRange:
            {
                int min = r.ReadInt32();
                return new IntRange(min, r.ReadInt32());
            }
            case KGlobalTarget:
            {
                switch (r.ReadByte())
                {
                    case 0: return RimWorld.Planet.GlobalTargetInfo.Invalid;
                    case 1: return Read(ref r, map) is Thing t ? new RimWorld.Planet.GlobalTargetInfo(t) : RimWorld.Planet.GlobalTargetInfo.Invalid;
                    case 2:
                    {
                        int id = r.ReadInt32();
                        RimWorld.Planet.WorldObject? wo = Find.WorldObjects.AllWorldObjects.FirstOrDefault(o => o.ID == id);
                        return wo != null ? new RimWorld.Planet.GlobalTargetInfo(wo) : RimWorld.Planet.GlobalTargetInfo.Invalid;
                    }
                    case 3:
                    {
                        int mapId = r.ReadInt32();
                        int x = r.ReadInt32();
                        int z = r.ReadInt32();
                        Map? m = Find.Maps.FirstOrDefault(mm => mm.uniqueID == mapId);
                        return m != null ? new RimWorld.Planet.GlobalTargetInfo(new IntVec3(x, 0, z), m) : RimWorld.Planet.GlobalTargetInfo.Invalid;
                    }
                    default:
                    {
                        int tile = r.ReadInt32();
                        int layer = r.ReadInt32();
                        return new RimWorld.Planet.GlobalTargetInfo(new RimWorld.Planet.PlanetTile(tile, layer));
                    }
                }
            }
            case KFloatRange:
            {
                float min = BitConverter.Int32BitsToSingle(r.ReadInt32());
                return new FloatRange(min, BitConverter.Int32BitsToSingle(r.ReadInt32()));
            }
            case KQualityRange:
            {
                QualityCategory min = (QualityCategory)r.ReadByte();
                return new QualityRange(min, (QualityCategory)r.ReadByte());
            }
            case KBill:
            {
                BillStack? stack = FindBillStack(map, r.ReadInt32());
                int loadId = r.ReadInt32();
                if (stack != null)
                {
                    foreach (Bill bill in stack.Bills)
                    {
                        if (billLoadId(bill) == loadId)
                        {
                            return bill;
                        }
                    }
                }
                return null;
            }
            case KBillStack:
                return FindBillStack(map, r.ReadInt32());
            case KNewBill:
            {
                Type? type = FindType(r.ReadString());
                string defName = r.ReadString();
                Precept_ThingStyle? precept = FindPrecept(r.ReadInt32()) as Precept_ThingStyle;
                RecipeDef? recipe = type == null ? null : GenDefDatabase.GetDef(type, defName, false) as RecipeDef;
                Bill? made = recipe == null ? null : BillUtility.MakeNewBill(recipe, precept);
                ReadBillSettings(ref r, map, made);
                return made;
            }
            case KResearchManager:
                return Find.ResearchManager;
            case KPlaySettings:
                return Find.PlaySettings;
            case KAutoSlaughter:
            {
                // Строка окна автозабоя: настройка карты команды для этого животного (T-089).
                ThingDef? animal = DefDatabase<ThingDef>.GetNamedSilentFail(r.ReadString());
                return animal == null ? null : map.autoSlaughterManager?.configs?.Find(c => c.animal == animal);
            }
            case KSlotGroup:
            {
                bool isZone = r.ReadBool();
                int id = r.ReadInt32();
                object? owner = isZone ? FindZone(map, id) : FindThing(map, id);
                return (owner as ISlotGroupParent)?.GetSlotGroup();
            }
            case KFilter:
                return ReadFilter(ref r, map);
            case KStoreSettings:
                return ReadStoreOwner(ref r, map)?.GetStoreSettings();
            case KDefList:
            {
                int count = r.ReadCount(100_000, 8);
                List<Def> list = new List<Def>(count);
                for (int i = 0; i < count; i++)
                {
                    Type? type = FindType(r.ReadString());
                    string defName = r.ReadString();
                    Def? def = type == null ? null : GenDefDatabase.GetDef(type, defName, false);
                    if (def != null)
                    {
                        list.Add(def);
                    }
                }
                return list;
            }
            case KPawnAnywhere:
                return FindPawnAnywhere(r.ReadInt32());
            case KPolicy:
            {
                string typeName = r.ReadString();
                return FindPolicy(typeName, r.ReadInt32());
            }
            case KThingComp:
            {
                int thingId = r.ReadInt32();
                int index = r.ReadInt32();
                string typeName = r.ReadString();
                ThingWithComps? parent = (FindThing(map, thingId) ?? FindPawnAnywhere(thingId)) as ThingWithComps;
                ThingComp? comp = parent != null && index >= 0 && index < parent.AllComps.Count ? parent.AllComps[index] : null;
                return comp != null && comp.GetType().FullName == typeName ? comp : null;
            }
            case KDrugEntry:
            {
                int policyId = r.ReadInt32();
                int index = r.ReadInt32();
                string drug = r.ReadString();
                DrugPolicy? policy = Current.Game.drugPolicyDatabase.AllPolicies.Find(p => p.id == policyId);
                DrugPolicyEntry? entry = policy != null && index >= 0 && index < policy.Count ? policy[index] : null;
                return entry != null && (entry.drug?.defName ?? "") == drug ? entry : null;
            }
            case KGene:
            {
                Pawn? owner = FindPawnAnywhere(r.ReadInt32());
                int loadId = r.ReadInt32();
                return owner?.genes?.GenesListForReading.Find(g => g.loadID == loadId);
            }
            case KPawnPart:
            {
                Pawn? owner = FindPawnAnywhere(r.ReadInt32());
                string fieldName = r.ReadString();
                return owner == null ? null : typeof(Pawn).GetField(fieldName, InstanceFields)?.GetValue(owner);
            }
            case KEnum:
            {
                Type? type = FindType(r.ReadString());
                long number = r.ReadInt64();
                return type == null || !type.IsEnum ? null : Enum.ToObject(type, number);
            }
            default:
                throw new ProtocolException("ValueCodec: неизвестный вид значения " + kind);
        }
    }

    // ---------- ссылки для команд-вызовов (T-023) ----------

    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>
    /// Как Write, но понимает ещё: часть пешки (объект с полем pawn, на который ссылается поле самой пешки:
    /// настройки работ, расписание, политики…), политику (одежда, препараты, еда, чтение) и пешку,
    /// которая может быть не на карте команды.
    /// </summary>
    public static bool TryWriteAny(PacketWriter w, object? value)
    {
        switch (value)
        {
            case Pawn pawn:
                w.WriteByte(KPawnAnywhere);
                w.WriteInt32(pawn.thingIDNumber);
                return true;
            case Policy policy:
                w.WriteByte(KPolicy);
                w.WriteString(policy.GetType().FullName ?? "");
                w.WriteInt32(policy.id);
                return true;
            case ResearchManager:
                w.WriteByte(KResearchManager);
                return true;
            case PlaySettings:
                w.WriteByte(KPlaySettings);
                return true;
            case AutoSlaughterConfig slaughter when slaughter.animal != null:
                w.WriteByte(KAutoSlaughter);
                w.WriteString(slaughter.animal.defName);
                return true;
            case ThingFilter filter:
                return TryWriteFilter(w, filter);
            case StorageSettings settings:
            {
                PacketWriter probe = new PacketWriter(16);
                if (!TryWriteStoreOwner(probe, settings.owner))
                {
                    return false;
                }
                w.WriteByte(KStoreSettings);
                TryWriteStoreOwner(w, settings.owner);
                return true;
            }
            case System.Collections.IEnumerable defs when !(value is string) && IsDefSequence(defs):
            {
                List<Def> list = new List<Def>();
                foreach (object item in defs)
                {
                    list.Add((Def)item);
                }
                w.WriteByte(KDefList);
                w.WriteInt32(list.Count);
                foreach (Def def in list)
                {
                    w.WriteString(def.GetType().FullName ?? "");
                    w.WriteString(def.defName ?? "");
                }
                return true;
            }
            case BillStack stack:
                if (!(stack.billGiver is Thing stackOwner))
                {
                    return false;
                }
                w.WriteByte(KBillStack);
                w.WriteInt32(stackOwner.thingIDNumber);
                return true;
            case Bill bill:
                if (bill.billStack == null)
                {
                    // Счёт только что создан интерфейсом и ещё не добавлен: передаём, из чего его создать.
                    // Операции (Bill_Medical) несут часть тела и так не передаются — пока не поддержаны.
                    if (bill is Bill_Medical || bill.recipe == null)
                    {
                        return false;
                    }
                    w.WriteByte(KNewBill);
                    w.WriteString(bill.recipe.GetType().FullName ?? "");
                    w.WriteString(bill.recipe.defName ?? "");
                    w.WriteInt32(bill.precept != null ? bill.precept.Id : -1);
                    WriteBillSettings(w, bill);
                    return true;
                }
                if (!(bill.billStack.billGiver is Thing billOwner))
                {
                    return false;
                }
                w.WriteByte(KBill);
                w.WriteInt32(billOwner.thingIDNumber);
                w.WriteInt32(billLoadId(bill));
                return true;
            case ThingComp comp when comp.parent != null:
            {
                int index = comp.parent.AllComps.IndexOf(comp);
                if (index < 0)
                {
                    return false;
                }
                w.WriteByte(KThingComp);
                w.WriteInt32(comp.parent.thingIDNumber);
                w.WriteInt32(index);
                w.WriteString(comp.GetType().FullName ?? "");
                return true;
            }
            case DrugPolicyEntry drugEntry:
            {
                foreach (DrugPolicy policy in Current.Game.drugPolicyDatabase.AllPolicies)
                {
                    for (int i = 0; i < policy.Count; i++)
                    {
                        if (ReferenceEquals(policy[i], drugEntry))
                        {
                            w.WriteByte(KDrugEntry);
                            w.WriteInt32(policy.id);
                            w.WriteInt32(i);
                            w.WriteString(drugEntry.drug?.defName ?? "");
                            return true;
                        }
                    }
                }
                return false; // строка ещё не в политике (окно её только собирает)
            }
            case DesignationManager manager:
                w.WriteByte(KDesignationManager);
                w.WriteInt32(manager.map.uniqueID);
                return true;
            case Designation designation:
                return WriteDesignation(w, designation);
            case MechanitorControlGroup group when group.Tracker?.Pawn != null:
                w.WriteByte(KControlGroup);
                w.WriteInt32(group.Tracker.Pawn.thingIDNumber);
                w.WriteInt32(group.Tracker.controlGroups.IndexOf(group));
                return true;
            case Gene gene when gene.pawn != null:
                w.WriteByte(KGene);
                w.WriteInt32(gene.pawn.thingIDNumber);
                w.WriteInt32(gene.loadID);
                return true;
        }
        if (value != null && !Supports(value.GetType()) && TryPawnPart(value, out Pawn? owner, out string? fieldName))
        {
            w.WriteByte(KPawnPart);
            w.WriteInt32(owner!.thingIDNumber);
            w.WriteString(fieldName!);
            return true;
        }
        if (value != null && !Supports(value.GetType()))
        {
            return false;
        }
        Write(w, value);
        return true;
    }

    /// <summary>Пешка, которой принадлежит объект-часть (поле pawn), и имя поля пешки, которое на него ссылается.</summary>
    public static bool TryPawnPart(object part, out Pawn? owner, out string? fieldName)
    {
        owner = null;
        fieldName = null;
        for (Type? t = part.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            FieldInfo? pawnField = t.GetField("pawn", InstanceFields | BindingFlags.DeclaredOnly);
            if (pawnField != null && typeof(Pawn).IsAssignableFrom(pawnField.FieldType))
            {
                owner = pawnField.GetValue(part) as Pawn;
                break;
            }
        }
        if (owner == null)
        {
            return false;
        }
        foreach (FieldInfo field in typeof(Pawn).GetFields(InstanceFields))
        {
            if (!field.FieldType.IsValueType && ReferenceEquals(field.GetValue(owner), part))
            {
                fieldName = field.Name;
                return true;
            }
        }
        return false;
    }

    public static Pawn? FindPawnAnywhere(int thingIdNumber)
    {
        foreach (Map map in Find.Maps)
        {
            foreach (Pawn pawn in map.mapPawns.AllPawns)
            {
                if (pawn.thingIDNumber == thingIdNumber)
                {
                    return pawn;
                }
            }
        }
        foreach (Pawn pawn in Find.WorldPawns.AllPawnsAlive)
        {
            if (pawn.thingIDNumber == thingIdNumber)
            {
                return pawn;
            }
        }
        return null;
    }

    // ---------- фильтры вещей и настройки хранения ----------

    private static bool IsDefSequence(System.Collections.IEnumerable sequence)
    {
        foreach (Type implemented in sequence.GetType().GetInterfaces())
        {
            if (implemented.IsGenericType && implemented.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && typeof(Def).IsAssignableFrom(implemented.GetGenericArguments()[0]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryWriteStoreOwner(PacketWriter w, IStoreSettingsParent? owner)
    {
        if (owner is Zone zone)
        {
            w.WriteByte(OwnerZone);
            w.WriteInt32(zone.ID);
            return true;
        }
        if (owner is Thing thing)
        {
            w.WriteByte(OwnerThing);
            w.WriteInt32(thing.thingIDNumber);
            return true;
        }
        return false;
    }

    private static IStoreSettingsParent? ReadStoreOwner(ref PacketReader r, Map map)
    {
        byte kind = r.ReadByte();
        int id = r.ReadInt32();
        if (kind == OwnerZone)
        {
            return FindZone(map, id) as IStoreSettingsParent;
        }
        return FindThing(map, id) as IStoreSettingsParent;
    }

    /// <summary>
    /// Фильтр вещей сам не знает, чей он. Ищем владельца: настройки хранения зон и вещей карты,
    /// счета верстаков, политики. Если фильтр — «родительский» (то, что владельцу вообще разрешено),
    /// передаётся владелец и признак. Фильтр без владельца (временный объект интерфейса) не передаётся.
    /// </summary>
    private static bool TryWriteFilter(PacketWriter w, ThingFilter filter)
    {
        foreach (Map map in Find.Maps)
        {
            foreach (Zone zone in map.zoneManager.AllZones)
            {
                if (zone is IStoreSettingsParent parent && MatchStore(w, parent, filter))
                {
                    return true;
                }
            }
            foreach (Thing thing in map.listerThings.AllThings)
            {
                if (thing is IStoreSettingsParent parent && MatchStore(w, parent, filter))
                {
                    return true;
                }
                if (thing is IBillGiver giver && giver.BillStack != null)
                {
                    foreach (Bill bill in giver.BillStack.Bills)
                    {
                        bool own = ReferenceEquals(bill.ingredientFilter, filter);
                        if (own || ReferenceEquals(bill.recipe?.fixedIngredientFilter, filter))
                        {
                            w.WriteByte(KFilter);
                            w.WriteByte(OwnerBill);
                            w.WriteBool(!own);
                            w.WriteInt32(thing.thingIDNumber);
                            w.WriteInt32(billLoadId(bill));
                            return true;
                        }
                    }
                }
            }
        }
        Game game = Current.Game;
        IEnumerable<Policy>[] databases =
        {
            game.outfitDatabase.AllOutfits, game.drugPolicyDatabase.AllPolicies,
            game.foodRestrictionDatabase.AllFoodRestrictions, game.readingPolicyDatabase.AllReadingPolicies,
        };
        foreach (IEnumerable<Policy> database in databases)
        {
            foreach (Policy policy in database)
            {
                foreach (FieldInfo field in policy.GetType().GetFields(InstanceFields))
                {
                    if (field.FieldType == typeof(ThingFilter) && ReferenceEquals(field.GetValue(policy), filter))
                    {
                        w.WriteByte(KFilter);
                        w.WriteByte(OwnerPolicy);
                        w.WriteBool(false);
                        w.WriteString(policy.GetType().FullName ?? "");
                        w.WriteInt32(policy.id);
                        w.WriteString(field.Name);
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool MatchStore(PacketWriter w, IStoreSettingsParent parent, ThingFilter filter)
    {
        bool own = ReferenceEquals(parent.GetStoreSettings()?.filter, filter);
        if (!own && !ReferenceEquals(parent.GetParentStoreSettings()?.filter, filter))
        {
            return false;
        }
        w.WriteByte(KFilter);
        w.WriteByte(parent is Zone ? OwnerZone : OwnerThing);
        w.WriteBool(!own);
        w.WriteInt32(parent is Zone zone ? zone.ID : ((Thing)parent).thingIDNumber);
        return true;
    }

    private static ThingFilter? ReadFilter(ref PacketReader r, Map map)
    {
        byte kind = r.ReadByte();
        bool parentFilter = r.ReadBool();
        switch (kind)
        {
            case OwnerZone:
            case OwnerThing:
            {
                int id = r.ReadInt32();
                IStoreSettingsParent? owner = null;
                foreach (Map candidate in Find.Maps)
                {
                    owner = (kind == OwnerZone ? (object?)FindZone(candidate, id) : FindThing(candidate, id)) as IStoreSettingsParent;
                    if (owner != null)
                    {
                        break;
                    }
                }
                if (owner == null)
                {
                    return null;
                }
                return parentFilter ? owner.GetParentStoreSettings()?.filter : owner.GetStoreSettings()?.filter;
            }
            case OwnerBill:
            {
                int ownerId = r.ReadInt32();
                int loadId = r.ReadInt32();
                foreach (Map candidate in Find.Maps)
                {
                    BillStack? stack = (FindThing(candidate, ownerId) as IBillGiver)?.BillStack;
                    if (stack == null)
                    {
                        continue;
                    }
                    foreach (Bill bill in stack.Bills)
                    {
                        if (billLoadId(bill) == loadId)
                        {
                            return parentFilter ? bill.recipe?.fixedIngredientFilter : bill.ingredientFilter;
                        }
                    }
                }
                return null;
            }
            case OwnerPolicy:
            {
                string typeName = r.ReadString();
                int id = r.ReadInt32();
                string fieldName = r.ReadString();
                Policy? policy = FindPolicy(typeName, id);
                return policy?.GetType().GetField(fieldName, InstanceFields)?.GetValue(policy) as ThingFilter;
            }
            default:
                throw new ProtocolException("ValueCodec: неизвестный владелец фильтра " + kind);
        }
    }

    private static BillStack? FindBillStack(Map map, int ownerThingId)
    {
        Thing? owner = FindThing(map, ownerThingId) ?? FindPawnAnywhere(ownerThingId);
        return (owner as IBillGiver)?.BillStack;
    }

    private static Precept? FindPrecept(int id)
    {
        if (id < 0)
        {
            return null;
        }
        foreach (Ideo ideo in Find.IdeoManager.IdeosListForReading)
        {
            foreach (Precept precept in ideo.PreceptsListForReading)
            {
                if (precept.Id == id)
                {
                    return precept;
                }
            }
        }
        return null;
    }

    private static Policy? FindPolicy(string typeName, int id)
    {
        Game game = Current.Game;
        foreach (Policy policy in game.outfitDatabase.AllOutfits)
        {
            if (policy.id == id && policy.GetType().FullName == typeName)
            {
                return policy;
            }
        }
        foreach (Policy policy in game.drugPolicyDatabase.AllPolicies)
        {
            if (policy.id == id && policy.GetType().FullName == typeName)
            {
                return policy;
            }
        }
        foreach (Policy policy in game.foodRestrictionDatabase.AllFoodRestrictions)
        {
            if (policy.id == id && policy.GetType().FullName == typeName)
            {
                return policy;
            }
        }
        foreach (Policy policy in game.readingPolicyDatabase.AllReadingPolicies)
        {
            if (policy.id == id && policy.GetType().FullName == typeName)
            {
                return policy;
            }
        }
        return null;
    }

    public static void WriteCell(PacketWriter w, IntVec3 cell)
    {
        w.WriteInt32(cell.x);
        w.WriteInt32(cell.y);
        w.WriteInt32(cell.z);
    }

    public static IntVec3 ReadCell(ref PacketReader r)
    {
        int x = r.ReadInt32();
        int y = r.ReadInt32();
        int z = r.ReadInt32();
        return new IntVec3(x, y, z);
    }

    // Пометка разметки: тип, цель (вещь по номеру или клетка), карта, цвет (покраска). При чтении — уже стоящая такая же
    // пометка (для снятия) или новая (для постановки).
    private static bool WriteDesignation(PacketWriter w, Designation d)
    {
        Map? map = d.designationManager?.map ?? (d.target.HasThing ? d.target.Thing.MapHeld : null) ?? Find.CurrentMap;
        if (map == null || d.def == null) return false;
        w.WriteByte(KDesignation);
        w.WriteInt32(map.uniqueID);
        w.WriteString(d.def.defName);
        w.WriteBool(d.target.HasThing);
        if (d.target.HasThing) w.WriteInt32(d.target.Thing.thingIDNumber);
        else { w.WriteInt32(d.target.Cell.x); w.WriteInt32(d.target.Cell.z); }
        w.WriteString(d.colorDef?.defName ?? "");
        return true;
    }

    private static Designation? ReadDesignation(ref PacketReader r)
    {
        int mapId = r.ReadInt32();
        DesignationDef? def = DefDatabase<DesignationDef>.GetNamedSilentFail(r.ReadString());
        bool hasThing = r.ReadBool();
        Map? map = Find.Maps.Find(m => m.uniqueID == mapId);
        LocalTargetInfo target;
        if (hasThing)
        {
            int id = r.ReadInt32();
            Thing? thing = map == null ? null : FindThing(map, id) ?? FindThingAnywhere(id);
            target = thing != null ? new LocalTargetInfo(thing) : LocalTargetInfo.Invalid;
        }
        else
        {
            int x = r.ReadInt32(), z = r.ReadInt32();
            target = new LocalTargetInfo(new IntVec3(x, 0, z));
        }
        string colorName = r.ReadString();
        if (map == null || def == null || !target.IsValid) return null;
        Designation? existing = target.HasThing ? map.designationManager.DesignationOn(target.Thing, def) : map.designationManager.DesignationAt(target.Cell, def);
        if (existing != null) return existing;
        Designation made = new Designation(target, def);
        if (colorName.Length > 0) made.colorDef = DefDatabase<ColorDef>.GetNamedSilentFail(colorName);
        return made;
    }

    /// <summary>Вещь не на карте команды: на других картах, в караванах (инвентарь, одежда, снаряжение пешек).</summary>
    public static Thing? FindThingAnywhere(int thingIdNumber)
    {
        foreach (Map m in Find.Maps)
        {
            Thing? onMap = FindThing(m, thingIdNumber);
            if (onMap != null) return onMap;
        }
        foreach (RimWorld.Planet.Caravan caravan in Find.WorldObjects.Caravans)
        {
            foreach (Pawn p in caravan.PawnsListForReading)
            {
                if (p.thingIDNumber == thingIdNumber) return p;
                Thing? held = p.inventory?.innerContainer.FirstOrDefault(t => t.thingIDNumber == thingIdNumber)
                    ?? p.apparel?.WornApparel.FirstOrDefault(t => t.thingIDNumber == thingIdNumber)
                    ?? (Thing?)p.equipment?.AllEquipmentListForReading.FirstOrDefault(t => t.thingIDNumber == thingIdNumber);
                if (held != null) return held;
            }
        }
        return null;
    }

    public static Thing? FindThing(Map map, int thingIdNumber)
    {
        List<Thing> things = map.listerThings.AllThings;
        for (int i = 0; i < things.Count; i++)
        {
            if (things[i].thingIDNumber == thingIdNumber)
            {
                return things[i];
            }
        }
        return null;
    }

    private static readonly AccessTools.FieldRef<Plan, int> planId = AccessTools.FieldRefAccess<Plan, int>("ID");

    public static int PlanId(Plan plan) => planId(plan);

    public static Plan? FindPlan(Map map, int id)
    {
        List<Plan>? plans = map.planManager?.AllPlans;
        if (plans == null) return null;
        for (int i = 0; i < plans.Count; i++)
        {
            if (planId(plans[i]) == id) return plans[i];
        }
        return null;
    }

    public static Zone? FindZone(Map map, int id)
    {
        List<Zone> zones = map.zoneManager.AllZones;
        for (int i = 0; i < zones.Count; i++)
        {
            if (zones[i].ID == id)
            {
                return zones[i];
            }
        }
        return null;
    }

    /// <summary>Тип по полному имени среди всех сборок игры и модов.</summary>
    public static Type? FindType(string fullName)
    {
        if (typesByName == null)
        {
            Dictionary<string, Type> index = new Dictionary<string, Type>();
            foreach (Type type in GenTypes.AllTypes)
            {
                string? name = type.FullName;
                if (name != null && !index.ContainsKey(name))
                {
                    index.Add(name, type);
                }
            }
            typesByName = index;
        }
        return typesByName.TryGetValue(fullName, out Type? found) ? found : null;
    }
}
