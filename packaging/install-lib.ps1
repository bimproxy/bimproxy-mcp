# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

# Shared helpers of install.ps1, uninstall.ps1 and scripts/deploy.ps1. Dot-source it. ASCII only.
# Compatible with Windows PowerShell 5.1 and PowerShell 7. No network access.

$script:BimproxyAddInId = '8d2f6c41-5e7a-4b39-a1c8-3f9e2d7b6a10'

# Removes what the pre-rename install created: the old manifest and the old add-in folder, in every Revit year
# under $AddinsBase (the ...\Autodesk\Revit\Addins folder). The same AddInId loaded twice would break Revit, so
# the old manifest is removed only when it carries the BIMproxy AddInId; the old folder only when it holds the BIMproxy loader.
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

# Removes the backups the installer wrote next to a client config file: <name>.bak-* (Claude Desktop, Backup-ClaudeConfig)
# and <name>.bimproxy-*.bak (the other clients, Backup-ClientConfig). Returns how many.
function Remove-ClaudeConfigBackups {
    param([Parameter(Mandatory)][string]$Path)
    $dir = Split-Path $Path
    if (-not (Test-Path $dir)) { return 0 }
    $leaf = Split-Path $Path -Leaf
    $old = @(Get-ChildItem $dir -Filter "$leaf.bak-*" -File) + @(Get-ChildItem $dir -Filter "$leaf.bimproxy-*.bak" -File)
    foreach ($f in $old) { Remove-Item $f.FullName -Force }
    return $old.Count
}

# The backups the installer wrote next to the config of another assistant (<file>.bimproxy-<timestamp>.bak), and nothing else.
function Remove-ClientConfigBackups {
    param([Parameter(Mandatory)][string]$Path)
    $dir = Split-Path $Path
    if (-not (Test-Path -LiteralPath $dir)) { return 0 }
    $leaf = Split-Path $Path -Leaf
    $old = @(Get-ChildItem -LiteralPath $dir -Filter "$leaf.bimproxy-*.bak" -File)
    foreach ($f in $old) { Remove-Item -LiteralPath $f.FullName -Force }
    return $old.Count
}

# Every config file of the other assistants where the installer may have written, present or not (the backups of a file
# deleted because it held only BIMproxy are next to where it was).
function Get-OtherClientConfigPaths {
    param([Parameter(Mandatory)]$Roots)
    $paths = @(foreach ($id in @('codex', 'vscode', 'cursor', 'gemini')) { Get-ClientTargetPaths -Id $id -Roots $Roots })
    $paths += Join-Path $Roots.UserHome '.gemini\config\mcp_config.json'
    $paths += Join-Path $Roots.UserHome '.gemini\antigravity\mcp_config.json'
    return @($paths)
}

# ---- AI clients ---------------------------------------------------------------------------------------------------
# One entry named 'bimproxy' (the installed BIMproxy.Server.exe, no arguments) is registered in each AI assistant the user
# asks for. Seven clients: claude-desktop, claude-code, codex, antigravity, vscode, cursor, gemini. Every config path
# derives from a Roots object (Get-ClientRoots), so that the tests run on a sandbox folder and never on the real user files.

$script:McpClientIds = @('claude-desktop', 'claude-code', 'codex', 'antigravity', 'vscode', 'cursor', 'gemini')
$script:McpClientNames = @{
    'claude-desktop' = 'Claude Desktop'
    'claude-code'    = 'Claude Code'
    'codex'          = 'Codex'
    'antigravity'    = 'Antigravity'
    'vscode'         = 'Visual Studio Code'
    'cursor'         = 'Cursor'
    'gemini'         = 'Gemini CLI'
}

# The folders client configs live in. With -ConfigRoot (tests) everything is below that folder: it replaces the user profile
# (<root>), %APPDATA% (<root>\AppData\Roaming), %LOCALAPPDATA% (<root>\AppData\Local) and CODEX_HOME (<root>\.codex).
function Get-ClientRoots {
    param([string]$ConfigRoot = '')
    if ($ConfigRoot) {
        return [pscustomobject]@{
            Sandboxed    = $true
            UserHome     = $ConfigRoot
            AppData      = (Join-Path $ConfigRoot 'AppData\Roaming')
            LocalAppData = (Join-Path $ConfigRoot 'AppData\Local')
            CodexHome    = (Join-Path $ConfigRoot '.codex')
        }
    }
    $userHome = $env:USERPROFILE
    if (-not $userHome) { $userHome = [Environment]::GetFolderPath('UserProfile') }
    $codexHome = $env:CODEX_HOME
    if (-not $codexHome) { $codexHome = Join-Path $userHome '.codex' }
    return [pscustomobject]@{
        Sandboxed    = $false
        UserHome     = $userHome
        AppData      = $env:APPDATA
        LocalAppData = $env:LOCALAPPDATA
        CodexHome    = $codexHome
    }
}

