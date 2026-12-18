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
  4. Registers the MCP server (the installed BIMproxy.Server.exe, no arguments) in the AI assistants. Without -Client:
     Claude Desktop and Claude Code, each when it is found. With -Client: the assistants listed (see -Client).
  5. With -UpdateNotice on|off, records whether BIMproxy may tell the user about new versions (<DataRoot>\updates.json,
     docs/adr/0029-update-notice.md). Without it the previous choice is kept; never chosen means off.
  Exit codes: 0 done, 2 Revit is running, 3 nothing to install (no supported Revit), 4 refused inside a packaged app,
  5 installed but no AI client could be configured (the add-in works; install a client and run this again), 6 Windows Smart App Control is on and blocks this unsigned version (nothing was changed), 1 other error. When the window would close at once (right-click > Run with PowerShell) the script
  waits for Enter before closing; -NoPause turns that off.
  The root folders can be overridden (used by the tests, never needed in normal use). -DataRoot must be a folder
  named BIMproxy and -AddinsRoot a folder named Addins.
  -WhatIf prints what each AI assistant would get and changes nothing at all (no add-in, no server copy, no config file,
  no backup, no log file). -ListClients prints one line per assistant (id, TAB, yes or no, TAB, name) and exits 0.
.PARAMETER Client
  The AI assistants to register BIMproxy in: claude-desktop, claude-code, codex, antigravity, vscode, cursor, gemini, all
  (every assistant found on this PC) or none (register nowhere). Several values: -Client codex,cursor (a comma-separated
  string also works). An unknown value stops the script before anything is changed (exit 1). A named assistant is
  configured even when it was not detected (its config file is created), except Claude Desktop (needs its config folder)
  and Claude Code (needs the claude command). Without -Client: Claude Desktop and Claude Code, each when found.
  -NoClaudeDesktop and -NoClaudeCode still remove these two from the list.
  Exit code 5 (no AI client configured): default run, or -Client with no assistant registered or already up to date (a
  named assistant that is skipped or fails counts as not configured, 'all' with nothing found too). -Client none never gives 5.
.PARAMETER ListClients
  Prints the assistants as lines 'id<TAB>yes|no<TAB>name' (yes: found on this PC) and exits 0 without changing anything.
.PARAMETER ClientConfigRoot
  TEST ONLY: a folder that replaces the user profile, %APPDATA% (<root>\AppData\Roaming), %LOCALAPPDATA%
  (<root>\AppData\Local) and CODEX_HOME (<root>\.codex) for the AI client configs. The PATH is then not searched.
.PARAMETER ClaudeCliPath
  TEST ONLY: the claude command to run instead of the one found on PATH.
.PARAMETER SkipCli
  TEST ONLY: does not run command-line based registrations (Claude Code).
.PARAMETER UpdateNotice
  'on': once a day, the Revit add-in asks GitHub for the number of the latest version and shows a notice when a newer one
  exists (nothing else is sent, nothing is downloaded). 'off': never. Omitted: the previous choice is kept.
.PARAMETER LocalAppData
  Folder whose Packages\Claude_* subfolders are searched for private copies of BIMproxy (tests override it).
.PARAMETER SimulatePackaged
  TEST ONLY: behaves as if the script ran inside a package container.
.PARAMETER SmartAppControlState
  TEST ONLY: replaces the Smart App Control registry read with 'on', 'evaluation', 'off' or 'absent'.
.PARAMETER ContinueWithSmartAppControl
  TEST ONLY: installs even when Smart App Control is on (exit code 6 becomes a warning). Smart App Control blocks the
  unsigned BIMproxy all the same.
.PARAMETER SkipProcessCheck
  TEST ONLY: skips the Revit running check. Never use it on a real install.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$AddinsRoot = (Join-Path $env:APPDATA 'Autodesk\Revit\Addins'),
    [string]$DataRoot = (Join-Path $env:LOCALAPPDATA 'BIMproxy'),
    [string]$ProgramFilesRoot = $env:ProgramFiles,
    [string[]]$ClaudeConfigPaths,
    [string[]]$Client,
    [switch]$ListClients,
    [string]$ClientConfigRoot = '',
    [string]$ClaudeCliPath = '',
    [switch]$SkipCli,
    [string[]]$Years,
    [switch]$NoClaudeDesktop,
    [Alias('SkipClaudeCode')][switch]$NoClaudeCode,
    [switch]$SkipProcessCheck,
    [ValidateSet('', 'on', 'off')][string]$UpdateNotice = '',
    [string]$LocalAppData = $env:LOCALAPPDATA,
    [switch]$SimulatePackaged,
    [ValidateSet('', 'on', 'evaluation', 'off', 'absent')][string]$SmartAppControlState = '',
    [switch]$ContinueWithSmartAppControl,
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

# AI clients: where their configs are (a sandbox folder in the tests), and what this run registers.
$clientRoots = Get-ClientRoots -ConfigRoot $ClientConfigRoot
$noPathProbe = [bool]$ClientConfigRoot

