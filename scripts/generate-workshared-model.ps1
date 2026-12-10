# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds the workshared fixture (worksharing ownership) outside the repository.
.DESCRIPTION
  From BIMproxy-Test-Plateau.rvt (a model without any link, so no unresolved-references dialog blocks Revit), in a temporary folder given as -Folder (its path must contain a folder named
  'bimproxy-worksharing': the Debug dev methods refuse any other):
    1. central.rvt          a central model (worksharing enabled, saved as central);
    2. local-A.rvt          a local copy for user A, in which the two walls with the lowest ids are checked out and
                            synchronized WITHOUT relinquishing (they stay borrowed by A);
    3. local-B.rvt          a local copy for user B (created after A's synchronization, so it knows the ownership).
  It prints the path of B's local copy, the ids of the two borrowed walls and the id of one free wall, and writes the
  same facts to <Folder>\fixture.json. The integration tests read the path of that file from the environment variable
  BIMPROXY_WORKSHARING_FIXTURE and are skipped, with a message, when it is not set.

  -SingleUser: everything runs in ONE session as the current user, because Revit takes the user name
  from the signed-in Autodesk account and ignores Revit.ini. The two walls are borrowed by the CURRENT user (so a write on them
  must succeed), local-A.rvt is the file the tests open, and fixture.json also lists up to 200 free walls (timingIds) and the path of
  the plain, not workshared copy (plainPath). Use -BaseModel BIMproxy-Test-Large.rvt to get 200 walls.

  Two user names: user A's session runs under -OwnerUserName, user B's (the test session) under the Windows/Autodesk
  user of the machine. Revit takes its user name from the signed-in Autodesk account, or from the Options when nobody
  is signed in. THE WAY TO SET IT HERE IS UNVERIFIED: see Set-RevitUserName below and
  docs/write-failures.md. The central path is absolute, so nothing of this fixture is committed.
.EXAMPLE
  .\scripts\generate-workshared-model.ps1 -Folder C:\BIMproxy-models\bimproxy-worksharing
  $env:BIMPROXY_WORKSHARING_FIXTURE = 'C:\BIMproxy-models\bimproxy-worksharing\fixture.json'; .\scripts\test.ps1 -Integration
#>
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$BaseModel = 'BIMproxy-Test-Plateau.rvt',
    [string]$OwnerUserName = 'bimproxy.owner',
    [switch]$SingleUser
)