# Splits the value of -Client (several strings, or one comma-separated string) into lower-case words and reports the
# words that are not a client id, 'all' or 'none'.
function Resolve-ClientRequest {
    param([string[]]$Value)
    $tokens = @()
    foreach ($v in @($Value)) {
        if ([string]::IsNullOrWhiteSpace($v)) { continue }
        $tokens += @($v -split '[,;\s]+' | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
    }
    $valid = $script:McpClientIds + @('all', 'none')
    $invalid = @($tokens | Where-Object { $valid -notcontains $_ })
    return [pscustomobject]@{ Tokens = @($tokens | Select-Object -Unique); Invalid = $invalid }
}

# True when a program of that name is found on PATH.
function Test-CommandOnPath {
    param([Parameter(Mandatory)][string]$Name)
    return $null -ne (Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)
}

# Full path of the Claude Code CLI, or ''. -ClaudeCliPath (tests) replaces the PATH search; -NoPathProbe turns the search off.
function Get-ClaudeCliPath {
    param([string]$ClaudeCliPath = '', [switch]$NoPathProbe)
    if ($ClaudeCliPath) {
        if (Test-Path -LiteralPath $ClaudeCliPath -PathType Leaf) { return $ClaudeCliPath }
        return ''
    }
    if ($NoPathProbe) { return '' }
    $found = Get-Command 'claude' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { return $found.Source }
    return ''
}

# The config files of a file-based client. For antigravity -All also returns the legacy file when it exists.
function Get-ClientTargetPaths {
    param([Parameter(Mandatory)][string]$Id, [Parameter(Mandatory)]$Roots, [switch]$All)
    switch ($Id) {
        # https://modelcontextprotocol.io/docs/develop/connect-local-servers
        'claude-desktop' { return @(Get-ClaudeDesktopConfigPaths -AppData $Roots.AppData -LocalAppData $Roots.LocalAppData) }
        # https://developers.openai.com/codex/mcp
        'codex' { return @(Join-Path $Roots.CodexHome 'config.toml') }
        # https://antigravity.google/docs/mcp/ : the global file; ~/.gemini/antigravity holds caches. A legacy file is used
        # only when the global one is absent.
        'antigravity' {
            $global = Join-Path $Roots.UserHome '.gemini\config\mcp_config.json'
            $legacy = Join-Path $Roots.UserHome '.gemini\antigravity\mcp_config.json'
            if ($All) { return @(@($global, $legacy) | Where-Object { Test-Path -LiteralPath $_ }) }
            if ((-not (Test-Path -LiteralPath $global)) -and (Test-Path -LiteralPath $legacy)) { return @($legacy) }
            return @($global)
        }
        # https://code.visualstudio.com/docs/copilot/customization/mcp-servers (user profile)
        'vscode' { return @(Join-Path $Roots.AppData 'Code\User\mcp.json') }
        # Location from Cursor's docs (https://cursor.com/docs/context/mcp), not re-checked.
        'cursor' { return @(Join-Path $Roots.UserHome '.cursor\mcp.json') }
        # https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md
        'gemini' { return @(Join-Path $Roots.UserHome '.gemini\settings.json') }
        default { return @() }
    }
}

# Every client with whether it looks installed and where its config goes: objects { Id, Name, Detected, Target }.
# -NoPathProbe: only folders and files are looked at, never the PATH (tests).
function Get-DetectedClients {
    param([Parameter(Mandatory)]$Roots, [switch]$NoPathProbe, [string]$ClaudeCliPath = '')
    $probe = -not $NoPathProbe
    $list = @()
    foreach ($id in $script:McpClientIds) {
        $detected = $false
        $target = ''
        switch ($id) {
            'claude-desktop' {
                $paths = @(Get-ClientTargetPaths -Id $id -Roots $Roots)
                if ($paths.Count -gt 0) { $detected = $true; $target = $paths[0] }
                else { $target = Join-Path $Roots.AppData 'Claude\claude_desktop_config.json' }
            }
            'claude-code' {
                # The CLI itself does the registration (claude mcp add --scope user).
                $cli = Get-ClaudeCliPath -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$NoPathProbe
                if ($cli) { $detected = $true; $target = $cli } else { $target = 'claude mcp add --scope user' }
            }
            'codex' {
                $target = @(Get-ClientTargetPaths -Id $id -Roots $Roots)[0]
                $detected = (Test-Path -LiteralPath $Roots.CodexHome) -or ($probe -and (Test-CommandOnPath 'codex'))
            }
            'antigravity' {
                $target = @(Get-ClientTargetPaths -Id $id -Roots $Roots)[0]
                $detected = (Test-Path -LiteralPath (Join-Path $Roots.UserHome '.gemini\config')) -or
                    (Test-Path -LiteralPath (Join-Path $Roots.LocalAppData 'Programs\Antigravity')) -or ($probe -and (Test-CommandOnPath 'agy'))
            }
            'vscode' {
                $target = @(Get-ClientTargetPaths -Id $id -Roots $Roots)[0]
                $detected = (Test-Path -LiteralPath (Join-Path $Roots.AppData 'Code\User')) -or ($probe -and (Test-CommandOnPath 'code'))
            }
            'cursor' {
                $target = @(Get-ClientTargetPaths -Id $id -Roots $Roots)[0]
                $detected = (Test-Path -LiteralPath (Join-Path $Roots.UserHome '.cursor')) -or ($probe -and (Test-CommandOnPath 'cursor'))
            }
            'gemini' {
                $target = @(Get-ClientTargetPaths -Id $id -Roots $Roots)[0]
                $detected = (Test-Path -LiteralPath $target) -or ($probe -and (Test-CommandOnPath 'gemini'))
            }
        }
        $list += [pscustomobject]@{ Id = $id; Name = $script:McpClientNames[$id]; Detected = [bool]$detected; Target = $target }
    }
    return $list
}

# Timestamped copy <file>.bimproxy-<yyyyMMdd-HHmmss>.bak (a numeric suffix when the name is taken). Returns '' when the
# file does not exist.
function Backup-ClientConfig {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $backup = "$Path.bimproxy-$stamp.bak"
    $n = 1
    while (Test-Path -LiteralPath $backup) { $backup = "$Path.bimproxy-$stamp-$n.bak"; $n++ }
    Copy-Item -LiteralPath $Path -Destination $backup
    return $backup
}

function ConvertTo-CompactJson {
    param($Value)
    return (ConvertTo-Json -InputObject $Value -Depth 8 -Compress)
}

# True when <Key>.bimproxy of the JSON config file already equals Entry. Throws on an invalid file or a Key that is not an
# object (the callers then change nothing).
function Test-McpJsonEntryCurrent {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Key, [Parameter(Mandatory)]$Entry)
    $obj = Read-ClaudeConfig -Path $Path
    if ($null -eq $obj) { return $false }
    if (-not (Test-JsonProperty $obj $Key)) { return $false }
    $section = $obj.$Key
    if ($section -isnot [System.Management.Automation.PSCustomObject]) { throw "Invalid config in ${Path}: $Key is not a JSON object. Nothing was changed." }
    if (-not (Test-JsonProperty $section 'bimproxy')) { return $false }
    return (ConvertTo-CompactJson $section.bimproxy) -ceq (ConvertTo-CompactJson $Entry)
}

