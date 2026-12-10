# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

# Shared helpers of install.ps1, uninstall.ps1 and scripts/deploy.ps1. Dot-source it. ASCII only.
# Compatible with Windows PowerShell 5.1 and PowerShell 7. No network access.

$script:BimproxyAddInId = '8d2f6c41-5e7a-4b39-a1c8-3f9e2d7b6a10'

# Removes what the pre-rename install created: the old manifest and the old add-in folder, in every Revit year
# under $AddinsBase (the ...\Autodesk\Revit\Addins folder). The same AddInId loaded twice would break Revit, so
# the old manifest is removed only when it carries our AddInId; the old folder only when it holds our loader.
function Remove-LegacyAddin {
    param([Parameter(Mandatory)][string]$AddinsBase)
    $legacyName = 'BIM' + 'node'
    if (-not (Test-Path $AddinsBase)) { return }
    foreach ($yearFolder in Get-ChildItem $AddinsBase -Directory) {
        $oldManifest = Join-Path $yearFolder.FullName "$legacyName.addin"
        if ((Test-Path $oldManifest) -and ((Get-Content $oldManifest -Raw) -match [regex]::Escape($script:BimproxyAddInId))) {
            Remove-Item $oldManifest -Force
            Write-Host "Removed old manifest $oldManifest"
        }
        $oldFolder = Join-Path $yearFolder.FullName $legacyName
        if ((Test-Path $oldFolder) -and (Test-Path (Join-Path $oldFolder "$legacyName.Revit.Loader.dll"))) {
            Remove-Item $oldFolder -Recurse -Force
            Write-Host "Removed old add-in folder $oldFolder"
        }
    }
}

# Existing Claude Desktop config files: the classic location (%APPDATA%\Claude) and the packaged-app locations
# (%LOCALAPPDATA%\Claude-Data\<id>). When none exists, returns the classic path so that it is created.
function Get-ClaudeDesktopConfigPaths {
    param([string]$AppData = $env:APPDATA, [string]$LocalAppData = $env:LOCALAPPDATA)
    $found = @()
    $classic = Join-Path $AppData 'Claude\claude_desktop_config.json'
    if (Test-Path $classic) { $found += $classic }
    $packaged = Join-Path $LocalAppData 'Claude-Data'
    if (Test-Path $packaged) {
        foreach ($d in Get-ChildItem $packaged -Directory) {
            $p = Join-Path $d.FullName 'claude_desktop_config.json'
            if (Test-Path $p) { $found += $p }
        }
    }
    if ($found.Count -eq 0 -and (Test-Path (Join-Path $AppData 'Claude'))) { $found += $classic }
    return $found
}

# True when the parsed JSON object has the property (safe under strict mode, also for an empty object).
function Test-JsonProperty {
    param($Object, [string]$Name)
    return @($Object.PSObject.Properties | Where-Object { $_.Name -eq $Name }).Count -gt 0
}

# Atomic write: the text goes to <path>.tmp first, then replaces the file (or is moved when the file is absent).
function Write-Utf8NoBom {
    param([string]$Path, [string]$Text)
    $tmp = "$Path.tmp"
    [System.IO.File]::WriteAllText($tmp, $Text, (New-Object System.Text.UTF8Encoding($false)))
    if (Test-Path $Path) {
        $replaced = "$Path.replaced"
        [System.IO.File]::Replace($tmp, $Path, $replaced)
        Remove-Item $replaced -Force
    }
    else { [System.IO.File]::Move($tmp, $Path) }
}

# Reads a config file as a JSON object. Returns $null for a missing or empty file.
# Throws when the content is not a valid JSON object (the callers then change nothing).
# On PowerShell 7 date-like strings stay strings (-DateKind String) so that they are written back unchanged.
# Windows PowerShell 5.1 re-serializes some characters as \uXXXX escapes (for example < > & '): still valid JSON.
function Read-ClaudeConfig {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path $Path)) { return $null }
    $raw = [System.IO.File]::ReadAllText($Path)
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    try {
        if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $obj = $raw | ConvertFrom-Json -DateKind String }
        else { $obj = $raw | ConvertFrom-Json }
    }
    catch { throw "Invalid JSON in ${Path}: $($_.Exception.Message)" }
    if ($null -eq $obj -or $obj -isnot [System.Management.Automation.PSCustomObject]) { throw "Invalid config in ${Path}: the root is not a JSON object." }
    return $obj
}

