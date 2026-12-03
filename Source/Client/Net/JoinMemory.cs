using System;
using System.Collections.Generic;
using System.IO;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Последнее подключение игрока: код сервера и имя (чтобы не вводить заново) или хост-друг в Steam, и просьба
/// «после перезапуска подключиться снова» — её ставит окно списка модов сервера перед перезапуском игры.
/// Файл — <c>join.txt</c> в папке данных мода, строки «ключ=значение». Пароль сервера хранится там же открытым
/// текстом (иначе вход после перезапуска со списком модов сервера шёл с пустым паролем и получал отказ).
/// </summary>
public static class JoinMemory
{
    private static string FilePath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "join.txt");

    private static Dictionary<string, string>? _values;

    /// <summary>Код последнего сервера; пусто — не подключались.</summary>
    public static string ServerCode => Get("code");
    /// <summary>Имя, с которым подключались к серверу; пусто — не подключались.</summary>
    public static string ServerName => Get("name");
    /// <summary>Пароль последнего сервера; пусто — без пароля.</summary>
    public static string ServerPassword => Get("password");

    /// <summary>Подключение к серверу по коду (кнопка «Подключиться» или вход после создания мира).</summary>
    public static void RememberServer(string code, string name, string password = "")
    {
        Set("code", code.Trim());
        Set("name", name.Trim());
        Set("password", password);
        Set("last", "server");
        Save();
    }

    /// <summary>Подключение к другу через Steam.</summary>
    public static void RememberSteam(ulong hostSteamId, string password = "")
    {
        Set("steam", hostSteamId.ToString());
        Set("steampassword", password);
        Set("last", "steam");
        Save();
    }

    /// <summary>Какие настройки хозяина уже записывались (ключ набора файлов) — чтобы заметить мод, переписывающий их сам.</summary>
    public static string ConfigsApplied
    {
        get => Get("configsapplied");
        set { Set("configsapplied", value); Save(); }
    }

    /// <summary>
    /// Файлы настроек, которые мод переписывает сам при запуске (после записи настроек хоста и перезапуска они снова
    /// другие): их больше не сверяем — иначе вход зацикливается на «обновить и перезапустить».
    /// </summary>
    public static HashSet<string> ConfigIgnored => new HashSet<string>(Get("configignore").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    public static void IgnoreConfigs(IEnumerable<string> names)
    {
        HashSet<string> set = ConfigIgnored;
        foreach (string n in names) set.Add(n);
        Set("configignore", string.Join("|", set));
        Save();
    }

    /// <summary>Имена файлов, записанных из настроек хоста в последний раз.</summary>
    public static HashSet<string> ConfigsWritten
    {
        get => new HashSet<string>(Get("configswritten").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        set { Set("configswritten", string.Join("|", value)); Save(); }
    }

    /// <summary>Последний выбранный цвет игрока (0xRRGGBB; 0 — не выбирал): при следующем входе он ставится сам.</summary>
    public static int SavedColor
    {
        get => int.TryParse(Get("color"), out int c) ? c : 0;
        set { Set("color", value.ToString()); Save(); }
    }

    /// <summary>После перезапуска игры подключиться туда же, куда подключались последний раз.</summary>
    public static void RequestRejoinAfterRestart()
    {
        Set("rejoin", "1");
        Save();
    }

    private static float _retryAt = -1f;

    /// <summary>Повторить вход тем же способом через несколько секунд (прежнее соединение должно успеть закрыться).</summary>
    public static void RetryIn(float seconds) => _retryAt = UnityEngine.Time.realtimeSinceStartup + seconds;

    /// <summary>Раз в кадр (меню и игра): пора повторить вход.</summary>
    internal static void RetryFrame()
    {
        if (_retryAt < 0f || UnityEngine.Time.realtimeSinceStartup < _retryAt) return;
        _retryAt = -1f;
        if (Sim.LockstepClient.CurrentState != Sim.LockstepClient.State.Off)
        {
            Sim.TestAutomation.Note("join: retry skipped, state=" + Sim.LockstepClient.CurrentState);
            return;
        }
        bool again = Reconnect.TryAgain();
        Sim.TestAutomation.Note("join: retry, same way=" + again);
        if (!again) RequestRejoinNow();
    }

    /// <summary>Переподключиться сейчас тем же способом (как после перезапуска), если окна подключения нет.</summary>
    public static void RequestRejoinNow()
    {
        Set("rejoin", "1");
        Save();
        if (Current.ProgramState == ProgramState.Entry) EntryFrame();
    }

    /// <summary>Раз в кадр в главном меню: была просьба переподключиться — открыть окно подключения и начать.</summary>
    internal static void EntryFrame()
    {
        RetryFrame();
        if (Get("rejoin") != "1" || LongEventHandler.AnyEventNowOrWaiting) return;
        Set("rejoin", "");
        Save();
        if (Sim.LockstepClient.CurrentState != Sim.LockstepClient.State.Off) return;
        if (Get("last") == "steam" && ulong.TryParse(Get("steam"), out ulong host) && host != 0)
        {
            Log.Message("[RWMLWC] перезапуск со списком модов сессии: подключаюсь к другу снова");
            Find.WindowStack.Add(new Dialog_SteamJoin(host, autoStart: true, password: Get("steampassword")));
        }
        else if (Get("last") == "server" && ServerCode.Length > 0)
        {
            Log.Message("[RWMLWC] перезапуск со списком модов сессии: подключаюсь к серверу снова");
            Find.WindowStack.Add(new Dialog_ServerJoin(autoStart: true));
        }
    }

    private static string Get(string key)
    {
        Load();
        return _values!.TryGetValue(key, out string? v) ? v : "";
    }

    private static void Set(string key, string value)
    {
        Load();
        _values![key] = value;
    }

    private static void Load()
    {
        if (_values != null) return;
        _values = new Dictionary<string, string>();
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) _values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
        }
        catch (Exception e)
        {
            Log.Warning("[RWMLWC] join.txt не прочитан: " + e.Message);
        }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var lines = new List<string>();
            foreach (var (k, v) in _values!)
                if (v.Length > 0) lines.Add(k + "=" + v);
            File.WriteAllLines(FilePath, lines);
        }
        catch (Exception e)
        {
            Log.Warning("[RWMLWC] join.txt не записан: " + e.Message);
        }
    }
}
