using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// «Переустановить» / «Установить» (Designator_Install): нажатие кнопки (ProcessInput) сразу убирает прежние чертежи
/// переноса этой вещи (InstallBlueprintUtility.CancelBlueprintsFor), а сама постановка чертежа (DesignateSingleCell)
/// их не трогает. Нажатие кнопки-обозначения исполняется только у нажавшего, команда — постановка, поэтому при
/// повторном переносе старый чертёж оставался у второго игрока. Расхождения 03.12 (игра пользователя с Miki):
/// 11:07 UTC — Blueprint_Install_DiningChair только у одного, 11:26 — Blueprint_Install_Heater только у другого
/// (повтор записи пользователя совпал со всеми его хешами — отклонялся второй игрок).
/// В сессии: из интерфейса чертежи не убираются; убираются при постановке нового, внутри команды — у всех.
/// </summary>
[HarmonyPatch(typeof(InstallBlueprintUtility), nameof(InstallBlueprintUtility.CancelBlueprintsFor))]
internal static class Patch_InstallBlueprintUtility_CancelBlueprintsFor_NotFromUi
{
    private static bool Prefix() => !CommandBus.CaptureActive;
}

[HarmonyPatch(typeof(Designator_Install), nameof(Designator_Install.DesignateSingleCell))]
internal static class Patch_DesignatorInstall_DesignateSingleCell_CancelOld
{
    private static readonly MethodInfo? Target = AccessTools.PropertyGetter(typeof(Designator_Install), "MiniToInstallOrBuildingToReinstall");

    private static void Prefix(Designator_Install __instance)
    {
        if (!RWMLWC.Client.Sim.LockstepClient.InSession || CommandBus.CaptureActive || Target == null) return;
        if (Target.Invoke(__instance, null) is Thing thing)
        {
            InstallBlueprintUtility.CancelBlueprintsFor(thing);
        }
    }
}
