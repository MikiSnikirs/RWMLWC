using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RWMLWC.Net;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;

namespace RWMLWC.Server;

/// <summary>
/// Выделенный сервер (T-058): хранит копии мира, ведёт общие часы, упорядочивает команды. Игру не симулирует.
/// Сессия — <see cref="Session"/> (T-013). Режим <c>--echo</c> — для проверки транспорта (TST-012).
/// Команды консоли — <c>help</c>.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Запуск двойным щелчком в Windows: при ошибке окно закрылось бы сразу, и причину не прочитать.
    /// Ввод не перенаправлен (не тест, не служба) — ждём Enter.
    /// </summary>
    private static bool Interactive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    private static async Task<int> Main(string[] args)
    {
        // Консоль Windows по умолчанию не в UTF-8 — русские сообщения сервера выходили нечитаемыми.
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine($"RWMLWC server, protocol v{ProtocolInfo.ProtocolVersion}");
        int code;
        try
        {
            code = await RunAsync(args).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("ОШИБКА: " + Explain(e));
            code = 1;
        }
        if (code != 0 && Interactive && OperatingSystem.IsWindows())
        {
            Console.WriteLine("Нажмите Enter, чтобы закрыть окно.");
            Console.ReadLine();
        }
        return code;
    }

    /// <summary>Понятное объяснение частых ошибок запуска вместо трассировки стека.</summary>
    private static string Explain(Exception e)
    {
        for (Exception? x = e; x != null; x = x.InnerException)
        {
            if (x is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
                x.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
                x.GetType().Name == "QuicException" && x.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
                return "порт уже занят — сервер, вероятно, уже запущен в другом окне. Закройте его или поменяйте port в server.txt.";
            if (x is SocketException { SocketErrorCode: SocketError.AccessDenied } || x is UnauthorizedAccessException)
                return "нет доступа: " + x.Message + ". Порт ниже 1024 или папка данных только для чтения? Поменяйте port в server.txt или запустите из другой папки.";
        }
        return e.ToString();
    }

    private static async Task<int> RunAsync(string[] args)
    {
        // Настройки: файл server.txt в папке данных; аргументы командной строки важнее файла.
        // По умолчанию папка данных — рядом с программой: двойной щелчок и ярлык с другой рабочей папкой
        // находят один и тот же мир.
        string dataDir = Path.Combine(AppContext.BaseDirectory, "server-data");
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--data") dataDir = args[i + 1];
        SettingsFile settings = SettingsFile.LoadOrCreate(Path.Combine(dataDir, "server.txt"), SettingsTemplate, w => Console.WriteLine("ВНИМАНИЕ: " + w));
        Console.WriteLine((settings.Created ? "создан файл настроек: " : "настройки: ") + Path.GetFullPath(settings.Path));
        int port = settings.GetInt("port", DefaultPort, 0, 65535);
        string? publicHost = settings.GetString("public_host");
        bool autoPublicHost = string.Equals(publicHost, "auto", StringComparison.OrdinalIgnoreCase);
        if (autoPublicHost) publicHost = null;
        double autosaveMinutes = settings.GetDouble("autosave_minutes", 5, 0, 24 * 60);
        int autosavePerDay = settings.GetInt("autosave_per_day", 0, 0, 24);
        int maxPlayers = settings.GetInt("max_players", 8, 1, 64);
        int maxLead = settings.GetInt("max_lead_ticks", 180, 0, 100000);
        int maxLeadMs = settings.GetInt("max_lead_ms", 500, 0, 60000);
        int keepCopies = settings.GetInt("keep_copies", SaveStore.DefaultKeepCopies, 1, 1000);
        double backupHours = settings.GetDouble("backup_hours", 24, 0, 24 * 365);
        int keepBackups = settings.GetInt("keep_backups", 7, 1, 1000);
        var whitelist = new HashSet<string>(
            (settings.GetString("whitelist") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        bool echo = false;
        int startTick = 0;
        uint? seed = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port": port = int.Parse(args[++i]); break;
                case "--data": i++; break;
                case "--echo": echo = true; break;
                case "--start-tick": startTick = int.Parse(args[++i]); break;
                case "--seed": seed = uint.Parse(args[++i]); break;
                case "--public-host": publicHost = args[++i]; break;
                default:
                    Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}");
                    Console.Error.WriteLine("Использование: RWMLWC.Server [--data папка] [--port N] [--public-host адрес] [--start-tick T] [--seed S] [--echo]. Остальное — в <папка>/server.txt.");
                    return 2;
            }
        }

        var cert = ServerCertificate.LoadOrCreate(Path.Combine(dataDir, "server.pfx"));
        // QUIC (UDP) и запасной TCP + TLS (T-055) на одном номере порта; без QUIC в системе — только TCP.
        IReadOnlyList<IConnectionListener> listeners = await NetTransport.ListenAsync(new IPEndPoint(IPAddress.Any, port), cert, Console.WriteLine);
        await using var stopListeners = new ListenersDisposer(listeners);
        IConnectionListener server = listeners[0];
        // Строку разбирает тест TST-012: порт и отпечаток сертификата.
        Console.WriteLine($"LISTENING {server.LocalEndPoint.Port} {ServerCertificate.Thumbprint(cert)}");
        Console.WriteLine("транспорт: " + string.Join(" и ", listeners.Select(l => l.Kind)));

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (echo)
        {
            await Task.WhenAll(listeners.Select(l => EchoService.RunAsync(l, stop.Token, Console.WriteLine)));
            return 0;
        }

        var store = new SaveStore(dataDir, keepCopies)
        {
            BackupInterval = backupHours > 0 ? TimeSpan.FromHours(backupHours) : null,
            KeepBackups = keepBackups,
        };
        SaveCopy? latest = store.Latest;
        if (latest != null)
        {
            Console.WriteLine($"SAVE world={latest.WorldId:X16} tick={latest.Tick} saved={latest.SavedUtc:u} size={latest.Size}");
            if (startTick == 0) startTick = latest.Tick;
        }
        else
        {
            Console.WriteLine("SAVE нет — ждём снимок мира от хоста");
        }
        var options = new SessionOptions
        {
            StartTick = startTick,
            SessionSeed = seed ?? (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue),
            Store = store,
            Dedicated = true,
            MaxPlayers = maxPlayers,
            MaxLeadTicks = maxLead,
            MaxLeadMs = maxLeadMs,
            AllowedNames = whitelist.Count > 0 ? whitelist : null,
            Password = settings.GetString("password"),
            State = new SessionStateFile(Path.Combine(dataDir, "session.json")),
            AlarmSeconds = settings.GetInt("alarm_seconds", 45, 5, 600),
            AutosaveInterval = autosaveMinutes > 0 ? TimeSpan.FromMinutes(autosaveMinutes) : null,
            AutosaveEveryTicks = autosavePerDay > 0 ? 60000 / autosavePerDay : 0,
        };
        Console.WriteLine($"SESSION startTick={options.StartTick} seed={options.SessionSeed}");
        Console.WriteLine($"игроков до {options.MaxPlayers}, автосохранение {Session.AutosaveText(options.AutosaveInterval, options.AutosaveEveryTicks)}"); Console.WriteLine($"копий мира: {keepCopies}, резервные копии: {(backupHours > 0 ? $"раз в {backupHours:0.##} ч, хранить {keepBackups}" : "выключены")}, белый список: {(whitelist.Count > 0 ? string.Join(", ", whitelist) : "нет (пускать всех)")}");
        if (autoPublicHost && publicHost == null)
        {
            publicHost = await DetectPublicAddressAsync().ConfigureAwait(false);
            Console.WriteLine(publicHost != null ? "внешний адрес (public_host = auto): " + publicHost : "внешний адрес узнать не удалось — укажите его в public_host вручную");
        }
        PrintConnectionCodes(server.LocalEndPoint.Port, ServerCertificate.Thumbprint(cert), publicHost, dataDir);
        PrintNextSteps(latest != null);
        var host = new SessionHost(new Session(options, Console.WriteLine));
        _ = Task.Run(() => ConsoleLoop(host, store, stop));
        if (Interactive && OperatingSystem.IsWindows())
            _ = Task.Run(() => TitleLoop(host, server.LocalEndPoint.Port, stop.Token));
        await host.RunAsync(listeners, stop.Token, Console.WriteLine);
        Console.WriteLine("сервер остановлен");
        return 0;
    }

    /// <summary>Порт выделенного сервера по умолчанию (UDP: QUIC).</summary>
    public const int DefaultPort = 47800;

    private const string SettingsTemplate =
        "# Настройки выделенного сервера RWMLWC.\r\n" +
        "# Строки «ключ = значение»; строки с # — комментарии. Изменения действуют после перезапуска сервера.\r\n" +
        "\r\n" +
        "# Порт UDP (QUIC). Для игры через интернет пробросьте его на роутере. 0 — любой свободный.\r\n" +
        "port = 47800\r\n" +
        "\r\n" +
        "# Внешний адрес (IP или имя) — сервер напечатает готовый код подключения для друзей через интернет.\r\n" +
        "# auto — узнать адрес самому (запрос к api.ipify.org при запуске).\r\n" +
        "public_host =\r\n" +
        "\r\n" +
        "# Автосохранение мира на сервер, минут (0 — выключено). Ещё сохраняется, когда кто-то выходит.\r\n" +
        "autosave_minutes = 5\r\n" +
        "# Ещё и по игровому времени: столько раз за игровые сутки (0 — нет; 1 — раз в сутки, 4 — каждые 6 игровых часов).\r\n" +
        "autosave_per_day = 0\r\n" +
        "\r\n" +
        "# Сколько игроков одновременно.\r\n" +
        "max_players = 8\r\n" +
        "\r\n" +
        "# На сколько тиков часы сервера могут опережать самого медленного игрока (0 — без ограничения).\r\n" +
        "# Меньше — быстрее исполняются приказы и входят новички; больше — медленный компьютер реже тормозит остальных.\r\n" +
        "max_lead_ticks = 180\r\n" +
        "# То же в реальном времени, миллисекунд (0 — только max_lead_ticks): игроки видят одно и то же с разницей не больше\r\n" +
        "# этого — письма и сообщения приходят почти одновременно. Меньше — быстрый компьютер чаще ждёт медленный.\r\n" +
        "max_lead_ms = 500\r\n" +
        "\r\n" +
        "# Сколько последних копий мира хранить в saves/.\r\n" +
        "keep_copies = 5\r\n" +
        "\r\n" +
        "# Резервная копия мира в backups/ раз в столько часов (0 — не делать) и сколько их хранить.\r\n" +
        "backup_hours = 24\r\n" +
        "keep_backups = 7\r\n" +
        "\r\n" +
        "# Белый список: имена игроков через запятую (регистр не важен). Пусто — пускать всех.\r\n" +
        "# Имя игрок задаёт сам, так что это защита от случайных людей, а не пароль.\r\n" +
        "whitelist =\r\n" +
        "\r\n" +
        "# Пароль сервера. Пусто — без пароля. Игроки вводят его в окне «Подключиться к серверу».\r\n" +
        "password =\r\n" +
        "\r\n" +
        "# Тревога: если на карте отошедшего игрока крупная угроза, игра у всех встаёт на паузу на столько секунд\r\n" +
        "# (или пока он не вернётся к компьютеру).\r\n" +
        "alarm_seconds = 45\r\n";

    private static void PrintConnectionCodes(int port, string thumbprint, string? publicHost, string dataDir)
    {
        var lines = new List<string>();
        string? main = null;
        Console.WriteLine();
        Console.WriteLine("================ КОД ПОДКЛЮЧЕНИЯ ================");
        Console.WriteLine("В игре: «Сетевая игра» → «Подключиться к серверу» → вставить код.");
        if (publicHost != null)
        {
            main = ConnectionCode.Format(publicHost, port, thumbprint);
            Console.WriteLine("  через интернет:    " + main);
            lines.Add("Через интернет: " + main);
        }
        (List<IPAddress> lan, List<IPAddress> other) = LocalAddresses();
        foreach (IPAddress ip in lan)
        {
            string code = ConnectionCode.Format(ip.ToString(), port, thumbprint);
            main ??= code;
            Console.WriteLine("  в локальной сети:  " + code);
            lines.Add("В локальной сети: " + code);
        }
        foreach (IPAddress ip in other)
        {
            string code = ConnectionCode.Format(ip.ToString(), port, thumbprint);
            main ??= code;
            Console.WriteLine("  другие сети (VPN): " + code);
            lines.Add("Другие сети (VPN — Radmin, ZeroTier и т.п.; WSL/Hyper-V друзьям не подходят): " + code);
        }
        if (other.Count > 0)
            Console.WriteLine("                     «другие сети» — для игры через VPN (Radmin VPN, ZeroTier, Tailscale); адреса WSL/Hyper-V друзьям не подходят.");
        if (publicHost == null)
        {
            Console.WriteLine("  через интернет:    впишите в server.txt «public_host = auto» (адрес узнается сам через api.ipify.org)");
            Console.WriteLine("                     или свой внешний адрес, и пробросьте на роутере порт " + port + ": UDP и TCP.");
        }
        try
        {
            string path = Path.Combine(dataDir, "connect-code.txt");
            File.WriteAllText(path, "Коды подключения к серверу RWMLWC. В игре: «Сетевая игра» → «Подключиться к серверу».\r\n" +
                string.Join("\r\n", lines) + "\r\n");
            Console.WriteLine("  коды записаны в " + Path.GetFullPath(path));
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
        }
        if (main != null && Interactive && OperatingSystem.IsWindows() && TryCopyToClipboard(main))
            Console.WriteLine("  код скопирован в буфер обмена: " + main);
        Console.WriteLine("=================================================");
        Console.WriteLine();
    }

    private static void PrintNextSteps(bool hasWorld)
    {
        if (hasWorld)
        {
            Console.WriteLine("Мир есть на сервере: игроки входят по коду и получают его.");
        }
        else
        {
            Console.WriteLine("На сервере ещё нет мира. Первый игрок: «Подключиться к серверу» → код →");
            Console.WriteLine("  «Создать новый мир» (обычное создание колонии) или «Загрузить сейв». Мир этого игрока станет миром сервера.");
        }
        Console.WriteLine("Окно не закрывайте: закрыть окно = остановить сервер. Остановить правильно — команда stop.");
        Console.WriteLine();
    }

    /// <summary>Внешний адрес — только если владелец сам вписал public_host = auto: запрос уходит на api.ipify.org.</summary>
    private static async Task<string?> DetectPublicAddressAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string text = (await http.GetStringAsync("https://api.ipify.org").ConfigureAwait(false)).Trim();
            return IPAddress.TryParse(text, out _) ? text : null;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException || e is TaskCanceledException)
        {
            return null;
        }
    }

    private static bool TryCopyToClipboard(string text)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("clip.exe")
            {
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p == null) return false;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            return p.WaitForExit(3000) && p.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is IOException || e is InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Заголовок окна: порт и сколько игроков в сети — видно, не вводя команд.</summary>
    private static async Task TitleLoop(SessionHost host, int port, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            host.Post(s =>
            {
                try
                {
                    Console.Title = $"RWMLWC сервер :{port} — в сети {s.Players.Count(p => p.Online)}, тик {s.TickUpTo}";
                }
                catch (Exception e) when (e is IOException || e is PlatformNotSupportedException)
                {
                }
            });
            try
            {
                await Task.Delay(5000, stop).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Адреса в локальной сети: сначала адаптеры со шлюзом (настоящая сеть, роутер), затем без шлюза — через них
    /// работают игровые VPN (Radmin VPN, ZeroTier, Tailscale), но так же выглядят WSL и Hyper-V.
    /// </summary>
    private static (List<IPAddress> lan, List<IPAddress> other) LocalAddresses()
    {
        var withGateway = new List<IPAddress>();
        var other = new List<IPAddress>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (UnicastIPAddressInformation a in props.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) (gateway ? withGateway : other).Add(a.Address);
            }
        }
        catch (NetworkInformationException)
        {
        }
        if (withGateway.Count == 0 && other.Count == 0) withGateway.Add(IPAddress.Loopback);
        return (withGateway, other);
    }

    private const string Help =
        "Команды: status — состояние; players — игроки; say <текст> — сообщение в чат; " +
        "kick <номер> — отключить игрока; save — сохранить мир сейчас; saves — копии мира; " +
        "mods — список модов сессии; mods reset — забыть его (задаст следующий вошедший); stop — остановить сервер; help — эта справка.";

    /// <summary>Команды администратора из консоли. Действия над сессией выполняются в её потоке.</summary>
    private static void ConsoleLoop(SessionHost host, SaveStore store, CancellationTokenSource stop)
    {
        Console.WriteLine(Help);
        while (!stop.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = Console.ReadLine();
            }
            catch (IOException)
            {
                return;
            }
            if (line == null) return; // ввода нет (запуск без консоли) — сервер работает дальше
            line = line.Trim();
            if (line.Length == 0) continue;
            int space = line.IndexOf(' ');
            string cmd = (space < 0 ? line : line.Substring(0, space)).ToLowerInvariant();
            string arg = space < 0 ? "" : line.Substring(space + 1).Trim();
            switch (cmd)
            {
                case "help":
                    Console.WriteLine(Help);
                    break;
                case "status":
                    host.Post(s => Console.WriteLine(
                        $"тик {s.TickUpTo}, скорость {s.Speed}{(s.AlarmActive ? " (ТРЕВОГА)" : "")}, игроков в сети {s.Players.Count(p => p.Online)} из {s.Players.Count}" +
                        $" (отошли {s.Players.Count(p => p.Online && p.Idle)}), " +
                        (store.Latest is { } l ? $"копия мира: тик {l.Tick}, {l.SavedUtc.ToLocalTime():g}" : "копии мира нет")));
                    break;
                case "players":
                    host.Post(s =>
                    {
                        if (s.Players.Count == 0) Console.WriteLine("игроков не было");
                        foreach (Session.Player p in s.Players)
                            Console.WriteLine($"  {p.Id}. {p.Name} — {(p.Online ? $"в сети, пинг {p.Connection.RoundTripMs} мс{(p.Idle ? ", отошёл" : "")}{(p.HasWorld ? "" : ", загружает мир")}" : "не в сети")}" +
                                (p.Color != 0 ? $", цвет #{p.Color:X6}" : ""));
                    });
                    break;
                case "say":
                    host.Post(s => s.ServerChat(arg));
                    break;
                case "kick":
                    if (!int.TryParse(arg, out int id)) { Console.WriteLine("kick <номер игрока>"); break; }
                    host.Post(s => { if (!s.Kick(id, "администратор")) Console.WriteLine($"игрока {id} нет в сети"); });
                    break;
                case "save":
                    host.Post(s =>
                    {
                        int? sender = s.SaveNow();
                        Console.WriteLine(sender == null ? "сохранить нельзя: в сети нет игрока с миром" : $"мир запрошен у игрока {sender}; копия появится через несколько секунд (saves)");
                    });
                    break;
                case "mods":
                    host.Post(s =>
                    {
                        if (arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
                        {
                            s.ResetModList();
                            Console.WriteLine("список модов сессии сброшен: его задаст следующий вошедший");
                            return;
                        }
                        if (s.ModList is not { } list) { Console.WriteLine("список модов сессии ещё не задан: его задаст первый вошедший"); return; }
                        if (list.Ids == null) { Console.WriteLine($"список модов задан старым клиентом: известен только хеш {list.Hash:X16}"); return; }
                        Console.WriteLine($"модов в сессии: {list.Ids.Count} (в порядке загрузки); хозяин настроек модов: {s.ConfigOwner ?? "не задан"}");
                        for (int i = 0; i < list.Ids.Count; i++) Console.WriteLine($"  {i + 1}. {list.Ids[i]}");
                    });
                    break;
                case "saves":
                    // В потоке сессии: она же удаляет старые копии, и чтение папки из потока консоли могло упасть.
                    host.Post(_ =>
                    {
                        try
                        {
                            foreach (SaveCopy c in store.List())
                                Console.WriteLine($"  мир {c.WorldId:X16}, тик {c.Tick}, {c.SavedUtc.ToLocalTime():g}, {c.Size} байт");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("список копий не прочитан: " + ex.Message);
                        }
                    });
                    break;
                case "stop":
                case "exit":
                case "quit":
                    stop.Cancel();
                    return;
                default:
                    Console.WriteLine("неизвестная команда. " + Help);
                    break;
            }
        }
    }
}

/// <summary>Закрывает все слушающие стороны при выходе из Main.</summary>
internal sealed class ListenersDisposer : IAsyncDisposable
{
    private readonly IReadOnlyList<IConnectionListener> _listeners;
    public ListenersDisposer(IReadOnlyList<IConnectionListener> listeners) => _listeners = listeners;

    public async ValueTask DisposeAsync()
    {
        foreach (IConnectionListener l in _listeners) await l.DisposeAsync().ConfigureAwait(false);
    }
}
