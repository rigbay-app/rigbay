<#
.SYNOPSIS
  Tests install.ps1 and uninstall.ps1 of an extracted release zip in SCRATCH folders. Run it elevated
  (tools\e2e\invoke-elevated.ps1 -File tools\test-installer.ps1 -Arguments '-ZipDir','<extracted folder>').

.DESCRIPTION
  Everything goes to <Work>\... and to test-named objects: -Root, -DataRoot, -ShortcutDir, -UninstallKeyRoot HKCU:\Software\<test>,
  -TaskName <test name>, and -UserDataDir for the uninstall script (so -RemoveData cannot reach %LOCALAPPDATA%\Rigbay).
  It never uses C:\Program Files\Rigbay, C:\ProgramData\Rigbay, the task "Rigbay", the real Start menu or the real Uninstall key.
  Steps (docs/RELEASING.md, section 11.3): -WhatIf changes nothing; install; the exe's version; admin-only modules folder; the task
  XML equals the one the app writes itself; upgrade over a running instance (the installer has to quit it) keeping modules and
  settings; uninstall -WhatIf; uninstall keeps modules and settings; reinstall; -RemoveData; a non-empty foreign folder is refused
  by both scripts; rigbay.exe is installed next to the app and -AddToPath adds the program folder to a scratch Environment key
  (-PathKey HKCU:\Software\Rigbay-test-<guid>\Environment, removed at the end) and uninstall removes only what install added;
  both scripts started from a NON-elevated shell open an elevated one (-NoPause) and rigbay.exe then runs from that normal
  shell without UAC - that last part is run by the caller's normal shell when -Unelevated is passed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ZipDir,
    [string]$Work,
    [switch]$Unelevated,   # run only the non-elevated part (start this one from a normal shell)
    [switch]$NoRunningInstance   # elevated part without sections 4 and 5's started copy: install.ps1 and uninstall.ps1 then never run --uninstall-cleanup, which talks to the pipe of whichever Rigbay owns it (the owner's, if it runs)
)
$ErrorActionPreference = 'Continue'   # schtasks.exe and the scripts under test write to stderr on purpose
$ZipDir = (Resolve-Path $ZipDir).Path
if (-not $Work) { $Work = Join-Path $PSScriptRoot 'out\installer-test' }
$tag = 'RigbayTest' + ([Guid]::NewGuid().ToString('N').Substring(0, 6))
$passed = 0; $failed = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:passed++; Write-Host "PASS $name" } else { $script:failed++; Write-Host "FAIL $name :: $detail" -ForegroundColor Red }
}
function Section($t) { Write-Host ''; Write-Host "== $t" }
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($Unelevated -and $isAdmin) { throw '-Unelevated must be started from a normal (not elevated) shell' }
if (-not $Unelevated -and -not $isAdmin) { throw 'run this elevated (tools\e2e\invoke-elevated.ps1), or pass -Unelevated for the non-elevated part' }

