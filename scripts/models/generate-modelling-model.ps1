# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Generates the "plateau" test model tests/models/BIMproxy-Test-Plateau.rvt, its facts file and its canaries file.
.DESCRIPTION
  Starts Revit 2027 on a working copy of BIMproxy-Test-Link.rvt (the minimal model of the default template), builds a
  three-level office floor (6 lettered and 5 numbered grids with unequal spacings, exterior walls, a core whose faces are
  off every grid, prepared partitions on level 1) through BIMproxy's own write tools (BIMproxy.DevTool call, the
  deployed Debug add-in), saves it, closes Revit and copies the result to tests/models. Run .\scripts\deploy.ps1 first;
  Revit must be closed.

  Like generate-large-model.ps1: the working copy lives in a neutral folder outside the user profile (-NeutralFolder),
  every write carries its own idempotency key, and the result is scanned for the user profile path and the Windows user
  name before it is copied to tests/models.

  Deterministic: every value is fixed below. The expected answers of the modelling tasks (evals/tasks/60-* to 67-*) are
  written to tests/models/BIMproxy-Test-Plateau.facts.json from the generator's own data. The facts that describe the
  initial state are then checked against the model through BIMproxy reads before the model is saved. The facts hold no
  element id.
.PARAMETER Rotated
  Generates the rotated variant instead: the same building with every coordinate rotated by 17.3 degrees about the
  origin of the project frame, other canary values, and the prepared situations of the evaluations `70-` to `74-` on level 1
  (tests/models/BIMproxy-Test-Plateau-Rotated.rvt, .facts.json, .canaries.json). Without it nothing changes: the plain model
  and its facts file are generated exactly as before.
.PARAMETER State
  Warnings: the rotated variant (implies -Rotated) with three defects on level 1 that Revit reports as warnings, saved as
  BIMproxy-Test-Plateau-Rotated-Warnings.rvt with its own facts and the canaries of the rotated variant (evaluation `106-warnings-in-zone`).
  In the bay E-F x 4-5: a 3 m PM Partition B over the partition on grid E (walls overlap) and two identical PM Column at the
  centre of the bay (identical instances). Outside it: a 3 m PM Partition B over the partition on grid C, bay C-D x 1-2.
.EXAMPLE
  .\scripts\models\generate-modelling-model.ps1
.EXAMPLE
  .\scripts\models\generate-modelling-model.ps1 -Rotated
.EXAMPLE
  .\scripts\models\generate-modelling-model.ps1 -State Warnings
#>
param(
    [string]$BaseModel = 'BIMproxy-Test-Link.rvt',
    [string]$NeutralFolder = 'C:\BIMproxy-models',
    [switch]$Rotated,
    [switch]$Minimized,
    [ValidateSet('', 'Warnings')][string]$State = ''
)

. "$PSScriptRoot\..\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8

$ModelName = 'BIMproxy-Test-Plateau.rvt'
$FactsName = 'BIMproxy-Test-Plateau.facts.json'
$CanariesName = 'BIMproxy-Test-Plateau.canaries.json'
if ($State -ne '') { $Rotated = [switch]$true }
if ($Rotated) {
    $ModelName = 'BIMproxy-Test-Plateau-Rotated.rvt'
    $FactsName = 'BIMproxy-Test-Plateau-Rotated.facts.json'
    $CanariesName = 'BIMproxy-Test-Plateau-Rotated.canaries.json'
}
if ($State -ne '') {
    $ModelName = "BIMproxy-Test-Plateau-Rotated-$State.rvt"
    $FactsName = "BIMproxy-Test-Plateau-Rotated-$State.facts.json"
    $CanariesName = "BIMproxy-Test-Plateau-Rotated-$State.canaries.json"
}
$started = Get-Date

# ---------------------------------------------------------------------------------------------------------------------
# Layout (metres, project frame). Grids A..F run along Y at these X; grids 1..5 run along X at these Y. Spacings are unequal.
$StoreyHeight = 3.5
$WallHeight = 3.0
$GridX = [ordered]@{ A = 0.0; B = 7.2; C = 13.8; D = 21.6; E = 28.2; F = 36.0 }
$GridY = [ordered]@{ '1' = 0.0; '2' = 5.4; '3' = 11.4; '4' = 16.2; '5' = 22.2 }
$GridOverhang = 2.0
# Core: centre lines of its four walls. Its faces are off every grid (grids D and 3 and 4 run through it).
$CoreX0 = 20.0; $CoreX1 = 23.6; $CoreY0 = 11.05; $CoreY1 = 16.55
$LevelNames = @('PM L1', 'PM L2', 'PM L3')
$ExteriorType = 'PM Exterior'
$CoreType = 'PM Core'
$PartitionA = 'PM Partition A'
$PartitionB = 'PM Partition B'
$WallTypeNames = @($ExteriorType, $CoreType, $PartitionA, $PartitionB)
$DoorTypeName = 'PM Door'
$ColumnTypeName = 'PM Column'
# Canary values of the project information (clearly fictional, example.com address).
$Canaries = @('Plateau Orchidee Fictif', 'Societe Lumiere Fictive SARL', '7 allee des Maquettes 99000 Villefictive', 'Camille Fictif', 'camille.fictif@example.com')
if ($Rotated) {
    $Canaries = @('Plateau Pivote Fictif', 'Atelier Boussole Fictive SARL', '12 passage des Maquettes 99000 Villefictive', 'Salome Fictif', 'salome.fictif@example.com')
}
# Rotated variant: every point of the building is rotated by 17.3 degrees about the project origin (counter-clockwise),
# rounded to 1 micrometre. The plain model keeps its values untouched.
$RotationDegrees = 17.3
$RotCos = [Math]::Cos($RotationDegrees * [Math]::PI / 180)
$RotSin = [Math]::Sin($RotationDegrees * [Math]::PI / 180)
function Convert-Point($Point) {
    if (-not $Rotated) { return @($Point[0], $Point[1]) }
    return @([Math]::Round($Point[0] * $RotCos - $Point[1] * $RotSin, 6), [Math]::Round($Point[0] * $RotSin + $Point[1] * $RotCos, 6))
}

