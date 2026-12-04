using System;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>До выключения Steam (и при выходе процесса) — остановить поток опроса Steam-соединений.</summary>
[HarmonyPatch(typeof(Verse.Steam.SteamManager), nameof(Verse.Steam.SteamManager.ShutdownSteam))]
internal static class Patch_SteamManager_ShutdownSteam
{
    private static void Prefix() => SteamNet.StopPolling();
}

[StaticConstructorOnStartup]
internal static class SteamShutdownGuard
{
    static SteamShutdownGuard()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SteamNet.StopPolling();
    }
}
