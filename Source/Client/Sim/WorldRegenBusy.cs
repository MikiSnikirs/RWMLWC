using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Первое открытие карты мира после изменений мира перестраивает её слои долгой операцией (WorldRenderer.
/// RegenerateLayersIfDirtyInLongEvent, «GeneratingPlanet»): пока она идёт, игра не тикает. В сессии часы ждали этого
/// игрока, и у остальных игра вставала — жалоба 03.12 «нажимаешь вкладку Мир — у второго игрока пауза». Теперь игрок
/// на это время сообщает серверу «занят» (PlayerState.Busy, v23): часы его не ждут, после перестройки он догоняет.
/// Долгие операции симуляции (генерация карты по команде) по-прежнему общие — это другой путь (SessionLongEvents).
/// </summary>
internal static class WorldRegenBusy
{
    private static readonly AccessTools.FieldRef<WorldRenderer, bool> active =
        AccessTools.FieldRefAccess<WorldRenderer, bool>("asynchronousRegenerationActive");

    private static bool started;

    /// <summary>Идёт перестройка слоёв карты мира, начатая этим игроком.</summary>
    internal static bool Busy
    {
        get
        {
            if (!started) return false;
            WorldRenderer? r = Find.World?.renderer;
            if (r == null || !active(r))
            {
                started = false;
                TestAutomation.Note("world: layers regenerated, ticking again");
                return false;
            }
            return true;
        }
    }

    internal static void OnRegenerationQueued()
    {
        if (!LockstepClient.InSession) return;
        started = true;
        TestAutomation.Note("world: layers regeneration started (busy)");
        // Сразу, не дожидаясь кадра: во время долгой операции кадры игры не идут.
        if (LockstepClient.TrySend(new RWMLWC.Shared.Protocol.PlayerStateMessage { Idle = RWMLWC.Client.Absence.IdleAlarm.IsIdle, Busy = true }))
            RWMLWC.Client.Absence.IdleAlarm.MarkBusySent();
    }
}

[HarmonyPatch(typeof(WorldRenderer), nameof(WorldRenderer.RegenerateLayersIfDirtyInLongEvent))]
internal static class Patch_WorldRenderer_RegenerateLayersIfDirtyInLongEvent_Busy
{
    private static void Postfix(bool __result)
    {
        if (__result) WorldRegenBusy.OnRegenerationQueued();
    }
}
