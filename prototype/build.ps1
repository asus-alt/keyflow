# build.ps1 -- compile KeyFlow with the .NET Framework 4.8 csc.exe and run the selftest.
# No .NET SDK / MSBuild / NuGet is required.
#
# v0.13 produces TWO binaries from the same sources (0.12: selection case cycle
# Ctrl+Shift+4, substitution templates with multi-line/cursor-marker support, config
# schema v10; 0.11: dictionary word forms via Snowball/Porter stems, stuck-Shift case fix,
# add-word hotkey, manual-toggle pin; 0.9: UI Automation context gating; 0.8: user word
# dictionary, learning from corrections, conservative short words). The UIA assemblies
# are referenced directly from the GAC -- no NuGet, no .NET SDK.
#   bin\KeyFlow.exe      - /target:winexe : tray application, NO console window
#   bin\KeyFlow-cli.exe  - /target:exe    : console binary for --selftest/--tune/--decide/--help
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File build.ps1            # build both + selftest via CLI
#   powershell -ExecutionPolicy Bypass -File build.ps1 -SkipTests # build only
param(
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root 'src'
$bin = Join-Path $root 'bin'
$guiExe = Join-Path $bin 'KeyFlow.exe'
$cliExe = Join-Path $bin 'KeyFlow-cli.exe'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

New-Item -ItemType Directory -Force -Path $bin | Out-Null
$sources = Get-ChildItem (Join-Path $src '*.cs') | Where-Object { $_.Name -ne '_gztest.cs' } | ForEach-Object { $_.FullName }
if (-not $sources) { throw "no C# sources in $src" }

# UI Automation (v0.9): System.Windows.Automation lives in the .NET Framework GAC.
# csc.exe needs the two implementation assemblies as explicit references; WindowsBase
# is resolved from the GAC at runtime.
$uiaClient = 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll'
$uiaTypes = 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll'
if (-not (Test-Path $uiaClient)) { throw "UIAutomationClient.dll not found at $uiaClient" }
if (-not (Test-Path $uiaTypes)) { throw "UIAutomationTypes.dll not found at $uiaTypes" }

# v0.13: the logo is linked twice -- as the executable icon (Explorer/taskbar/Alt-Tab)
# and as a manifest resource so the tray can use the multi-size artwork.
$iconFile = Join-Path $root 'assets\keyflow.ico'
$iconArgs = @()
if (Test-Path $iconFile) {
    $iconArgs = @("/win32icon:$iconFile", "/resource:$iconFile,keyflow.ico")
} else {
    Write-Host "WARNING: assets\keyflow.ico not found - building without the custom icon"
}

$commonArgs = @(
    '/nologo',
    '/langversion:5',
    '/optimize+',
    '/codepage:65001',
    '/warn:4',
    '/r:System.dll',
    '/r:System.Core.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll',
    "/r:$uiaClient",
    "/r:$uiaTypes"
) + $iconArgs + $sources

function Build-One {
    param([string]$Target, [string]$OutFile)
    $args = @("/target:$Target", "/out:$OutFile") + $commonArgs
    Write-Host "Compiling $($sources.Count) sources -> $OutFile (/target:$Target) ..."
    & $csc @args
    if ($LASTEXITCODE -ne 0) { throw "csc.exe failed for $OutFile with exit code $LASTEXITCODE" }
    Write-Host ("Built: {0} ({1} bytes)" -f $OutFile, (Get-Item $OutFile).Length)
}

Build-One 'winexe' $guiExe
Build-One 'exe' $cliExe

if (-not $SkipTests) {
    Write-Host ""
    Write-Host "Running --selftest through KeyFlow-cli.exe ..."
    $env:PYTHONUTF8 = '1'
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    & $cliExe --selftest
    $code = $LASTEXITCODE
    Write-Host "selftest exit code: $code"
    if ($code -ne 0) { throw "selftest failed with exit code $code" }
}
Write-Host "Done."
