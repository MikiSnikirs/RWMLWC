using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Архив журналов игры: Player.log перезаписывается при каждом запуске (прежний — в Player-prev.log, а следующий
/// запуск стирает и его), поэтому журнал сессии с десинком или вылетом пропадал после двух перезапусков.
/// <list type="bullet">
/// <item>При каждом расхождении — копия текущего Player.log: <c>RWMLWC/logs/desync-&lt;дата&gt;-t&lt;тик&gt;.zip</c>.</item>
/// <item>При запуске игры — Player-prev.log прошлого запуска (там и вылет): <c>RWMLWC/logs/game-&lt;время его запуска&gt;.zip</c>.</item>
/// </list>
/// Папка — в данных игры по умолчанию (рядом с Logs), хранится не больше 40 архивов и 600 МБ, старые удаляются.
/// </summary>
internal static class LogArchive
{
    private static bool previousDone;
    private const int MaxFiles = 40;
    private const long MaxBytes = 600L * 1024 * 1024;
    private const long MaxLogBytes = 64L * 1024 * 1024;

    /// <summary>Как можно раньше при запуске (конструктор мода): журнал прошлого запуска, пока его не сдвинул следующий.</summary>
    public static void ArchivePrevious()
    {
        if (previousDone) return;
        previousDone = true;
        try
        {
            string prev = Path.Combine(Path.GetDirectoryName(BugReport.PlayerLogPath()) ?? "", "Player-prev.log");
            if (!File.Exists(prev)) return;
            string stamp = StartedStamp(prev) ?? File.GetLastWriteTime(prev).ToString("yyyyMMdd-HHmmss");
            string target = Path.Combine(Dir, $"game-{stamp}.zip");
            if (File.Exists(target)) return; // этот запуск уже в архиве
            Write(target, prev, "Player.log");
            Log.Message("[RWMLWC] журнал прошлого запуска сохранён: " + target);
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] журнал прошлого запуска не сохранён: " + ex.Message);
        }
    }

    /// <summary>Папка архивов: RWMLWC/logs в данных игры по умолчанию (не в -savedatafolder тестов).</summary>
    public static string Dir
    {
        get
        {
            string logs = Path.GetDirectoryName(BugReport.PlayerLogPath()) ?? GenFilePaths.SaveDataFolderPath;
            string data = Path.GetDirectoryName(logs) ?? GenFilePaths.SaveDataFolderPath;
            return Path.Combine(data, "RWMLWC", "logs");
        }
    }

    public static void OnDesync(int tick)
    {
        try
        {
            string target = Path.Combine(Dir, $"desync-{DateTime.Now:yyyyMMdd-HHmmss}-t{tick}.zip");
            Write(target, BugReport.PlayerLogPath(), "Player.log");
            Sim.TestAutomation.Note("logarchive: " + target);
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] журнал при расхождении не сохранён: " + ex.Message);
        }
    }

    /// <summary>«Started: 2026-12-04 14:28:10.001 +05:00» из шапки журнала → 20261204-142810.</summary>
    private static string? StartedStamp(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        for (int i = 0; i < 6; i++)
        {
            string? line = r.ReadLine();
            if (line == null) break;
            if (!line.StartsWith("Started:")) continue;
            string[] p = line.Substring(8).Trim().Split(' ');
            if (p.Length >= 2 && DateTime.TryParse(p[0] + " " + p[1], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime t))
                return t.ToString("yyyyMMdd-HHmmss");
        }
        return null;
    }

    private static void Write(string target, string source, string entryName)
    {
        if (!File.Exists(source)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var zipFile = new FileStream(target, FileMode.Create))
        using (var zip = new ZipArchive(zipFile, ZipArchiveMode.Create))
        {
            src.Seek(Math.Max(0, src.Length - MaxLogBytes), SeekOrigin.Begin);
            using Stream s = zip.CreateEntry(entryName, CompressionLevel.Optimal).Open();
            src.CopyTo(s);
        }
        Prune();
    }

    private static void Prune()
    {
        var files = new DirectoryInfo(Dir).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        long total = 0;
        for (int i = 0; i < files.Count; i++)
        {
            total += files[i].Length;
            if (i >= MaxFiles || total > MaxBytes)
            {
                try { files[i].Delete(); } catch { }
            }
        }
    }
}
