using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Input;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Ночной прогон 04.12 на снимке колонии пользователя (сценарий modwindows): у открывшего окна модов в мире стало
/// на две мёртвые пешки больше, у мирной пешки другое настроение. Здесь — журнал (со стеком, один раз на место
/// вызова) изменений, которые интерфейс в сессии делает в мировых пешках, смерти пешек и потребностях вне симуляции.
/// Ничего не запрещает: только показывает источник.
/// </summary>
internal static class UiStateWriteProbe
{
    private static readonly HashSet<string> reported = new HashSet<string>();

    internal static void Report(string what, object? subject)
    {
        if (!SimUi.Interface || CommandBus.Executing || Scribe.mode != LoadSaveMode.Inactive || Current.ProgramState != ProgramState.Playing)
        {
            return;
        }
        System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(2, false);
        string key = what;
        for (int i = 0; i < st.FrameCount && i < 6; i++)
        {
            System.Reflection.MethodBase? m = st.GetFrame(i)?.GetMethod();
            key += " <- " + (m?.DeclaringType?.FullName ?? "?") + "." + (m?.Name ?? "?");
        }
        if (reported.Add(key))
        {
            TestAutomation.Note($"ui write: {what} {subject} at tick {Find.TickManager?.TicksGame}: {key}");
            Log.Warning($"[RWMLWC] интерфейс меняет состояние игры: {what} {subject}\n{st}");
        }
    }
}

[HarmonyPatch(typeof(WorldPawns), "AddPawn")]
internal static class Patch_UiProbe_WorldPawnsAdd
{
    private static void Prefix(Pawn p) => UiStateWriteProbe.Report("WorldPawns.AddPawn", p);
}

[HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.RemovePawn))]
internal static class Patch_UiProbe_WorldPawnsRemove
{
    private static void Prefix(Pawn p) => UiStateWriteProbe.Report("WorldPawns.RemovePawn", p);
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.Kill))]
internal static class Patch_UiProbe_PawnKill
{
    private static void Prefix(Pawn __instance) => UiStateWriteProbe.Report("Pawn.Kill", __instance);
}

[HarmonyPatch(typeof(Thing), nameof(Thing.Destroy))]
internal static class Patch_UiProbe_ThingDestroy
{
    private static void Prefix(Thing __instance)
    {
        if (__instance is Pawn || __instance.Spawned)
        {
            UiStateWriteProbe.Report("Thing.Destroy", __instance);
        }
    }
}

[HarmonyPatch(typeof(Need), nameof(Need.CurLevel), MethodType.Setter)]
internal static class Patch_UiProbe_NeedLevel
{
    private static readonly AccessTools.FieldRef<Need, Pawn> needPawn = AccessTools.FieldRefAccess<Need, Pawn>("pawn");

    private static void Prefix(Need __instance, float value)
    {
        if (__instance.CurLevel != value && needPawn(__instance) is Pawn p && p.Spawned)
        {
            UiStateWriteProbe.Report("Need.CurLevel " + __instance.GetType().Name, null);
        }
    }
}
