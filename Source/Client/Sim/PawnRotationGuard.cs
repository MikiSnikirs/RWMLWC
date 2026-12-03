using System.Collections.Generic;
using HarmonyLib;
using RWMLWC.Client.Input;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Поворот пешки входит в хеш карты и меняется только симуляцией (TickDrivenRotation). Расхождение 03.12 08:57 UTC
/// (игра пользователя с Miki): у дикого зайца поворот у пользователя «восток», у Miki «запад»; повтор записи
/// пользователя по командам совпал с Miki — поворот поменяло что-то вне тика (отрисовка или интерфейс), что
/// именно — по записям не видно.
/// В сессии запись поворота заспавненной пешки вне симуляции и вне исполнения команды не делается; вызвавший метод
/// пишется в журнал один раз (со стеком), чтобы найти источник.
/// </summary>
[HarmonyPatch(typeof(Thing), nameof(Thing.Rotation), MethodType.Setter)]
internal static class Patch_Thing_Rotation_PawnGuard
{
    private static readonly HashSet<string> reported = new HashSet<string>();

    internal static int Blocked { get; private set; }

    private static bool Prefix(Thing __instance, Rot4 value)
    {
        if (__instance is not Pawn || !SimUi.Interface || CommandBus.Executing || !__instance.Spawned
            || Scribe.mode != LoadSaveMode.Inactive || Current.ProgramState != ProgramState.Playing || __instance.Rotation == value)
        {
            return true;
        }
        Blocked++;
        System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(1, false);
        System.Reflection.MethodBase? caller = st.FrameCount > 0 ? st.GetFrame(0)?.GetMethod() : null;
        string key = (caller?.DeclaringType?.FullName ?? "?") + "." + (caller?.Name ?? "?");
        if (reported.Add(key))
        {
            TestAutomation.Note($"rotation guard: {__instance.def.defName} {__instance.thingIDNumber} {__instance.Rotation} -> {value} outside sim by {key}");
            Log.Warning($"[RWMLWC] поворот пешки вне симуляции не применён ({__instance.LabelShort}, {key}):\n{st}");
        }
        return false;
    }
}
