using System.Collections.Generic;
using System.Linq;
using RWMLWC.Client.Sim;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Сервер отказал при подключении: моды и порядок как в сессии, а настройки модов отличаются от настроек хозяина.
/// Окно перечисляет моды с другими настройками и предлагает записать настройки хозяина и перезапустить игру
/// (моды читают настройки при запуске); после перезапуска вход начинается сам. Можно войти и без этого.
/// </summary>
public class Dialog_SessionConfigs : RWMLWC.Client.SessionView.ModWindow
{
    private readonly List<(string name, byte[]? content)> _files;
    private readonly bool _again;
    private Vector2 _scroll;
    private bool _autoChecked;

    // Не выше экрана: при малом разрешении кнопки внизу иначе уходили за край (t113i, окно 960×540).
    public override Vector2 InitialSize => new Vector2(Mathf.Min(640f, UI.screenWidth - 20f), Mathf.Min(560f, UI.screenHeight - 20f));

    /// <summary>
    /// Отказ сервера по настройкам. Файлы, которые мы уже записывали из настроек хоста и которые после перезапуска
    /// снова другие, мод переписывает сам — они запоминаются как несравниваемые. Если других отличий нет, вход
    /// повторяется сразу, без окна.
    /// </summary>
    public static void OnReject(List<(string name, byte[]? content)> files)
    {
        HashSet<string> written = JoinMemory.ConfigsWritten;
        List<string> selfRewriting = files.Where(f => written.Contains(f.name)).Select(f => f.name).ToList();
        if (selfRewriting.Count > 0)
        {
            JoinMemory.IgnoreConfigs(selfRewriting);
            JoinMemory.ConfigsWritten = new HashSet<string>();
            Log.Message("[RWMLWC] настройки этих модов меняются сами при запуске — больше не сверяются: " + string.Join(", ", selfRewriting));
            TestAutomation.Note("modconfig: self-rewriting, ignored from now on: " + string.Join(", ", selfRewriting));
        }
        List<(string name, byte[]? content)> rest = files.Where(f => !selfRewriting.Contains(f.name)).ToList();
        if (rest.Count == 0)
        {
            JoinMemory.RetryIn(2f); // сразу нельзя: прежнее соединение ещё закрывается
            return;
        }
        Find.WindowStack.Add(new Dialog_SessionConfigs(rest));
    }

    public Dialog_SessionConfigs(List<(string name, byte[]? content)> files)
    {
        _files = files;
        doCloseX = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = true;
        forcePause = false;
        // Те же файлы уже записывали и перезапускались, а они снова другие: мод сам переписывает настройки при запуске.
        string key = Key(files);
        _again = JoinMemory.ConfigsApplied == key;
        TestAutomation.Note($"modconfig: server reports {files.Count} different settings files{(_again ? " (again after applying)" : "")}: {string.Join(", ", files.Select(f => f.name))}");
    }

    // Ключ набора файлов: стабильный между запусками игры (string.GetHashCode в .NET каждый запуск другой).
    private static string Key(List<(string name, byte[]? content)> files)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("|", files.Select(f => f.name).OrderBy(n => n, System.StringComparer.Ordinal)));
        byte[] hash = System.Security.Cryptography.SHA256.Create().ComputeHash(bytes);
        return System.BitConverter.ToString(hash, 0, 8).Replace("-", "");
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 34f), "Настройки модов отличаются от хоста");
        Text.Font = GameFont.Small;
        float y = inRect.y + 38f;
        string intro = "Моды одинаковые, порядок одинаковый, но настройки модов у вас другие, чем у хоста. "
            + "С разными настройками миры у игроков расходятся. Обновите настройки как у хоста: игра запишет их, перезапустится и подключится снова.";
        if (_again)
            intro += "\n\nЭти же настройки уже обновлялись, но после перезапуска снова отличаются: похоже, мод сам переписывает их при запуске. Можно войти без обновления.";
        float h = Text.CalcHeight(intro, inRect.width);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, h), intro);
        y += h + 8f;
        Widgets.Label(new Rect(inRect.x, y, inRect.width, 24f), $"Моды с другими настройками ({_files.Count}):");
        y += 24f;

        float listBottom = inRect.yMax - 84f;
        var outer = new Rect(inRect.x, y, inRect.width, listBottom - y);
        var view = new Rect(0f, 0f, outer.width - 16f, _files.Count * 22f);
        Widgets.BeginScrollView(outer, ref _scroll, view);
        for (int i = 0; i < _files.Count; i++)
        {
            string label = ModConfigSync.ModLabel(_files[i].name) + (_files[i].content == null ? " (у хоста — по умолчанию)" : "");
            Widgets.Label(new Rect(0f, i * 22f, view.width, 22f), label);
        }
        Widgets.EndScrollView();

        var apply = new Rect(inRect.x, inRect.yMax - 76f, inRect.width, 36f);
        bool auto = !_autoChecked && RWMLWC.Client.World.CaravanSelfTest.ArmKey("configapply=1"); // тест: нажать сразу
        _autoChecked = true;
        if (auto) TestAutomation.Note("modconfig: applying the host settings (configapply=1)");
        if (Widgets.ButtonText(apply, "Обновить настройки как у хоста и перезапустить") || auto)
        {
            JoinMemory.ConfigsWritten = new HashSet<string>(ModConfigSync.WriteOwnerFiles(_files), System.StringComparer.OrdinalIgnoreCase);
            JoinMemory.ConfigsApplied = Key(_files);
            JoinMemory.RequestRejoinAfterRestart();
            GenCommandLine.Restart();
        }
        float half = (inRect.width - 10f) / 2f;
        if (Widgets.ButtonText(new Rect(inRect.x, inRect.yMax - 36f, half, 36f), "Войти без обновления"))
        {
            LockstepClient.AcceptConfigDiffOnce = true;
            Close();
            Reconnect.TryAgain();
        }
        if (Widgets.ButtonText(new Rect(inRect.x + half + 10f, inRect.yMax - 36f, half, 36f), "Закрыть")) Close();
    }
}
