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

    /// <summary>Автосохранение сессии, которую открыли вы (хост): как часто.</summary>
    public enum AutosaveMode { Off, PerGameDay, Minutes }

    public AutosaveMode Autosave = AutosaveMode.PerGameDay;

    /// <summary>Сколько раз за игровые сутки (режим PerGameDay).</summary>
    public int AutosavePerDay = 1;

    /// <summary>Раз в сколько минут реального времени (режим Minutes).</summary>
    public int AutosaveMinutes = 10;

    /// <summary>Сколько последних автосохранений «RWMLWC-автосохранение-N» хранить в папке сохранений.</summary>
    public int AutosaveKeep = 5;

    public const int TicksPerDay = 60000;

    /// <summary>Интервал реального времени для сервера сессии; null — не по времени.</summary>
    public System.TimeSpan? AutosaveInterval => Autosave == AutosaveMode.Minutes ? System.TimeSpan.FromMinutes(UnityEngine.Mathf.Clamp(AutosaveMinutes, 1, 240)) : null;

    /// <summary>Интервал игрового времени в тиках; 0 — не по игровому времени.</summary>
    public int AutosaveEveryTicks => Autosave == AutosaveMode.PerGameDay ? TicksPerDay / UnityEngine.Mathf.Clamp(AutosavePerDay, 1, 24) : 0;

    public override void ExposeData()
    {
        Scribe_Values.Look(ref PingKey, "pingKey", KeyCode.Mouse4);
        Scribe_Values.Look(ref Autosave, "autosave", AutosaveMode.PerGameDay);
        Scribe_Values.Look(ref AutosavePerDay, "autosavePerDay", 1);
        Scribe_Values.Look(ref AutosaveMinutes, "autosaveMinutes", 10);
        Scribe_Values.Look(ref AutosaveKeep, "autosaveKeep", 5);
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