# -ListClients: one line per assistant, nothing is changed (the setup reads it).
if ($ListClients) {
    foreach ($c in @(Get-DetectedClients -Roots $clientRoots -NoPathProbe:$noPathProbe -ClaudeCliPath $ClaudeCliPath)) {
        Write-Output ("{0}`t{1}`t{2}" -f $c.Id, $(if ($c.Detected) { 'yes' } else { 'no' }), $c.Name)
    }
    exit 0
}

$implicitClients = -not $PSBoundParameters.ContainsKey('Client')
$noneRequested = $false
$selectedClients = @()
$undetectedClients = @()
if ($implicitClients) {
    if (-not $NoClaudeDesktop) { $selectedClients += 'claude-desktop' }
    if (-not $NoClaudeCode) { $selectedClients += 'claude-code' }
}
else {
    $request = Resolve-ClientRequest -Value $Client
    $everyone = $script:McpClientIds -join ', '
    if (($request.Tokens.Count -eq 0) -or ($request.Invalid.Count -gt 0) -or (($request.Tokens -contains 'none') -and ($request.Tokens.Count -gt 1))) {
        $what = if ($request.Invalid.Count -gt 0) { "Unknown -Client value: $($request.Invalid -join ', ')." } else { 'Invalid -Client value (empty, or none mixed with other values).' }
        Write-Host "$what Use: $everyone, all or none. Nothing was changed. / Valeur -Client invalide. Utilisez : $everyone, all ou none. Rien n'a ete modifie."
        Exit-Install 1
    }
    if ($request.Tokens -contains 'none') { $noneRequested = $true }
    else {
        $wanted = @($request.Tokens | Where-Object { $script:McpClientIds -contains $_ })
        if ($request.Tokens -contains 'all') {
            $found = @(Get-DetectedClients -Roots $clientRoots -NoPathProbe:$noPathProbe -ClaudeCliPath $ClaudeCliPath)
            $wanted += @($found | Where-Object { $_.Detected } | ForEach-Object { $_.Id })
            $undetectedClients = @($found | Where-Object { -not $_.Detected } | ForEach-Object { $_.Id })
        }
        $selectedClients = @($script:McpClientIds | Where-Object { $wanted -contains $_ })
    }
}
if ($NoClaudeDesktop) { $selectedClients = @($selectedClients | Where-Object { $_ -ne 'claude-desktop' }); $undetectedClients = @($undetectedClients | Where-Object { $_ -ne 'claude-desktop' }) }
if ($NoClaudeCode) { $selectedClients = @($selectedClients | Where-Object { $_ -ne 'claude-code' }); $undetectedClients = @($undetectedClients | Where-Object { $_ -ne 'claude-code' }) }

