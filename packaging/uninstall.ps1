# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Removes BIMproxy for the current user. Keeps user data (settings, aliases, audit) unless -RemoveUserData (history, privacy tables, settings, logs).
  Supprime BIMproxy pour l'utilisateur courant. Conserve les donnees utilisateur sauf avec -RemoveUserData.
.DESCRIPTION
  -RemoveUserData also removes the private BIMproxy folders and *.shadowed-* copies of a packaged Claude Desktop, the data of
  the pre-rename product and the claude_desktop_config.json.bak-* backups. An mcpServers left empty is removed, and a Claude
  config file that held only BIMproxy is deleted (after a backup). When the window would close at once (right-click > Run
  with PowerShell) the script waits for Enter before closing; -NoPause turns that off.
  Exit codes: 0 done, 2 Revit is running, 4 refused inside a packaged app, 1 other error.
  The root folders can be overridden (used by the tests, never needed in normal use). -DataRoot must be a folder
  named BIMproxy and -AddinsRoot a folder named Addins.
.PARAMETER LocalAppData
  Folder whose Packages\Claude_* subfolders are searched for private copies of BIMproxy (tests override it).
.PARAMETER SimulatePackaged
  TEST ONLY: behaves as if the script ran inside a package container.
.PARAMETER SkipProcessCheck
  TEST ONLY: skips the Revit running check. Never use it on a real uninstall.
#>
[CmdletBinding()]
param(
    [string]$AddinsRoot = (Join-Path $env:APPDATA 'Autodesk\Revit\Addins'),
    [string]$DataRoot = (Join-Path $env:LOCALAPPDATA 'BIMproxy'),
    [string[]]$ClaudeConfigPaths,
    [switch]$NoClaudeDesktop,
    [Alias('SkipClaudeCode')][switch]$NoClaudeCode,
    [switch]$RemoveUserData,
    [switch]$SkipProcessCheck,
    [string]$LocalAppData = $env:LOCALAPPDATA,
    [switch]$SimulatePackaged,
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'install-lib.ps1')

# Every exit goes through here: when the window would close at once (right-click > Run with PowerShell), wait for Enter.
function Exit-Uninstall {
    param([int]$Code)
    Invoke-ExitPause -NoPause:$NoPause
    exit $Code
}

try {
    Assert-DataRoot -Path $DataRoot
    Assert-AddinsRoot -Path $AddinsRoot
}
catch {
    Write-Host $_.Exception.Message
    Exit-Uninstall 1
}

$serverTarget = Join-Path $DataRoot 'server'
$serverExe = Join-Path $serverTarget 'BIMproxy.Server.exe'

