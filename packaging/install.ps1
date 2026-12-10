# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Installs BIMproxy for the current user (no administrator rights, no network access). Also used as upgrade.
  Installe BIMproxy pour l'utilisateur courant (sans droits administrateur, sans acces reseau).
.DESCRIPTION
  1. Refuses while Revit runs. A running BIMproxy server of the previous install (Claude Desktop open) is stopped.
  2. Installs the add-in for each detected Revit year (2024-2027) into <AddinsRoot>\<year>\BIMproxy + BIMproxy.addin.
  3. Copies server\ to <DataRoot>\server (user data next to it is never touched).
  4. Registers the MCP server in Claude Desktop and Claude Code.
  5. With -UpdateNotice on|off, records whether BIMproxy may tell the user about new versions (<DataRoot>\updates.json,
     docs/adr/0029-update-notice.md). Without it the previous choice is kept; never chosen means off.
  Exit codes: 0 done, 2 Revit is running, 3 nothing to install (no supported Revit), 4 refused inside a packaged app,
  5 installed but no AI client (Claude Desktop, Claude Code) could be configured (the add-in works; install a client
  and run this again), 6 Windows Smart App Control is on and blocks this unsigned version (nothing was changed), 1 other error. When the window would close at once (right-click > Run with PowerShell) the script
  waits for Enter before closing; -NoPause turns that off.
  The root folders can be overridden (used by the tests, never needed in normal use). -DataRoot must be a folder
  named BIMproxy and -AddinsRoot a folder named Addins.
.PARAMETER UpdateNotice
  'on': once a day, the Revit add-in asks GitHub for the number of the latest version and shows a notice when a newer one
  exists (nothing else is sent, nothing is downloaded). 'off': never. Omitted: the previous choice is kept.
.PARAMETER LocalAppData
  Folder whose Packages\Claude_* subfolders are searched for private copies of BIMproxy (tests override it).
.PARAMETER SimulatePackaged
  TEST ONLY: behaves as if the script ran inside a package container.
.PARAMETER SmartAppControlState
  TEST ONLY: replaces the Smart App Control registry read with 'on', 'evaluation', 'off' or 'absent'.
.PARAMETER SkipProcessCheck
  TEST ONLY: skips the Revit running check. Never use it on a real install.
#>
[CmdletBinding()]
param(
    [string]$AddinsRoot = (Join-Path $env:APPDATA 'Autodesk\Revit\Addins'),
    [string]$DataRoot = (Join-Path $env:LOCALAPPDATA 'BIMproxy'),
    [string]$ProgramFilesRoot = $env:ProgramFiles,
    [string[]]$ClaudeConfigPaths,
    [string[]]$Years,
    [switch]$NoClaudeDesktop,
    [Alias('SkipClaudeCode')][switch]$NoClaudeCode,
    [switch]$SkipProcessCheck,
    [ValidateSet('', 'on', 'off')][string]$UpdateNotice = '',
    [string]$LocalAppData = $env:LOCALAPPDATA,
    [switch]$SimulatePackaged,
    [ValidateSet('', 'on', 'evaluation', 'off', 'absent')][string]$SmartAppControlState = '',
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'install-lib.ps1')

# Every exit goes through here: when the window would close at once (right-click > Run with PowerShell), wait for Enter.
function Exit-Install {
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
    Exit-Install 1
}