# Adds or replaces only <Key>.bimproxy of a JSON config file. Every other key and entry is kept. Does nothing (no write, no
# backup) when the entry is already there. Creates the file and its folder when missing. Refuses an invalid JSON file, or a
# Key that is not an object, without changing anything. -PlanOnly computes the result and writes nothing.
# Returns { Status = 'registered' | 'unchanged'; Backup }.
function Set-McpJsonEntry {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Key, [Parameter(Mandatory)]$Entry, [switch]$PlanOnly)
    $obj = Read-ClaudeConfig -Path $Path
    if ($null -eq $obj) { $obj = [pscustomobject]@{} }
    if (Test-JsonProperty $obj $Key) {
        $section = $obj.$Key
        if ($section -isnot [System.Management.Automation.PSCustomObject]) { throw "Invalid config in ${Path}: $Key is not a JSON object. Nothing was changed." }
        if (Test-JsonProperty $section 'bimproxy') {
            if ((ConvertTo-CompactJson $section.bimproxy) -ceq (ConvertTo-CompactJson $Entry)) { return [pscustomobject]@{ Status = 'unchanged'; Backup = '' } }
            $section.bimproxy = $Entry
        }
        else { $section | Add-Member -NotePropertyName 'bimproxy' -NotePropertyValue $Entry }
    }
    else {
        $obj | Add-Member -NotePropertyName $Key -NotePropertyValue ([pscustomobject]@{ bimproxy = $Entry })
    }
    if ($PlanOnly) { return [pscustomobject]@{ Status = 'registered'; Backup = '' } }
    $json = $obj | ConvertTo-Json -Depth 32
    $backup = Backup-ClientConfig -Path $Path
    $dir = Split-Path $Path
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    Write-Utf8NoBom -Path $Path -Text $json
    return [pscustomobject]@{ Status = 'registered'; Backup = $backup }
}