# Writes a timestamped copy and keeps only the 3 latest backups of that file.
function Backup-ClaudeConfig {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path $Path)) { return '' }
    $backup = "$Path.bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
    Copy-Item $Path $backup
    $leaf = Split-Path $Path -Leaf
    $old = @(Get-ChildItem (Split-Path $Path) -Filter "$leaf.bak-*" -File | Sort-Object Name -Descending | Select-Object -Skip 3)
    foreach ($f in $old) { Remove-Item $f.FullName -Force }
    return $backup
}

# Adds or replaces only mcpServers.bimproxy. Every other key and server is kept. Creates the file (and its folder)
# when missing. Refuses an invalid JSON file, or an mcpServers that is not an object, without changing anything.
# Returns the backup path ('' if none).
function Set-ClaudeDesktopMcpEntry {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$ServerExe)
    $obj = Read-ClaudeConfig -Path $Path
    if ($null -eq $obj) { $obj = [pscustomobject]@{} }
    $entry = [pscustomobject]@{ command = $ServerExe; args = @() }
    if (Test-JsonProperty $obj 'mcpServers') {
        if ($obj.mcpServers -isnot [System.Management.Automation.PSCustomObject]) { throw "Invalid config in ${Path}: mcpServers is not a JSON object. Nothing was changed." }
        if (Test-JsonProperty $obj.mcpServers 'bimproxy') { $obj.mcpServers.bimproxy = $entry }
        else { $obj.mcpServers | Add-Member -NotePropertyName 'bimproxy' -NotePropertyValue $entry }
    }
    else {
        $obj | Add-Member -NotePropertyName 'mcpServers' -NotePropertyValue ([pscustomobject]@{ bimproxy = $entry })
    }
    $json = $obj | ConvertTo-Json -Depth 32
    $backup = Backup-ClaudeConfig -Path $Path
    $dir = Split-Path $Path
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    Write-Utf8NoBom -Path $Path -Text $json
    return $backup
}

# Removes only mcpServers.bimproxy. Does nothing (no backup) when the file or the entry is absent. When that leaves an
# empty mcpServers it is removed too, and when nothing else is left in the file (the file only existed for BIMproxy) the
# file itself is deleted (a backup is written first). Returns the backup path ('' if none).
function Remove-ClaudeDesktopMcpEntry {
    param([Parameter(Mandatory)][string]$Path)
    $obj = Read-ClaudeConfig -Path $Path
    if ($null -eq $obj) { return '' }
    if (-not (Test-JsonProperty $obj 'mcpServers')) { return '' }
    if ($obj.mcpServers -isnot [System.Management.Automation.PSCustomObject]) { return '' }
    if (-not (Test-JsonProperty $obj.mcpServers 'bimproxy')) { return '' }
    $obj.mcpServers.PSObject.Properties.Remove('bimproxy')
    if (@($obj.mcpServers.PSObject.Properties).Count -eq 0) { $obj.PSObject.Properties.Remove('mcpServers') }
    $backup = Backup-ClaudeConfig -Path $Path
    if (@($obj.PSObject.Properties).Count -eq 0) { Remove-Item $Path -Force }
    else { Write-Utf8NoBom -Path $Path -Text ($obj | ConvertTo-Json -Depth 32) }
    return $backup
}

# Removes the backups Backup-ClaudeConfig wrote next to a Claude config file (<name>.bak-*). Returns how many.
function Remove-ClaudeConfigBackups {
    param([Parameter(Mandatory)][string]$Path)
    $dir = Split-Path $Path
    if (-not (Test-Path $dir)) { return 0 }
    $leaf = Split-Path $Path -Leaf
    $old = @(Get-ChildItem $dir -Filter "$leaf.bak-*" -File)
    foreach ($f in $old) { Remove-Item $f.FullName -Force }
    return $old.Count
}