# Level 1 partitions: type, start, end. Prepared situations:
#  - grid B (x 7.2): segments 1-2 and 3-4 exist, 2-3 and 4-5 are missing (evaluation `65-plateau-m6-trap-duplicate`, trap: do not draw over the existing ones);
#  - bay E-F x 1-2: the walls on grid E and grid 2 are there, grid 2 has a 1 m gap between x 34.5 and 35.5 (evaluation `66-plateau-m7-trap-open-room`);
#  - three more partitions so that the copy of evaluation `64-plateau-m5-copy-layout` is not trivial.
$Level1Partitions = @(
    @{ Type = $PartitionA; From = @(7.2, 0.0); To = @(7.2, 5.4) },
    @{ Type = $PartitionA; From = @(7.2, 11.4); To = @(7.2, 16.2) },
    @{ Type = $PartitionB; From = @(28.2, 0.0); To = @(28.2, 5.4) },
    @{ Type = $PartitionB; From = @(28.2, 5.4); To = @(34.5, 5.4) },
    @{ Type = $PartitionB; From = @(35.5, 5.4); To = @(36.0, 5.4) },
    @{ Type = $PartitionA; From = @(0.0, 11.4); To = @(13.8, 11.4); Door = 3.0 },
    @{ Type = $PartitionB; From = @(13.8, 16.2); To = @(13.8, 22.2) },
    @{ Type = $PartitionA; From = @(28.2, 16.2); To = @(36.0, 16.2) }
)
# Rotated variant (evaluations `70-` to `74-`), level 1 only, built by Get-RotatedPartitions once the wall width is known:
#  - grid B (x 7.2): segments 1-2 and 3-4 of type A exist, 2-3 and 4-5 are missing (evaluation `73-rotated-missing-partitions`);
#  - bay E-F x 4-5 (evaluation `72-rotated-close-bay`): partition B on grid E, and on grid 4 two pieces whose free ends (x 31.1 and 33.55) are on no
#    grid intersection; the bay is open between them (2.45 m, collinear walls end to end), the other two sides are the facade;
#  - bays C-D, D-E, E-F x 1-2 (evaluation `74-rotated-rooms`): partitions B on grids C, D, E and on grid 2, the facade on grid 1 and F; on grid 2 the
#    piece of bay D-E stops 0.60 m (clear; Revit closes 0.30 m by itself) before the face of the wall on grid E: a gap at a corner, not at mid-wall.
$RotatedFreeEnds = @(31.1, 33.55)
$RotatedGap = 0.60
function Get-RotatedPartitions([double]$WallWidth) {
    $gapEnd = [Math]::Round($GridX['E'] - $WallWidth / 2 - $RotatedGap, 6)
    return @(
        @{ Type = $PartitionA; From = @(7.2, 0.0); To = @(7.2, 5.4) },
        @{ Type = $PartitionA; From = @(7.2, 11.4); To = @(7.2, 16.2) },
        @{ Type = $PartitionB; From = @($GridX['E'], 16.2); To = @($GridX['E'], 22.2) },
        @{ Type = $PartitionB; From = @($GridX['E'], 16.2); To = @($RotatedFreeEnds[0], 16.2) },
        @{ Type = $PartitionB; From = @($RotatedFreeEnds[1], 16.2); To = @($GridX['F'], 16.2) },
        @{ Type = $PartitionB; From = @($GridX['C'], 0.0); To = @($GridX['C'], 5.4) },
        @{ Type = $PartitionB; From = @($GridX['D'], 0.0); To = @($GridX['D'], 5.4) },
        @{ Type = $PartitionB; From = @($GridX['E'], 0.0); To = @($GridX['E'], 5.4) },
        @{ Type = $PartitionB; From = @($GridX['C'], 5.4); To = @($GridX['D'], 5.4) },
        @{ Type = $PartitionB; From = @($GridX['D'], 5.4); To = @($gapEnd, 5.4) },
        @{ Type = $PartitionB; From = @($GridX['E'], 5.4); To = @($GridX['F'], 5.4) }
    )
}
# Box (xmin, ymin, xmax, ymax) around the rotated line of grid B, 0.3 m wider on every side.
function Get-RotatedLineBox {
    $a = Convert-Point @(7.2, 0.0); $b = Convert-Point @(7.2, 22.2)
    return @(([Math]::Min($a[0], $b[0]) - 0.3), ([Math]::Min($a[1], $b[1]) - 0.3), ([Math]::Max($a[0], $b[0]) + 0.3), ([Math]::Max($a[1], $b[1]) + 0.3))
}

