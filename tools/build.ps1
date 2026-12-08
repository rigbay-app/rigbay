# Builds the app and the demo modules into tools\out:
#   out\app            Rigbay.App.exe (framework-dependent: needs the Windows App Runtime 1.8 and .NET 10, both installed here)
#                      and rigbay.exe next to it (the command line and MCP server for agents; one file, framework-dependent)
#   out\modules       the demo modules (one folder each); used by run-elevated.ps1 and shots.ps1
#   out\modules-test   the same plus three modules that misbehave on purpose; used by selftest.ps1
# Usage: .\build.ps1 [-Config Release] [-SkipDemo]
# There is no self-contained switch. A self-contained build (Windows App SDK 1.8) was tried on 2026-11-01 and crashed at start 3 of 3
# times (exit -1073741189 = 0xC000027B, fault module Microsoft.UI.Xaml.dll), as the spike saw. docs/APP.md has the details.
param(
    [string]$Config = 'Release',
    [switch]$SkipDemo
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$out = Join-Path $PSScriptRoot 'out'
$app = Join-Path $out 'app'
function Run($a) { $ErrorActionPreference = 'Continue'; & dotnet @a 2>&1 | ForEach-Object { "$_" } | Write-Host; if ($LASTEXITCODE -ne 0) { throw "dotnet $($a -join ' ') failed ($LASTEXITCODE)" } }

& "$PSScriptRoot\sync-brand-assets.ps1" -Check
if ($LASTEXITCODE -ne 0) { throw 'the app copies of the brand files differ from assets\brand (run tools\sync-brand-assets.ps1)' }
New-Item -ItemType Directory -Force $out | Out-Null
$sc = 'false'
Run @('publish', "$repo\src\Rigbay.App\Rigbay.App.csproj", '-c', $Config, '-r', 'win-x64', "--self-contained:$sc", "-p:WindowsAppSDKSelfContained=$sc", '-o', $app, '-v', 'q', '--nologo')
# rigbay.exe with the settings tools\package-app.ps1 uses for the release zip (one file, framework-dependent, win-x64)
Run @('publish', "$repo\src\Rigbay.Cli\Rigbay.Cli.csproj", '-c', $Config, '-r', 'win-x64', '--self-contained', 'false', '-p:PublishSingleFile=true', '-p:ContinuousIntegrationBuild=true', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', $app, '-v', 'q', '--nologo')
$size = (Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
"app: {0:N1} MB, {1} files -> {2}" -f $size, (Get-ChildItem $app -Recurse -File).Count, $app

if (-not $SkipDemo) { & "$PSScriptRoot\build-demo.ps1" -Config $Config }
