# Replay a recorded session segment (RWMLWC/replays/*.rwr) on this machine, without a server.
#
#   powershell -ExecutionPolicy Bypass -File tools\run-replay.ps1 -Replay <file.rwr> [-Compare <other player's .rwr>]
#              [-TraceFrom T1 -TraceTo T2] [-Vanilla] [-Name replay]
#
# The game starts with its own data folder, loads the base snapshot of the segment and feeds the recorded server
# messages through the normal session code. Hashes are compared with the recorded ones (own and, with -Compare,
# the other player's). -TraceFrom/-TraceTo record a Rand stack trace for those ticks (slow, replay only).
# The mod list is the one of your normal game (it must match the session's); -Vanilla = core + DLC + Harmony + RWMLWC.
# Result: <data>\RWMLWC\replay-result.txt in %LOCALAPPDATA%\RWMLWC-test\<Name>.
# Messages are ASCII on purpose: PowerShell 5.1 misreads UTF-8 scripts without BOM.

param(
    [Parameter(Mandatory = $true)][string]$Replay,
    [string]$Compare = '',
    [int]$TraceFrom = -1,
    [int]$TraceTo = -1,
    [switch]$Vanilla,
    [string]$Name = 'replay',
    [int]$TimeoutMin = 15,
    [string]$ModsConfig = '',   # ModsConfig.xml of the session's mod pack instead of the normal game's list
    [string[]]$ExtraArm = @()   # test keys of the recorded run that change the simulation, e.g. gizmoscan=1 (its build runs in ticks)
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestWindow.ps1')
. (Join-Path $PSScriptRoot 'StartQuiet.ps1')
$game = [Environment]::GetEnvironmentVariable('RIMWORLD_DIR', 'User')
$exe = Join-Path $game 'RimWorld.exe'
$data = Join-Path $env:USERPROFILE 'AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios'
Save-PlayerLogsBeforeTest $data
$dir = Join-Path $env:LOCALAPPDATA "RWMLWC-test\$Name"
if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $dir 'RWMLWC') | Out-Null
Copy-Item (Join-Path $data 'Config') (Join-Path $dir 'Config') -Recurse
$mc = Join-Path $dir 'Config\ModsConfig.xml'
if ($ModsConfig) { Copy-Item -LiteralPath $ModsConfig -Destination $mc -Force }
$xml = [xml](Get-Content -LiteralPath $mc -Raw -Encoding UTF8)
$gv = (Get-Content (Join-Path $game 'Version.txt') | Select-Object -First 1)
$xml.ModsConfigData.SelectSingleNode('version').InnerText = $gv.Trim()
if ($Vanilla) {
    $active = $xml.ModsConfigData.activeMods
    foreach ($li in @($active.li)) {
        if ($li -notmatch '^(brrainz\.harmony|ludeon\.rimworld(\..+)?)$') {
            foreach ($n in @($active.SelectNodes('li') | Where-Object { $_.InnerText -eq $li })) { [void]$active.RemoveChild($n) }
        }
    }
    $add = $xml.CreateElement('li'); $add.InnerText = 'mikisnikirs.rwmlwc'; [void]$active.AppendChild($add)
}
$xml.Save($mc)
$pf = Join-Path $dir 'Config\Prefs.xml'
$px = [xml](Get-Content -LiteralPath $pf -Raw -Encoding UTF8)
foreach ($kv in @(@('runInBackground', 'True'), @('volumeMaster', '0'))) {
    $n = $px.PrefsData.SelectSingleNode($kv[0])
    if (-not $n) { $n = $px.CreateElement($kv[0]); [void]$px.PrefsData.AppendChild($n) }
    $n.InnerText = $kv[1]
}
$px.Save($pf)
Set-TestWindow $pf 0
$lines = @("replay=$((Resolve-Path $Replay).Path)", 'replayquit=1')
if ($Compare) { $lines += "replaycompare=$((Resolve-Path $Compare).Path)" }
if ($TraceFrom -ge 0 -and $TraceTo -gt $TraceFrom) { $lines += "replaytrace=$TraceFrom-$TraceTo" }
[IO.File]::WriteAllLines((Join-Path $dir 'RWMLWC\replay.txt'), $lines)
# Not into arm-determinism-run.txt: that file starts the test automation (HashRecorder resets map Rand).
$extra = @($ExtraArm | ForEach-Object { $_ -split "," } | Where-Object { $_ })
if ($extra.Count -gt 0) { [IO.File]::AppendAllLines((Join-Path $dir 'RWMLWC\replay.txt'), [string[]]$extra) }
$result = Join-Path $dir 'RWMLWC\replay-result.txt'
$p = Start-GameQuiet $exe "-savedatafolder=$dir" $game
[void](Show-GameQuiet $p)
$deadline = (Get-Date).AddMinutes($TimeoutMin)
while ((Get-Date) -lt $deadline -and -not $p.HasExited -and -not (Test-Path $result)) { Start-Sleep 2 }
Start-Sleep 3
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
if (Test-Path $result) { Write-Host "DONE. Result: $result" } else { Write-Host "FAILED: no result (see Player.log)" -ForegroundColor Red; exit 1 }
