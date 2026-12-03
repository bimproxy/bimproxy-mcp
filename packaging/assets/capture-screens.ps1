# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Captures the setup and uninstaller screens in English and French, light and dark, as PNG files, for the documentation.
.DESCRIPTION
  Compiles packaging\BIMproxy.iss as a TEST build over a small fake package, then drives that setup with its test
  switches: /BIMPROXYTESTROOT redirects every root into a temporary folder (nothing is installed on this PC),
  /BIMPROXYTESTHOLD keeps the installing screen visible, /BIMPROXYTESTRUNNING shows the "Revit is open" notice,
  /BIMPROXYTESTCLAUDE the "Claude is running" line, /BIMPROXYTESTNOCLAUDE a PC without Claude Desktop. Restart Claude is a dry run.
  The test build writes its own uninstall entry (another AppId than the real setup): it is removed at the end.
  Needs an interactive Windows desktop. Output: <OutputDir>\setup-<screen>-<lang>.png
#>
[CmdletBinding()]
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\..\artifacts\setup-screens'),
    [string]$Iscc
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Iscc) {
    $Iscc = @($env:BIMPROXY_ISCC,
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $Iscc) { throw 'Inno Setup (ISCC.exe) not found.' }

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public static class SetupShot {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    public static void Save(IntPtr hwnd, string path) {
        RECT r; GetWindowRect(hwnd, out r);
        using (Bitmap bmp = new Bitmap(r.Right - r.Left, r.Bottom - r.Top))
        using (Graphics g = Graphics.FromImage(bmp)) {
            IntPtr hdc = g.GetHdc();
            try { PrintWindow(hwnd, hdc, 2); } finally { g.ReleaseHdc(hdc); }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@ -ReferencedAssemblies System.Drawing
[void][SetupShot]::SetProcessDPIAware()

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("bimproxy-shots-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$testKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7F3B9C20-4A51-4E8D-9B6A-0D2E5C1F8A77}_is1'

# 1. Fake package: the real scripts, empty add-in and server files.
$package = Join-Path $work 'package'
foreach ($d in @('revit\2025\BIMproxy', 'revit\2027\BIMproxy', 'server')) { New-Item -ItemType Directory -Path (Join-Path $package $d) -Force | Out-Null }
foreach ($f in @('install.ps1', 'uninstall.ps1', 'install-lib.ps1')) { Copy-Item (Join-Path $repoRoot "packaging\$f") $package }
foreach ($f in @('LICENSE', 'NOTICE', 'THIRD-PARTY-NOTICES.txt')) { Copy-Item (Join-Path $repoRoot $f) $package }
Copy-Item (Join-Path $repoRoot 'packaging\BIMproxy.addin') (Join-Path $package 'revit\BIMproxy.addin')
foreach ($year in @('2025', '2027')) {
    New-Item -ItemType Directory -Path (Join-Path $package "revit\$year") -Force | Out-Null
    Set-Content (Join-Path $package "revit\$year\BIMproxy.Revit.Loader.dll") 'x'
}
Set-Content (Join-Path $package 'server\BIMproxy.Server.exe') 'x'
$zip = Join-Path $work 'payload.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($package, $zip)
$setups = @{}
foreach ($appearance in @('light', 'dark')) {
    # ShotLight / ShotDark force the appearance (the real setup follows the Windows mode).
    $out = Join-Path $work "out-$appearance"
    & $Iscc '/Qp' '/DTestBuild' "/DShot$($appearance.Substring(0, 1).ToUpper() + $appearance.Substring(1))" '/DAppVersion=0.1.0' '/DNumericVersion=0.1.0.0' "/DPayloadDir=$package" "/DPayloadZip=$zip" "/DOutputDir=$out" (Join-Path $repoRoot 'packaging\BIMproxy.iss')
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)." }
    $setups[$appearance] = Join-Path $out 'BIMproxy-test-setup.exe'
}

function Find-Button {
    param($Window, [string]$Pattern, [int]$TimeoutSeconds = 30)
    $condition = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty), ([System.Windows.Automation.ControlType]::Button)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        foreach ($b in $Window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
            if ($b.Current.Name -match $Pattern -and -not $b.Current.IsOffscreen -and $b.Current.IsEnabled) { return $b }
        }
        Start-Sleep -Milliseconds 300
    }
    throw "Button '$Pattern' not found."
}

function Invoke-Button {
    param($Button)
    # Posted (not UI Automation Invoke, which blocks until the whole installation ends inside the click handler).
    [void][SetupShot]::PostMessage([IntPtr]$Button.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
}

function Save-Shot {
    param($Window, [string]$Name)
    Start-Sleep -Milliseconds 700
    [SetupShot]::Save([IntPtr]$Window.Current.NativeWindowHandle, (Join-Path $OutputDir $Name))
    Write-Host "  $Name"
}

function New-Root {
    $root = Join-Path $work ("root-" + [guid]::NewGuid().ToString('N').Substring(0, 6))
    foreach ($y in @('2025', '2027')) { New-Item -ItemType Directory -Path (Join-Path $root "Addins\$y") -Force | Out-Null }
    Set-Content (Join-Path $root 'claude_desktop_config.json') '{ "mcpServers": {} }'
    return $root
}

function Get-FormWindow {
    # The setup window (TWizardForm) or the uninstaller window (TSetupForm).
    param([int]$TimeoutSeconds = 30, [string]$ClassName = 'TWizardForm')
    $condition = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ClassNameProperty), $ClassName
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        foreach ($w in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition)) {
            if ($w.Current.NativeWindowHandle -ne 0) { return $w }
        }
        Start-Sleep -Milliseconds 300
    }
    throw "The $ClassName window did not appear."
}

