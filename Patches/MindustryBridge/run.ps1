<#
Starts the bridged pair on this machine, each server in its own window:

  .\Patches\MindustryBridge\run.ps1 [-MindustryDir C:\GitHub\mindustry] [-Map Fortress] [-Mode sandbox] [-Clients]

- Mindustry server with the horizon-bridge mod, hosting -Map in -Mode (sandbox, the creative mode, by default);
  it reads sprites from the desktop Mindustry.jar.
- SS14 server from this checkout's bin, connecting to it. It spawns its planets at round start (unless -NoPlanet), and
  the Grasslands planet becomes the Mindustry map, with Mindustry's waves on it.
- With -Clients, also both game clients (Mindustry joins via Play > Join game > localhost).

Both sides share a token kept in %LOCALAPPDATA%\HorizonBridge\token (made on first run). Build first with build.ps1.
#>
param(
    [string] $MindustryDir = 'C:\GitHub\mindustry',
    [string] $Map = 'Fortress',
    # Mindustry game mode: sandbox (creative: free building, endless resources), survival, attack or pvp.
    [ValidateSet('sandbox', 'survival', 'attack', 'pvp')]
    [string] $Mode = 'sandbox',
    [int] $Port = 6570,
    [switch] $Clients,
    # Don't spawn SS14's planets at round start: no planet map, only the rift.
    [switch] $NoPlanet
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$state = Join-Path $env:LOCALAPPDATA 'HorizonBridge'
$serverDir = Join-Path $state 'mindustry-server'
New-Item -ItemType Directory -Force (Join-Path $serverDir 'config\mods') | Out-Null

$serverJar = Join-Path $MindustryDir 'server\build\libs\server-release.jar'
$desktopJar = Join-Path $MindustryDir 'desktop\build\libs\Mindustry.jar'
$modJar = Join-Path $PSScriptRoot 'mindustry-mod\build\libs\horizon-bridge.jar'
$ss14 = Join-Path $repo 'bin\Content.Server\Content.Server.dll'
foreach ($f in $serverJar, $desktopJar, $modJar, $ss14) {
    if (-not (Test-Path $f)) { throw "Missing $f - run build.ps1 first." }
}

$java = if ($env:JAVA_HOME) { Join-Path $env:JAVA_HOME 'bin\java.exe' } else { (Get-Command java -ErrorAction SilentlyContinue).Source }
if (-not $java -or -not (Test-Path $java)) {
    $java = Get-ChildItem 'C:\Program Files\Eclipse Adoptium\jdk-17*\bin\java.exe' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $java) { throw 'No JDK 17 found.' }

$tokenFile = Join-Path $state 'token'
if (-not (Test-Path $tokenFile)) {
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    [IO.File]::WriteAllText($tokenFile, [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'))
}
$token = (Get-Content $tokenFile -Raw).Trim()

# The mod goes to the server and to the desktop client (it draws the SS14 side).
Copy-Item $modJar (Join-Path $serverDir 'config\mods') -Force
$clientMods = Join-Path $env:APPDATA 'Mindustry\mods'
New-Item -ItemType Directory -Force $clientMods | Out-Null
Copy-Item $modJar $clientMods -Force

# Mindustry server: the token and paths go through the environment; command-line arguments run as server commands.
$start = Join-Path $state 'start-mindustry.cmd'
@"
@echo off
title Mindustry server (horizon-bridge)
cd /d "$serverDir"
set HORIZON_BRIDGE_TOKEN=$token
set HORIZON_BRIDGE_PORT=$Port
set HORIZON_BRIDGE_MINDUSTRY_JAR=$desktopJar
"$java" -jar "$serverJar" host $Map $Mode
"@ | Set-Content -Encoding ASCII $start
Start-Process cmd.exe -ArgumentList '/k', "`"$start`""

Start-Process dotnet -WorkingDirectory (Split-Path $ss14) -ArgumentList @(
    'Content.Server.dll',
    '--cvar', 'mindustrybridge.enabled=true',
    '--cvar', "mindustrybridge.address=127.0.0.1:$Port",
    '--cvar', "mindustrybridge.token=$token",
    '--cvar', "game.spawn_roundstart_planets=$(if ($NoPlanet) { 'false' } else { 'true' })"
)

if ($Clients) {
    Start-Process dotnet -WorkingDirectory (Join-Path $repo 'bin\Content.Client') -ArgumentList 'Content.Client.dll', '--connect', '--connect-address', '127.0.0.1:1212'
    Start-Process $java -WorkingDirectory (Split-Path $desktopJar) -ArgumentList '-jar', "`"$desktopJar`""
}

Write-Host "Started. Mindustry server data: $serverDir"
if ($NoPlanet) {
    Write-Host 'In SS14 put a "MindustryRift" (spawn menu); in Mindustry build the "SS14 Rift" block. The rift opens around them.'
} else {
    Write-Host 'Start an SS14 round (lobby countdown, or "startround" in the SS14 server window): the Grasslands planet then becomes'
    Write-Host 'the Mindustry map. First wave in 3 min, then every 2 min; "runwave" in the Mindustry server window calls one now.'
}
