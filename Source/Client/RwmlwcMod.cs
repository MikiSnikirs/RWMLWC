using HarmonyLib;
using RWMLWC.Shared;
using UnityEngine;
using Verse;

namespace RWMLWC.Client;

/// <summary>
/// Точка входа мода. Игра создаёт экземпляр при загрузке модов.
/// Здесь только инициализация и окно настроек: логика живёт в Sim/, Input/, Maps/, Net/, World/, Absence/, UI/.
/// </summary>
public sealed class RwmlwcMod : Mod
{
    public static Harmony HarmonyInstance { get; private set; } = null!;

    public static RwmlwcSettings Settings { get; private set; } = null!;

    // Ждём нажатия новой кнопки для отметки точки.
    private bool _waitingKey;

    public RwmlwcMod(ModContentPack content) : base(content)
    {
        // Сразу: журнал прошлого запуска, пока его не сдвинул следующий запуск (тестовые копии стартуют подряд).
        RWMLWC.Client.SessionView.LogArchive.ArchivePrevious();
        Settings = GetSettings<RwmlwcSettings>();
        HarmonyInstance = new Harmony(ProtocolInfo.ModId);
        // До своих патчей: если CE упал при загрузке на 1.7, он перезагружается здесь (Compat/CombatExtendedWaylithFix).
        try { RWMLWC.Client.Compat.CombatExtendedWaylithFix.Apply(HarmonyInstance); }
        catch (System.Exception ex) { Log.Error("[RWMLWC] исправление Combat Extended: " + ex); }
        HarmonyInstance.PatchAll(typeof(RwmlwcMod).Assembly);

        Log.Message($"[RWMLWC] загружен, протокол v{ProtocolInfo.ProtocolVersion}");
    }

    public override string SettingsCategory() => "RWMLWC (сетевая игра)";

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);
        list.Label("Отметка точки на карте: наведите мышь на точку и нажмите кнопку — точку увидят все игроки сессии. Alt + левая кнопка мыши работает всегда.");
        list.Gap(6f);
        Rect row = list.GetRect(32f);
        Widgets.Label(row.LeftPart(0.45f), "Кнопка отметки:");
        string label = _waitingKey ? "Нажмите кнопку или клавишу… (Esc — отмена)" : RwmlwcSettings.KeyLabel(Settings.PingKey);
        if (Widgets.ButtonText(row.RightPart(0.55f), label) && !_waitingKey)
        {
            _waitingKey = true;
        }
        else if (_waitingKey)
        {
            CaptureKey();
        }
        if (list.ButtonText("Вернуть по умолчанию (кнопка мыши 5)"))
        {
            _waitingKey = false;
            Settings.PingKey = KeyCode.Mouse4;
        }
        if (list.ButtonText("Без кнопки (только Alt + левая кнопка мыши)"))
        {
            _waitingKey = false;
            Settings.PingKey = KeyCode.None;
        }
        list.End();
    }

    // Клавиатура — из событий интерфейса; кнопки мыши 3–7 — опросом (боковые кнопки IMGUI не сообщает).
    // Левая и правая кнопки мыши не назначаются: ими выбирают и отдают приказы.
    private void CaptureKey()
    {
        Event e = Event.current;
        if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None)
        {
            if (e.keyCode != KeyCode.Escape) Settings.PingKey = e.keyCode;
            _waitingKey = false;
            e.Use();
            return;
        }
        for (KeyCode k = KeyCode.Mouse2; k <= KeyCode.Mouse6; k++)
        {
            if (UnityEngine.Input.GetKeyDown(k))
            {
                Settings.PingKey = k;
                _waitingKey = false;
                return;
            }
        }
    }
}
