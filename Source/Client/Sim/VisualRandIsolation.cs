using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Изоляция чисто визуального кода, который игра вызывает из тика и который берёт числа из Rand.
/// Такой код срабатывает по-разному на разных машинах (или в разных запусках), сдвигает общий
/// счётчик генератора и этим ломает совпадение симуляции.
///
/// Метод из списка выполняется между Rand.PushState и Rand.PopState: его вызовы на состояние
/// симуляции не влияют. Сам эффект может выглядеть по-разному у разных игроков — это допустимо.
///
/// Каждая запись списка должна иметь доказательство в docs/research/sim.md (раздел 6б).
/// </summary>
[HarmonyPatch]
internal static class VisualRandIsolation
{
    // (тип, метод). Тип ищется по имени: часть таких классов в игре не публичные.
    private static readonly (string type, string method)[] Targets =
    {
        // Тени рыб (Odyssey): момент появления зависит от WaterBody.GetHashCode, который включает
        // адрес объекта и потому различается между запусками. Найдено трассировкой TST-010.
        ("Verse.FishShadowComponent", "MapComponentTick"),

        // Звуки, запускаемые из тика (крики животных и т. п.). Будет ли звук сыгран, решает
        // SoundSlotManager.CanPlayNow по реальному времени; сыгранный звук берёт числа из Rand
        // (SubSoundDef.RandomizedResolvedGrain). Найдено трассировкой T-009: после перезагрузки
        // сейва в работающей игре крик животного прозвучал на тике, где в свежем процессе его не было.
        ("Verse.Sound.SoundStarter", "PlayOneShot"),
        ("Verse.Sound.SoundStarter", "TrySpawnSustainer"),

        // Вспышки и мошки (flecks, motes): пыль из-под ног, дым выстрела, искры, надписи над головой.
        // Игра создаёт их из тика и тут же берёт для них числа из Rand, но только если
        // GenView.ShouldSpawnMotesAt вернул true — а он проверяет, что карта открыта у игрока
        // (map == Find.CurrentMap), а для части эффектов ещё и что клетка в кадре камеры; мошки
        // к тому же ограничены счётчиком, который зависит от их времени жизни в реальных секундах.
        // У двух игроков, смотрящих на разные карты, число вызовов Rand в тике было бы разным.
        // «*» — все открытые статические методы класса. См. docs/research/sim.md, 6ж.
        ("RimWorld.FleckMaker", "*"),
        ("RimWorld.MoteMaker", "*"),
        ("Verse.FleckManager", "CreateFleck"),
        ("Verse.Mote", ".ctor"),
        ("Verse.Effecter", "EffectTick"),
        ("Verse.Effecter", "Trigger"),
        ("RimWorld.CompFleckEmitterLongTerm", "CompTick"),
        ("Verse.LavaFXComponent", "MapComponentTick"),

        // Крик животного: звучит, только если животное в кадре камеры. Решение принимается в тике,
        // а само действие — только звук. Внутри изолированного кода камера настоящая (см. SimCamera).
        ("Verse.Pawn_CallTracker", "TryDoCall"),

        // Прыжок камеры из тика (T-081: GravshipLandingMarker.BeginLanding, GravshipUtility.TravelTo и др.):
        // только вид, но может переключить текущую карту у одного игрока и не у другого (у кого камера уже
        // там), а смена карты берёт Rand (звуки, музыка). Посадка на существующую карту давала расхождение
        // общего Rand на 3 вызова (t081-g8, g10, g11, g13). См. docs/research/sim.md, 6ф.
        ("Verse.CameraJumper", "*"),

        // Окна названия фракции и поселения: игра открывает их из Faction.FactionTick, а конструктор берёт общий Rand
        // (GenCollection.RandomElement для подсказки имени). Открытие зависит от карты поселения — в режиме заглушки
        // её есть не у всех: общий Rand расходился на 2 вызова (t056-sr27/sr28 на 258250, трассировка sr29).
        ("RimWorld.Dialog_GiveName", ".ctor"),
        ("RimWorld.Dialog_NamePlayerFactionAndSettlement", ".ctor"),
        ("RimWorld.Dialog_NamePlayerFaction", ".ctor"),
        ("RimWorld.Dialog_NamePlayerSettlement", ".ctor"),
        ("Verse.Window", "PostOpen"),

        // Открытие любого окна: WindowStack.Add вызывает PreOpen и PostOpen окна, а наследники переопределяют их без
        // base (запись Window.PostOpen выше их не ловит). Кнопка ритуала идёт командой у всех, а окно «Начать ритуал»
        // открывается только у нажавшего: его PostOpen подбирает зрителей (FillPawns → RitualSpectatorFilter_WillWitnessExecution
        // → PreceptComp_UnwillingToDo_Chance: Rand.Value) — у автора 2 лишних вызова общего Rand в тике (десинк 04.12 22:58, стеки Rand).
        ("Verse.WindowStack", "Add"),

        // Конструктор любого Def: поле debugRandomId = (ushort)Rand.RangeInclusive(0, 65535) (1.7) берёт общий Rand.
        // Моды создают Def лениво при первом обращении (Genes40k: ModSettings.CustomPreset → new ChapterColourDef):
        // у одного игрока это случилось вне тика, у другого — в тике (флаг Building_DecorativeFlag в modmech),
        // общий Rand расходился на 1–9 вызовов сразу после входа (t097c2–c7, трассировка t097c7).
        ("Verse.Def", ".ctor"),

        // Портрет пешки, нарисованный из тика: мысль «беспокоится о здоровье возлюбленного» показывает пузырь влюблённых
        // (MakeLoverBubble → PortraitsCache.Get), и если портрета нет в кэше, он рисуется тут же — а при отрисовке мод
        // лицевой анимации берёт общий Rand. В только что загруженной игре кэш пуст, в давно идущей — нет: у Mikael и
        // Кошки общий Rand расходился на 3–5 вызовов после каждого входа и синхронизации (тест long3 04.12, стеки Rand).
        ("RimWorld.PortraitsCache", "Get"),
    };

