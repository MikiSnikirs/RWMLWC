using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RWMLWC.Client.Input.MpApi;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Combat Extended, окно комплектов (Dialog_ManageLoadouts.DrawExtraOptions): галочки «Выбрасывать неуказанное»,
/// «Особый» и числа магазинов/веса/объёма пишутся прямо в поля комплекта (ref CurrentLoadout.dropUndefined…) —
/// модуль мультиплеера CE их не синхронизирует (в Multiplayer это делает отдельный мод совместимости).
/// Игра 04.12: галочка менялась только у нажавшего; у другого игрока пешка с тем же комплектом относила оружие
/// на склад (GetExcessEquipment) — десинк на тике 517620 (UACGGun_AKU12Gun только у игрока 2) и «пушку не взять,
/// сразу несёт на склад». Здесь эти поля наблюдаются через наш Multiplayer API: изменение уходит командой всем.
/// Без CE ничего не ставится.
/// </summary>
[StaticConstructorOnStartup]
internal static class CombatExtendedLoadoutFields
{
    private static readonly string[] FieldNames = { "dropUndefined", "adHoc", "adHocMags", "adHocMass", "adHocBulk" };
    private static readonly List<ApiField> fields = new List<ApiField>();
    private static PropertyInfo? current;

    static CombatExtendedLoadoutFields()
    {
        Type? dialog = AccessTools.TypeByName("CombatExtended.Dialog_ManageLoadouts");
        Type? loadout = AccessTools.TypeByName("CombatExtended.Loadout");
        MethodInfo? draw = dialog != null ? AccessTools.DeclaredMethod(dialog, "DrawExtraOptions") : null;
        current = dialog != null ? AccessTools.Property(dialog, "CurrentLoadout") : null;
        if (draw == null || loadout == null || current == null || !CombatExtendedMultiplayer.Installed) return;
        try
        {
            foreach (string name in FieldNames)
            {
                var f = new ApiField(loadout, name);
                MpSync.AddField(f);
                fields.Add(f);
            }
            var h = new Harmony("MikiSnikirs.RWMLWC.CeLoadoutFields");
            h.Patch(draw, prefix: new HarmonyMethod(typeof(CombatExtendedLoadoutFields), nameof(Prefix)),
                postfix: new HarmonyMethod(typeof(CombatExtendedLoadoutFields), nameof(Postfix)));
            Log.Message("[RWMLWC] Combat Extended: галочки комплекта (выбрасывать неуказанное, особый) синхронизируются");
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] Combat Extended: галочки комплекта не синхронизируются: " + ex);
        }
    }

    internal static void Prefix(object __instance)
    {
        MpSync.WatchBegin();
        object? loadout = current!.GetValue(__instance);
        if (loadout == null) return;
        foreach (ApiField f in fields) MpSync.Watch(f, loadout, null);
    }

    internal static void Postfix() => MpSync.WatchEnd();
}