$logFolder = Join-Path $DataRoot 'logs'
$logFile = Join-Path $logFolder 'install.log'
function Write-Log {
    param([string]$Message)
    Write-Host $Message
    try {
        New-Item -ItemType Directory -Path $logFolder -Force | Out-Null
        Add-Content -Path $logFile -Value ("{0} {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message)
    }
    catch {
        Write-Verbose "Log not written: $($_.Exception.Message)"
    }
}

# What this run changed, so that a failure can put everything back (a failed install never leaves a half install).
$swapped = @()
$shadowed = @()
$newManifests = @()
$configChanges = @()
function Undo-Install {
    Write-Log 'Rolling back this install. / Annulation de cette installation.'
    Restore-ShadowedCopies -Renamed $shadowed -Log ${function:Write-Log}
    foreach ($c in $configChanges) {
        try {
            if ($c.Backup) { Copy-Item $c.Backup $c.Path -Force }
            elseif (Test-Path $c.Path) { Remove-Item $c.Path -Force }
        }
        catch { Write-Log "Rollback: cannot restore $($c.Path): $($_.Exception.Message)" }
    }
    foreach ($m in $newManifests) {
        try { if (Test-Path $m) { Remove-Item $m -Force } }
        catch { Write-Log "Rollback: cannot remove ${m}: $($_.Exception.Message)" }
    }
    for ($i = $swapped.Count - 1; $i -ge 0; $i--) {
        try { Undo-FolderSwap -Target $swapped[$i] }
        catch { Write-Log "Rollback: cannot restore $($swapped[$i]): $($_.Exception.Message)" }
    }
}

try {
    $serverTarget = Join-Path $DataRoot 'server'
    $serverExe = Join-Path $serverTarget 'BIMproxy.Server.exe'

    # 0. Inside a package container (Claude Desktop MSIX) the writes would land in a private copy of %LOCALAPPDATA%.
    # No supported way to install for real from there was found: refuse.
    if ($SimulatePackaged -or (Test-InPackageContainer)) {
        Write-Log 'This script runs inside a packaged app (Claude Desktop): files would go to a private copy of your user folders, not a real install. Nothing was changed. Run the setup (.exe), or this script from a normal Windows PowerShell window. / Ce script s''execute dans une application empaquetee (Claude Desktop) : les fichiers iraient dans une copie privee de vos dossiers. Rien n''a ete modifie. Lancez l''installeur (.exe), ou ce script depuis une fenetre Windows PowerShell normale.'
        Exit-Install 4
    }

    # 0b. Smart App Control blocks every program that is not code-signed, and this version is not: the install would
    # succeed and BIMproxy would never start. Say it before changing anything.
    $sac = Get-SmartAppControlState -Override $SmartAppControlState
    # A signed release (this script carries a valid signature) runs under Smart App Control: nothing to say.
    if (Test-ScriptSigned -Path $PSCommandPath) { $sac = 'off' }
    if ($sac -eq 'on') {
        Write-Log 'Smart App Control is on in Windows. It blocks programs that are not code-signed, and this version of BIMproxy is not code-signed yet, so it cannot run on this PC. Nothing was changed. Options: wait for a signed version of BIMproxy, or turn Smart App Control off in Windows Security (App and browser control > Smart App Control settings). Turning it off lowers a Windows protection: it is your choice. / Smart App Control est active dans Windows. Il bloque les programmes non signes, et cette version de BIMproxy n''est pas encore signee : elle ne peut pas fonctionner sur ce PC. Rien n''a ete modifie. Options : attendre une version signee de BIMproxy, ou desactiver Smart App Control dans Securite Windows (Controle des applications et du navigateur > Parametres de Smart App Control). Le desactiver abaisse une protection de Windows : c''est votre choix.'
        Exit-Install 6
    }
    if ($sac -eq 'evaluation') {
        Write-Log 'Note: Smart App Control is in evaluation mode; if Windows turns it on, BIMproxy will be blocked until a signed version exists. / Note : Smart App Control est en mode evaluation ; si Windows l''active, BIMproxy sera bloque jusqu''a une version signee.'
    }

    # 1. Running programs.
    if (-not $SkipProcessCheck) {
        if (@(Get-Process -Name 'Revit' -ErrorAction SilentlyContinue).Count -gt 0) {
            Write-Log 'Revit is running. Close Revit, then run this script again. / Revit est ouvert : fermez Revit puis relancez ce script.'
            Exit-Install 2
        }
        # An AI client may be running with the BIMproxy server of the previous install: that is allowed. The server
        # is stopped here (its files are replaced) and the client starts it again when it restarts.
        if ((Stop-BimproxyServer -ServerExe $serverExe) -gt 0) {
            Write-Log 'The BIMproxy server of the previous install was stopped; restart Claude Desktop to use the new one. / Le serveur BIMproxy de l''installation precedente a ete arrete ; redemarrez Claude Desktop pour utiliser le nouveau.'
        }
        if (@(Get-Process -Name 'Claude' -ErrorAction SilentlyContinue).Count -gt 0) {
            Write-Log 'Claude Desktop is running: restart it when this install ends. / Claude Desktop est ouvert : redemarrez-le a la fin de cette installation.'
        }
    }

    # 2. Revit years (method: Revit.exe under Program Files\Autodesk\Revit <year>, or the add-ins folder of that year exists).
    $detected = @(if ($Years) { $Years | ForEach-Object { $_ -split "," } } else { Get-InstalledRevitYears -ProgramFilesRoot $ProgramFilesRoot -AddinsBase $AddinsRoot })
    foreach ($y in $detected) {
        if (@('2024', '2025', '2026', '2027') -notcontains $y) { throw "Unsupported Revit year '$y' (use 2024 to 2027)." }
    }
    $available = @($detected | Where-Object { Test-Path (Join-Path $PSScriptRoot "revit\$_") })
    if ($available.Count -eq 0) {
        Write-Log 'No supported Revit (2024-2027) found: nothing to install. / Aucun Revit 2024-2027 detecte : rien a installer.'
        Exit-Install 3
    }
    if (-not (Test-Path (Join-Path $PSScriptRoot 'server\BIMproxy.Server.exe'))) { throw 'The package is incomplete: server\BIMproxy.Server.exe is missing.' }

    # A private copy left by a packaged Claude Desktop would shadow the real install: rename it aside.
    $shadowed = @(Hide-ShadowedCopies -PackageRoots (Get-ClaudePackageRoots -LocalAppData $LocalAppData) -Log ${function:Write-Log})

    Remove-LegacyAddin -AddinsBase $AddinsRoot
    foreach ($year in $available) {
        $yearRoot = Join-Path $AddinsRoot $year
        $folder = Join-Path $yearRoot 'BIMproxy'
        New-Item -ItemType Directory -Path $yearRoot -Force | Out-Null
        Copy-FolderSwap -Source (Join-Path $PSScriptRoot "revit\$year") -Target $folder -KeepOld
        $swapped += $folder
        $manifest = Join-Path $yearRoot 'BIMproxy.addin'
        if (-not (Test-Path $manifest)) {
            Copy-Item (Join-Path $PSScriptRoot 'revit\BIMproxy.addin') $manifest -Force
            $newManifests += $manifest
        }
        elseif (Test-OurManifest $manifest) {
            Copy-Item (Join-Path $PSScriptRoot 'revit\BIMproxy.addin') $manifest -Force
        }
        else { Write-Log "Warning: $manifest belongs to something else and was left unchanged." }
        Write-Log "Installed the add-in for Revit $year in $folder"
    }

    # 3. Server: replace the folder content only (settings.json, privacy, audit live next to it).
    New-Item -ItemType Directory -Path $DataRoot -Force | Out-Null
    Copy-FolderSwap -Source (Join-Path $PSScriptRoot 'server') -Target $serverTarget -KeepOld
    $swapped += $serverTarget
    Write-Log "Installed the server in $serverTarget"

    # 4. MCP registration.
    $clientsRegistered = 0
    if (-not $NoClaudeDesktop) {
        $paths = @(if ($ClaudeConfigPaths) { $ClaudeConfigPaths } else { Get-ClaudeDesktopConfigPaths })
        if ($paths.Count -eq 0) { Write-Log 'Claude Desktop config not found: skipped. / Configuration de Claude Desktop introuvable : ignoree.' }
        foreach ($p in $paths) {
            try {
                $backup = Set-ClaudeDesktopMcpEntry -Path $p -ServerExe $serverExe
                $configChanges += [pscustomobject]@{ Path = $p; Backup = $backup }
                $clientsRegistered++
                Write-Log "Claude Desktop: registered in $p (backup: $(if ($backup) { $backup } else { 'none, new file' }))"
            }
            catch {
                Write-Log "Claude Desktop: $p left unchanged. $($_.Exception.Message)"
            }
        }
    }
    if (-not $NoClaudeCode) {
        $claude = Get-Command 'claude' -ErrorAction SilentlyContinue
        if ($claude) {
            # Native stderr output must not throw in Windows PowerShell 5.1: judge by the exit code only.
            $savedPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & $claude.Source mcp remove bimproxy --scope user *> $null
                & $claude.Source mcp add --scope user bimproxy $serverExe *> $null
                $addExit = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $savedPreference
            }
            if ($addExit -eq 0) { Write-Log 'Claude Code: server registered (user scope).'; $clientsRegistered++ }
            else { Write-Log "Claude Code: 'claude mcp add' failed (exit $addExit)." }
        }
        else { Write-Log 'Claude Code not found on PATH: skipped. / Claude Code introuvable : ignore.' }
    }

    # An AI client was looked for (neither -NoClaudeDesktop nor -NoClaudeCode given) and none could be set up.
    $noClient = ($clientsRegistered -eq 0) -and ((-not $NoClaudeDesktop) -or (-not $NoClaudeCode))
}
catch {
    Write-Log "Install failed: $($_.Exception.Message)"
    Undo-Install
    Exit-Install 1
}