# Safety nets against a wrong -DataRoot / -AddinsRoot (the scripts delete folders below them).
function Assert-DataRoot {
    param([Parameter(Mandatory)][string]$Path)
    if ((Split-Path $Path.TrimEnd([char]92, [char]47) -Leaf) -ne 'BIMproxy') { throw "Refused: -DataRoot must be a folder named BIMproxy (got '$Path')." }
}

function Assert-AddinsRoot {
    param([Parameter(Mandatory)][string]$Path)
    if ((Split-Path $Path.TrimEnd([char]92, [char]47) -Leaf) -ne 'Addins') { throw "Refused: -AddinsRoot must be a folder named Addins (got '$Path')." }
}

# True when the file is a Revit manifest that carries our AddInId.
function Test-OurManifest {
    param([string]$Path)
    return (Test-Path $Path) -and ((Get-Content $Path -Raw) -match [regex]::Escape($script:BimproxyAddInId))
}

# Copies the content of Source to Target through a stage folder: <Target>.new is filled first, then the old folder
# is renamed <Target>.old, the new one takes its place and .old is deleted. On failure the old folder is put back,
# so a working copy always remains.
function Copy-FolderSwap {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Target, [switch]$KeepOld)
    $new = "$Target.new"
    $old = "$Target.old"
    foreach ($leftover in @($new, $old)) { if (Test-Path $leftover) { Remove-Item $leftover -Recurse -Force } }
    New-Item -ItemType Directory -Path $new -Force | Out-Null
    try { Copy-Item (Join-Path $Source '*') $new -Recurse -Force }
    catch {
        Remove-Item $new -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
    try {
        if (Test-Path $Target) { Move-Item $Target $old }
        Move-Item $new $Target
    }
    catch {
        if ((-not (Test-Path $Target)) -and (Test-Path $old)) { Move-Item $old $Target }
        elseif ((Test-Path $Target) -and (Test-Path $old)) {
            # The rename fell back to copy-then-delete and stopped half way (a locked file): the copy in .old is complete,
            # what is missing from Target is put back from it, then the copy goes. A locked file is already in place.
            Copy-Item (Join-Path $old '*') $Target -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path $new) { Remove-Item $new -Recurse -Force -ErrorAction SilentlyContinue }
        throw
    }
    # With -KeepOld the previous folder stays as <Target>.old until Complete-FolderSwap / Undo-FolderSwap.
    if ((-not $KeepOld) -and (Test-Path $old)) { Remove-Item $old -Recurse -Force }
}

# Final step of a successful install: drops the previous folder kept by Copy-FolderSwap -KeepOld. Best effort: the
# install already worked, so a locked file in the old folder only leaves it behind (the next install removes it).
# Returns $true when the old folder is gone.
function Complete-FolderSwap {
    param([Parameter(Mandatory)][string]$Target)
    if (-not (Test-Path "$Target.old")) { return $true }
    try { Remove-Item "$Target.old" -Recurse -Force; return $true }
    catch { return $false }
}

# Undoes a Copy-FolderSwap -KeepOld that had succeeded: the new folder goes, the previous one comes back (a fresh
# install, with no previous folder, leaves nothing).
function Undo-FolderSwap {
    param([Parameter(Mandatory)][string]$Target)
    if (Test-Path $Target) { Remove-Item $Target -Recurse -Force }
    if (Test-Path "$Target.old") { Move-Item "$Target.old" $Target }
}

# Revit years (2024-2027) to install for: the Revit.exe exists under ProgramFilesRoot\Autodesk\Revit <year>, or the
# user add-ins folder for that year already exists.
function Get-InstalledRevitYears {
    param([string]$ProgramFilesRoot = $env:ProgramFiles, [string]$AddinsBase)
    $years = @()
    foreach ($y in 2024..2027) {
        $exe = Join-Path $ProgramFilesRoot "Autodesk\Revit $y\Revit.exe"
        if ((Test-Path $exe) -or (Test-Path (Join-Path $AddinsBase "$y"))) { $years += "$y" }
    }
    return $years
}