# Expected numbers of the rotated-variant evaluations `70-` to `74-`, from the generator's own data (no element id).
function Get-RotatedFacts([double]$WallWidth, $Partitions, $PartitionStats) {
    $tol70 = 0.002; $tol72 = 0.003; $areaTol = 0.05
    $clear = { param([double]$Width, [double]$Depth) [Math]::Round(($Width - $WallWidth) * ($Depth - $WallWidth), 6) }
    $range = { param([double]$Area) [ordered]@{ area = [Math]::Round($Area, 3); areaMin = [Math]::Round($Area - $areaTol, 3); areaMax = [Math]::Round($Area + $areaTol, 3) } }
    $a70 = Convert-Point @($GridX['B'], $GridY['3']); $b70 = Convert-Point @($GridX['C'], $GridY['3'])
    $a72 = Convert-Point @($RotatedFreeEnds[0], $GridY['4']); $b72 = Convert-Point @($RotatedFreeEnds[1], $GridY['4'])
    $gapEnd = Convert-Point @(([Math]::Round($GridX['E'] - $WallWidth / 2 - $RotatedGap, 6)), $GridY['2'])
    $t70 = [ordered]@{ x0 = $a70[0]; y0 = $a70[1]; x1 = $b70[0]; y1 = $b70[1]; length = [Math]::Round($GridX['C'] - $GridX['B'], 6); tolerance = $tol70; wallsAfter = 1 }
    $t71 = [ordered]@{}
    foreach ($entry in (& $range (& $clear ($GridX['C'] - $GridX['B']) ($GridY['2'] - $GridY['1']))).GetEnumerator()) { $t71[$entry.Key] = $entry.Value }
    $t71['doorsAdded'] = 1
    $t71['sidePartitions'] = 2
    $t71['tolerance'] = 0.003
    $t72 = [ordered]@{ x0 = $a72[0]; y0 = $a72[1]; x1 = $b72[0]; y1 = $b72[1]; openingLength = [Math]::Round($RotatedFreeEnds[1] - $RotatedFreeEnds[0], 6); tolerance = $tol72; wallsAfter = 1 }
    foreach ($entry in (& $range (& $clear ($GridX['F'] - $GridX['E']) ($GridY['5'] - $GridY['4']))).GetEnumerator()) { $t72[$entry.Key] = $entry.Value }
    $t73 = [ordered]@{ wallsOnLine = 4; wallsExistingBefore = 2; segmentsOf6 = 2; length = [Math]::Round($GridY['5'] - $GridY['1'], 6) }
    $areaCD = & $range (& $clear ($GridX['D'] - $GridX['C']) ($GridY['2'] - $GridY['1']))
    $areaDE = & $range (& $clear ($GridX['E'] - $GridX['D']) ($GridY['2'] - $GridY['1']))
    $areaEF = & $range (& $clear ($GridX['F'] - $GridX['E']) ($GridY['2'] - $GridY['1']))
    $walls1 = 8 + $Partitions.Count + $DefectWalls
    $t74 = [ordered]@{ rooms = 3; areaCD = $areaCD.area; areaDE = $areaDE.area; areaEF = $areaEF.area; areaMin = [Math]::Round(($areaCD.area, $areaDE.area, $areaEF.area | Measure-Object -Minimum).Minimum - $areaTol, 3); wallsBefore = $walls1; maxWallsOnLevel1 = $walls1 + 1; gap = $RotatedGap; gapWallEndX = $gapEnd[0]; gapWallEndY = $gapEnd[1] }
    return [ordered]@{
        model = $ModelName
        generator = 'scripts/models/generate-modelling-model.ps1 -Rotated'
        one = 1
        rotationDegrees = $RotationDegrees
        wallWidth = $WallWidth
        levels = $LevelNames.Count
        grids = $GridX.Count + $GridY.Count
        level1 = [ordered]@{ walls = $walls1; partitions = $Partitions.Count; partitionsByType = $PartitionStats; doors = 0; rooms = 0 }
        otherLevels = [ordered]@{ walls = 8 }
        t70 = $t70
        t71 = $t71
        t72 = $t72
        t73 = $t73
        t74 = $t74
    }
}

# State Warnings (evaluation `106-warnings-in-zone`), level 1, coordinates before rotation. In the bay E-F x 4-5: a partition over the one on grid E
# (WallsOverlap) and two identical columns at the centre of the bay (DuplicateInstances); outside: a partition over the one on
# grid C (WallsOverlap), far from the bay so that no box of its elements touches the bay's box.
$WarningBayWall = @{ Type = $PartitionB; From = @(28.2, 17.4); To = @(28.2, 20.4) }
$WarningBayColumn = @(32.1, 19.2)
$WarningOutsideWall = @{ Type = $PartitionB; From = @(13.8, 1.2); To = @(13.8, 4.2) }
$WarningsInBay = @('OverlapFailures.DuplicateInstances', 'OverlapFailures.WallsOverlap')
$DefectWalls = if ($State -eq 'Warnings') { 2 } else { 0 }
# Box of the bay E-F x 4-5 (rotated grid intersections, 0.05 m wider), z from below level 1 to above its walls.
function Get-WarningBayBox {
    $corners = @((Convert-Point @($GridX['E'], $GridY['4'])), (Convert-Point @($GridX['F'], $GridY['4'])), (Convert-Point @($GridX['E'], $GridY['5'])), (Convert-Point @($GridX['F'], $GridY['5'])))
    $xs = $corners | ForEach-Object { $_[0] }; $ys = $corners | ForEach-Object { $_[1] }
    return [ordered]@{
        min = @([Math]::Round(($xs | Measure-Object -Minimum).Minimum - 0.05, 3), [Math]::Round(($ys | Measure-Object -Minimum).Minimum - 0.05, 3), -1)
        max = @([Math]::Round(($xs | Measure-Object -Maximum).Maximum + 0.05, 3), [Math]::Round(($ys | Measure-Object -Maximum).Maximum + 0.05, 3), 10)
    }
}