# From here the install worked and nothing is rolled back: the previous folders kept for a rollback go, best effort
# (a locked old file only leaves a folder behind, which the next install removes).
foreach ($t in $swapped) {
    if (-not (Complete-FolderSwap -Target $t)) { Write-Log "Note: the previous copy $t.old could not be removed (a file is in use). It is harmless; the next install removes it." }
}

# 5. Update notice: the user's choice, written once the install is done (a failure here never undoes the install).
if ($UpdateNotice) {
    try {
        $notify = if ($UpdateNotice -eq 'on') { 'true' } else { 'false' }
        [IO.File]::WriteAllText((Join-Path $DataRoot 'updates.json'), "{`n  `"notify`": $notify`n}`n", (New-Object Text.UTF8Encoding($false)))
        Write-Log "Update notice: $UpdateNotice. / Avis de nouvelle version : $UpdateNotice."
    }
    catch { Write-Log "Note: the update notice choice could not be saved ($($_.Exception.GetType().Name)); change it in the BIMproxy settings in Revit." }
}

Write-Log ''
if ($noClient) {
    Write-Log 'BIMproxy is installed in Revit, but no AI assistant was found to connect it to (Claude Desktop or Claude Code). Nothing is wrong with BIMproxy: install Claude Desktop or Claude Code, then run this installer again.'
    Write-Log "BIMproxy est installe dans Revit, mais aucun assistant IA n'a ete trouve pour le relier (Claude Desktop ou Claude Code). BIMproxy fonctionne : installez Claude Desktop ou Claude Code, puis relancez cette installation."
    Write-Log "Log / Journal : $logFile"
    Exit-Install 5
}
Write-Log 'BIMproxy is installed. Next steps:'
Write-Log '  1. Restart Claude Desktop (quit it fully, then reopen it).'
Write-Log '  2. Start Revit. Click "Always load" once for BIMproxy (expected: this version is not code-signed yet).'
Write-Log '  3. In Claude, ask: "List the levels of my model".'
Write-Log "Nothing happens? Check that Revit is open with a model, that Claude was restarted, then see docs/install.md (troubleshooting). Log: $logFile"
Write-Log 'BIMproxy est installe. Etapes suivantes :'
Write-Log '  1. Redemarrez Claude Desktop (quittez-le completement puis rouvrez-le).'
Write-Log '  2. Demarrez Revit. Cliquez une fois sur "Toujours charger" pour BIMproxy (normal : cette version n''est pas encore signee).'
Write-Log '  3. Dans Claude, demandez : "Liste les niveaux de ma maquette".'
Write-Log "Rien ne se passe ? Verifiez que Revit est ouvert avec une maquette, que Claude a ete redemarre, puis voir docs/install.fr.md (depannage). Journal : $logFile"
Exit-Install 0
