# Live check of the Game streaming module in YOUR OWN Rigbay instance (own --data folder, --allow-multi, never the owner's Rigbay), against the real Sunshine of this PC, READ ONLY.
#
#   tools\build.ps1 -SkipDemo                         (the app: tools\out\app)
#   dotnet build modules\sunshine\src\Rigbay.Sunshine -c Release
#   powershell -ExecutionPolicy Bypass -File modules\sunshine\tools\live-check.ps1
#
# What it does:
#   1. lays out a scratch modules folder with this module only, and a scratch data folder (no password is stored: nothing authenticated is ever sent);
#   2. runs the unit-test project's two LiveFacts elevated (RIGBAY_SUNSHINE_LIVE=1): the probe, an unauthenticated GET to the real web port with the certificate pinned
#      (answer 401), the same GET with another certificate (refused), and the module's status and metrics from the real service and log;
#   3. starts the app elevated with --allow-multi, its own --data and a window script: the module page and the status verb, with shots of the instance's own window;
#   4. stops our app (only its pid) and writes a report.
# It NEVER starts, stops or configures SunshineService, changes its start type, posts to its web interface, restarts it, pairs, unpairs or closes an app. No real-screen
# capture: the shots are of the instance's own window (--shot-mode rtb).
param(
    [string]$OutDir,
    [int]$ExitAfterMs = 45000
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$tools = Join-Path $repo 'tools'
if (-not $OutDir) { $OutDir = Join-Path $tools 'out\live-sunshine' }
$data = Join-Path $OutDir 'data'
$mods = Join-Path $OutDir 'modules'
$shots = Join-Path $OutDir 'shots'
$report = Join-Path $OutDir 'report.txt'
$unit = Join-Path $OutDir 'unit-live.txt'
$build = Join-Path $repo 'modules\sunshine\src\Rigbay.Sunshine\bin\Release\net8.0'
$log = Join-Path $data 'logs\rigbay.log'
foreach ($p in @((Join-Path $tools 'out\app\Rigbay.App.exe'), (Join-Path $build 'Rigbay.Sunshine.dll'))) { if (-not (Test-Path $p)) { throw "missing: $p (see the header of this script)" } }

if (Test-Path $data) { & (Join-Path $tools 'remove-elevated.ps1') $data | Out-Null }
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force $data, $mods, $shots | Out-Null
$sun = Join-Path $mods 'sunshine'
New-Item -ItemType Directory -Force $sun | Out-Null
Copy-Item (Join-Path $build 'Rigbay.Sunshine.dll'), (Join-Path $build 'module.json') $sun
Copy-Item (Join-Path $build 'lang') $sun -Recurse
Get-ChildItem $build -Filter 'icon*.svg' | Copy-Item -Destination $sun

$before = (& sc.exe query SunshineService | Out-String) -replace '\s+', ' '
$beforeCfg = (& sc.exe qc SunshineService | Select-String 'START_TYPE' | Out-String).Trim()

# --- 2. the unit project's live facts, elevated (Sunshine's certificate file is readable by administrators only)
$testDll = Join-Path $repo 'modules\sunshine\tests\Rigbay.Sunshine.Tests\bin\Release\net8.0\Rigbay.Sunshine.Tests.dll'
if (Test-Path $testDll) {
    $cmd = "`$env:RIGBAY_SUNSHINE_LIVE='1'; `$env:RIGBAY_SUNSHINE_LIVE_OUT='$unit'; Set-Location '$repo'; dotnet test '$testDll' --nologo --filter 'FullyQualifiedName~LiveTests' *> '$OutDir\unit-live-run.txt'"
    Start-Process powershell -Verb RunAs -WindowStyle Hidden -Wait -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cmd
}

# --- 3. the app
function Stop-OurApp([int]$appPid) {
    # an elevated process cannot be stopped from a normal shell; this stops only the pid of OUR instance (never stop-elevated.ps1: it ends every Rigbay.App, the owner's too)
    Start-Process powershell -Verb RunAs -WindowStyle Hidden -Wait -ArgumentList '-NoProfile', '-Command', "Stop-Process -Id $appPid -Force -ErrorAction SilentlyContinue"
}
$script = 'enable:sunshine;page:sunshine;wait:4000;expand-all;wait:1500;shot:a-page;cmd:sunshine status;wait:1500;scroll:900;wait:800;shot:b-lower;scroll:99999;wait:800;shot:c-bottom;lang:vi;wait:1500;scroll:0;wait:800;shot:d-vi'
$extra = @('--allow-multi', '--script', $script, '--shot', (Join-Path $shots 'live.png'), '--shot-mode', 'rtb', '--size', '1240x1500', '--theme', 'dark', '--exit-after', "$ExitAfterMs")
$out = & (Join-Path $tools 'run-elevated.ps1') -Data $data -Modules $mods @extra
Write-Host "$out"
$appPid = if ("$out" -match 'pid (\d+)') { [int]$Matches[1] } else { throw "could not start the app: $out" }
$until = (Get-Date).AddMilliseconds($ExitAfterMs + 25000)
while ((Get-Date) -lt $until -and (Get-Process -Id $appPid -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
if (Get-Process -Id $appPid -ErrorAction SilentlyContinue) { Stop-OurApp $appPid }

$after = (& sc.exe query SunshineService | Out-String) -replace '\s+', ' '
$afterCfg = (& sc.exe qc SunshineService | Select-String 'START_TYPE' | Out-String).Trim()

# --- 4. the report
$lines = @()
$lines += 'live check of the Game streaming module (read only)'
$lines += "service before: $before"
$lines += "service after:  $after"
$lines += "start type before: $beforeCfg"
$lines += "start type after:  $afterCfg"
$lines += "service unchanged: $($before -eq $after -and $beforeCfg -eq $afterCfg)"
$lines += ''
$lines += 'unit project live facts:'
if (Test-Path $unit) { $lines += Get-Content $unit -Encoding utf8 } else { $lines += '(did not run)' }
$lines += ''
$lines += 'log lines about the module and the verb:'
if (Test-Path $log) { $lines += Get-Content $log -Encoding utf8 | Where-Object { $_ -match 'sunshine|Sunshine|WARN|ERROR' } }
$lines += ''
$lines += 'shots:'
$lines += Get-ChildItem $shots -Filter *.png | ForEach-Object { '{0} {1} bytes' -f $_.FullName, $_.Length }
$lines | Set-Content -Path $report -Encoding utf8
$lines