# Removes only <Key>.bimproxy of a JSON config file (same rules as Remove-ClaudeDesktopMcpEntry, backup in the
# <file>.bimproxy-<stamp>.bak form). Returns the backup path ('' when nothing changed).
function Remove-McpJsonEntry {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Key)
    $obj = Read-ClaudeConfig -Path $Path
    if ($null -eq $obj) { return '' }
    if (-not (Test-JsonProperty $obj $Key)) { return '' }
    if ($obj.$Key -isnot [System.Management.Automation.PSCustomObject]) { return '' }
    if (-not (Test-JsonProperty $obj.$Key 'bimproxy')) { return '' }
    $obj.$Key.PSObject.Properties.Remove('bimproxy')
    if (@($obj.$Key.PSObject.Properties).Count -eq 0) { $obj.PSObject.Properties.Remove($Key) }
    $backup = Backup-ClientConfig -Path $Path
    if (@($obj.PSObject.Properties).Count -eq 0) { Remove-Item -LiteralPath $Path -Force }
    else { Write-Utf8NoBom -Path $Path -Text ($obj | ConvertTo-Json -Depth 32) }
    return $backup
}

# ---- Codex (TOML) ----
# Codex has a command to add a server (codex mcp add), but it cannot set tool_timeout_sec: Revit writes can last longer than
# the 60 s default. The file is edited as text instead, and only the [mcp_servers.bimproxy] table is replaced.

# 'mcp_servers."bimproxy"' -> @('mcp_servers', 'bimproxy'): the parts of a TOML table name, quotes removed.
function ConvertTo-TomlKeyPath {
    param([string]$Name)
    $parts = @()
    $part = New-Object System.Text.StringBuilder
    $quote = ''
    foreach ($ch in $Name.ToCharArray()) {
        $c = [string]$ch
        if ($quote -ne '') {
            if ($c -ceq $quote) { $quote = '' } else { [void]$part.Append($c) }
        }
        elseif (($c -ceq '"') -or ($c -ceq "'")) { $quote = $c }
        elseif ($c -ceq '.') { $parts += $part.ToString().Trim(); [void]$part.Clear() }
        else { [void]$part.Append($c) }
    }
    $parts += $part.ToString().Trim()
    return $parts
}

# $null when the line is not a table header ([a.b] or [[a.b]]), else { Array; Path }.
function Get-TomlTableHeader {
    param([string]$Line)
    $m = [regex]::Match($Line, '^\s*(\[\[?)(.*)$')
    if (-not $m.Success) { return $null }
    $rest = $m.Groups[2].Value
    $quote = ''
    $end = -1
    for ($i = 0; $i -lt $rest.Length; $i++) {
        $c = [string]$rest[$i]
        if ($quote -ne '') { if ($c -ceq $quote) { $quote = '' } }
        elseif (($c -ceq '"') -or ($c -ceq "'")) { $quote = $c }
        elseif ($c -ceq ']') { $end = $i; break }
    }
    if ($end -lt 0) { return $null }
    return [pscustomobject]@{ Array = ($m.Groups[1].Value -eq '[['); Path = @(ConvertTo-TomlKeyPath -Name $rest.Substring(0, $end)) }
}

# Tracks multi-line strings (""" and ''') so that a line inside one is never read as a table header.
# State: '' (none), 'basic' or 'literal'. Returns the state after the line.
function Update-TomlStringState {
    param([string]$Line, [string]$State)
    $pos = 0
    $ordinal = [System.StringComparison]::Ordinal
    while ($pos -lt $Line.Length) {
        if ($State -eq 'basic') {
            $j = $Line.IndexOf('"""', $pos, $ordinal)
            if ($j -lt 0) { break }
            $State = ''
            $pos = $j + 3
        }
        elseif ($State -eq 'literal') {
            $j = $Line.IndexOf("'''", $pos, $ordinal)
            if ($j -lt 0) { break }
            $State = ''
            $pos = $j + 3
        }
        else {
            $hash = $Line.IndexOf('#', $pos, $ordinal)
            $b = $Line.IndexOf('"""', $pos, $ordinal)
            $l = $Line.IndexOf("'''", $pos, $ordinal)
            $first = -1
            $kind = ''
            if ($b -ge 0) { $first = $b; $kind = 'basic' }
            if (($l -ge 0) -and (($first -lt 0) -or ($l -lt $first))) { $first = $l; $kind = 'literal' }
            if ($first -lt 0) { break }
            if (($hash -ge 0) -and ($hash -lt $first)) { break }
            $State = $kind
            $pos = $first + 3
        }
    }
    return $State
}