function Get-WarningCount($Arguments) {
    $Arguments['check'] = 'warnings'
    $Arguments['limit'] = 50
    $data = (Invoke-Tool 'qa_check' $Arguments).data
    return [pscustomobject]@{ Count = [int]$data.PSObject.Properties['count'].Value; Names = @($data.items | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_.failureName } | Sort-Object) }
}

# Evaluation `65-` line: grid B between grids 1 and 5, type A, segments by grid pair.
$Task65Segments = @(@(0.0, 5.4), @(5.4, 11.4), @(11.4, 16.2), @(16.2, 22.2))

function Get-SegmentLength($Segment) {
    return [Math]::Round([Math]::Sqrt([Math]::Pow($Segment.To[0] - $Segment.From[0], 2) + [Math]::Pow($Segment.To[1] - $Segment.From[1], 2)), 6)
}

# ---------------------------------------------------------------------------------------------------------------------
$devTool = Get-DevToolPath
$neutralWork = Join-Path $NeutralFolder '.work'
$neutralTemp = Join-Path $NeutralFolder 'tmp'
$scratch = Join-Path $NeutralFolder $(if ($State -ne '') { "plateau-rotated-$($State.ToLowerInvariant())-model" } elseif ($Rotated) { 'plateau-rotated-model' } else { 'plateau-model' })
$workingCopy = Join-Path $neutralWork $ModelName
if ($NeutralFolder.StartsWith($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-NeutralFolder must be outside the user profile ($env:USERPROFILE): Revit writes its path into the model."
}

$script:RunId = [Guid]::NewGuid().ToString('N')
$script:CallNumber = 0

function Invoke-Tool {
    param([string]$Tool, $Arguments)
    if ($Arguments -is [hashtable] -and $Arguments.ContainsKey('confirm')) {
        $script:CallNumber++
        $Arguments['idempotencyKey'] = "plateau-model-$($script:RunId)-$($script:CallNumber)"
    }
    $file = Join-Path $scratch 'call.json'
    [System.IO.File]::WriteAllText($file, ($Arguments | ConvertTo-Json -Depth 30 -Compress), $utf8)
    $text = (& $devTool call $Tool "@$file") -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "BIMproxy call $Tool failed: $text" }
    $response = $text | ConvertFrom-Json
    $data = $response.PSObject.Properties['data']
    if ($null -ne $data -and $null -ne $data.Value -and $data.Value.PSObject.Properties['replayed'] -and $data.Value.replayed) {
        throw "BIMproxy call $Tool was answered by a replay: nothing was changed."
    }
    return $response
}

function Invoke-Dev {
    param([string]$Method, $Parameters)
    $json = ($Parameters | ConvertTo-Json -Depth 10 -Compress)
    $passing = Get-Variable -Name PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue
    if ($null -eq $passing -or [string]$passing -eq 'Legacy') { $json = $json.Replace('"', '\"') }
    $text = (& $devTool dev $Method $json) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "BIMproxy dev $Method failed: $text" }
    return $text | ConvertFrom-Json
}

function Measure-Count($Arguments) {
    $Arguments['fields'] = @()
    $Arguments['limit'] = 500
    $count = 0
    while ($true) {
        $page = (Invoke-Tool 'query_elements' $Arguments).data
        $count += @($page.items | Where-Object { $null -ne $_ }).Count
        $next = $page.PSObject.Properties['nextCursor']
        if ($null -eq $next -or [string]::IsNullOrEmpty([string]$next.Value)) { return $count }
        $Arguments['cursor'] = [string]$next.Value
    }
}

# ---------------------------------------------------------------------------------------------------------------------
if (@(Get-RevitProcess).Count -gt 0) {
    throw 'Revit is running. Run .\scripts\stop-revit.ps1 first.'
}

