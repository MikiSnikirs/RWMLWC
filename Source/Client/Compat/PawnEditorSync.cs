using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Pawn Editor (и форк segaswolf.pawneditor.fork): редактор правит пешек напрямую, из интерфейса — у остальных игроков
/// правок не было. Повторять каждую правку командой ненадёжно (сотни видов правок, совместимости с другими модами),
/// поэтому в сессии: пока редактор открыт, игра стоит у всех (пауза редактора включается, даже если в его настройках
/// выключена), а при закрытии все берут мир редактировавшего — общий снимок от него (команда «раздать мой мир», v19).
/// Без Pawn Editor патчи не ставятся.
/// </summary>
internal static class PawnEditorSync
{
    internal static MethodBase? Method(string name) => AccessTools.Method("PawnEditor.Dialog_PawnEditor_InGame:" + name);
}

[HarmonyPatch]
internal static class Patch_PawnEditor_PreOpen
{
    private static bool Prepare() => PawnEditorSync.Method("PreOpen") != null;
    private static MethodBase TargetMethod() => PawnEditorSync.Method("PreOpen")!;

    private static void Postfix(Window __instance)
    {
        if (LockstepClient.InSession) __instance.forcePause = true;
    }
}

[HarmonyPatch]
internal static class Patch_PawnEditor_PostClose
{
    private static bool Prepare() => PawnEditorSync.Method("PostClose") != null;
    private static MethodBase TargetMethod() => PawnEditorSync.Method("PostClose")!;

    private static void Postfix()
    {
        if (LockstepClient.InSession) LockstepClient.ShareMyWorld("закрыт редактор пешек (Pawn Editor)");
    }
}
