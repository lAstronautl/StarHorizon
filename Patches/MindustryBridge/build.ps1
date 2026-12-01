<#
Builds everything for the Mindustry bridge on Windows.

  .\Patches\MindustryBridge\build.ps1 [-MindustryDir C:\GitHub\mindustry] [-Skip Mindustry,Mod,Ss14]

1. Mindustry: the server (server-release.jar) and the desktop client (Mindustry.jar, whose sprite atlas the bridge
   reads), with Mindustry's own Gradle wrapper. Needs JDK 17 (JAVA_HOME or java on PATH).
2. The horizon-bridge mod jar, built with the same wrapper against that checkout.
3. SS14: installs the patch into this checkout (apply.sh, through Git Bash) if it isn't installed yet, then builds.

Outputs are listed at the end.
#>
param(
    [string] $MindustryDir = 'C:\GitHub\mindustry',
    [ValidateSet('Mindustry', 'Mod', 'Ss14')]
    [string[]] $Skip = @()
)

$ErrorActionPreference = 'Stop'
$patch = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $patch '..\..')).Path
$modDir = Join-Path $patch 'mindustry-mod'

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }

# Windows PowerShell turns a native program's stderr into errors, which Stop would make fatal; judge by exit code.
function Invoke-Checked([string] $exe, [string[]] $arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $exe @arguments 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

# --- checks ---
if (-not (Test-Path (Join-Path $MindustryDir 'gradlew.bat'))) {
    throw "No Mindustry checkout at $MindustryDir (gradlew.bat missing). Clone https://github.com/Anuken/Mindustry there first."
}

$java = if ($env:JAVA_HOME) { Join-Path $env:JAVA_HOME 'bin\java.exe' } else { (Get-Command java -ErrorAction SilentlyContinue).Source }
if (-not $java -or -not (Test-Path $java)) {
    throw 'No JDK found. Install JDK 17 (for example: winget install EclipseAdoptium.Temurin.17.JDK) and open a new terminal.'
}
$javaVersion = cmd /c "`"$java`" -version 2>&1" | Select-Object -First 1
Write-Host "Java: $javaVersion"

$gradlew = Join-Path $MindustryDir 'gradlew.bat'

# --- 1. Mindustry ---
if ($Skip -notcontains 'Mindustry') {
    Step 'Mindustry: server and desktop client'
    Push-Location $MindustryDir
    try { Invoke-Checked $gradlew @('server:dist', 'desktop:dist', '--console=plain') }
    finally { Pop-Location }
}

# --- 2. The mod ---
if ($Skip -notcontains 'Mod') {
    Step 'horizon-bridge mod'
    if (-not (Test-Path (Join-Path $MindustryDir 'core\build\libs\core-release.jar'))) {
        throw 'core-release.jar is missing: build Mindustry first (run without -Skip Mindustry).'
    }
    Invoke-Checked $gradlew @('-p', $modDir, 'jar', "-PmindustryDir=$MindustryDir", '--console=plain')
}

# --- 3. SS14 ---
if ($Skip -notcontains 'Ss14') {
    Step 'SS14: patch and build'
    if (-not (Test-Path (Join-Path $repo '.mindustry-bridge-installed'))) {
        $bash = @(
            (Get-Command bash -ErrorAction SilentlyContinue).Source,
            'C:\Program Files\Git\bin\bash.exe'
        ) | Where-Object { $_ -and (Test-Path $_) -and $_ -notlike '*\System32\*' } | Select-Object -First 1
        if (-not $bash) { throw 'Git Bash not found; it runs apply.sh.' }
        Push-Location $repo
        try { Invoke-Checked $bash @('Patches/MindustryBridge/apply.sh', '.') }
        finally { Pop-Location }
    }
    else {
        Write-Host 'Patch already installed (.mindustry-bridge-installed); building.'
    }
    Push-Location $repo
    try {
        Invoke-Checked 'git' @('submodule', 'update', '--init', '--recursive')
        Invoke-Checked 'dotnet' @('build', '-c', 'Debug', '--nologo', '-v', 'q')
    }
    finally { Pop-Location }
}

# --- results ---
Step 'Done'
@(
    (Join-Path $MindustryDir 'server\build\libs\server-release.jar'),
    (Join-Path $MindustryDir 'desktop\build\libs\Mindustry.jar'),
    (Join-Path $modDir 'build\libs\horizon-bridge.jar'),
    (Join-Path $repo 'bin\Content.Server\Content.Server.dll'),
    (Join-Path $repo 'bin\Content.Client\Content.Client.dll')
) | ForEach-Object { '{0}  {1}' -f $(if (Test-Path $_) { 'ok     ' } else { 'missing' }), $_ }