. "$PSScriptRoot\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
if ($Folder.StartsWith($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-Folder must be outside the user profile ($env:USERPROFILE): Revit writes its path into the model."
}
if (-not (($Folder.TrimEnd('\') + '\') -match '\\bimproxy-worksharing\\')) {
    throw "-Folder must contain a folder named 'bimproxy-worksharing'."
}
if (@(Get-RevitProcess).Count -gt 0) { throw 'Revit is running. Run .\scripts\stop-revit.ps1 first.' }
if (-not (Test-Path $RevitExe)) { throw "Revit not found at $RevitExe (set BIMPROXY_REVIT_EXE)." }

$devTool = Get-DevToolPath
$revitIni = Join-Path $env:APPDATA "Autodesk\Revit\Autodesk Revit $RevitYear\Revit.ini"
$central = Join-Path $Folder 'central.rvt'
$localA = Join-Path $Folder 'local-A.rvt'
$localB = Join-Path $Folder 'local-B.rvt'
$start = Join-Path $Folder 'start.rvt'
New-Item -ItemType Directory -Path $Folder -Force | Out-Null
Copy-Item (Join-Path $ModelsFolder $BaseModel) $start -Force

function Invoke-Dev {
    param([string]$Method, $Parameters)
    $json = ($Parameters | ConvertTo-Json -Depth 10 -Compress)
    $passing = Get-Variable -Name PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue
    if ($null -eq $passing -or [string]$passing -eq 'Legacy') { $json = $json.Replace('"', '\"') }
    $text = (& $devTool dev $Method $json) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "BIMproxy dev $Method failed: $text" }
    return $text | ConvertFrom-Json
}

# UNVERIFIED (requirement 1 of the lot): Revit takes the user name of the session from the Options (General, "Username")
# when nobody is signed in to an Autodesk account; the setting is kept in Revit.ini. The key name below is the one the
# Options dialog is believed to write; check it (and that Application.Username changes: 'dev worksharing info') before
# trusting this script. The previous value is restored by the caller.
function Set-RevitUserName([string]$Name) {
    $lines = if (Test-Path $revitIni) { @(Get-Content $revitIni) } else { @() }
    $out = @(); $inApp = $false; $done = $false
    foreach ($line in $lines) {
        if ($line -match '^\[(.+)\]\s*$') {
            if ($inApp -and -not $done -and $Name) { $out += "Username=$Name"; $done = $true }
            $inApp = ($Matches[1] -eq 'Application')
        }
        if ($inApp -and $line -match '^Username=') { if ($Name) { $out += "Username=$Name" }; $done = $true; continue }
        $out += $line
    }
    if (-not $done -and $Name) {
        if (-not ($lines -contains '[Application]')) { $out += '[Application]' }
        $out += "Username=$Name"
    }
    [System.IO.File]::WriteAllLines($revitIni, $out, $utf8)
}

function Start-RevitOn([string]$Path) {
    Wait-RevitLock
    $arguments = if ($Path) { "`"$Path`"" } else { '' }
    Start-Process -FilePath $RevitExe -ArgumentList $arguments | Out-Null
    if ((Invoke-DevTool @('wait-ready', '240')) -ne 0) { throw 'BIMproxy did not become ready in Revit.' }
}

function Stop-Revit {
    $code = Invoke-DevTool @('can-close', $Folder)
    & (Join-Path $PSScriptRoot 'stop-revit.ps1') -SafeFolder $Folder
    if (@(Get-RevitProcess).Count -gt 0) { throw "Revit is still running (stop-revit exit code $LASTEXITCODE): close it yourself." }
}

$iniBackup = if (Test-Path $revitIni) { Get-Content $revitIni -Raw } else { $null }
try {
    # --- Phase A: the session of user A builds the central, borrows two walls and synchronizes without relinquishing.
    if (-not $SingleUser) { Set-RevitUserName $OwnerUserName }
    Start-RevitOn $start
    $info = Invoke-Dev 'worksharing' @{ action = 'info' }
    if (-not $SingleUser -and $info.username -ne $OwnerUserName) {
        throw "Revit runs as '$($info.username)', not '$OwnerUserName': a second user name is not possible this way (see the report)."
    }
    $null = Invoke-Dev 'worksharing' @{ action = 'enableCentral'; path = $central }
    $null = Invoke-Dev 'worksharing' @{ action = 'createLocal'; centralPath = $central; path = $localA }
    $null = Invoke-Dev 'worksharing' @{ action = 'openLocal'; path = $localA; parkPath = $start }
    $walls = @((& $devTool dev listTestWalls '{}' | ConvertFrom-Json).walls)
    if ($walls.Count -lt 3) { throw 'The base model needs at least 3 walls.' }
    $ids = @($walls | Sort-Object { [long]$_.id } | Select-Object -ExpandProperty id)
    $owned = @($ids[0], $ids[1])
    $free = $ids[2]
    $got = Invoke-Dev 'worksharing' @{ action = 'checkout'; ids = $owned }
    if (@($got.ids).Count -ne 2) { throw "Only $(@($got.ids).Count) of the 2 walls could be checked out." }
    $null = Invoke-Dev 'worksharing' @{ action = 'synchronize' }
    $timing = @($ids | Select-Object -Skip 3 -First 200)
    # Single-user: nothing may stay borrowed when the document closes (Revit would raise a dialog); the tests borrow what they need.
    if ($SingleUser) { $null = Invoke-Dev 'worksharing' @{ action = 'release' } }
    Stop-Revit

    if ($SingleUser) {
        $fixture = [ordered]@{ mode = 'singleUser'; localB = $localA; ownedWallIds = $owned; freeWallId = $free; timingIds = $timing; plainPath = $start; ownerUserName = $info.username; centralPath = $central }
        [System.IO.File]::WriteAllText((Join-Path $Folder 'fixture.json'), ($fixture | ConvertTo-Json), $utf8)
        Write-Host "Local copy (current user): $localA"
        Write-Host "Borrowed by me : $($owned -join ', ')"
        Write-Host "Free wall      : $free ($($timing.Count) timing walls)"
        Write-Host "Fixture file   : $(Join-Path $Folder 'fixture.json')"
        return
    }

    # --- Phase B: the session of the machine's own user gets its local copy (B) from the central.
    Set-RevitUserName ''
    Start-RevitOn ''
    $infoB = Invoke-Dev 'worksharing' @{ action = 'info' }
    if ($infoB.username -eq $OwnerUserName) { throw 'User B has the same name as user A.' }
    $null = Invoke-Dev 'worksharing' @{ action = 'createLocal'; centralPath = $central; path = $localB }
    Stop-Revit

    $fixture = [ordered]@{ localB = $localB; ownedWallIds = $owned; freeWallId = $free; ownerUserName = $OwnerUserName; centralPath = $central }
    [System.IO.File]::WriteAllText((Join-Path $Folder 'fixture.json'), ($fixture | ConvertTo-Json), $utf8)
    Write-Host "B's local copy : $localB"
    Write-Host "Borrowed by A  : $($owned -join ', ')"
    Write-Host "Free wall      : $free"
    Write-Host "Fixture file   : $(Join-Path $Folder 'fixture.json')"
}
finally {
    if ($null -ne $iniBackup) { [System.IO.File]::WriteAllText($revitIni, $iniBackup, $utf8) }
    Clear-RevitLock
}