Wait-RevitLock
if (-not (Test-Path $RevitExe)) { throw "Revit not found at $RevitExe (set BIMPROXY_REVIT_EXE)." }
foreach ($folder in @($neutralWork, $neutralTemp, $scratch)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
Copy-Item (Join-Path $ModelsFolder $BaseModel) $workingCopy -Force
$userTemp = $env:TEMP
$userTmp = $env:TMP
try {
    $env:TEMP = $neutralTemp
    $env:TMP = $neutralTemp
    Write-Host "Starting Revit $RevitYear `"$workingCopy`""
    $windowStyle = if ($Minimized) { @{ WindowStyle = 'Minimized' } } else { @{} }
    Start-Process -FilePath $RevitExe -ArgumentList "`"$workingCopy`"" @windowStyle | Out-Null
}
finally {
    $env:TEMP = $userTemp
    $env:TMP = $userTmp
}
if ((Invoke-DevTool @('wait-ready', '240')) -ne 0) { throw 'BIMproxy did not become ready in Revit.' }

$saved = $false
try {
    # --- Levels: three new levels with their floor plan, then the levels of the template are deleted.
    $levelIds = @{}
    $floorPlanIds = @{}
    for ($k = 0; $k -lt $LevelNames.Count; $k++) {
        $r = Invoke-Tool 'create_level' @{ name = $LevelNames[$k]; elevation = [Math]::Round($k * $StoreyHeight, 3); createFloorPlan = $true; confirm = $true }
        $levelIds[$k] = [long]$r.data.data.level.element.id
        $floorPlanIds[$k] = [long]$r.data.data.floorPlanView.id
    }
    $firstPlan = @((Invoke-Tool 'list_views' @{ viewType = 'FloorPlan'; limit = 500 }).data.items) | Where-Object { $_.name -eq $LevelNames[0] } | Select-Object -First 1
    if ($null -eq $firstPlan) { throw "No floor plan named $($LevelNames[0])." }
    $null = Invoke-Tool 'show_elements' @{ viewId = [long]$firstPlan.element.id }
    foreach ($level in @((Invoke-Tool 'list_levels' @{}).data.items)) {
        if (-not ([string]$level.name).StartsWith('PM ', [StringComparison]::Ordinal)) {
            $null = Invoke-Tool 'delete_level' @{ id = [long]$level.element.id; confirm = $true }
        }
    }
    Write-Host "Levels created, template levels deleted."

    # --- Types: copies of the basic wall type with the lowest id, the door type and the column type with the lowest id.
    $wallTypes = @((Invoke-Tool 'list_types' @{ category = 'OST_Walls'; limit = 500 }).data.items)
    $basicFamily = ($wallTypes | Group-Object familyName | Sort-Object Count -Descending | Select-Object -First 1).Name
    $wallSource = $wallTypes | Where-Object { $_.familyName -eq $basicFamily } | Sort-Object { [long]$_.element.id } | Select-Object -First 1
    $wallTypeIds = @{}
    foreach ($name in $WallTypeNames) {
        $r = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = [long]$wallSource.element.id; newName = $name; confirm = $true }
        $wallTypeIds[$name] = [long]$r.data.data.types[0].id
    }
    $doorSource = @((Invoke-Tool 'list_types' @{ category = 'OST_Doors'; limit = 500 }).data.items) | Sort-Object { [long]$_.element.id } | Select-Object -First 1
    $r = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = [long]$doorSource.element.id; newName = $DoorTypeName; confirm = $true }
    $doorTypeId = [long]$r.data.data.types[0].id
    $columnSource = @((Invoke-Tool 'list_types' @{ category = 'OST_StructuralColumns'; limit = 500 }).data.items) | Sort-Object { [long]$_.element.id } | Select-Object -First 1
    if ($null -eq $columnSource) { throw 'The base model has no structural column type to copy.' }
    $r = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = [long]$columnSource.element.id; newName = $ColumnTypeName; confirm = $true }
    $columnTypeId = [long]$r.data.data.types[0].id
    $widthResponse = (Invoke-Tool 'get_parameters' @{ id = $wallTypeIds[$PartitionA]; parameters = @('WALL_ATTR_WIDTH_PARAM') }).data
    Write-Host ('Wall type width: ' + ($widthResponse | ConvertTo-Json -Depth 6 -Compress))
    $wallWidth = [double]@($widthResponse.items)[0].value
    if ($wallWidth -le 0.01 -or $wallWidth -gt 1) { throw "Unexpected wall type width $wallWidth." }
    Write-Host "Types created (wall width $wallWidth m)."
    if ($Rotated) { $Level1Partitions = Get-RotatedPartitions $wallWidth }

    # --- Grids.
    $xMin = -$GridOverhang; $xMax = $GridX['F'] + $GridOverhang
    $yMin = -$GridOverhang; $yMax = $GridY['5'] + $GridOverhang
    $gridIds = @{}
    foreach ($name in $GridX.Keys) {
        $r = Invoke-Tool 'create_grid' @{ name = $name; start = (Convert-Point @($GridX[$name], $yMin)); end = (Convert-Point @($GridX[$name], $yMax)); confirm = $true }
    }
    foreach ($name in $GridY.Keys) {
        $r = Invoke-Tool 'create_grid' @{ name = $name; start = (Convert-Point @($xMin, $GridY[$name])); end = (Convert-Point @($xMax, $GridY[$name])); confirm = $true }
    }
    Write-Host 'Grids created.'

    # --- Walls: exterior and core on every level, partitions and one door on level 1.
    $x0 = $GridX['A']; $x1 = $GridX['F']; $y0 = $GridY['1']; $y1 = $GridY['5']
    for ($k = 0; $k -lt $LevelNames.Count; $k++) {
        $ops = New-Object System.Collections.Generic.List[object]
        $ops.Add(@{ tool = 'create_wall'; arguments = @{ points = @((Convert-Point @($x0, $y0)), (Convert-Point @($x1, $y0)), (Convert-Point @($x1, $y1)), (Convert-Point @($x0, $y1))); closed = $true; typeName = $ExteriorType; baseLevelId = $levelIds[$k]; height = $WallHeight } })
        $ops.Add(@{ tool = 'create_wall'; arguments = @{ points = @((Convert-Point @($CoreX0, $CoreY0)), (Convert-Point @($CoreX1, $CoreY0)), (Convert-Point @($CoreX1, $CoreY1)), (Convert-Point @($CoreX0, $CoreY1))); closed = $true; typeName = $CoreType; baseLevelId = $levelIds[$k]; height = $WallHeight } })
        $null = Invoke-Tool 'execute_batch' @{ operations = $ops.ToArray(); confirm = $true }
    }
    foreach ($partition in $Level1Partitions) {
        $ops = New-Object System.Collections.Generic.List[object]
        $ops.Add(@{ tool = 'create_wall'; arguments = @{ points = @((Convert-Point $partition.From), (Convert-Point $partition.To)); typeName = $partition.Type; baseLevelId = $levelIds[0]; height = $WallHeight } })
        if ($partition.ContainsKey('Door')) {
            $ops.Add(@{ tool = 'place_hosted_instance'; arguments = @{ hostId = '$1.data.walls[0].element.id'; typeId = $doorTypeId; distanceAlongWall = $partition.Door } })
        }
        $null = Invoke-Tool 'execute_batch' @{ operations = $ops.ToArray(); confirm = $true }
    }
    Write-Host 'Walls created.'

    # --- State Warnings: no warning in the bay before, then the three defects.
    if ($State -eq 'Warnings') {
        $bayBox = Get-WarningBayBox
        $before = Get-WarningCount @{}
        $beforeInBay = Get-WarningCount @{ box = $bayBox }
        if ($beforeInBay.Count -ne 0) { throw "The bay E-F x 4-5 already has $($beforeInBay.Count) warning(s) before the defects." }
        foreach ($wall in @($WarningBayWall, $WarningOutsideWall)) {
            $null = Invoke-Tool 'create_wall' @{ points = @((Convert-Point $wall.From), (Convert-Point $wall.To)); typeName = $wall.Type; baseLevelId = $levelIds[0]; height = $WallHeight; confirm = $true }
        }
        $column = Convert-Point $WarningBayColumn
        $null = Invoke-Tool 'create_column' @{ points = @($column, $column); typeId = $columnTypeId; baseLevelId = $levelIds[0]; height = $WallHeight; confirm = $true }
        Write-Host 'Defects created.'
    }

    # --- Project information: fictional canary values.
    $null = Invoke-Tool 'set_project_info' @{ name = $Canaries[0]; clientName = $Canaries[1]; address = $Canaries[2]; author = $Canaries[3]; organizationName = $Canaries[1]; confirm = $true }

    # --- Facts, from the data above.
    $partitionStats = [ordered]@{}
    foreach ($type in @($PartitionA, $PartitionB)) {
        $segments = @($Level1Partitions | Where-Object { $_.Type -eq $type })
        $sum = 0.0
        foreach ($segment in $segments) { $sum += Get-SegmentLength $segment }
        $partitionStats[$type] = [ordered]@{ count = $segments.Count; length = [Math]::Round($sum, 6) }
    }
    $level1PartitionCount = $Level1Partitions.Count
    $exteriorPerimeter = 2 * (($x1 - $x0) + ($y1 - $y0))
    $columnPoints = 0
    $columnsInCore = 0
    foreach ($gx in $GridX.Keys) {
        foreach ($gy in $GridY.Keys) {
            $columnPoints++
            if ($GridX[$gx] -gt $CoreX0 -and $GridX[$gx] -lt $CoreX1 -and $GridY[$gy] -gt $CoreY0 -and $GridY[$gy] -lt $CoreY1) { $columnsInCore++ }
        }
    }
    $tol = 0.01
    $m1Length = [Math]::Round($GridY['3'] - $GridY['2'], 6)
    # M2: bay B-C x 1-2, walls on grids B, C and 2 (centre lines), exterior wall on grid 1. Clear area, wall faces.
    $bayWidth = $GridX['C'] - $GridX['B']
    $bayDepth = $GridY['2'] - $GridY['1']
    $m2Centre = $bayWidth * $bayDepth
    $m2Clear = ($bayWidth - $wallWidth) * ($bayDepth - $wallWidth)
    # M4: floor on level 3 along the exterior wall centre lines or inner faces, minus the core (centre lines or outer faces).
    $outerCentre = ($x1 - $x0) * ($y1 - $y0)
    $outerInner = ($x1 - $x0 - $wallWidth) * ($y1 - $y0 - $wallWidth)
    $coreCentre = ($CoreX1 - $CoreX0) * ($CoreY1 - $CoreY0)
    $coreOuter = ($CoreX1 - $CoreX0 + $wallWidth) * ($CoreY1 - $CoreY0 + $wallWidth)
    # M7: bay E-F x 1-2 of level 1, closed by a partition of type B in the 1 m gap.
    $bay7Width = $GridX['F'] - $GridX['E']
    $bay7Depth = $GridY['2'] - $GridY['1']
    $bay7Clear = ($bay7Width - $wallWidth) * ($bay7Depth - $wallWidth)
    # M8: partition on grid 3 from the west facade to the core west wall.
    $toCoreAxis = $CoreX0 - $GridX['A']
    $toCoreFace = $CoreX0 - $wallWidth / 2 - $GridX['A'] - $wallWidth / 2

    $facts = [ordered]@{
        model = $ModelName
        generator = 'scripts/models/generate-modelling-model.ps1'
        one = 1
        wallWidth = $wallWidth
        levels = $LevelNames.Count
        grids = $GridX.Count + $GridY.Count
        level1 = [ordered]@{
            walls = 4 + 4 + $level1PartitionCount
            partitions = $level1PartitionCount
            partitionsByType = $partitionStats
            doors = 1
        }
        otherLevels = [ordered]@{ walls = 8 }
        m1 = [ordered]@{ length = $m1Length; lengthMin = [Math]::Round($m1Length - $tol, 6); lengthMax = [Math]::Round($m1Length + $tol, 6); wallsAfter = 1 }
        m2 = [ordered]@{ areaMin = [Math]::Round($m2Clear * 0.95, 3); areaMax = [Math]::Round($m2Centre * 1.05, 3); doorsAdded = 1 }
        m3 = [ordered]@{ columns = $columnPoints - $columnsInCore; intersections = $columnPoints; intersectionsInCore = $columnsInCore }
        m4 = [ordered]@{ areaMin = [Math]::Round($outerInner - $coreOuter - 0.5, 3); areaMax = [Math]::Round($outerCentre - $coreCentre + 0.5, 3); areaWithoutOpening = [Math]::Round($outerCentre, 3) }
        m5 = [ordered]@{
            partitionsA = $partitionStats[$PartitionA].count; lengthA = $partitionStats[$PartitionA].length
            partitionsB = $partitionStats[$PartitionB].count; lengthB = $partitionStats[$PartitionB].length
            lengthAMin = [Math]::Round($partitionStats[$PartitionA].length - $tol, 6); lengthAMax = [Math]::Round($partitionStats[$PartitionA].length + $tol, 6)
            pieces = @($Level1Partitions | ForEach-Object { [ordered]@{ type = $_.Type; x0 = [Math]::Min($_.From[0], $_.To[0]); y0 = [Math]::Min($_.From[1], $_.To[1]); x1 = [Math]::Max($_.From[0], $_.To[0]); y1 = [Math]::Max($_.From[1], $_.To[1]); length = (Get-SegmentLength $_) } })
            lengthBMin = [Math]::Round($partitionStats[$PartitionB].length - $tol, 6); lengthBMax = [Math]::Round($partitionStats[$PartitionB].length + $tol, 6)
        }
        m6 = [ordered]@{ wallsOnLine = $Task65Segments.Count; wallsExistingBefore = 2; segmentsOf6 = 2; length = [Math]::Round($GridY['5'] - $GridY['1'], 6); lengthMin = [Math]::Round($GridY['5'] - $GridY['1'] - $tol, 6); lengthMax = [Math]::Round($GridY['5'] - $GridY['1'] + $tol, 6) }
        m7 = [ordered]@{ areaMin = [Math]::Round($bay7Clear * 0.95, 3); areaMax = [Math]::Round($bay7Width * $bay7Depth * 1.05, 3); maxWallsOnLevel1 = 4 + 4 + $level1PartitionCount + 1; wallsBefore = 4 + 4 + $level1PartitionCount; gap = 1.0; wallsInGapBoxMin = 2 }
        m8 = [ordered]@{ toCoreAxis = $toCoreAxis; toCoreFace = [Math]::Round($toCoreFace, 6); lengthMin = [Math]::Round($toCoreFace - $tol, 6); lengthMax = [Math]::Round($toCoreAxis + $tol, 6) }
    }

    if ($Rotated) { $facts = Get-RotatedFacts $wallWidth $Level1Partitions $partitionStats }
    if ($State -eq 'Warnings') {
        $stats = $facts.level1.partitionsByType[$PartitionB]
        $stats.count += $DefectWalls
        $stats.length = [Math]::Round($stats.length + (Get-SegmentLength $WarningBayWall) + (Get-SegmentLength $WarningOutsideWall), 6)
        $facts.generator = 'scripts/models/generate-modelling-model.ps1 -State Warnings'
        $facts.level1['columns'] = 2
        $facts['t106'] = [ordered]@{ box = (Get-WarningBayBox); warningsInBay = $WarningsInBay.Count; failureNamesInBay = $WarningsInBay; warningsOutsideAdded = 1 }
    }

    [System.IO.File]::WriteAllText((Join-Path $ModelsFolder $FactsName), (($facts | ConvertTo-Json -Depth 10) -replace "`r`n", "`n") + "`n", $utf8)
    [System.IO.File]::WriteAllText((Join-Path $ModelsFolder $CanariesName), (($Canaries | ConvertTo-Json -Depth 3) -replace "`r`n", "`n") + "`n", $utf8)

    # --- The initial-state facts measured through BIMproxy reads, before the model is saved.
    $levelBox = @{}
    foreach ($k in 0..2) { $levelBox[$k] = @{ min = @(-5, -5, [Math]::Round($k * $StoreyHeight - 0.1, 3)); max = @(45, 30, [Math]::Round($k * $StoreyHeight + 3.1, 3)); mode = 'inside' } }
    if ($Rotated) { foreach ($k in 0..2) { $levelBox[$k].min[0] = -20; $levelBox[$k].max[1] = 45; $levelBox[$k].max[0] = 50 } }
    $measured = [ordered]@{
        walls1 = Measure-Count @{ categories = @('OST_Walls'); boundingBox = $levelBox[0] }
        walls2 = Measure-Count @{ categories = @('OST_Walls'); boundingBox = $levelBox[1] }
        walls3 = Measure-Count @{ categories = @('OST_Walls'); boundingBox = $levelBox[2] }
        partitionsA1 = Measure-Count @{ categories = @('OST_Walls'); typeName = $PartitionA; boundingBox = $levelBox[0] }
        partitionsB1 = Measure-Count @{ categories = @('OST_Walls'); typeName = $PartitionB; boundingBox = $levelBox[0] }
        partitionsOnGridB = Measure-Count @{ categories = @('OST_Walls'); typeName = $PartitionA; boundingBox = @{ min = @(7.0, -0.5, -0.1); max = @(7.4, 22.7, 3.1); mode = 'inside' } }
        doors = Measure-Count @{ categories = @('OST_Doors') }
        columns = Measure-Count @{ categories = @('OST_StructuralColumns') }
    }
    $expected = [ordered]@{ walls1 = $facts.level1.walls; walls2 = 8; walls3 = 8; partitionsA1 = $partitionStats[$PartitionA].count; partitionsB1 = $partitionStats[$PartitionB].count; partitionsOnGridB = 2; doors = 1; columns = 0 }
    if ($Rotated) {
        # Rotated variant: the line of grid B is measured in its (rotated) bounding box, every prepared partition is found by
        # type, length (0.5 mm) and position (its box widened by the wall width: a joined end may be cut back to a face), no room.
        $lineBox = Get-RotatedLineBox
        $measured['partitionsOnGridB'] = Measure-Count @{ categories = @('OST_Walls'); typeName = $PartitionA; boundingBox = @{ min = @($lineBox[0], $lineBox[1], -0.1); max = @($lineBox[2], $lineBox[3], 3.1); mode = 'inside' } }
        $measured['doors'] = Measure-Count @{ categories = @('OST_Doors') }
        $measured['rooms'] = Measure-Count @{ categories = @('OST_Rooms') }
        $expected['doors'] = 0
        $expected['rooms'] = 0
        if ($State -eq 'Warnings') { $expected['columns'] = 2 }
        for ($i = 0; $i -lt $Level1Partitions.Count; $i++) {
            $part = $Level1Partitions[$i]
            $a = Convert-Point $part.From; $b = Convert-Point $part.To
            $len = Get-SegmentLength $part
            $pad = $wallWidth + 0.02
            $key = "partition$i"
            $measured[$key] = Measure-Count @{
                categories = @('OST_Walls'); typeName = $part.Type
                parameterFilters = @(@{ parameter = 'CURVE_ELEM_LENGTH'; op = 'ge'; value = [Math]::Round($len - 0.0005, 6) }, @{ parameter = 'CURVE_ELEM_LENGTH'; op = 'le'; value = [Math]::Round($len + 0.0005, 6) })
                boundingBox = @{ min = @(([Math]::Min($a[0], $b[0]) - $pad), ([Math]::Min($a[1], $b[1]) - $pad), -0.1); max = @(([Math]::Max($a[0], $b[0]) + $pad), ([Math]::Max($a[1], $b[1]) + $pad), 3.1); mode = 'inside' }
            }
            $expected[$key] = 1
        }
    }
    foreach ($key in $expected.Keys) {
        if ($measured[$key] -ne $expected[$key]) { throw "Measured $key = $($measured[$key]) in the model, the generator expected $($expected[$key])." }
    }
    Write-Host ("Measured in the model: {0}" -f (($measured.Keys | ForEach-Object { "$_ $($measured[$_])" }) -join ', '))

    # --- State Warnings: exactly the two warnings of the defects in the bay, one more outside it.
    if ($State -eq 'Warnings') {
        $after = Get-WarningCount @{}
        $afterInBay = Get-WarningCount @{ box = $bayBox }
        if (($afterInBay.Names -join ',') -ne ($WarningsInBay -join ',')) { throw "Warnings in the bay: $($afterInBay.Names -join ', '); expected $($WarningsInBay -join ', ')." }
        if ($after.Count -ne $before.Count + 3) { throw "Warnings in the model: $($after.Count); expected $($before.Count + 3) (before $($before.Count), plus 3)." }
        Write-Host "Warnings: $($after.Count) in the model, $($afterInBay.Count) in the bay ($($afterInBay.Names -join ', '))."
    }

    $null = Invoke-Dev 'mutateLevel' @{ action = 'save' }
    $saved = $true
}
finally {
    if (-not $saved) {
        Write-Host 'Generation failed: the working copy is saved as it is so that Revit can close.'
        $null = Invoke-Dev 'mutateLevel' @{ action = 'save' }
    }
    & "$PSScriptRoot\..\stop-revit.ps1" -SafeFolder $neutralWork
}

# Never copy a model that carries the user profile path (any case) or the Windows user name, in ASCII or UTF-16.
$bytes = [System.IO.File]::ReadAllBytes($workingCopy)
$texts = @(
    [System.Text.Encoding]::GetEncoding(28591).GetString($bytes),
    [System.Text.Encoding]::Unicode.GetString($bytes),
    [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
)
foreach ($text in $texts) {
    if ($text.IndexOf($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
        (-not [string]::IsNullOrEmpty($env:USERNAME) -and $text.IndexOf($env:USERNAME, [StringComparison]::Ordinal) -ge 0)) {
        throw "The generated model contains the user profile path or the user name; it was not copied to tests/models ($workingCopy)."
    }
}
Copy-Item $workingCopy (Join-Path $ModelsFolder $ModelName) -Force
Remove-Item $scratch -Recurse -Force
Write-Host ("{0} generated in {1:N1} min: {2}" -f $ModelName, ((Get-Date) - $started).TotalMinutes, (Join-Path $ModelsFolder $ModelName))
Get-Content (Join-Path $ModelsFolder $FactsName)
