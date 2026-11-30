using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

// T-085: «своё время карт» RimWorld Multiplayer, которое спрашивают модули Multiplayer Compatibility (VEF, DMS,
// Cinders, Fortified и др.). В RWMLWC время одно на все карты, поэтому время карты и время мира — это
// TickManager.TicksGame, а «тикающая карта» — карта, чей MapPreTick…MapPostTick сейчас идёт. Поля обновляются
// перед каждым тиком; если модуль сам пишет в часы карты, это ни на что не влияет (одинаково у всех игроков).

namespace Multiplayer.Client
{
    public class AsyncTimeComp
    {
        public static Map? tickingMap;
        public static Map? executingCmdMap;
        public Map map;
        public int mapTicks;
        public TimeSpeed timeSpeed = TimeSpeed.Normal;

        // Часы карты в новой Compatibility (PatchingUtilities.SetupAsyncTime). Копия часов игры, обновляется перед тиком.
        public TimeSlower slower = new TimeSlower();
        public TimeSpeed timeSpeedInt = TimeSpeed.Normal;
        public int gameStartAbsTickMap;

        internal void Refresh()
        {
            TickManager? tm = Find.TickManager;
            mapTicks = tm?.TicksGame ?? 0;
            if (tm != null)
            {
                slower = tm.slower;
                timeSpeedInt = tm.CurTimeSpeed;
                timeSpeed = tm.CurTimeSpeed;
                gameStartAbsTickMap = tm.gameStartAbsTick;
            }
        }

        public AsyncTimeComp(Map map)
        {
            this.map = map;
        }

        public static int GetWorldTicks() => Find.TickManager?.TicksGame ?? 0;

        public static int GetWorldTicksAbs() => Find.TickManager?.TicksAbs ?? 0;

        /// <summary>Своя пауза карты в Multiplayer. В RWMLWC время одно на все карты: пауза карты = пауза игры.</summary>
        public bool Paused => Find.TickManager?.Paused ?? false;

        public void PreContext() { }

        public void PostContext() { }
    }

    public static partial class Extensions
    {
        private static readonly Dictionary<Map, AsyncTimeComp> comps = new Dictionary<Map, AsyncTimeComp>();

        public static AsyncTimeComp AsyncTime(this Map map)
        {
            if (!comps.TryGetValue(map, out AsyncTimeComp? comp))
            {
                comp = new AsyncTimeComp(map);
                comps[map] = comp;
            }
            comp.Refresh();
            return comp;
        }

        internal static void UpdateAll()
        {
            int ticks = Find.TickManager?.TicksGame ?? 0;
            List<Map>? dead = null;
            foreach (KeyValuePair<Map, AsyncTimeComp> pair in comps)
            {
                if (pair.Key.Disposed)
                {
                    (dead ??= new List<Map>()).Add(pair.Key);
                    continue;
                }
                pair.Value.Refresh();
            }
            if (dead != null)
            {
                foreach (Map m in dead)
                {
                    comps.Remove(m);
                }
            }
        }
    }

    public class MultiplayerGame
    {
        public AsyncTime.AsyncWorldTimeComp asyncWorldTimeComp = new AsyncTime.AsyncWorldTimeComp();
        public Comp.MultiplayerGameComp gameComp = new Comp.MultiplayerGameComp();
        public MultiplayerWorldComp worldComp = new MultiplayerWorldComp();
    }

    /// <summary>
    /// Мировой компонент Multiplayer. Модуль Compatibility для Cinders читает `game.worldComp.factionData`
    /// (свой рассказчик у каждой фракции игрока); без объекта `worldComp` он падал NullReference каждый кадр.
    /// В RWMLWC рассказчик один на всех: `factionData` = null — модуль тогда берёт `Find.Storyteller`.
    /// </summary>
    public class MultiplayerWorldComp
    {
        public System.Collections.IDictionary? factionData;
    }

    public static class Multiplayer
    {
        public static MultiplayerGame game = new MultiplayerGame();

        /// <summary>Сериализация (Compatibility: MpSyncWorkers.HasSyncWorker).</summary>
        public static SyncSerialization serialization = new SyncSerialization();

        /// <summary>Настройки сессии Multiplayer (IdeoTickOpt читает `GameComp.asyncTime`).</summary>
        public static Comp.MultiplayerGameComp GameComp => game.gameComp;
        public static bool dontSync;

        /// <summary>Просмотр записи игры (повтор) — в RWMLWC его нет.</summary>
        public static bool IsReplay => false;