# the real things that must not change
function RealState {
    $task = (& schtasks.exe /query /tn Rigbay 2>&1 | Out-String); $global:LASTEXITCODE = 0
    [pscustomobject]@{
        ProgramFiles = (Test-Path (Join-Path $env:ProgramFiles 'Rigbay'))
        ProgramData  = (Test-Path (Join-Path $env:ProgramData 'Rigbay'))
        Task         = ($task -notmatch 'ERROR')
        StartMenu    = (Test-Path (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Rigbay.lnk'))
        UninstallKey = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Rigbay')
        Running      = @(Get-Process Rigbay.App -ErrorAction SilentlyContinue).Count
    } | ConvertTo-Json -Compress
}
$realBefore = RealState
Write-Host "real state before: $realBefore"

if (-not $Unelevated) {
    $psExe = (Get-Process -Id $PID).Path
    function Case([string]$name) {   # fresh scratch names per case
        $c = @{}
        $c.Root = Join-Path $Work "$name\Program Files\Rigbay"
        $c.Data = Join-Path $Work "$name\ProgramData\Rigbay"
        $c.Menu = Join-Path $Work "$name\Menu"
        $c.User = Join-Path $Work "$name\LocalAppData\Rigbay"
        $c.Key = "HKCU:\Software\$tag-$name"
        $c.Task = "$tag-$name"
        New-Item -ItemType Directory -Force $c.Menu | Out-Null
        $c.Args = @('-Root', $c.Root, '-DataRoot', $c.Data, '-ShortcutDir', $c.Menu, '-UninstallKeyRoot', $c.Key, '-TaskName', $c.Task)
        $c
    }
    function Install($c, [string[]]$extra = @()) { $o = & $psExe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ZipDir 'install.ps1') @($c.Args) -NoPause @extra *>&1 | Out-String; [pscustomobject]@{ Code = $LASTEXITCODE; Out = $o } }
    function Uninstall($c, [string[]]$extra = @()) { $o = & $psExe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ZipDir 'uninstall.ps1') -Root $c.Root -DataRoot $c.Data -UserDataDir $c.User -ShortcutDir $c.Menu -UninstallKeyRoot $c.Key -TaskName $c.Task -NoPause @extra *>&1 | Out-String; [pscustomobject]@{ Code = $LASTEXITCODE; Out = $o } }
    function TaskExists($n) { $o = & schtasks.exe /query /tn $n 2>&1 | Out-String; $global:LASTEXITCODE = 0; $o -notmatch 'ERROR' }
    function Snapshot($c) { [pscustomobject]@{ Root = (Test-Path $c.Root); Data = (Test-Path $c.Data); Lnk = (Test-Path (Join-Path $c.Menu 'Rigbay.lnk')); Key = (Test-Path (Join-Path $c.Key 'Rigbay')); Task = (TaskExists $c.Task) } }
    function Snap($c) { (Snapshot $c | ConvertTo-Json -Compress) }

    Remove-Item $Work -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $Work | Out-Null
    $exeSrc = Join-Path $ZipDir 'app\Rigbay.App.exe'
    Check 'the zip folder has install.ps1, uninstall.ps1 and app\Rigbay.App.exe' ((Test-Path (Join-Path $ZipDir 'install.ps1')) -and (Test-Path (Join-Path $ZipDir 'uninstall.ps1')) -and (Test-Path $exeSrc))

    # ------------------------------------------------------------------------------------------------ 1. -WhatIf changes nothing
    Section '1. install -WhatIf'
    $a = Case 'whatif'
    $before = Snap $a
    $r = Install $a @('-WhatIf')
    Check 'install -WhatIf: exit 0, nothing created (folder, data, shortcut, key, task)' ($r.Code -eq 0 -and (Snap $a) -eq $before -and -not (Test-Path $a.Root)) "code=$($r.Code) snapshot=$(Snap $a)"
    Check 'install -WhatIf: names the steps it would take' ($r.Out -match 'What if' -and $r.Out -match ('Rigbay ' + [regex]::Escape((Get-Item $exeSrc).VersionInfo.ProductVersion))) ($r.Out.Substring(0, [Math]::Min(300, $r.Out.Length)))

    # ------------------------------------------------------------------------------------------------ 2. install
    Section '2. install'
    $b = Case 'main'
    $r = Install $b
    $snap = Snapshot $b
    Check 'install: exit 0' ($r.Code -eq 0) "code=$($r.Code)`n$($r.Out)"
    Check 'install: program folder, data folder, shortcut, Installed apps entry and the task all exist' ($snap.Root -and $snap.Data -and $snap.Lnk -and $snap.Key -and $snap.Task) (Snap $b)
    $exe = Join-Path $b.Root 'Rigbay.App.exe'
    $ver = (& $exe --version 2>&1 | Out-String).Trim()
    $zipVer = (Get-Item $exeSrc).VersionInfo.ProductVersion
    Check "install: the installed exe says ""Rigbay $zipVer"" (the version of the zip's exe)" ($ver -eq "Rigbay $zipVer") $ver
    $same = (Get-FileHash $exe).Hash -eq (Get-FileHash $exeSrc).Hash
    Check 'install: the installed exe is byte-equal to the one in the zip' $same
    $cliSrc = Join-Path $ZipDir 'app\rigbay.exe'
    $cliDst = Join-Path $b.Root 'rigbay.exe'
    Check 'install: rigbay.exe is installed next to Rigbay.App.exe, byte-equal to the one in the zip' ((Test-Path $cliSrc) -and (Test-Path $cliDst) -and ((Get-FileHash $cliDst).Hash -eq (Get-FileHash $cliSrc).Hash))
    $uk = Get-ItemProperty (Join-Path $b.Key 'Rigbay') -ErrorAction SilentlyContinue
    Check 'install: the Installed apps entry has name, the version of the zip and an uninstall command' ($uk -and $uk.DisplayName -eq 'Rigbay' -and $uk.DisplayVersion -eq $zipVer -and $uk.UninstallString) ($uk | Out-String)
    # admin-only modules folder: only Administrators and SYSTEM may have an allow entry, none inherited
    $modules = Join-Path $b.Data 'modules'
    $acl = Get-Acl $modules
    $names = @($acl.Access | ForEach-Object { $_.IdentityReference.Value })
    $bad = @($acl.Access | Where-Object { $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin 'BUILTIN\Administrators', 'NT AUTHORITY\SYSTEM' })
    Check 'install: the modules folder is writable only by Administrators and SYSTEM, access rules protected' ((Test-Path $modules) -and $bad.Count -eq 0 -and $acl.AreAccessRulesProtected) ("entries: " + ($names -join ', ') + "; protected=$($acl.AreAccessRulesProtected)")

    # ------------------------------------------------------------------------------------------------ 3. the task XML equals the app's own
    Section '3. the scheduled task'
    $other = "$tag-own"
    $dataOwn = Join-Path $Work 'own-data'
    $p = Start-Process $exe -ArgumentList @('--data', "`"$dataOwn`"", '--modules', "`"$modules`"", '--task-name', $other, '--script', 'startup:on;wait:800', '--exit-after', '2500', '--allow-multi') -PassThru -Wait
    $ownExists = TaskExists $other
    function NormXml($name) {
        $x = (& schtasks.exe /query /tn $name /xml | Out-String)
        $global:LASTEXITCODE = 0
        $x = [regex]::Replace($x, '<(Date|URI|Author|UserId|StartBoundary|Description)>.*?</\1>', '')
        $x = $x.Replace($name, '<NAME>')
        (($x -split "\r?\n" | ForEach-Object { $_.Trim() } | Where-Object { $_ }) -join "`n")
    }
    if ($ownExists) {
        $xa = NormXml $b.Task; $xb = NormXml $other
        Check 'task: the XML the installer wrote equals the one the app writes itself (dates, URI, user ids and names left out)' ($xa -eq $xb) ("installer:`n$xa`napp:`n$xb")
        $xml = & schtasks.exe /query /tn $b.Task /xml | Out-String; $global:LASTEXITCODE = 0
        Check 'task: logon trigger, 15 s delay, highest privileges, starts the installed exe with --tray' ($xml -match '<LogonTrigger>' -and $xml -match 'PT15S' -and $xml -match 'HighestAvailable' -and $xml.Contains($exe) -and $xml -match '--tray') ''
        & schtasks.exe /delete /tn $other /f 2>&1 | Out-Null; $global:LASTEXITCODE = 0
    }
    else { Check 'task: the app wrote its own test task (startup:on)' $false "exit $($p.ExitCode), no task $other" }
    Remove-Item $dataOwn -Recurse -Force -ErrorAction SilentlyContinue

    # ------------------------------------------------------------------------------------------------ 4. upgrade over a running instance
    Section '4. upgrade over a running instance, modules and settings kept'
    $marker = Join-Path $modules 'marker-module'
    New-Item -ItemType Directory $marker -Force | Out-Null
    Set-Content (Join-Path $marker 'x.txt') 'keep me'
    $userData = Join-Path $b.User 'x'
    New-Item -ItemType Directory $b.User -Force | Out-Null
    Set-Content (Join-Path $b.User 'settings.json') '{"kept":true}'
    Set-Content (Join-Path $b.Root 'stale-from-old-version.txt') 'old file'
    if ($NoRunningInstance) {
        Write-Host 'SKIP upgrade over a RUNNING instance: -NoRunningInstance (the installer would call --uninstall-cleanup on whichever Rigbay owns the pipe)'
        $r = Install $b
        Check 'upgrade (nothing running): exit 0' ($r.Code -eq 0) "code=$($r.Code)`n$($r.Out)"
    }
    else {
    $app = Start-Process $exe -ArgumentList @('--data', "`"$($b.User)`"", '--modules', "`"$modules`"", '--task-name', "$tag-run", '--allow-multi') -PassThru
    Start-Sleep -Seconds 6
    $alive = -not $app.HasExited
    Check 'upgrade: a Rigbay started from the install folder is running' $alive
    $r = Install $b
    Start-Sleep -Milliseconds 500
    $stillThere = @(Get-Process -Id $app.Id -ErrorAction SilentlyContinue).Count
    Check 'upgrade: exit 0 and the running instance was quit by the installer' ($r.Code -eq 0 -and $stillThere -eq 0) "code=$($r.Code) running=$stillThere`n$($r.Out)"
    }
    Check 'upgrade: the modules folder and its content, and the settings, are kept' ((Test-Path (Join-Path $marker 'x.txt')) -and (Test-Path (Join-Path $b.User 'settings.json'))) ''
    Check 'upgrade: the exe is still the zip''s, the task, shortcut and entry still exist' (((Get-FileHash $exe).Hash -eq (Get-FileHash $exeSrc).Hash) -and (Snapshot $b).Task -and (Snapshot $b).Lnk -and (Snapshot $b).Key) (Snap $b)

    # ------------------------------------------------------------------------------------------------ 5. uninstall
    Section '5. uninstall'
    $before = Snap $b
    $r = Uninstall $b @('-WhatIf')
    Check 'uninstall -WhatIf: exit 0, nothing changed' ($r.Code -eq 0 -and (Snap $b) -eq $before -and (Test-Path $modules)) "code=$($r.Code) $(Snap $b)"
    if ($NoRunningInstance) {
        Write-Host 'SKIP uninstall with a RUNNING instance: -NoRunningInstance'
        $r = Uninstall $b
        $s = Snapshot $b
        Check 'uninstall (nothing running): exit 0, folder, shortcut, entry and task removed' ($r.Code -eq 0 -and -not $s.Root -and -not $s.Lnk -and -not $s.Key -and -not $s.Task) "code=$($r.Code) $(Snap $b)`n$($r.Out)"
    }
    else {
    $app = Start-Process $exe -ArgumentList @('--data', "`"$($b.User)`"", '--modules', "`"$modules`"", '--task-name', $b.Task, '--allow-multi') -PassThru
    Start-Sleep -Seconds 6
    $r = Uninstall $b
    Start-Sleep -Milliseconds 500
    $s = Snapshot $b
    Check 'uninstall (with a running instance): exit 0, instance gone, folder, shortcut, entry and task removed' ($r.Code -eq 0 -and @(Get-Process -Id $app.Id -ErrorAction SilentlyContinue).Count -eq 0 -and -not $s.Root -and -not $s.Lnk -and -not $s.Key -and -not $s.Task) "code=$($r.Code) $(Snap $b)`n$($r.Out)"
    }
    Check 'uninstall: modules and settings are kept' ((Test-Path (Join-Path $marker 'x.txt')) -and (Test-Path (Join-Path $b.User 'settings.json'))) ''
    $r = Install $b
    Check 'reinstall after uninstall: exit 0, everything back, the old modules still there' ($r.Code -eq 0 -and (Snapshot $b).Root -and (Snapshot $b).Task -and (Test-Path (Join-Path $marker 'x.txt'))) "code=$($r.Code)`n$($r.Out)"
    $r = Uninstall $b @('-RemoveData')
    Check 'uninstall -RemoveData: the data folder and the user data folder are gone too' ($r.Code -eq 0 -and -not (Test-Path $b.Data) -and -not (Test-Path $b.User) -and -not (Test-Path $b.Root)) "code=$($r.Code) data=$(Test-Path $b.Data) user=$(Test-Path $b.User)"
    Check 'uninstall -RemoveData: only the test folders were touched (the real state is unchanged)' ((RealState) -eq $realBefore) "before=$realBefore after=$(RealState)"

    # ------------------------------------------------------------------------------------------------ 6. a foreign folder is refused
    Section '6. a non-empty foreign folder'
    $f = Case 'foreign'
    New-Item -ItemType Directory $f.Root -Force | Out-Null
    Set-Content (Join-Path $f.Root 'precious.txt') 'not rigbay'
    $r = Install $f
    Check 'install into a non-empty folder that is not a Rigbay install: refused, nothing changed' ($r.Code -ne 0 -and (Test-Path (Join-Path $f.Root 'precious.txt')) -and -not (Test-Path (Join-Path $f.Root 'Rigbay.App.exe')) -and -not (Snapshot $f).Task -and -not (Snapshot $f).Key) "code=$($r.Code)`n$($r.Out)"
    $r = Uninstall $f
    Check 'uninstall on that folder: nothing deleted (it is not a Rigbay install)' ((Test-Path (Join-Path $f.Root 'precious.txt'))) "code=$($r.Code)`n$($r.Out)"
    $r = Install $f @('-WhatIf')
    Check 'install -WhatIf on that folder: also refused, nothing changed' ($r.Code -ne 0 -and (Test-Path (Join-Path $f.Root 'precious.txt'))) "code=$($r.Code)"

    # ------------------------------------------------------------------------------------------------ 8. -AddToPath
    # Only a scratch Environment key, unique per run and removed in finally; HKCU:\Environment is never read or written here. No app is started.
    Section '8. rigbay.exe on PATH with -AddToPath (scratch Environment key)'
    $pathRoot = "HKCU:\Software\Rigbay-test-$([Guid]::NewGuid().ToString('N'))"
    $envKey = "$pathRoot\Environment"
    function PathOf { $i = Get-Item $envKey -ErrorAction SilentlyContinue; if ($i -and (@($i.GetValueNames()) -contains 'Path')) { [string]$i.GetValue('Path', '', 'DoNotExpandEnvironmentNames') } else { $null } }
    function Times($value, $dir) { @(("$value" -split ';') | Where-Object { $_ -and $_.TrimEnd('\') -ieq $dir.TrimEnd('\') }).Count }
    try {
        $c = Case 'path'
        $pathArgs = @('-AddToPath', '-PathKey', $envKey, '-NoTask')
        $r = Install $c $pathArgs
        $marker = Join-Path $c.Data 'path-added.json'
        Check 'install -AddToPath: exit 0, rigbay.exe installed' ($r.Code -eq 0 -and (Test-Path (Join-Path $c.Root 'rigbay.exe'))) "code=$($r.Code)`n$($r.Out)"
        $kind = if (Test-Path $envKey) { "$((Get-Item $envKey).GetValueKind('Path'))" } else { '' }
        Check 'install -AddToPath: the program folder is on the PATH once (expandable string) and the change is recorded' ((Times (PathOf) $c.Root) -eq 1 -and $kind -eq 'ExpandString' -and (Test-Path $marker)) "path=$(PathOf) kind=$kind marker=$(Test-Path $marker)"
        $r = Install $c $pathArgs
        Check 'install -AddToPath again (upgrade): still once' ($r.Code -eq 0 -and (Times (PathOf) $c.Root) -eq 1) "path=$(PathOf)"
        $r = Install $c @('-NoTask')
        Check 'install without -AddToPath (upgrade): PATH entry and record kept' ($r.Code -eq 0 -and (Times (PathOf) $c.Root) -eq 1 -and (Test-Path $marker)) "path=$(PathOf)"
        $r = Uninstall $c
        Check 'uninstall: the entry is gone, and the Path value install created with it; the record is gone' ($r.Code -eq 0 -and $null -eq (PathOf) -and -not (Test-Path $marker)) "path=$(PathOf) marker=$(Test-Path $marker)`n$($r.Out)"

        $d = Case 'path2'
        $before = "C:\Some\Tool;$($d.Root);%SystemRoot%\Example"
        New-Item -Path $envKey -Force | Out-Null
        New-ItemProperty -Path $envKey -Name 'Path' -Value $before -PropertyType ExpandString -Force | Out-Null
        $r = Install $d $pathArgs
        Check 'install -AddToPath when the folder is already on PATH: nothing added, nothing recorded' ($r.Code -eq 0 -and (PathOf) -eq $before -and -not (Test-Path (Join-Path $d.Data 'path-added.json')) -and $r.Out -match 'already on the PATH') "path=$(PathOf)`n$($r.Out)"
        $r = Uninstall $d
        Check 'uninstall then: the PATH entry it did not add stays' ($r.Code -eq 0 -and (PathOf) -eq $before) "path=$(PathOf)"

        $e = Case 'path3'
        New-ItemProperty -Path $envKey -Name 'Path' -Value 'C:\A;C:\B' -PropertyType ExpandString -Force | Out-Null
        $r = Install $e @('-AddToPath', '-PathKey', $envKey, '-NoTask', '-WhatIf')
        Check 'install -AddToPath -WhatIf: PATH unchanged' ($r.Code -eq 0 -and (PathOf) -eq 'C:\A;C:\B') "path=$(PathOf)"
        $r = Install $e $pathArgs
        Check 'install -AddToPath appends to the PATH that is there' ($r.Code -eq 0 -and (PathOf) -eq "C:\A;C:\B;$($e.Root)") "path=$(PathOf)"
        $r = Uninstall $e
        Check 'uninstall gives back exactly the PATH that was there' ($r.Code -eq 0 -and (PathOf) -eq 'C:\A;C:\B') "path=$(PathOf)"
    }
    finally { Remove-Item $pathRoot -Recurse -Force -ErrorAction SilentlyContinue }
    Check 'the scratch Environment key is removed again' (-not (Test-Path $pathRoot))
}
else {
    # ------------------------------------------------------------------------------------------------ 7. from a NON-elevated shell
    Section '7. both scripts from a non-elevated shell (they open an elevated window; -NoPause closes it)'
    $psExe = (Get-Process -Id $PID).Path
    $name = 'unelevated'
    $root = Join-Path $Work "$name\Program Files\Rigbay"; $data = Join-Path $Work "$name\ProgramData\Rigbay"; $menu = Join-Path $Work "$name\Menu"; $user = Join-Path $Work "$name\LocalAppData\Rigbay"
    $key = "HKCU:\Software\$tag-$name"; $task = "$tag-$name"
    Remove-Item (Join-Path $Work $name) -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $menu | Out-Null
    $r = (& $psExe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ZipDir 'install.ps1') -Root $root -DataRoot $data -ShortcutDir $menu -UninstallKeyRoot $key -TaskName $task -NoPause -WhatIf *>&1 | Out-String)
    Check 'non-elevated install -WhatIf: reads only, nothing created' ($LASTEXITCODE -eq 0 -and -not (Test-Path $root) -and $r -match 'not elevated') "code=$LASTEXITCODE`n$r"
    $r = (& $psExe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ZipDir 'install.ps1') -Root $root -DataRoot $data -ShortcutDir $menu -UninstallKeyRoot $key -TaskName $task -NoPause *>&1 | Out-String)
    $code = $LASTEXITCODE
    Check 'non-elevated install: opened an elevated window and installed' ($code -eq 0 -and (Test-Path (Join-Path $root 'Rigbay.App.exe')) -and (Test-Path (Join-Path $key 'Rigbay'))) "code=$code`n$r"
    $cliOut = (& (Join-Path $root 'rigbay.exe') --help 2>&1 | Out-String)
    Check 'rigbay.exe runs from the installed folder in this NON-elevated shell (asInvoker: no UAC)' ($LASTEXITCODE -eq 0 -and $cliOut -match 'rigbay - read Rigbay') "code=$LASTEXITCODE`n$cliOut"
    $r = (& $psExe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ZipDir 'uninstall.ps1') -Root $root -DataRoot $data -UserDataDir $user -ShortcutDir $menu -UninstallKeyRoot $key -TaskName $task -NoPause *>&1 | Out-String)
    $code = $LASTEXITCODE
    Check 'non-elevated uninstall: opened an elevated window and removed it (the data folder is admin-only, so this shell cannot look inside)' ($code -eq 0 -and -not (Test-Path $root) -and -not (Test-Path (Join-Path $key 'Rigbay'))) "code=$code`n$r"
    Check 'the real state is unchanged' ((RealState) -eq $realBefore) "before=$realBefore after=$(RealState)"
}

# the uninstall script removes the Rigbay entry but not the test's own HKCU:\Software\<tag>-<case> root: remove this run's roots
# (the tag is new for every run, so this never reaches another run's keys or anything else under HKCU:\Software)
Get-ChildItem HKCU:\Software -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like "$tag-*" } | ForEach-Object { Remove-Item -LiteralPath $_.PSPath -Recurse -Force -ErrorAction SilentlyContinue }
Check "this run's scratch keys HKCU:\Software\$tag-* are removed" (-not (Get-ChildItem HKCU:\Software -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like "$tag-*" }))

Section 'Result'
Write-Host "installer test: $passed passed, $failed failed"
Write-Host "real state after: $(RealState)"
exit ([int]($failed -gt 0))
