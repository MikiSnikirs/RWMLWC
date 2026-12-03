using System;
using HarmonyLib;
using RWMLWC.Client.Input.MpApi;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// RimHUD (Jaxe.RimHUD) рисует свою панель пешки с кнопками «лечиться самому», ограничение еды, расписание, зона,
/// одежда. Изменения идут через RimHUD.Integration.Multiplayer.Mod_Multiplayer.SetSelfTend/… — синхронными их
/// делает только сам RimHUD, когда видит мод «Multiplayer» со сборкой 0MultiplayerAPI. С RWMLWC он их не
/// регистрирует, и кнопки меняли пешку только у нажавшего: жалоба 03.12 «при каждом десинке слетают настройки
/// self heal» (после общего снимка возвращалось значение другого игрока, а до того пешки вели себя по-разному).
/// Здесь те же методы регистрируются синхронными через свой Multiplayer API (команда уходит всем).
/// Без RimHUD ничего не делается.
/// </summary>
[StaticConstructorOnStartup]
internal static class RimHudSync
{
    private static readonly string[] Methods = { "SetSelfTend", "SetFoodRestriction", "SetAssignment", "SetArea", "SetOutfit" };

    internal static int Registered { get; private set; }

    static RimHudSync()
    {
        Type? type = AccessTools.TypeByName("RimHUD.Integration.Multiplayer.Mod_Multiplayer");
        if (type == null)
        {
            return;
        }
        foreach (string name in Methods)
        {
            var method = AccessTools.DeclaredMethod(type, name);
            if (method == null)
            {
                Log.Warning("[RWMLWC] RimHUD: нет метода " + name + " — эта кнопка в сессии не синхронизируется");
                continue;
            }
            try
            {
                MpSync.Add(new ApiMethod(method, null));
                Registered++;
            }
            catch (Exception ex)
            {
                Log.Warning("[RWMLWC] RimHUD: " + name + ": " + ex.Message);
            }
        }
        Log.Message("[RWMLWC] RimHUD: синхронных методов " + Registered);
    }
}
