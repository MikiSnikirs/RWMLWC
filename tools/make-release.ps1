# Сборка архивов релиза: мод (клиент собирается только здесь — нужны файлы игры) и выделенный сервер (win-x64, linux-x64).
# Запуск: powershell -File tools/make-release.ps1 [-Out <папка>]
# Пути сборки в DLL заменяются на /_/ (ContinuousIntegrationBuild), .pdb в архивы не кладутся: в них пути этой машины.
param([string]$Out = "")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ($Out -eq "") { $Out = Join-Path $root "out/release" }
$version = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$protocol = (Select-String -Path (Join-Path $root "Source/Shared/ProtocolInfo.cs") -Pattern "ProtocolVersion\s*=\s*(\d+)").Matches[0].Groups[1].Value
Write-Host "RWMLWC $version, протокол v$protocol"
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
$stage = Join-Path $Out "stage"
$ci = @("-c", "Release", "-p:ContinuousIntegrationBuild=true", "-p:Deterministic=true", "-nologo", "-v:q")

# Мод: копия папки Mod без собранных сборок, затем сборки клиента в 1.7/Assemblies (без .pdb).
$mod = Join-Path $stage "RWMLWC"
New-Item -ItemType Directory -Force $mod | Out-Null
foreach ($item in @("About", "Textures", "LoadFolders.xml", "ModRatings.tsv")) { Copy-Item -Recurse (Join-Path $root "Mod/$item") $mod }
New-Item -ItemType Directory -Force (Join-Path $mod "1.7") | Out-Null
Copy-Item -Recurse (Join-Path $root "Mod/1.7/Defs") (Join-Path $mod "1.7")
$asm = Join-Path $mod "1.7/Assemblies"
$build = Join-Path $Out "build-client/"
dotnet build (Join-Path $root "Source/Client/RWMLWC.Client.csproj") @ci "-p:OutputPath=$build"
if ($LASTEXITCODE -ne 0) { throw "сборка клиента" }
dotnet build (Join-Path $root "Source/MpBridge/MpBridge.csproj") @ci "-p:OutputPath=$build"
if ($LASTEXITCODE -ne 0) { throw "сборка MpBridge" }
New-Item -ItemType Directory -Force $asm | Out-Null
foreach ($dll in @("RWMLWC.dll", "RWMLWC.Shared.dll", "RWMLWC.Net.dll", "RWMLWC.ServerCore.dll", "Multiplayer.dll", "0MultiplayerAPI.dll")) {
    Copy-Item (Join-Path $build $dll) $asm
}
Compress-Archive -Path $mod -DestinationPath (Join-Path $Out "RWMLWC-mod-$version.zip")

# Выделенный сервер, self-contained (.NET ставить не нужно).
foreach ($rid in @("win-x64", "linux-x64")) {
    $srv = Join-Path $stage "rwmlwc-server-$rid"
    dotnet publish (Join-Path $root "Source/Server/RWMLWC.Server.csproj") @ci -r $rid --self-contained true -p:DebugType=none -o $srv
    if ($LASTEXITCODE -ne 0) { throw "сборка сервера $rid" }
    Get-ChildItem $srv -Filter *.pdb | Remove-Item
    Copy-Item (Join-Path $root "docs/DEDICATED_SERVER.md") (Join-Path $srv "README-server.md")
    Compress-Archive -Path (Join-Path $srv "*") -DestinationPath (Join-Path $Out "rwmlwc-server-$rid-$version.zip")
}
Get-ChildItem $Out -Filter *.zip | ForEach-Object { "{0}  {1:N1} МБ" -f $_.Name, ($_.Length / 1MB) }