function Stop-Windows {
    # Stops the processes that own a leftover test window (setup, uninstaller or its message box).
    foreach ($class in @('TWizardForm', 'TSetupForm', 'TUninstallProgressForm', 'TNewSetupForm')) {
        $condition = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ClassNameProperty), $class
        foreach ($w in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition)) {
            Stop-Process -Id $w.Current.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Seconds 1
}

function Stop-TestProcesses {
    # Every process started from the work folder (setups, uninstallers and their message boxes), so nothing stays open.
    Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($work) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}

function Invoke-SilentUninstall {
    param([string]$Uninstaller, [string]$Root)
    if (-not (Test-Path $Uninstaller)) { return }
    $u = Start-Process $Uninstaller "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /BIMPROXYTESTROOT=`"$Root`"" -PassThru
    if (-not $u.WaitForExit(30000)) { Write-Warning 'Silent uninstall did not finish in 30 s: stopped.' }
    Stop-TestProcesses
}

try {
    foreach ($appearance in @('light', 'dark')) {
        $setup = $setups[$appearance]
        foreach ($lang in @(
                @{ Id = 'english'; Code = 'en'; Install = '^Install'; Finish = '^Finish'; Later = '^Later'; Uninstall = '^Uninstall' },
                @{ Id = 'french'; Code = 'fr'; Install = '^Installer'; Finish = '^Terminer'; Later = '^Plus tard'; Uninstall = '^D.sinstaller' })) {
            Write-Host "== $appearance $($lang.Id)"
            $suffix = "$($lang.Code)-$appearance"

            # Welcome screens: Revit open (notice and Retry), Claude Desktop running (restart line).
            foreach ($case in @(@{ Name = 'running'; Switch = '/BIMPROXYTESTRUNNING=1' }, @{ Name = 'claude'; Switch = '/BIMPROXYTESTCLAUDE=1' })) {
                $root = New-Root
                $p = Start-Process $setup "/LANG=$($lang.Id) /BIMPROXYTESTROOT=`"$root`" $($case.Switch)" -PassThru
                try {
                    $w = Get-FormWindow
                    Save-Shot $w "setup-welcome-$($case.Name)-$suffix.png"
                }
                finally { Stop-Windows }
            }

            # Without Claude Desktop: welcome, then done with Finish only.
            $root = New-Root
            $p = Start-Process $setup "/LANG=$($lang.Id) /BIMPROXYTESTROOT=`"$root`" /BIMPROXYTESTNOCLAUDE=1" -PassThru
            try {
                $w = Get-FormWindow
                $install = Find-Button $w $lang.Install
                Invoke-Button $install
                $finish = Find-Button $w $lang.Finish 60
                Save-Shot $w "setup-done-noclaude-$suffix.png"
                Invoke-Button $finish
                Start-Sleep -Seconds 3
            }
            finally { Stop-Windows }
            $unins = Join-Path $root 'BIMproxy\setup\unins000.exe'
            Invoke-SilentUninstall $unins $root

            # Full run with Claude Desktop: welcome, installing, done with Restart Claude / Later.
            $root = New-Root
            $p = Start-Process $setup "/LANG=$($lang.Id) /BIMPROXYTESTROOT=`"$root`" /BIMPROXYTESTHOLD=8000" -PassThru
            try {
                $w = Get-FormWindow
                $install = Find-Button $w $lang.Install
                Save-Shot $w "setup-welcome-$suffix.png"
                Invoke-Button $install
                Start-Sleep -Seconds 3
                $w = Get-FormWindow
                Save-Shot $w "setup-installing-$suffix.png"
                $later = Find-Button $w $lang.Later 60
                Save-Shot $w "setup-done-$suffix.png"
                Invoke-Button $later
                Start-Sleep -Seconds 4
            }
            finally { Stop-Windows }

            # Uninstaller (inside the test root): the choice, then the result. Nothing is deleted outside the test root.
            $unins = Join-Path $root 'BIMproxy\setup\unins000.exe'
            if (Test-Path $unins) {
                $p = Start-Process $unins "/BIMPROXYTESTROOT=`"$root`"" -PassThru
                try {
                    $w = Get-FormWindow -ClassName 'TSetupForm'
                    Save-Shot $w "uninstall-$suffix.png"
                    Invoke-Button (Find-Button $w $lang.Uninstall)
                    $finish = Find-Button $w $lang.Finish 60
                    Save-Shot $w "uninstall-done-$suffix.png"
                    Invoke-Button $finish
                    Start-Sleep -Seconds 4
                }
                finally { Stop-Windows }
                Invoke-SilentUninstall $unins $root
            }
        }
    }
}
finally {
    Stop-TestProcesses
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($testKey, $false)
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Screens written to $OutputDir"