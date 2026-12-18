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
  The BIMproxy entry is removed from every AI client config file that exists (Claude Desktop, Codex config.toml,
  Antigravity, VS Code mcp.json, Cursor, Gemini CLI settings.json) and with 'claude mcp remove' for Claude Code. Other
  entries and keys stay; each changed file is saved first as <file>.bimproxy-<stamp>.bak. When -ClaudeConfigPaths is given
  without -ClientConfigRoot the run is a test run: only the Claude Desktop files given are touched.
  The root folders can be overridden (used by the tests, never needed in normal use). -DataRoot must be a folder
  named BIMproxy and -AddinsRoot a folder named Addins.
.PARAMETER ClientConfigRoot
  TEST ONLY: a folder that replaces the user profile, %APPDATA% (<root>\AppData\Roaming), %LOCALAPPDATA%
  (<root>\AppData\Local) and CODEX_HOME (<root>\.codex) for the AI client configs. The PATH is then not searched.
.PARAMETER ClaudeCliPath
  TEST ONLY: the claude command to run instead of the one found on PATH.
.PARAMETER SkipCli
  TEST ONLY: does not run command-line based removals (Claude Code).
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
    [string]$ClientConfigRoot = '',
    [string]$ClaudeCliPath = '',
    [switch]$SkipCli,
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

$clientRoots = Get-ClientRoots -ConfigRoot $ClientConfigRoot
$noPathProbe = [bool]$ClientConfigRoot
# Test runs (-ClaudeConfigPaths without -ClientConfigRoot) never reach the real files of the other clients.
$touchOtherClients = [bool]$ClientConfigRoot -or (-not $ClaudeConfigPaths)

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

    # Add-in folders and manifests (every Revit year folder that holds BIMproxy).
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
        $paths = @(if ($ClaudeConfigPaths) { $ClaudeConfigPaths } else { Get-ClaudeDesktopConfigPaths -AppData $clientRoots.AppData -LocalAppData $clientRoots.LocalAppData })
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
        $claude = if ($SkipCli) { '' } else { Get-ClaudeCliPath -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$noPathProbe }
        if ($claude) {
            # A missing entry is fine.
            [void](Invoke-ClaudeMcpCli -CliPath $claude -Arguments @('mcp', 'remove', 'bimproxy', '--scope', 'user'))
            Write-Log 'Claude Code: server entry removed (if present).'
        }
    }
    # The other assistants: every config file that exists loses its bimproxy entry (backup first, other entries untouched).
    if ($touchOtherClients) {
        foreach ($id in @('codex', 'antigravity', 'vscode', 'cursor', 'gemini')) {
            $r = Unregister-McpClient -Id $id -Roots $clientRoots
            if ($r.Status -eq 'removed') { Write-Log "$($r.Name): $($r.Detail)" }
            elseif ($r.Status -eq 'failed') { Write-Log "$($r.Name): $($r.Detail)" }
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
        # *.shadowed-* copies, the legacy data folder, and the backups of the assistant configs written by the installer.
        Remove-PackagedBimproxyData -PackageRoots (Get-ClaudePackageRoots -LocalAppData $LocalAppData) -DataRoot $DataRoot -Log { param($m) Write-Host $m } | Out-Null
        foreach ($p in $configPaths) {
            $n = Remove-ClaudeConfigBackups -Path $p
            if ($n -gt 0) { Write-Host "Removed $n backup file(s) next to $p" }
        }
        # The other assistants: only the .bimproxy-*.bak copies the installer wrote.
        if ($touchOtherClients) {
            foreach ($p in Get-OtherClientConfigPaths -Roots $clientRoots) {
                $n = Remove-ClientConfigBackups -Path $p
                if ($n -gt 0) { Write-Host "Removed $n backup file(s) next to $p" }
            }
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