# The line ranges of the [mcp_servers.bimproxy] table and its sub-tables: objects { Start; End } (End excluded). A block
# runs to the next table header that is not part of it; the blank and comment lines just before that header stay out of it
# (they belong to the next table).
function Get-TomlBimproxyBlocks {
    param([string[]]$Lines)
    $blocks = New-Object System.Collections.ArrayList
    $state = ''
    $start = -1
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($state -eq '') {
            $h = Get-TomlTableHeader -Line $Lines[$i]
            if ($null -ne $h) {
                $mine = ($h.Path.Count -ge 2) -and ($h.Path[0] -ceq 'mcp_servers') -and ($h.Path[1] -ceq 'bimproxy')
                if (($start -ge 0) -and (-not $mine)) {
                    [void]$blocks.Add((Get-TomlBlockRange -Lines $Lines -Start $start -End $i))
                    $start = -1
                }
                if ($mine -and ($start -lt 0)) { $start = $i }
            }
        }
        $state = Update-TomlStringState -Line $Lines[$i] -State $state
    }
    if ($start -ge 0) { [void]$blocks.Add((Get-TomlBlockRange -Lines $Lines -Start $start -End $Lines.Count)) }
    return $blocks.ToArray()
}

function Get-TomlBlockRange {
    param([string[]]$Lines, [int]$Start, [int]$End)
    while ($End - 1 -gt $Start) {
        $t = $Lines[$End - 1].Trim()
        if (($t -eq '') -or $t.StartsWith('#')) { $End-- } else { break }
    }
    return [pscustomobject]@{ Start = $Start; End = $End }
}

# Splits a text into lines that keep their own line ending.
function Split-TextLines {
    param([string]$Text)
    if ($Text.Length -eq 0) { return @() }
    # The split leaves an empty last element when the text ends with a line ending: it is dropped.
    return $Text -split '(?<=\n)' | Where-Object { $_ -ne '' }
}

# Reads a text file keeping what is needed to write it back unchanged: { Text; Bom; Exists }.
function Read-TextKeepingBom {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return [pscustomobject]@{ Text = ''; Bom = $false; Exists = $false } }
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $bom = ($bytes.Length -ge 3) -and ($bytes[0] -eq 0xEF) -and ($bytes[1] -eq 0xBB) -and ($bytes[2] -eq 0xBF)
    $offset = if ($bom) { 3 } else { 0 }
    $text = (New-Object System.Text.UTF8Encoding($false)).GetString($bytes, $offset, $bytes.Length - $offset)
    return [pscustomobject]@{ Text = $text; Bom = $bom; Exists = $true }
}

