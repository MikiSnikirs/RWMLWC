using UnityEngine;
using Verse;

namespace RWMLWC.Client;

/// <summary>
/// Личные настройки мода (Параметры → Настройки модов → RWMLWC). Файл Config/Mod_…_RwmlwcMod.xml; другим игрокам
/// не передаётся (ModConfigSync пропускает наш мод).
/// </summary>
public sealed class RwmlwcSettings : ModSettings
{
    /// <summary>Кнопка «отметить точку на карте» (по умолчанию — пятая кнопка мыши, боковая «вперёд»).</summary>
    public KeyCode PingKey = KeyCode.Mouse4;

    public override void ExposeData()
    {
        Scribe_Values.Look(ref PingKey, "pingKey", KeyCode.Mouse4);
    }

    /// <summary>Название кнопки для игрока.</summary>
    public static string KeyLabel(KeyCode key) => key switch
    {
        KeyCode.None => "не задана",
        KeyCode.Mouse0 => "левая кнопка мыши",
        KeyCode.Mouse1 => "правая кнопка мыши",
        KeyCode.Mouse2 => "средняя кнопка мыши",
        KeyCode.Mouse3 => "кнопка мыши 4 (боковая «назад»)",
        KeyCode.Mouse4 => "кнопка мыши 5 (боковая «вперёд»)",
        KeyCode.Mouse5 => "кнопка мыши 6",
        KeyCode.Mouse6 => "кнопка мыши 7",
        >= KeyCode.Alpha0 and <= KeyCode.Alpha9 => "клавиша " + (key - KeyCode.Alpha0),
        _ => key.ToStringReadable(),
    };
}