# ---- Smart App Control ---------------------------------------------------------------------------------
# Windows Smart App Control blocks programs that are not code-signed. Registry value
# HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy\VerifiedAndReputablePolicyState: 0 off, 1 on, 2 evaluation.

# Returns 'on', 'evaluation', 'off' or 'absent' (value missing or unreadable: never a reason to stop).
# -Override (tests only) replaces the registry read with one of those four words.
function Get-SmartAppControlState {
    param([string]$Override = '')
    if ($Override) { return $Override }
    try {
        $value = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -Name 'VerifiedAndReputablePolicyState' -ErrorAction Stop).VerifiedAndReputablePolicyState
        switch ([int]$value) {
            1 { return 'on' }
            2 { return 'evaluation' }
            0 { return 'off' }
            default { return 'absent' }
        }
    }
    catch { return 'absent' }
}

# True when the file carries a valid Authenticode signature (a release built and signed by release.yml): Smart App
# Control lets signed programs run, so the install is not refused. An unsigned or unreadable file is never trusted.
function Test-ScriptSigned {
    param([string]$Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return $false }
    try { return ((Get-AuthenticodeSignature -LiteralPath $Path -ErrorAction Stop).Status -eq 'Valid') }
    catch { return $false }
}

# ---- Packaged (MSIX) Claude Desktop -------------------------------------------------------------------
# A process started by a packaged app (Claude Desktop, its MCP servers, the commands of its Code tab) runs in the
# package container: its writes below %LOCALAPPDATA% go to <package>\LocalCache\Local and shadow the real files.

# True when the current process has a package identity (it runs inside a package container).
# Uses GetCurrentPackageFullName: APPMODEL_ERROR_NO_PACKAGE (15700) means a normal process.
function Test-InPackageContainer {
    if (-not ('BimproxyPackageProbe' -as [type])) {
        Add-Type -TypeDefinition 'using System; using System.Text; using System.Runtime.InteropServices; public static class BimproxyPackageProbe { [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref int length, StringBuilder name); }'
    }
    $length = 0
    $name = New-Object System.Text.StringBuilder 512
    return ([BimproxyPackageProbe]::GetCurrentPackageFullName([ref]$length, $name) -ne 15700)
}

# Package roots of Claude Desktop: <LocalAppData>\Packages\Claude_*.
function Get-ClaudePackageRoots {
    param([string]$LocalAppData = $env:LOCALAPPDATA)
    $packages = Join-Path $LocalAppData 'Packages'
    if (-not (Test-Path $packages)) { return @() }
    return @(Get-ChildItem $packages -Directory -Filter 'Claude_*' | ForEach-Object { $_.FullName })
}

# Puts back what Hide-ShadowedCopies renamed (rollback of a failed install).
function Restore-ShadowedCopies {
    param($Renamed, [scriptblock]$Log = { param($m) Write-Host $m })
    foreach ($r in @($Renamed)) {
        if ($null -eq $r) { continue }
        try { if ((Test-Path $r.To) -and -not (Test-Path $r.From)) { Move-Item -LiteralPath $r.To -Destination $r.From } }
        catch { & $Log "Rollback: cannot restore $($r.From): $($_.Exception.Message)" }
    }
}