$script:logDisabled = $false
function Write-Log {
    param([string]$Message)
    Write-Host $Message
    if ($script:logDisabled) { return }
    try {
        $logFolder = Join-Path $DataRoot 'logs'
        New-Item -ItemType Directory -Path $logFolder -Force | Out-Null
        Add-Content -Path (Join-Path $logFolder 'uninstall.log') -Value ("{0} {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message)
    }
    catch {
        Write-Verbose "Log not written: $($_.Exception.Message)"
    }
}

try {
    if ($SimulatePackaged -or (Test-InPackageContainer)) {
        Write-Log 'This script runs inside a packaged app (Claude Desktop): it would only see a private copy of your user folders. Nothing was changed. Run it from a normal Windows PowerShell window. / Ce script s''execute dans une application empaquetee (Claude Desktop) : il ne verrait qu''une copie privee de vos dossiers. Rien n''a ete modifie. Lancez-le depuis une fenetre Windows PowerShell normale.'
        Exit-Uninstall 4
    }
    if (-not $SkipProcessCheck) {
        if (@(Get-Process -Name 'Revit' -ErrorAction SilentlyContinue).Count -gt 0) {
            Write-Log 'Revit is running. Close Revit, then run this script again. / Revit est ouvert : fermez Revit puis relancez ce script.'
            Exit-Uninstall 2
        }
        if ((Stop-BimproxyServer -ServerExe $serverExe) -gt 0) {
            Write-Log 'The BIMproxy server was stopped (its files are removed). / Le serveur BIMproxy a ete arrete (ses fichiers sont supprimes).'
        }
        if (@(Get-Process -Name 'Claude' -ErrorAction SilentlyContinue).Count -gt 0) {
            Write-Log 'Claude Desktop is running: it may keep the BIMproxy entry until it restarts. / Claude Desktop est ouvert : il peut garder l''entree BIMproxy jusqu''a son redemarrage.'
        }
    }

    # Add-in folders and manifests (every Revit year folder that holds ours).
    if (Test-Path $AddinsRoot) {
        foreach ($yearFolder in Get-ChildItem $AddinsRoot -Directory) {
            $folder = Join-Path $yearFolder.FullName 'BIMproxy'
            $manifest = Join-Path $yearFolder.FullName 'BIMproxy.addin'
            if ((Test-Path $folder) -and (Test-Path (Join-Path $folder 'BIMproxy.Revit.Loader.dll'))) { Remove-Item $folder -Recurse -Force; Write-Log "Removed $folder" }
            if (Test-OurManifest $manifest) {
                Remove-Item $manifest -Force
                Write-Log "Removed $manifest"
            }
        }
    }
    Remove-LegacyAddin -AddinsBase $AddinsRoot

    # Private copies left by a packaged Claude Desktop: renamed aside, never deleted.
    Hide-ShadowedCopies -PackageRoots (Get-ClaudePackageRoots -LocalAppData $LocalAppData) -Log ${function:Write-Log} | Out-Null

    if (Test-Path $serverTarget) { Remove-Item $serverTarget -Recurse -Force; Write-Log "Removed $serverTarget" }

    # The config files are listed once, before the entry is removed: a file that only held BIMproxy is deleted with it.
    $configPaths = @()
    if (-not $NoClaudeDesktop) {
        $paths = @(if ($ClaudeConfigPaths) { $ClaudeConfigPaths } else { Get-ClaudeDesktopConfigPaths })
        $configPaths = $paths
        foreach ($p in $paths) {
            try {
                $backup = Remove-ClaudeDesktopMcpEntry -Path $p
                if ($backup) { Write-Log "Claude Desktop: entry removed from $p (backup: $backup)" }
            }
            catch {
                Write-Log "Claude Desktop: $p left unchanged. $($_.Exception.Message)"
            }
        }
    }
    if (-not $NoClaudeCode) {
        $claude = Get-Command 'claude' -ErrorAction SilentlyContinue
        if ($claude) {
            # Native stderr output must not throw in Windows PowerShell 5.1; a missing entry is fine.
            $savedPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try { & $claude.Source mcp remove bimproxy --scope user *> $null }
            finally { $ErrorActionPreference = $savedPreference }
            Write-Log 'Claude Code: server entry removed (if present).'
        }
    }

    if ($RemoveUserData -and (Test-Path $DataRoot)) {
        # When this script runs from <DataRoot>\setup (the uninstaller of the setup), that folder stays: the uninstaller
        # is still running from it and removes it itself. Everything else (audit, privacy tables, settings, logs) goes.
        $keep = ''
        if ($PSScriptRoot -and ($PSScriptRoot.TrimEnd([char]92) + '').StartsWith($DataRoot.TrimEnd([char]92) + '', [System.StringComparison]::OrdinalIgnoreCase)) { $keep = $PSScriptRoot.TrimEnd([char]92) }
        $script:logDisabled = $true
        foreach ($child in @(Get-ChildItem $DataRoot -Force)) {
            if ($keep -and ($keep -ieq $child.FullName -or $keep.StartsWith($child.FullName + '\', [System.StringComparison]::OrdinalIgnoreCase))) { continue }
            Remove-Item $child.FullName -Recurse -Force
        }
        if (-not $keep) { Remove-Item $DataRoot -Recurse -Force }
        Write-Host "Removed user data $DataRoot"
    }
    if ($RemoveUserData) {
        # What a packaged Claude Desktop and the pre-rename product left elsewhere: the private BIMproxy folder, the
        # *.shadowed-* copies, the legacy data folder, and the .bak-* copies of the Claude config written by the installer.
        Remove-PackagedBimproxyData -PackageRoots (Get-ClaudePackageRoots -LocalAppData $LocalAppData) -DataRoot $DataRoot -Log { param($m) Write-Host $m } | Out-Null
        foreach ($p in $configPaths) {
            $n = Remove-ClaudeConfigBackups -Path $p
            if ($n -gt 0) { Write-Host "Removed $n backup file(s) next to $p" }
        }
    }
    elseif (Test-Path $DataRoot) {
        Write-Log "User data kept in $DataRoot (use -RemoveUserData to delete it). / Donnees conservees dans $DataRoot."
    }
    Write-Log 'BIMproxy is uninstalled. / BIMproxy est desinstalle.'
    Exit-Uninstall 0
}
catch {
    Write-Log "Uninstall failed: $($_.Exception.Message)"
    Exit-Uninstall 1
}
