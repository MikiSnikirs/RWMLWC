using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Sim;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// The Dead Man's Switch – Control Spine (RKCS): при каждой загрузке мира RKCS_HollowAbducteeTracker.LoadedGame →
/// EnsureHollowLeader сверяет лидера фракции «Полые» с образцом (имя, ксенотип, гены, причёска, татуировки, позвоночник)
/// и при несовпадении «инициализирует» его заново: новые броня и оружие (4 вещи из общего счётчика номеров).
/// Игра пользователя 04.12: у загружавших снимок заново (вход в сессию, оба повтора) проверка не проходила, у Miki в уже
/// идущей игре — проходила (какое условие — не установлено; язык у обоих русский). Счётчик номеров у загрузивших уходил
/// на 4 вперёд, следующая новая пешка (задание «Зоизз и Зайцы») получала другой номер — десинк, и снова после каждой
/// синхронизации. В сессии (и при загрузке её снимка) проверка при загрузке пропускается у всех; вне сессии мод работает
/// как был (хост приносит мир уже проверенным). Без мода ничего не ставится.
/// </summary>
[StaticConstructorOnStartup]
internal static class ControlSpineHollowLeader
{
    static ControlSpineHollowLeader()
    {
        MethodInfo? ensure = AccessTools.DeclaredMethod(AccessTools.TypeByName("RKCS.RKCS_HollowAbducteeTracker"), "EnsureHollowLeader");
        if (ensure == null) return;
        new Harmony("MikiSnikirs.RWMLWC.ControlSpine").Patch(ensure, prefix: new HarmonyMethod(typeof(ControlSpineHollowLeader), nameof(Prefix)));
        Log.Message("[RWMLWC] Control Spine: проверка лидера «Полых» при загрузке в сессии пропускается");
    }

    private static bool Prefix() => !LockstepClient.SessionWorld;
}