# The table written for Codex. command is a TOML literal string (single quotes: backslashes stay as they are); a path that
# contains a single quote uses a basic string with escapes instead.
function Get-CodexBimproxyBlock {
    param([Parameter(Mandatory)][string]$ServerExe, [string]$NewLine = "`n")
    if ($ServerExe.Contains("'")) { $command = '"' + ($ServerExe.Replace('\', '\\').Replace('"', '\"')) + '"' }
    else { $command = "'" + $ServerExe + "'" }
    $lines = @('[mcp_servers.bimproxy]', "command = $command", 'args = []', 'tool_timeout_sec = 300', 'startup_timeout_sec = 30')
    return (($lines -join $NewLine) + $NewLine)
}

# Writes the [mcp_servers.bimproxy] table into the Codex config.toml and keeps everything else byte for byte. An existing
# bimproxy table (and its sub-tables) is replaced in place; otherwise the table is appended. Creates the file and its folder.
# Does nothing (no write, no backup) when the file already holds exactly this table. -PlanOnly writes nothing.
# Returns { Status = 'registered' | 'unchanged'; Backup }.
function Set-CodexTomlEntry {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$ServerExe, [switch]$PlanOnly)
    $file = Read-TextKeepingBom -Path $Path
    $text = $file.Text
    $nl = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $block = Get-CodexBimproxyBlock -ServerExe $ServerExe -NewLine $nl
    $lines = @(Split-TextLines -Text $text)
    $blocks = @(Get-TomlBimproxyBlocks -Lines $lines)
    if ($blocks.Count -gt 0) {
        $out = New-Object System.Text.StringBuilder
        $i = 0
        $inserted = $false
        foreach ($b in $blocks) {
            while ($i -lt $b.Start) { [void]$out.Append($lines[$i]); $i++ }
            if (-not $inserted) { [void]$out.Append($block); $inserted = $true }
            $i = $b.End
        }
        while ($i -lt $lines.Count) { [void]$out.Append($lines[$i]); $i++ }
        $newText = $out.ToString()
    }
    else {
        $newText = $text
        if (($newText.Length -gt 0) -and (-not $newText.EndsWith("`n"))) { $newText += $nl }
        $last = @(Split-TextLines -Text $newText)
        if (($last.Count -gt 0) -and ($last[$last.Count - 1].Trim() -ne '')) { $newText += $nl }
        $newText += $block
    }
    if ($file.Exists -and ($newText -ceq $text)) { return [pscustomobject]@{ Status = 'unchanged'; Backup = '' } }
    if ($PlanOnly) { return [pscustomobject]@{ Status = 'registered'; Backup = '' } }
    $backup = Backup-ClientConfig -Path $Path
    $dir = Split-Path $Path
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $prefix = if ($file.Bom) { [string][char]0xFEFF } else { '' }
    Write-Utf8NoBom -Path $Path -Text ($prefix + $newText)
    return [pscustomobject]@{ Status = 'registered'; Backup = $backup }
}

# Removes the [mcp_servers.bimproxy] table (and its sub-tables) from the Codex config.toml; the rest stays byte for byte.
# Does nothing (no backup) when the file or the table is absent. A file that held only BIMproxy is deleted (after a backup).
# Returns the backup path ('' when nothing changed).
function Remove-CodexTomlEntry {
    param([Parameter(Mandatory)][string]$Path)
    $file = Read-TextKeepingBom -Path $Path
    if (-not $file.Exists) { return '' }
    $lines = @(Split-TextLines -Text $file.Text)
    $blocks = @(Get-TomlBimproxyBlocks -Lines $lines)
    if ($blocks.Count -eq 0) { return '' }
    $drop = New-Object 'System.Collections.Generic.HashSet[int]'
    foreach ($b in $blocks) {
        for ($i = $b.Start; $i -lt $b.End; $i++) { [void]$drop.Add($i) }
        # The blank line that separated the table from what came before goes with it when nothing follows or a blank follows.
        $before = $b.Start - 1
        if (($before -ge 0) -and ($lines[$before].Trim() -eq '') -and (($b.End -ge $lines.Count) -or ($lines[$b.End].Trim() -eq ''))) { [void]$drop.Add($before) }
    }
    $out = New-Object System.Text.StringBuilder
    for ($i = 0; $i -lt $lines.Count; $i++) { if (-not $drop.Contains($i)) { [void]$out.Append($lines[$i]) } }
    $newText = $out.ToString()
    $backup = Backup-ClientConfig -Path $Path
    if ($newText.Trim() -eq '') { Remove-Item -LiteralPath $Path -Force }
    else {
        $prefix = if ($file.Bom) { [string][char]0xFEFF } else { '' }
        Write-Utf8NoBom -Path $Path -Text ($prefix + $newText)
    }
    return $backup
}

# ---- Claude Code (CLI) ----

# Native stderr output must not throw in Windows PowerShell 5.1: only the exit code counts.
function Invoke-ClaudeMcpCli {
    param([Parameter(Mandatory)][string]$CliPath, [Parameter(Mandatory)][string[]]$Arguments)
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $CliPath @Arguments *> $null
        return $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $savedPreference }
}

function New-McpClientResult {
    param([string]$Id, [string]$Status, [string]$Detail, $Changes = @())
    return [pscustomobject]@{ Id = $Id; Name = $script:McpClientNames[$Id]; Status = $Status; Detail = $Detail; Changes = @($Changes) }
}

# Registers the server in one client. Status: registered | unchanged | skipped | failed. A change that wrote a file is listed
# in Changes ({ Path; Backup }) so that a failed install can put it back. -PlanOnly changes nothing and reports what would
# happen (Status 'registered' then means "would be registered").
# -ClaudeConfigPaths overrides the Claude Desktop files; -SkipCli skips the clients that need a command line (Claude Code).
function Register-McpClient {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$ServerExe,
        [Parameter(Mandatory)]$Roots,
        [string[]]$ClaudeConfigPaths,
        [string]$ClaudeCliPath = '',
        [switch]$NoPathProbe,
        [switch]$SkipCli,
        [switch]$PlanOnly
    )
    if ($Id -eq 'claude-code') {
        # Source: the Claude Code documentation, page /docs/en/mcp (scopes; 'claude mcp add --scope user').
        if ($SkipCli) { return New-McpClientResult $Id 'skipped' 'command-line step skipped / etape en ligne de commande ignoree' }
        $cli = Get-ClaudeCliPath -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$NoPathProbe
        if (-not $cli) { return New-McpClientResult $Id 'skipped' 'not found on PATH / introuvable' }
        if ($PlanOnly) { return New-McpClientResult $Id 'registered' "would run: claude mcp add --scope user bimproxy $ServerExe" }
        [void](Invoke-ClaudeMcpCli -CliPath $cli -Arguments @('mcp', 'remove', 'bimproxy', '--scope', 'user'))
        $exit = Invoke-ClaudeMcpCli -CliPath $cli -Arguments @('mcp', 'add', '--scope', 'user', 'bimproxy', $ServerExe)
        if ($exit -eq 0) { return New-McpClientResult $Id 'registered' 'user scope' }
        return New-McpClientResult $Id 'failed' "'claude mcp add' failed (exit $exit)"
    }

    if (($Id -eq 'claude-desktop') -and $ClaudeConfigPaths) { $targets = @($ClaudeConfigPaths) }
    else { $targets = @(Get-ClientTargetPaths -Id $Id -Roots $Roots) }
    if ($targets.Count -eq 0) { return New-McpClientResult $Id 'skipped' 'config not found / configuration introuvable' }

    $key = if ($Id -eq 'vscode') { 'servers' } else { 'mcpServers' }
    $entry = if ($Id -eq 'vscode') { [pscustomobject]@{ type = 'stdio'; command = $ServerExe; args = @() } } else { [pscustomobject]@{ command = $ServerExe; args = @() } }
    $registered = 0
    $unchanged = 0
    $failures = @()
    $notes = @()
    $changes = @()
    foreach ($target in $targets) {
        try {
            if ($Id -eq 'codex') { $r = Set-CodexTomlEntry -Path $target -ServerExe $ServerExe -PlanOnly:$PlanOnly }
            elseif ($Id -eq 'claude-desktop') {
                # Claude Desktop keeps its own backup naming (<file>.bak-*, the 3 latest kept).
                if (Test-McpJsonEntryCurrent -Path $target -Key $key -Entry $entry) { $r = [pscustomobject]@{ Status = 'unchanged'; Backup = '' } }
                elseif ($PlanOnly) { $r = [pscustomobject]@{ Status = 'registered'; Backup = '' } }
                else { $r = [pscustomobject]@{ Status = 'registered'; Backup = (Set-ClaudeDesktopMcpEntry -Path $target -ServerExe $ServerExe) } }
            }
            else { $r = Set-McpJsonEntry -Path $target -Key $key -Entry $entry -PlanOnly:$PlanOnly }
            if ($r.Status -eq 'unchanged') { $unchanged++; $notes += "$target (already up to date / deja a jour)" }
            else {
                $registered++
                $notes += "$target (backup: $(if ($r.Backup) { $r.Backup } else { 'none, new file' }))"
                if (-not $PlanOnly) { $changes += [pscustomobject]@{ Path = $target; Backup = $r.Backup } }
            }
        }
        catch { $failures += "$target left unchanged. $($_.Exception.Message)" }
    }
    $detail = (@($notes) + @($failures)) -join '; '
    if (($registered + $unchanged) -eq 0) { return New-McpClientResult $Id 'failed' $detail }
    if ($registered -gt 0) { return New-McpClientResult $Id 'registered' $detail $changes }
    return New-McpClientResult $Id 'unchanged' $detail
}