    // То же для методов модов: без мода записи нет — и предупреждения нет.
    private static readonly (string type, string method)[] ModTargets =
    {
        // Лучевая турель DMS Synthriada: вид луча, искры и спираль — Rand по «бюджету эффектов» (сканер кнопок,
        // коллекция 3848446320, расхождение карты 65280). Урон и наведение — в TryCastShot, вне этого метода.
        ("DMSSR.Verbs.Verb_MechParticleBeam", "UpdateBeamVisual"),
        // Летящая гильза Combat Extended (только вспышка): с настоящей камерой — видна у смотрящего, общий Rand не тратит.
        ("CombatExtended.CE_Utility", "ThrowEmptyCasing"),
        // Facial Animation: анимация лица при отрисовке пешки (моргание и т. п.) — Rand; отрисовка бывает и внутри тика (портреты).
        ("FacialAnimation.FacialAnimationControllerComp", "UpdateAnimation"),
    };

    /// <summary>Сейчас выполняется изолированный визуальный код (вложенность). Для SimCamera.</summary>
    public static int Depth { get; private set; }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach ((string type, string method) target in Targets)
        {
            System.Type? type = AccessTools.TypeByName(target.type);
            int count = 0;
            if (type != null)
            {
                const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                if (target.method == ".ctor")
                {
                    foreach (ConstructorInfo ctor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        count++;
                        yield return ctor;
                    }
                }
                else
                {
                    // Все перегрузки с этим именем; «*» — все открытые статические методы.
                    foreach (MethodInfo method in type.GetMethods(declared))
                    {
                        bool match = target.method == "*" ? method.IsStatic && method.IsPublic : method.Name == target.method;
                        if (match && !method.IsAbstract && !method.IsGenericMethodDefinition && method.GetMethodBody() != null)
                        {
                            count++;
                            yield return method;
                        }
                    }
                }
            }
            if (count == 0)
            {
                Log.Warning($"[RWMLWC] VisualRandIsolation: не найден {target.type}.{target.method}");
            }
        }
        foreach ((string type, string method) target in ModTargets)
        {
            System.Type? type = AccessTools.TypeByName(target.type);
            if (type == null) continue;
            MethodInfo? m = AccessTools.DeclaredMethod(type, target.method);
            if (m != null && !m.IsAbstract && m.GetMethodBody() != null) yield return m;
            else Log.Warning($"[RWMLWC] VisualRandIsolation: мод есть, но метод {target.type}.{target.method} не найден");
        }
    }

    private static void Prefix(out bool __state)
    {
        __state = PerMapSim.Enabled;
        if (__state)
        {
            Rand.PushState();
            RandTracer.PushSuppress();
            Depth++;
        }
    }

    private static void Finalizer(bool __state)
    {
        if (__state)
        {
            Depth--;
            RandTracer.PopSuppress();
            Rand.PopState();
        }
    }
}