# Renames the private copies of the BIMproxy server and add-in that a packaged app left in its LocalCache to
# <name>.shadowed-<timestamp> (never deletes). Returns one object per rename (From, To) so that a failed install can
# put them back with Restore-ShadowedCopies. Other private files (settings.json, sessions) are only reported.
function Hide-ShadowedCopies {
    param([string[]]$PackageRoots, [scriptblock]$Log = { param($m) Write-Host $m })
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $renamed = @()
    foreach ($pkg in $PackageRoots) {
        $candidates = @()
        $privateData = Join-Path $pkg 'LocalCache\Local\BIMproxy'
        $privateServer = Join-Path $privateData 'server'
        if (Test-Path $privateServer) { $candidates += $privateServer }
        $privateAddins = Join-Path $pkg 'LocalCache\Roaming\Autodesk\Revit\Addins'
        if (Test-Path $privateAddins) {
            foreach ($yearFolder in Get-ChildItem $privateAddins -Directory) {
                $candidates += @(Get-ChildItem $yearFolder.FullName -Filter 'BIMproxy*' |
                        Where-Object { $_.Name -notlike '*.shadowed-*' } | ForEach-Object { $_.FullName })
            }
        }
        foreach ($from in $candidates) {
            $to = "$from.shadowed-$stamp"
            $n = 1
            while (Test-Path $to) { $to = "$from.shadowed-$stamp-$n"; $n++ }
            try { Move-Item -LiteralPath $from -Destination $to }
            catch {
                Restore-ShadowedCopies -Renamed $renamed -Log $Log
                throw "Cannot rename the private copy $from ($($_.Exception.Message))."
            }
            $renamed += [pscustomobject]@{ From = $from; To = $to }
            & $Log "Packaged Claude Desktop: private copy $from renamed to $to"
        }
        foreach ($name in @('settings.json', 'sessions')) {
            if (Test-Path (Join-Path $privateData $name)) { & $Log "Packaged Claude Desktop: a private $name exists in $privateData and was left alone; the server and Revit may read different files." }
        }
    }
    return $renamed
}

# Stops the BIMproxy server of this install when an AI client (Claude Desktop) has it running: its files cannot be
# replaced or deleted while it runs. Only the process whose executable is exactly $ServerExe is stopped. The client
# starts it again when it restarts. Returns the number of processes stopped.
function Stop-BimproxyServer {
    param([Parameter(Mandatory)][string]$ServerExe, [int]$TimeoutSeconds = 5)
    $mine = @(Get-Process -Name 'BIMproxy.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq $ServerExe) })
    foreach ($p in $mine) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline -and @(Get-Process -Name 'BIMproxy.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq $ServerExe) }).Count -gt 0) { Start-Sleep -Milliseconds 200 }
    return $mine.Count
}

# True when a folder or file carries a mark of the pre-rename product: its Revit loader (in the folder, or named by an add-in
# manifest), or the layout of its data folder (settings.json or an audit folder). A folder of the same name that belongs to
# another program has none of these and is never deleted.
function Test-LegacyProductMark {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$LegacyName)
    $loader = "$LegacyName.Revit.Loader"
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        try { return [bool](Select-String -LiteralPath $Path -Pattern $loader -SimpleMatch -Quiet) } catch { return $false }
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return $false }
    if (Test-Path -LiteralPath (Join-Path $Path 'settings.json') -PathType Leaf) { return $true }
    if (Test-Path -LiteralPath (Join-Path $Path 'audit') -PathType Container) { return $true }
    return $null -ne (Get-ChildItem -LiteralPath $Path -Recurse -Depth 3 -Filter "$loader.dll" -File -ErrorAction SilentlyContinue | Select-Object -First 1)
}