# Removes the server from one client. Status: removed | absent | skipped | failed. Every existing config file of the client is
# handled (both Antigravity files); a backup is written before a change. -ClaudeConfigPaths overrides the Claude Desktop files.
# Paths lists the files looked at (the callers clean the backups of them with -RemoveUserData).
function Unregister-McpClient {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)]$Roots,
        [string[]]$ClaudeConfigPaths,
        [string]$ClaudeCliPath = '',
        [switch]$NoPathProbe,
        [switch]$SkipCli
    )
    $name = $script:McpClientNames[$Id]
    if ($Id -eq 'claude-code') {
        if ($SkipCli) { return [pscustomobject]@{ Id = $Id; Name = $name; Status = 'skipped'; Detail = 'command-line step skipped'; Paths = @() } }
        $cli = Get-ClaudeCliPath -ClaudeCliPath $ClaudeCliPath -NoPathProbe:$NoPathProbe
        if (-not $cli) { return [pscustomobject]@{ Id = $Id; Name = $name; Status = 'skipped'; Detail = 'not found on PATH'; Paths = @() } }
        # A missing entry is fine.
        [void](Invoke-ClaudeMcpCli -CliPath $cli -Arguments @('mcp', 'remove', 'bimproxy', '--scope', 'user'))
        return [pscustomobject]@{ Id = $Id; Name = $name; Status = 'removed'; Detail = 'server entry removed (if present)'; Paths = @() }
    }
    if (($Id -eq 'claude-desktop') -and $ClaudeConfigPaths) { $targets = @($ClaudeConfigPaths) }
    else { $targets = @(Get-ClientTargetPaths -Id $Id -Roots $Roots -All) }
    $key = if ($Id -eq 'vscode') { 'servers' } else { 'mcpServers' }
    $removed = 0
    $notes = @()
    $failures = @()
    foreach ($target in $targets) {
        if (-not (Test-Path -LiteralPath $target)) { continue }
        try {
            if ($Id -eq 'codex') { $backup = Remove-CodexTomlEntry -Path $target }
            elseif ($Id -eq 'claude-desktop') { $backup = Remove-ClaudeDesktopMcpEntry -Path $target }
            else { $backup = Remove-McpJsonEntry -Path $target -Key $key }
            if ($backup) { $removed++; $notes += "entry removed from $target (backup: $backup)" }
        }
        catch { $failures += "$target left unchanged. $($_.Exception.Message)" }
    }
    $detail = (@($notes) + @($failures)) -join '; '
    $status = if ($failures.Count -gt 0) { 'failed' } elseif ($removed -gt 0) { 'removed' } else { 'absent' }
    return [pscustomobject]@{ Id = $Id; Name = $name; Status = $status; Detail = $detail; Paths = @($targets) }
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

