# Live check of a Game scene that starts from a READING, in YOUR OWN Rigbay instance (own --data folder, --allow-multi, never the owner's Rigbay).
#
#   tools\build.ps1                      (the app and the demo modules; this script needs tools\out\app and tools\out\modules-test)
#   dotnet build modules\scenes\src\Rigbay.Scenes -c Release -m:2 -nodeReuse:false
#   powershell -ExecutionPolicy Bypass -File modules\scenes\tools\live-check-reading.ps1
#
# What it does:
#   1. lays out a scratch modules folder: demo-plan-target (it changes a number in its own memory, nothing else), this module, and scenes-drive
#      (modules\scenes\tools\drive: TEST ONLY, publishes the made-up reading scenes-drive.streaming from a file that this script writes);
#   2. seeds one scene: "while scenes-drive.streaming is at or above 1"; steps: demo-plan-target set 5 (undo recorded) and mark on (undo: mark off);
#   3. starts the app elevated with --allow-multi, its own --data, a window script that presses Approve (the harness answers the host's plan question) and takes shots;
#   4. drives the reading by writing the file: none (no publisher), 0, 1, a 0 inside the grace, 0 for good, 1 and then silence (no data), and reads the app's log;
#   5. restart adoption both ways: the app is stopped (elevated Stop-Process of OUR instance only) while the scene runs and started again with the reading still 1
#      (the run is adopted) and with the reading 0 (the run is ended).
# No real module verb is used (no XTU, Steam, tunnel, PredatorSense, power rules or Sunshine), nothing here touches hardware, nothing talks to the owner's Rigbay, no real-screen
# capture (the shots are of the instance's own window: --shot-mode rtb).
param(
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$tools = Join-Path $repo 'tools'
if (-not $OutDir) { $OutDir = Join-Path $tools 'out\live-scenes-reading' }
$data = Join-Path $OutDir 'data'
$mods = Join-Path $OutDir 'modules'
$shots = Join-Path $OutDir 'shots'
$report = Join-Path $OutDir 'report.txt'
$build = Join-Path $repo 'modules\scenes\src\Rigbay.Scenes\bin\Release\net8.0'
$target = Join-Path $tools 'out\modules-test\demo-plan-target'
$driveProject = Join-Path $repo 'modules\scenes\tools\drive'
$drive = Join-Path $mods 'scenes-drive'
$driveFile = Join-Path $drive 'drive.txt'
$log = Join-Path $data 'logs\rigbay.log'

foreach ($p in @((Join-Path $tools 'out\app\Rigbay.App.exe'), (Join-Path $build 'Rigbay.Scenes.dll'), (Join-Path $target 'module.json'))) { if (-not (Test-Path $p)) { throw "missing: $p (see the header of this script)" } }

# --- scratch folders (the host keeps approved plans in an admin-only folder inside --data, so it is removed by the elevated helper)
if (Test-Path $data) { & (Join-Path $tools 'remove-elevated.ps1') $data | Out-Null }
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force $data, $mods, $shots, $drive | Out-Null
Copy-Item $target (Join-Path $mods 'demo-plan-target') -Recurse
$sc = Join-Path $mods 'scenes'
New-Item -ItemType Directory -Force $sc | Out-Null
Copy-Item (Join-Path $build 'Rigbay.Scenes.dll'), (Join-Path $build 'module.json') $sc
Copy-Item (Join-Path $build 'lang') $sc -Recurse
Get-ChildItem $build -Filter 'icon*.svg' | Copy-Item -Destination $sc
& dotnet build (Join-Path $driveProject 'Rigbay.Scenes.Drive.csproj') -c Release -o $drive -v q --nologo -m:2 -nodeReuse:false
if ($LASTEXITCODE -ne 0) { throw 'the drive module did not build' }
Get-ChildItem $drive -Filter 'Rigbay.Abstractions.*' | Remove-Item -Force
Get-ChildItem $drive -Filter '*.pdb' | Remove-Item -Force
Copy-Item (Join-Path $driveProject 'module.json') (Join-Path $drive 'module.json') -Force
dotnet build-server shutdown | Out-Null

# --- the seed: one reading scene, switched on, not approved
$settingsDir = Join-Path $data 'modules\scenes'
New-Item -ItemType Directory -Force $settingsDir | Out-Null
$seed = @'
{ "version": 1, "data": { "scenes": [ {
  "id": "scene-live-r", "name": "While streaming", "enabled": true, "trigger": "reading", "metric": "scenes-drive.streaming", "compare": "above", "value": 1,
  "steps": [
    { "module": "demo-plan-target", "verb": "set", "args": [ "5" ], "undo": "recorded" },
    { "module": "demo-plan-target", "verb": "mark", "args": [ "on" ], "undo": "fixed", "undoModule": "demo-plan-target", "undoVerb": "mark", "undoArgs": [ "off" ] }
  ] } ] } }
'@
[System.IO.File]::WriteAllText((Join-Path $settingsDir 'settings.json'), $seed, (New-Object System.Text.UTF8Encoding($false)))

# --- helpers
function Start-App([string]$script, [string]$shotName, [int]$exitAfter) {
    $extra = @('--allow-multi', '--script', $script, '--shot', (Join-Path $shots $shotName), '--shot-mode', 'rtb', '--size', '1240x1500', '--theme', 'dark', '--exit-after', "$exitAfter")
    $out = & (Join-Path $tools 'run-elevated.ps1') -Data $data -Modules $mods @extra
    Write-Host "$out"
    if ("$out" -match 'pid (\d+)') { return [int]$Matches[1] }
    throw "could not start the app: $out"
}
function Stop-OurApp([int]$appPid) {
    # an elevated process cannot be stopped from a normal shell; this stops only the pid of OUR instance (never stop-elevated.ps1: it ends every Rigbay.App, the owner's too)
    Start-Process powershell -Verb RunAs -WindowStyle Hidden -Wait -ArgumentList '-NoProfile', '-Command', "Stop-Process -Id $appPid -Force -ErrorAction SilentlyContinue"
}
function Log-Count { if (Test-Path $log) { return @(Get-Content $log -Encoding utf8).Count } return 0 }
function Wait-Log([string]$pattern, [int]$seconds, [int]$after = 0) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        if (Test-Path $log) {
            $lines = @(Get-Content $log -Encoding utf8)
            if ($lines.Count -gt $after -and (@($lines[$after..($lines.Count - 1)] | Where-Object { $_ -match $pattern }).Count -gt 0)) { return $true }
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}
function Count-Log([string]$pattern, [int]$after = 0) {
    if (-not (Test-Path $log)) { return 0 }
    $lines = @(Get-Content $log -Encoding utf8)
    if ($lines.Count -le $after) { return 0 }
    return @($lines[$after..($lines.Count - 1)] | Where-Object { $_ -match $pattern }).Count
}
function Set-Drive([string]$text) {
    if ($text -eq 'none') { Remove-Item $driveFile -Force -ErrorAction SilentlyContinue } else { [System.IO.File]::WriteAllText($driveFile, $text) }
    "{0:HH:mm:ss} drive.txt = {1}" -f (Get-Date), $text
}
$result = [ordered]@{}
$timeline = New-Object System.Collections.Generic.List[string]
function Mark([string]$what) { $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $what; $timeline.Add($line); Write-Host $line }

# --- phase 1: approval, no data, start, a flap inside the grace, end after the grace, no data ends a run
$script1 = 'enable:demo-plan-target;enable:scenes-drive;enable:scenes;page:scenes;wait:2500;expand-all;wait:800;shot:a-needs-approval;approve:true;invoke:Approve;wait:2500;shot:b-approved'
1..16 | ForEach-Object { $script1 += (';wait:15000;shot:t{0:00}' -f $_) }
Set-Drive 'none' | Out-Null
$app1 = Start-App $script1 'live.png' 330000
$result.first = if (Wait-Log 'Rigbay host' 60) { (Get-Content $log -TotalCount 1 -Encoding utf8) } else { 'NO LOG' }
$result.approved = Wait-Log 'scenes: scene-live-r: approval answer Approved' 90
Mark ("approved = {0}" -f $result.approved)
if ($result.approved) {
    # no publisher: the reading is withdrawn; the page says "No data from scenes-drive.streaming"
    Start-Sleep -Seconds 14
    Mark ('no publisher for 14 s: starts = {0}' -f (Count-Log 'scene-live-r started'))
    $mark = Log-Count
    Mark (Set-Drive '0')
    Start-Sleep -Seconds 14
    $result.zero_no_start = (Count-Log 'scene-live-r started' $mark) -eq 0
    $mark = Log-Count
    Mark (Set-Drive '1')
    $result.started = Wait-Log 'scenes: scene-live-r started for scenes-drive.streaming' 40 $mark
    Mark ("started = {0}" -f $result.started)
    Start-Sleep -Seconds 10
    # a flap inside the grace: 1 -> 0 for 4 s -> 1 keeps the run
    $mark = Log-Count
    Mark (Set-Drive '0')
    Start-Sleep -Seconds 4
    Mark (Set-Drive '1')
    Start-Sleep -Seconds 22
    $result.flap_one_run = ((Count-Log 'scene-live-r ended' $mark) -eq 0) -and ((Count-Log 'scene-live-r started' $mark) -eq 0)
    Mark ("flap kept one run = {0}" -f $result.flap_one_run)
    # 0 for good: put back after the grace
    $mark = Log-Count
    $t0 = Get-Date
    Mark (Set-Drive '0')
    $result.ended = Wait-Log 'scenes: scene-live-r ended' 60 $mark
    $result.ended_after_s = [int]((Get-Date) - $t0).TotalSeconds
    Mark ("ended = {0} after {1} s" -f $result.ended, $result.ended_after_s)
    Start-Sleep -Seconds 3
    # 1 again, then the publisher goes silent: its last value gets old, "no data", the run ends after the grace
    $mark = Log-Count
    Mark (Set-Drive '1')
    $result.started_again = Wait-Log 'scenes: scene-live-r started for scenes-drive.streaming' 40 $mark
    Start-Sleep -Seconds 8
    $mark = Log-Count
    $t0 = Get-Date
    Mark (Set-Drive 'silent')
    $result.ended_by_no_data = Wait-Log 'scenes: scene-live-r ended' 90 $mark
    $result.ended_by_no_data_after_s = [int]((Get-Date) - $t0).TotalSeconds
    Mark ("ended by no data = {0} after {1} s" -f $result.ended_by_no_data, $result.ended_by_no_data_after_s)
}

# --- phase 2: Rigbay restarted while the scene runs, the reading still holds -> adopted, then ended with the reading
if ($result.ended_by_no_data) {
    Stop-OurApp $app1
    Start-Sleep -Seconds 3
    Mark (Set-Drive '1')
    $mark = Log-Count
    $app2 = Start-App 'enable:demo-plan-target;enable:scenes-drive;enable:scenes;page:scenes;wait:3000;expand-all;wait:1000;shot:g-approved-again;wait:60000' 'restart.png' 100000
    $result.second_started = Wait-Log 'scenes: scene-live-r started for scenes-drive.streaming' 60 $mark
    Mark ("second instance started the scene = {0}" -f $result.second_started)
    Start-Sleep -Seconds 4
    $mark = Log-Count
    Stop-OurApp $app2                                  # Rigbay ends while the scene runs, the reading stays 1
    Start-Sleep -Seconds 3
    $app3 = Start-App 'enable:demo-plan-target;enable:scenes-drive;enable:scenes;page:scenes;wait:6000;expand-all;wait:1000;shot:h-adopted;wait:40000' 'restart2.png' 90000
    $result.interrupted_notice = Wait-Log 'were open when Rigbay ended' 60 $mark
    $result.adopted = Wait-Log 'scenes: scene-live-r: adopted run' 60 $mark
    Mark ("adopted = {0}" -f $result.adopted)
    Start-Sleep -Seconds 6
    $mark = Log-Count
    Mark (Set-Drive '0')
    $result.adopted_ended = Wait-Log 'scenes: scene-live-r ended' 60 $mark
    Mark ("adopted run ended with the reading = {0}" -f $result.adopted_ended)
    Start-Sleep -Seconds 3

    # --- phase 3: Rigbay restarted while the scene runs, and by then the reading is 0 -> the run is ended at the first fresh value
    $mark = Log-Count
    Mark (Set-Drive '1')
    $result.third_started = Wait-Log 'scenes: scene-live-r started for scenes-drive.streaming' 40 $mark
    Start-Sleep -Seconds 3
    Stop-OurApp $app3
    Start-Sleep -Seconds 3
    Mark (Set-Drive '0')
    $mark = Log-Count
    $app4 = Start-App 'enable:demo-plan-target;enable:scenes-drive;enable:scenes;page:scenes;wait:3000;expand-all;wait:1000;shot:i-ended;wait:30000' 'restart3.png' 60000
    $result.not_adopted_ended = Wait-Log 'scenes: scene-live-r ended \(the reading did not hold' 60 $mark
    $result.not_adopted_adopted = (Count-Log 'scenes: scene-live-r: adopted run' $mark) -gt 0
    Mark ("restart with the reading 0: ended = {0}, adopted = {1}" -f $result.not_adopted_ended, $result.not_adopted_adopted)
    Start-Sleep -Seconds 4
    Stop-OurApp $app4
}

Start-Sleep -Seconds 2
Stop-OurApp $app1
$result.demand_background_lines = Count-Log 'drive: published .*\(Background'
$result.demand_fast_lines = Count-Log 'drive: published .*\(Fast'

# --- the report
$lines = @()
$lines += 'live check of a Game scene that starts from a reading'
$lines += ($result.GetEnumerator() | ForEach-Object { '{0} = {1}' -f $_.Key, $_.Value })
$lines += ''
$lines += 'timeline of the driver:'
$lines += $timeline
$lines += ''
$lines += 'log lines about scenes and plans (the drive module'+"'"+'s per-reading lines left out):'
if (Test-Path $log) { $lines += Get-Content $log -Encoding utf8 | Where-Object { ($_ -match ' scenes |INFO  plans|WARN  plans| notice |notification sent|tray balloon|run [0-9a-f]{6,}|demo-plan-target plan step|drive: no file') -and ($_ -notmatch 'drive: published') } }
$lines += ''
$lines += 'a few of the drive module'+"'"+'s lines (the demand it saw: Background means SubscribeBackground, Fast would mean a Subscribe):'
if (Test-Path $log) { $lines += (Get-Content $log -Encoding utf8 | Where-Object { $_ -match 'drive: published' } | Select-Object -First 3) }
$lines += ''
$lines += 'shots:'
$lines += Get-ChildItem $shots -Filter *.png | ForEach-Object { '{0} {1} bytes' -f $_.FullName, $_.Length }
$lines | Set-Content -Path $report -Encoding utf8
$lines