# One line per assistant: registered / already up to date / skipped / failed.
function Write-ClientSummary {
    param($Results, [bool]$Plan)
    Write-Log 'AI assistants / Assistants IA :'
    foreach ($r in $Results) {
        $label = switch ($r.Status) {
            'registered' { if ($Plan) { 'would be registered / serait enregistre' } else { 'registered / enregistre' } }
            'unchanged' { 'already up to date / deja a jour' }
            'skipped' { 'skipped / ignore' }
            default { 'failed / echec' }
        }
        $line = "  $($r.Name): $label"
        if ($r.Detail) { $line += " - $($r.Detail)" }
        Write-Log $line
    }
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
    if ($WhatIfPreference) { return }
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
    if (($sac -eq 'on') -and $ContinueWithSmartAppControl) {
        Write-Log 'Warning: Smart App Control is on and this version of BIMproxy is not code-signed. Installing anyway, as asked (-ContinueWithSmartAppControl): Windows may block BIMproxy. / Attention : Smart App Control est active et cette version de BIMproxy n''est pas signee. Installation quand meme, comme demande : Windows peut bloquer BIMproxy.'
    }
    elseif ($sac -eq 'on') {
        Write-Log 'Smart App Control is on in Windows. It blocks programs that are not code-signed, and this version of BIMproxy is not code-signed yet, so it cannot run on this PC. Nothing was changed. Options: wait for a signed version of BIMproxy, or turn Smart App Control off in Windows Security (App and browser control > Smart App Control settings). Turning it off lowers a Windows protection: it is your choice. / Smart App Control est active dans Windows. Il bloque les programmes non signes, et cette version de BIMproxy n''est pas encore signee : elle ne peut pas fonctionner sur ce PC. Rien n''a ete modifie. Options : attendre une version signee de BIMproxy, ou desactiver Smart App Control dans Securite Windows (Controle des applications et du navigateur > Parametres de Smart App Control). Le desactiver abaisse une protection de Windows : c''est votre choix.'
        Exit-Install 6
    }
    if ($sac -eq 'evaluation') {
        Write-Log 'Note: Smart App Control is in evaluation mode; if Windows turns it on, BIMproxy will be blocked until a signed version exists. / Note : Smart App Control est en mode evaluation ; si Windows l''active, BIMproxy sera bloque jusqu''a une version signee.'
    }

    # 1. Running programs.
    if ((-not $SkipProcessCheck) -and (-not $WhatIfPreference)) {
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

    # -WhatIf: say what each assistant would get, change nothing.
    if ($WhatIfPreference) {
        Write-Log 'What if: nothing is changed (no add-in, no server, no config file, no backup). / Simulation : rien n''est modifie (ni module Revit, ni serveur, ni configuration, ni sauvegarde).'
        Write-Log "What if: would install the add-in for Revit $($available -join ', ') and the server in $serverTarget"
        $plan = @()
        foreach ($id in $undetectedClients) { $plan += New-McpClientResult $id 'skipped' 'not detected / non detecte' }
        foreach ($id in $selectedClients) {
            $plan += Register-McpClient -Id $id -ServerExe $serverExe -Roots $clientRoots -ClaudeConfigPaths $ClaudeConfigPaths -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$noPathProbe -SkipCli:$SkipCli -PlanOnly
        }
        Write-ClientSummary -Results $plan -Plan $true
        Exit-Install 0
    }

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

    # A zip saved by a browser marks every file as downloaded from the Internet: Revit 2024 refuses such add-ins and SmartScreen warns on the server.
    $installedPaths = @($serverTarget) + @($swapped) + @($available | ForEach-Object { Join-Path (Join-Path $AddinsRoot $_) 'BIMproxy.addin' })
    $unmarked = Remove-InternetMark -Paths ($installedPaths | Select-Object -Unique)
    Write-Log "Removed the Internet mark from $unmarked files"

    # 4. MCP registration: one entry named bimproxy per assistant (see Register-McpClient in install-lib.ps1).
    $clientResults = @()
    foreach ($id in $undetectedClients) { $clientResults += New-McpClientResult $id 'skipped' 'not detected / non detecte' }
    foreach ($id in $selectedClients) {
        $r = Register-McpClient -Id $id -ServerExe $serverExe -Roots $clientRoots -ClaudeConfigPaths $ClaudeConfigPaths -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$noPathProbe -SkipCli:$SkipCli
        foreach ($c in $r.Changes) { $configChanges += $c }
        $clientResults += $r
    }
    Write-ClientSummary -Results $clientResults -Plan $false
    $clientsRegistered = @($clientResults | Where-Object { ($_.Status -eq 'registered') -or ($_.Status -eq 'unchanged') }).Count

    # An AI client was looked for and none could be set up. The default run looks for Claude only when it was not turned off.
    if ($noneRequested) { $noClient = $false }
    elseif ($implicitClients) { $noClient = ($clientsRegistered -eq 0) -and ((-not $NoClaudeDesktop) -or (-not $NoClaudeCode)) }
    else { $noClient = ($clientsRegistered -eq 0) }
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
    if ($implicitClients) {
        Write-Log 'BIMproxy is installed in Revit, but no AI assistant was found to connect it to (Claude Desktop or Claude Code). Nothing is wrong with BIMproxy: install Claude Desktop or Claude Code, then run this installer again.'
        Write-Log "BIMproxy est installe dans Revit, mais aucun assistant IA n'a ete trouve pour le relier (Claude Desktop ou Claude Code). BIMproxy fonctionne : installez Claude Desktop ou Claude Code, puis relancez cette installation."
    }
    else {
        Write-Log 'BIMproxy is installed in Revit, but no AI assistant could be connected (see the list above). Nothing is wrong with BIMproxy: install the assistant, then run this installer again.'
        Write-Log "BIMproxy est installe dans Revit, mais aucun assistant IA n'a pu etre relie (voir la liste ci-dessus). BIMproxy fonctionne : installez l'assistant, puis relancez cette installation."
    }
    Write-Log "Log / Journal : $logFile"
    Exit-Install 5
}
Write-Log 'BIMproxy is installed. Next steps:'
if ($implicitClients) { Write-Log '  1. Restart Claude Desktop (quit it fully, then reopen it).' }
else { Write-Log '  1. Restart your AI assistant (quit it fully, then reopen it).' }
Write-Log '  2. Start Revit. Click "Always load" once for BIMproxy (expected: this version is not code-signed yet).'
Write-Log '  3. In your AI assistant, ask: "List the levels of my model".'
Write-Log "Nothing happens? Check that Revit is open with a model, that the assistant was restarted, then see docs/install.md (troubleshooting). Log: $logFile"
Write-Log 'BIMproxy est installe. Etapes suivantes :'
if ($implicitClients) { Write-Log '  1. Redemarrez Claude Desktop (quittez-le completement puis rouvrez-le).' }
else { Write-Log '  1. Redemarrez votre assistant IA (quittez-le completement puis rouvrez-le).' }
Write-Log '  2. Demarrez Revit. Cliquez une fois sur "Toujours charger" pour BIMproxy (normal : cette version n''est pas encore signee).'
Write-Log '  3. Dans votre assistant IA, demandez : "Liste les niveaux de ma maquette".'
Write-Log "Rien ne se passe ? Verifiez que Revit est ouvert avec une maquette, que l'assistant a ete redemarre, puis voir docs/fr/install.md (depannage). Journal : $logFile"
Exit-Install 0