# True when the file is a Revit manifest that carries the BIMproxy AddInId.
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

# Removes the "downloaded from the Internet" mark (the Zone.Identifier stream) from every file under the given paths
# and returns how many files carried it. Revit 2024 (.NET Framework) refuses add-in assemblies with that mark, and
# SmartScreen warns on a marked server exe. A file that cannot be read or unblocked is left as it is.
function Remove-InternetMark {
    param([string[]]$Paths)
    $count = 0
    foreach ($p in @($Paths)) {
        if (-not $p -or -not (Test-Path -LiteralPath $p)) { continue }
        foreach ($f in @(Get-ChildItem -LiteralPath $p -Recurse -File -Force -ErrorAction SilentlyContinue)) {
            $marked = $null -ne (Get-Item -LiteralPath $f.FullName -Stream 'Zone.Identifier' -ErrorAction SilentlyContinue)
            if (-not $marked) { continue }
            try { Unblock-File -LiteralPath $f.FullName -ErrorAction Stop; $count++ }
            catch { Write-Verbose "Not unblocked: $($f.FullName): $($_.Exception.Message)" }
        }
    }
    return $count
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

# True when a package manifest lets Windows redirect the writes of its processes: only a manifest that turns off both
# file system and registry write virtualization (desktop6, as the Microsoft Store PowerShell 7.2+ does) writes the
# real files. Unreadable XML counts as redirected.
function Test-ManifestVirtualizesWrites {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$ManifestXml)
    try { [xml]$doc = $ManifestXml } catch { return $true }
    $ns = New-Object System.Xml.XmlNamespaceManager $doc.NameTable
    $ns.AddNamespace('d6', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10/6')
    $files = $doc.SelectSingleNode('//d6:FileSystemWriteVirtualization', $ns)
    $registry = $doc.SelectSingleNode('//d6:RegistryWriteVirtualization', $ns)
    return -not ($files -and $registry -and $files.InnerText.Trim() -eq 'disabled' -and $registry.InnerText.Trim() -eq 'disabled')
}

# True when the current process runs inside a package container whose writes are redirected (packaged Claude Desktop).
# GetCurrentPackageFullName: APPMODEL_ERROR_NO_PACKAGE (15700) means a normal process. A package that turns write
# virtualization off (Microsoft Store PowerShell) installs for real. A manifest that cannot be read counts as redirected.
function Test-InPackageContainer {
    if (-not ('BimproxyPackageInfo' -as [type])) {
        Add-Type -TypeDefinition 'using System; using System.Text; using System.Runtime.InteropServices; public static class BimproxyPackageInfo { [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref int length, StringBuilder name); [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackagePath(ref int length, StringBuilder path); }'
    }
    $length = 512
    if ([BimproxyPackageInfo]::GetCurrentPackageFullName([ref]$length, (New-Object System.Text.StringBuilder 512)) -eq 15700) { return $false }
    try {
        $length = 1024
        $path = New-Object System.Text.StringBuilder 1024
        if ([BimproxyPackageInfo]::GetCurrentPackagePath([ref]$length, $path) -ne 0) { return $true }
        $manifest = [System.IO.File]::ReadAllText((Join-Path $path.ToString() 'AppxManifest.xml'))
        return (Test-ManifestVirtualizesWrites -ManifestXml $manifest)
    }
    catch { return $true }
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
