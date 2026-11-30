using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RWMLWC.Client.Input;

/// <summary>
/// Буферы «копировать/вставить» игры — статические поля, у каждого игрока свои (issue Multiplayer #255).
/// Кнопки «копировать» настройки склада и цвет светильника — нажатия кнопок; они уходят командой и
/// исполняются у всех, поэтому буферы игроков совпадают. Расходятся они у того, кто вошёл позже (или с
/// буфером от прошлой игры): у всех буферы очищаются в одной точке — при подключении и при снимке мира
/// для входящего (LockstepClient). Вставка расписания (PawnColumnWorker_CopyPasteTimetable.PasteTo) писала
/// часы прямо в список — теперь это вызовы SetAssignment, они уходят командой (MethodCommands).
/// Буферы счёта и приоритетов работ остаются личными: их вставка и так передаёт значения.
/// </summary>
public static class ClipboardSync
{
    private static readonly FieldInfo? StorageCopied = AccessTools.Field(typeof(StorageSettingsClipboard), "copied");
    private static readonly FieldInfo? TimetableClipboard = AccessTools.Field(typeof(PawnColumnWorker_CopyPasteTimetable), "clipboard");

    /// <summary>Очистить общие буферы (у всех игроков в одной и той же точке).</summary>
    public static void Reset()
    {
        if (RWMLWC.Client.World.CaravanSelfTest.ArmKey("clipnoreset=1"))
        {
            return; // только тестовые прогоны: контроль — без очистки буферы вошедшего расходятся
        }
        StorageCopied?.SetValue(null, false);
        CompGlower.ColorClipboard = null;
    }

    internal static bool OnPasteTimetable(Pawn p)
    {
        if (!CommandBus.CaptureActive || p?.timetable == null || !(TimetableClipboard?.GetValue(null) is List<TimeAssignmentDef> clip))
        {
            return true;
        }
        for (int hour = 0; hour < 24 && hour < clip.Count; hour++)
        {
            if (p.timetable.GetAssignment(hour) != clip[hour])
            {
                p.timetable.SetAssignment(hour, clip[hour]); // перехватывается и уходит командой
            }
        }
        return false;
    }
}

[HarmonyPatch(typeof(PawnColumnWorker_CopyPasteTimetable), "PasteTo")]
internal static class Patch_PawnColumnWorker_CopyPasteTimetable_PasteTo
{
    private static bool Prefix(Pawn p) => ClipboardSync.OnPasteTimetable(p);
}