        /// <summary>Арбитр Multiplayer (безголовый клиент-судья) — в RWMLWC его нет.</summary>
        public static bool arbiterInstance;
    }

    /// <summary>Догон тиков Multiplayer при входе («симуляция»): в RWMLWC вошедший загружает снимок, догона нет.</summary>
    public static class TickPatch
    {
        public static bool Simulating => false;
    }

    /// <summary>
    /// Сверка описаний (defs) при входе в Multiplayer. Модули Compatibility добавляют сюда свои отпечатки
    /// (StartupDefFingerprint). В RWMLWC совпадение сборки проверяет сервер по списку модов; отпечатки не сверяются.
    /// </summary>
    public static class MultiplayerData
    {
        public static System.Collections.Generic.Dictionary<string, Common.DefInfo> localDefInfos = new System.Collections.Generic.Dictionary<string, Common.DefInfo>();

        public static void CollectDefInfos() { }
    }

    public static class LoadPatch
    {
        public static bool IsInitializingCaches => false;
    }

    public static class SimulationTimeContext
    {
        public static object CurrentOwner => (object?)AsyncTimeComp.tickingMap?.AsyncTime() ?? Multiplayer.game.asyncWorldTimeComp;

        public static int ReadTicks(object owner) => Find.TickManager?.TicksGame ?? 0;

        public static void ReadClock(object owner, out int ticks, out TimeSpeed speed, out TimeSlower slower, out int gameStartAbsTick)
        {
            ticks = Find.TickManager?.TicksGame ?? 0;
            speed = Find.TickManager?.CurTimeSpeed ?? TimeSpeed.Normal;
            slower = Find.TickManager?.slower ?? new TimeSlower();
            gameStartAbsTick = Find.TickManager?.gameStartAbsTick ?? 0;
        }
    }

    /// <summary>Обновление «часов» перед тиком и «тикающей карты» на время её тика.</summary>
    internal static class AsyncTimeShimPatches
    {
        private static bool installed;

        public static void Install()
        {
            if (installed)
            {
                return;
            }
            installed = true;
            Harmony h = new Harmony("MikiSnikirs.RWMLWC.MpShims");
            h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
                prefix: new HarmonyMethod(typeof(AsyncTimeShimPatches), nameof(BeforeTick)) { priority = Priority.First });
            // Игра зовёт MapPreTick у всех карт, затем общий тик вещей, затем MapPostTick у всех карт, поэтому карта
            // ставится и снимается вокруг каждого из двух вызовов отдельно (иначе во время тика вещей и в MapPostTick
            // первых карт tickingMap указывал бы на последнюю карту или был бы null).
            foreach (string name in new[] { nameof(Map.MapPreTick), nameof(Map.MapPostTick) })
            {
                h.Patch(AccessTools.Method(typeof(Map), name),
                    prefix: new HarmonyMethod(typeof(AsyncTimeShimPatches), nameof(MapTickBegin)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(AsyncTimeShimPatches), nameof(MapTickEnd)));
            }
            OnlyConstructorsPlaceNoCostFrames.Install(h);
        }

        private static void BeforeTick()
        {
            int ticks = Find.TickManager.TicksGame;
            Multiplayer.game.asyncWorldTimeComp.worldTicks = ticks;
            Extensions.UpdateAll();
            if (global::Multiplayer.API.MP.IsInMultiplayer)
            {
                Multiplayer.game.asyncWorldTimeComp.Tick();
            }
        }

        private static void MapTickBegin(Map __instance)
        {
            AsyncTimeComp.tickingMap = __instance;
            __instance.AsyncTime();
        }

        private static void MapTickEnd()
        {
            AsyncTimeComp.tickingMap = null;
        }
    }
}

namespace Multiplayer.Client.AsyncTime
{
    public class AsyncWorldTimeComp
    {
        public int worldTicks;
        public TimeSpeed timeSpeed = TimeSpeed.Normal;

        /// <summary>
        /// Тик мира в Multiplayer. Моды патчат его, чтобы в сессии делать то, что вне сессии делают в
        /// TickManager.DoSingleTick (IdeoTickOpt: пересчёт идеологий). Без метода IdeoTickOpt падал при запуске
        /// (Harmony: Null method). В RWMLWC мир тикает в DoSingleTick, поэтому Tick вызывается в его начале,
        /// только в сессии, раз за тик у всех игроков.
        /// </summary>
        public void Tick() { }
    }
}

namespace Multiplayer.Client.Comp
{
    public class MultiplayerGameComp
    {
        public bool asyncTime;
    }
}
