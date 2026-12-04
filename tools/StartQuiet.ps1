# Start a game instance without taking keyboard focus from what the person is doing (a game, a video...).
# The process starts minimized and inactive (SW_SHOWMINNOACTIVE); once its window exists it is shown in its
# normal place (windowPositionX/Y from tools/TestWindow.ps1) without activation (SW_SHOWNOACTIVATE).
# Dot-source, then: $p = Start-GameQuiet $exe $arguments $workDir ; ... Show-GameQuiet $p
# Messages are ASCII on purpose: PowerShell 5.1 misreads UTF-8 scripts without BOM.

if (-not ('RwmlwcQuiet' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class RwmlwcQuiet
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, int flags,
        IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);

    const int STARTF_USESHOWWINDOW = 1;
    const short SW_SHOWMINNOACTIVE = 7;
    public const int SW_SHOWNOACTIVATE = 4;

    public static int Start(string exe, string args, string dir)
    {
        STARTUPINFO si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = SW_SHOWMINNOACTIVE;
        PROCESS_INFORMATION pi;
        if (!CreateProcess(exe, "\"" + exe + "\" " + args, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, dir, ref si, out pi))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }

    // ---- focus guard: the game activates its own window on creation; give focus back at once ----

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, int flags, IntPtr extra);

    static IntPtr saved = IntPtr.Zero;
    public static int Restored;

    static string NameOf(IntPtr h)
    {
        int pid;
        GetWindowThreadProcessId(h, out pid);
        try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { return ""; }
    }

    /// Called often while test instances run: remembers the person's window, and if a test instance
    /// (RimWorld) took the foreground, hands it back to that window.
    public static void Guard()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        bool game = string.Equals(NameOf(fg), "RimWorld", StringComparison.OrdinalIgnoreCase);
        if (!game) { saved = fg; return; }
        if (saved == IntPtr.Zero || !IsWindow(saved)) return;
        // SetForegroundWindow works for a process that produced the last input: a bare Alt tap to the
        // foreground window (the test instance itself) gives us that right.
        keybd_event(0x12, 0, 0, IntPtr.Zero);
        keybd_event(0x12, 0, 2, IntPtr.Zero);
        if (SetForegroundWindow(saved)) Restored++;
    }
}
'@
}

# Poll the focus guard for $Seconds (use instead of Start-Sleep while test instances run).
# The guard is OFF by default (owner's request 2026-11-15): it handed focus back with Alt taps whenever the
# person clicked a test window, so the test windows could not be used at all. Turn it on with the user
# variable RWMLWC_TEST_FOCUS_GUARD=1. Without it this is a plain wait; test windows still start without focus.
function Test-FocusGuardOn {
    $v = [Environment]::GetEnvironmentVariable('RWMLWC_TEST_FOCUS_GUARD', 'User')
    if (-not $v) { $v = $env:RWMLWC_TEST_FOCUS_GUARD }
    return $v -eq '1'
}
function Wait-GuardingFocus([double]$Seconds) {
    $guard = Test-FocusGuardOn
    $until = (Get-Date).AddSeconds($Seconds)
    do { if ($guard) { [RwmlwcQuiet]::Guard() }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $until)
}

# A fullscreen game of the person minimizes on any focus loss, and a starting RimWorld takes focus for a moment.
# So test instances do not start while one of these processes runs (user variable RWMLWC_TEST_BLOCKERS,
# comma-separated process names; default: dota2). Returns the names found, empty when it is safe to start.
function Get-GameBlockers {
    $list = [Environment]::GetEnvironmentVariable('RWMLWC_TEST_BLOCKERS', 'User')
    if (-not $list) { $list = $env:RWMLWC_TEST_BLOCKERS }
    if (-not $list) { $list = 'dota2' }
    return @($list.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -and (Get-Process -Name $_ -ErrorAction SilentlyContinue) })
}

function Start-GameQuiet([string]$Exe, [string]$Arguments, [string]$WorkDir) {
    $id = [RwmlwcQuiet]::Start($Exe, $Arguments, $WorkDir)
    return Get-Process -Id $id
}

# Show the window (restored, not activated) once it exists. Waits up to $TimeoutSec; returns $true when shown.
function Show-GameQuiet($Process, [int]$TimeoutSec = 90) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline -and -not $Process.HasExited) {
        $Process.Refresh()
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
            Wait-GuardingFocus 2   # let the game finish creating the window first
            [void][RwmlwcQuiet]::ShowWindow($Process.MainWindowHandle, [RwmlwcQuiet]::SW_SHOWNOACTIVATE)
            return $true
        }
        Wait-GuardingFocus 0.5
    }
    return $false
}


# Журналы обычной игры (не тестовой копии) — в архив RWMLWC\logs до запуска тестовых копий: копии пишут в тот же
# Player.log, и журнал сессии игрока с десинком пропадал (04.12).
function Save-PlayerLogsBeforeTest([string]$Data) {
    $logs = Join-Path $Data 'Logs'
    $arch = Join-Path $Data 'RWMLWC\logs'
    foreach ($n in @('Player.log', 'Player-prev.log')) {
        $p = Join-Path $logs $n
        if (-not (Test-Path -LiteralPath $p)) { continue }
        try {
            $fs = [IO.File]::Open($p, 'Open', 'Read', 'ReadWrite, Delete')
            $sr = New-Object IO.StreamReader($fs)
            $head = @(); for ($i = 0; $i -lt 8; $i++) { $l = $sr.ReadLine(); if ($l -eq $null) { break }; $head += $l }
            $fs.Position = 0
            if (($head -join "`n") -match '-savedatafolder') { $sr.Dispose(); continue }   # журнал тестовой копии
            $stamp = (Get-Item -LiteralPath $p).LastWriteTime.ToString('yyyyMMdd-HHmmss')
            $m = [regex]::Match(($head -join "`n"), 'Started:\s+(\d{4})-(\d{2})-(\d{2}) (\d{2}):(\d{2}):(\d{2})')
            if ($m.Success) { $stamp = "$($m.Groups[1])$($m.Groups[2])$($m.Groups[3])-$($m.Groups[4])$($m.Groups[5])$($m.Groups[6])" }
            New-Item -ItemType Directory -Force -Path $arch | Out-Null
            $zip = Join-Path $arch "game-$stamp.zip"
            if (Test-Path -LiteralPath $zip) { $sr.Dispose(); continue }
            Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
            $out = [IO.File]::Open($zip, 'Create')
            $za = New-Object IO.Compression.ZipArchive($out, [IO.Compression.ZipArchiveMode]::Create)
            $entry = $za.CreateEntry('Player.log')
            $es = $entry.Open(); $fs.CopyTo($es); $es.Dispose(); $za.Dispose(); $out.Dispose(); $sr.Dispose()
            Write-Host "player log saved before the test: $zip"
        } catch { Write-Host "player log not saved: $($_.Exception.Message)" -ForegroundColor Yellow }
    }
}