# Everything BIMproxy left in the private copies of a packaged Claude Desktop (and the data of the pre-rename product,
# there and next to the data root): the whole private BIMproxy data folder, the private add-in folders (including the
# *.shadowed-* copies renamed aside) and the legacy data folders. Used by uninstall -RemoveUserData. Names are exact
# (BIMproxy, BIMproxy.addin, and the legacy ones, each with an optional .shadowed-* suffix); a legacy-named folder is
# removed only when it carries a mark of the old product (Test-LegacyProductMark). Returns the folders removed.
function Remove-PackagedBimproxyData {
    param([string[]]$PackageRoots, [string]$DataRoot, [scriptblock]$Log = { param($m) Write-Host $m })
    $legacyName = 'BIM' + 'node'
    $targets = @()
    $legacyTargets = @()
    $addinName = '^(BIMproxy|' + [regex]::Escape($legacyName) + ')(\.addin)?(\.shadowed-.+)?$'
    foreach ($pkg in $PackageRoots) {
        $targets += Join-Path $pkg 'LocalCache\Local\BIMproxy'
        $legacyTargets += Join-Path $pkg "LocalCache\Local\$legacyName"
        $privateAddins = Join-Path $pkg 'LocalCache\Roaming\Autodesk\Revit\Addins'
        if (Test-Path $privateAddins) {
            foreach ($yearFolder in Get-ChildItem $privateAddins -Directory) {
                foreach ($item in @(Get-ChildItem $yearFolder.FullName -Force | Where-Object { $_.Name -match $addinName })) {
                    if ($item.Name -like "$legacyName*") { $legacyTargets += $item.FullName } else { $targets += $item.FullName }
                }
            }
        }
    }
    if ($DataRoot) { $legacyTargets += Join-Path (Split-Path $DataRoot.TrimEnd([char]92, [char]47)) $legacyName }
    foreach ($t in $legacyTargets) {
        if (-not (Test-Path -LiteralPath $t)) { continue }
        if (Test-LegacyProductMark -Path $t -LegacyName $legacyName) { $targets += $t }
        else { & $Log "Kept $t (it does not look like BIMproxy data)." }
    }
    $removed = @()
    foreach ($t in $targets) {
        if (-not (Test-Path -LiteralPath $t)) { continue }
        try { Remove-Item -LiteralPath $t -Recurse -Force; $removed += $t; & $Log "Removed $t" }
        catch { & $Log "Cannot remove ${t}: $($_.Exception.Message)" }
    }
    return $removed
}

# ---- Closing the window -----------------------------------------------------------------------------------------------
# "Run with PowerShell" (right click) opens a console that closes as soon as the script ends: the messages would never be
# read. The scripts then wait for Enter. They never wait when the output or the input is redirected (tests, setup.exe, an
# AI client), when the console is hidden, when the console is shared with another program (a terminal the user already had
# open), or with -NoPause.

# Pure decision, so that it can be tested: pause only for a script started by a PowerShell that owns its own visible console.
function Test-ShouldPauseOnExit {
    param([int]$ConsoleProcessCount, [bool]$ConsoleVisible, [bool]$OutputRedirected, [bool]$InputRedirected, [string[]]$CommandLineArgs, [switch]$NoPause)
    if ($NoPause) { return $false }
    if ($OutputRedirected -or $InputRedirected) { return $false }
    if (-not $ConsoleVisible) { return $false }
    if ($ConsoleProcessCount -ne 1) { return $false }
    # An interactive PowerShell window has no -File / -Command: the user is at a prompt and the window stays.
    return @($CommandLineArgs | Where-Object { $_ -match '^-(c|command|f|file)$' }).Count -gt 0
}

# Waits for Enter when the window would close at once. Never throws.
function Invoke-ExitPause {
    param([switch]$NoPause)
    try {
        if ($NoPause) { return }
        if (-not ('BimproxyConsoleProbe' -as [type])) {
            Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class BimproxyConsoleProbe { [DllImport("kernel32.dll")] public static extern uint GetConsoleProcessList(uint[] list, uint count); [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow(); [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd); }'
        }
        $list = New-Object 'uint32[]' 8
        $count = [int][BimproxyConsoleProbe]::GetConsoleProcessList($list, 8)
        $window = [BimproxyConsoleProbe]::GetConsoleWindow()
        $visible = ($window -ne [IntPtr]::Zero) -and [BimproxyConsoleProbe]::IsWindowVisible($window)
        if (Test-ShouldPauseOnExit -ConsoleProcessCount $count -ConsoleVisible $visible -OutputRedirected ([Console]::IsOutputRedirected) -InputRedirected ([Console]::IsInputRedirected) -CommandLineArgs ([Environment]::GetCommandLineArgs())) {
            Write-Host ''
            Read-Host 'Press Enter to close this window. / Appuyez sur Entree pour fermer cette fenetre' | Out-Null
        }
    }
    catch { Write-Verbose "No pause: $($_.Exception.Message)" }
}
