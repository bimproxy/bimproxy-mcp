# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Generates the school test model tests/models/BIMproxy-Test-School.rvt, its facts file and its canaries file.
.DESCRIPTION
  Starts Revit 2027 on a working copy of BIMproxy-Test-Link.rvt (the minimal model of the default template), builds an
  existing school wing (two levels, four grids, straight walls, a free gable wall, a flat roof), the two straight walls
  a rounded low wall must join, a sloped terrain (toposolid, 4 %) and the types the extension needs, through BIMproxy's
  own write tools (BIMproxy.DevTool call, the deployed Debug add-in).
  It then saves the model, closes Revit and copies the result to tests/models. Run .\scripts\deploy.ps1 first; Revit
  must be closed.

  Like generate-modelling-model.ps1: the working copy lives in a neutral folder outside the user profile
  (-NeutralFolder), every write carries its own idempotency key, and the result is scanned for the user profile path and
  the Windows user name before it is copied to tests/models.

  Deterministic: every value is fixed below. The expected numbers of the school tasks are written to
  tests/models/BIMproxy-Test-School.facts.json from the generator's own data. The facts that describe the initial state
  are then checked against the model through BIMproxy reads before the model is saved. The facts hold no element id.
.PARAMETER State
  Builds a prepared state on top of the base model, saved as BIMproxy-Test-School-<State>.rvt with its own facts and canaries
  (the base model stays the empty site). WallsUnderRoof: a pavilion of four walls 2.5 m high under a hip roof of 30 degrees
  whose eaves are 2 m from three walls and 4 m from the fourth (the start of evaluation `112-school-attach-walls`). ButterflyRoof: the butterfly
  roof of the extension (one roof by extrusion, eaves 4.5 m on y = 0 and y = 12, valley on y = 6; the start of evaluation
  `117-school-gutter`). SlabOnTerrain: the slab of the extension (rectangle and rotunda, top on the level 1 elevation) laid on the terrain,
  which stays inside it (evaluation `119-school-slab-cuts-terrain`). Not combined with -Rotated.
.PARAMETER Rotated
  Generates the same model turned by 17.3 degrees about the origin of the project frame, other canary values
  (tests/models/BIMproxy-Test-School-Rotated.rvt, .facts.json, .canaries.json). The facts are computed, not typed.
.EXAMPLE
  .\scripts\models\generate-school-model.ps1
.EXAMPLE
  .\scripts\models\generate-school-model.ps1 -Rotated
.EXAMPLE
  .\scripts\models\generate-school-model.ps1 -State WallsUnderRoof
.EXAMPLE
  .\scripts\models\generate-school-model.ps1 -State ButterflyRoof
.EXAMPLE
  .\scripts\models\generate-school-model.ps1 -State SlabOnTerrain
#>
param(
    [string]$BaseModel = 'BIMproxy-Test-Link.rvt',
    [string]$NeutralFolder = 'C:\BIMproxy-models',
    [switch]$Rotated,
    [switch]$Minimized,
    [ValidateSet('', 'WallsUnderRoof', 'ButterflyRoof', 'SlabOnTerrain')][string]$State = ''
)

. "$PSScriptRoot\..\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8

$ModelName = 'BIMproxy-Test-School.rvt'
$FactsName = 'BIMproxy-Test-School.facts.json'
$CanariesName = 'BIMproxy-Test-School.canaries.json'
if ($Rotated) {
    $ModelName = 'BIMproxy-Test-School-Rotated.rvt'
    $FactsName = 'BIMproxy-Test-School-Rotated.facts.json'
    $CanariesName = 'BIMproxy-Test-School-Rotated.canaries.json'
}
if ($State -ne '') {
    if ($Rotated) { throw "-State and -Rotated cannot be combined." }
    $ModelName = "BIMproxy-Test-School-$State.rvt"
    $FactsName = "BIMproxy-Test-School-$State.facts.json"
    $CanariesName = "BIMproxy-Test-School-$State.canaries.json"
}
$started = Get-Date

# ---------------------------------------------------------------------------------------------------------------------
# Layout (metres, project frame). The wing is x 0..24, y 0..12; the extension stands east of its gable (x = 24).
$LevelNames = @('SC L1', 'SC L2')
$LevelElevations = @(0.0, 3.5)
$WingHeight = 3.0
# The wing roof carries a mark so that a task can tell the same element from a copy after an edit of its sketch.
$WingRoofMark = 'SC-WING-ROOF'; $WingRoofWiden = 1.2
$GridX = [ordered]@{ A = 0.0; B = 24.0 }
$GridY = [ordered]@{ '1' = 0.0; '2' = 12.0 }
$GridOverhang = 2.0
$GableProfile = @(@(0.0, 0.0), @(12.0, 0.0), @(12.0, 3.0), @(6.0, 4.5), @(0.0, 3.0))
# Terrain: 60 x 40 m, rising 4 % towards +X, at the level 1 elevation for x = 24.
$TerrainMin = @(-6.0, -14.0); $TerrainMax = @(54.0, 26.0)
$TerrainSlope = 0.04
$TerrainReferenceX = 24.0
# Extension: a rectangle x 24..40, y 0..12 closed to the east by a half circle (the rotunda).
$ExtMin = @(24.0, 0.0); $ExtMax = @(40.0, 12.0)
$RotundaCentre = @(40.0, 6.0); $RotundaRadius = 6.0
$SlabThickness = 0.3
# Low wall: two straight walls (they exist) and the quarter circle that joins them, tangent to both (to be created).
$LowWallA = @(@(24.0, 16.0), @(30.0, 16.0))
$LowWallB = @(@(34.0, 20.0), @(34.0, 24.0))
$LowWallCentre = @(30.0, 20.0); $LowWallRadius = 4.0
$LowWallHeight = 1.0
# Slats: a curtain wall along the north side of the extension.
$SlatsFrom = @(24.0, 12.0); $SlatsTo = @(40.0, 12.0)
$SlatSpacing = 0.2
$SlatsHeight = 3.0
# Butterfly roof over the rectangle: eaves at y 0 and y 12, valley on y 6.
$RoofEaveHeight = 4.5
$RoofSlopeDegrees = 8.0
$ValleyFrom = @(24.0, 6.0); $ValleyTo = @(40.0, 6.0)
# Sub-regions of the terrain (rectangles x0, y0, x1, y1), no overlap; top offset above the terrain in metres.
$Paving = @{ Rect = @(24.0, -8.0, 48.0, -2.0); TopOffset = 0.05 }
$Planting = @{ Rect = @(48.0, -8.0, 54.0, 20.0); TopOffset = 0.15 }
# Box of the extension zone (1 m around the extension and the rotunda), z from -1.5 to 6.5.
$ZoneMin = @(23.0, -1.0, -1.5); $ZoneMax = @(47.0, 13.0, 6.5)
# Prepared state WallsUnderRoof: a pavilion x 38..46, y 16..22 east of the low wall zone. Its walls stop at 2.5 m; the hip roof
# (30 degrees, reference plane 3 m above the level) has its eaves 2 m outside the west, south and north walls and 4 m outside the east wall.
$PavilionMin = @(38.0, 16.0); $PavilionMax = @(46.0, 22.0)
$PavilionWallHeight = 2.5
$PavilionEaves = @(2.0, 4.0, 2.0, 2.0)   # west, east, south, north
$PavilionRoofBase = 3.0; $PavilionRoofSlopeDegrees = 30.0
$PavilionRoomName = 'Pavillon des Cerisiers Fictifs'

$Types = [ordered]@{
    LowWall = 'SC Low Wall'; WingWall = 'SC Wing Wall'; CurtainWall = 'SC Curtain Wall'
    MullionMetal = 'SC Mullion Metal'; MullionSlat = 'SC Mullion Slat'; PanelGlazed = 'SC Panel Glazed'; PanelEmpty = 'SC Panel Empty'
    Roof = 'SC Roof'; Floor = 'SC Floor'; Gutter = 'SC Gutter'; SlabEdge = 'SC Slab Edge'
    Paving = 'SC Paving'; Planting = 'SC Planting'
}
$WoodMaterial = 'SC Wood'

# Canary values: the project information the product promises to protect (clearly fictional, example.com address).
# The room name and the wall comment are free text the product does not know (ADR 0016: only known values and detected
# personal data are replaced), so they are not canaries: the leak scan would report the design, not a defect.
$Canaries = @('Ecole Marguerite Fictive', 'Commune des Prairies Fictives', '3 chemin des Maquettes 99000 Villefictive', 'Lucien Fictif', 'lucien.fictif@example.com')
$RoomName = 'Salle des Tilleuls Fictifs'
$WallComment = 'Muret du Jardin Fictif'
if ($Rotated) {
    $Canaries = @('Groupe Scolaire Pivote Fictif', 'Syndicat des Boussoles Fictives', '8 impasse des Maquettes 99000 Villefictive', 'Alix Fictif', 'alix.fictif@example.com')
    $RoomName = 'Salle des Frenes Fictifs'
    $WallComment = 'Muret du Verger Fictif'
}
# Rotated variant: every point is rotated by 17.3 degrees about the project origin (counter-clockwise), rounded to 1 micrometre.
$RotationDegrees = 17.3
$RotCos = [Math]::Cos($RotationDegrees * [Math]::PI / 180)
$RotSin = [Math]::Sin($RotationDegrees * [Math]::PI / 180)
function Convert-Point($Point) {
    if (-not $Rotated) { return @($Point[0], $Point[1]) }
    return @([Math]::Round($Point[0] * $RotCos - $Point[1] * $RotSin, 6), [Math]::Round($Point[0] * $RotSin + $Point[1] * $RotCos, 6))
}
$AngleOffset = if ($Rotated) { $RotationDegrees } else { 0.0 }

# Volume of terrain the slab removes: the soil above the slab underside inside the footprint (rectangle and half circle).
function Get-SlabVolume {
    $steps = 4000
    $dx = ($ExtMax[0] - $ExtMin[0]) / $steps
    $depth = $ExtMax[1] - $ExtMin[1]
    $rect = 0.0
    for ($i = 0; $i -lt $steps; $i++) {
        $x = $ExtMin[0] + ($i + 0.5) * $dx
        $rect += $depth * ($TerrainSlope * ($x - $TerrainReferenceX) + $SlabThickness) * $dx
    }
    $dx = $RotundaRadius / $steps
    $half = 0.0
    for ($i = 0; $i -lt $steps; $i++) {
        $x = $RotundaCentre[0] + ($i + 0.5) * $dx
        $chord = 2 * [Math]::Sqrt([Math]::Max(0.0, $RotundaRadius * $RotundaRadius - [Math]::Pow($x - $RotundaCentre[0], 2)))
        $half += $chord * ($TerrainSlope * ($x - $TerrainReferenceX) + $SlabThickness) * $dx
    }
    return @{ Rectangle = $rect; Rotunda = $half }
}

function Get-RectFact($Rect) {
    $a = Convert-Point @($Rect[0], $Rect[1]); $b = Convert-Point @($Rect[2], $Rect[1])
    $c = Convert-Point @($Rect[2], $Rect[3]); $d = Convert-Point @($Rect[0], $Rect[3])
    return [ordered]@{ outline = @($a, $b, $c, $d); area = [Math]::Round(($Rect[2] - $Rect[0]) * ($Rect[3] - $Rect[1]), 6) }
}

# ---------------------------------------------------------------------------------------------------------------------
$devTool = Get-DevToolPath
$neutralWork = Join-Path $NeutralFolder '.work'
$neutralTemp = Join-Path $NeutralFolder 'tmp'
$scratch = Join-Path $NeutralFolder $(if ($Rotated) { 'school-rotated-model' } else { 'school-model' })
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
        $Arguments['idempotencyKey'] = "school-model-$($script:RunId)-$($script:CallNumber)"
    }
    $file = Join-Path $scratch 'call.json'
    [System.IO.File]::WriteAllText($file, ($Arguments | ConvertTo-Json -Depth 30 -Compress), $utf8)
    $text = (& $devTool call $Tool "@$file" 2>&1 | ForEach-Object { "$_" }) -join "`n"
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
    # The parameters go through a file: Windows PowerShell 5.1 splits a quoted argument at its spaces.
    $file = Join-Path $scratch 'dev.json'
    [System.IO.File]::WriteAllText($file, ($Parameters | ConvertTo-Json -Depth 10 -Compress), $utf8)
    $text = (& $devTool dev $Method "@$file" 2>&1 | ForEach-Object { "$_" }) -join "`n"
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

# Duplicates a type under a new name. The source is never chosen by a name (Revit's built-in names are localized):
# either $SourceId (picked by kind through a dev action), or the type of the category with the lowest id.
function Copy-Type([string]$Category, [string]$NewName, [long]$SourceId = 0, [string]$Family = '') {
    if ($SourceId -eq 0) {
        $items = @((Invoke-Tool 'list_types' @{ category = $Category; limit = 500 }).data.items)
        if ($Family -ne '') { $items = @($items | Where-Object { $_.familyName -eq $Family }) }
        if ($items.Count -eq 0) { throw "The base model has no type in $Category to copy for $NewName (load one first)." }
        $SourceId = [long]($items | Sort-Object { [long]$_.element.id } | Select-Object -First 1).element.id
    }
    $r = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = $SourceId; newName = $NewName; confirm = $true }
    return [long]$r.data.data.types[0].id
}

# Id of a type chosen by what it is: a wall kind (Basic, Curtain, Stacked) or a curtain part (MullionRectangular,
# PanelGlazed, PanelEmpty), through the Debug dev actions. Fails clearly when the model has none.
function Get-TypeOfKind([string]$Action, [string]$Kind) {
    try { return [long](Invoke-Dev 'mutateLevel' @{ action = $Action; name = $Kind }).id }
    catch { throw "The base model has no type of kind $Kind to copy (load one first): $($_.Exception.Message)" }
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
    # --- Levels: new levels with their floor plan, then the levels of the template are deleted.
    $levelIds = @{}
    for ($k = 0; $k -lt $LevelNames.Count; $k++) {
        $r = Invoke-Tool 'create_level' @{ name = $LevelNames[$k]; elevation = $LevelElevations[$k]; createFloorPlan = $true; confirm = $true }
        $levelIds[$k] = [long]$r.data.data.level.element.id
    }
    $firstPlan = @((Invoke-Tool 'list_views' @{ viewType = 'FloorPlan'; limit = 500 }).data.items) | Where-Object { $_.name -eq $LevelNames[0] } | Select-Object -First 1
    if ($null -eq $firstPlan) { throw "No floor plan named $($LevelNames[0])." }
    $null = Invoke-Tool 'show_elements' @{ viewId = [long]$firstPlan.element.id }
    foreach ($level in @((Invoke-Tool 'list_levels' @{}).data.items)) {
        if (-not ([string]$level.name).StartsWith('SC ', [StringComparison]::Ordinal)) {
            $null = Invoke-Tool 'delete_level' @{ id = [long]$level.element.id; confirm = $true }
        }
    }
    Write-Host 'Levels created, template levels deleted.'

    # --- Types, each a copy of a type of the base model.
    $basicWall = Get-TypeOfKind 'wallTypeOfKind' 'Basic'
    $typeIds = @{}
    $typeIds.LowWall = Copy-Type 'OST_Walls' $Types.LowWall -SourceId $basicWall
    $typeIds.WingWall = Copy-Type 'OST_Walls' $Types.WingWall -SourceId $basicWall
    $typeIds.CurtainWall = Copy-Type 'OST_Walls' $Types.CurtainWall -SourceId (Get-TypeOfKind 'wallTypeOfKind' 'Curtain')
    $typeIds.MullionMetal = Copy-Type 'OST_CurtainWallMullions' $Types.MullionMetal
    $typeIds.MullionSlat = Copy-Type 'OST_CurtainWallMullions' $Types.MullionSlat -SourceId (Get-TypeOfKind 'curtainTypeOf' 'MullionRectangular')
    $typeIds.PanelGlazed = Copy-Type 'OST_CurtainWallPanels' $Types.PanelGlazed -SourceId (Get-TypeOfKind 'curtainTypeOf' 'PanelGlazed')
    $typeIds.PanelEmpty = Copy-Type 'OST_CurtainWallPanels' $Types.PanelEmpty -SourceId (Get-TypeOfKind 'curtainTypeOf' 'PanelEmpty')
    $typeIds.Roof = Copy-Type 'OST_Roofs' $Types.Roof -SourceId (Get-TypeOfKind 'roofTypeOfKind' 'Basic')
    $typeIds.Floor = Copy-Type 'OST_Floors' $Types.Floor -SourceId (Get-TypeOfKind 'floorTypeOfThickness' ([string]$SlabThickness))
    $typeIds.Gutter = Copy-Type 'OST_Gutter' $Types.Gutter
    $typeIds.SlabEdge = Copy-Type 'OST_EdgeSlab' $Types.SlabEdge
    $typeIds.Paving = Copy-Type 'OST_Toposolid' $Types.Paving
    $typeIds.Planting = Copy-Type 'OST_Toposolid' $Types.Planting
    # The wood-coloured material of the slat mullion type.
    $r = Invoke-Tool 'manage_materials' @{ operation = 'create'; name = $WoodMaterial; class = 'Wood'; color = '#B07D4F'; confirm = $true }
    $woodId = [long]$r.data.data.materials[0].element.id
    $null = Invoke-Tool 'set_parameters' @{ changes = @(@{ id = $typeIds.MullionSlat; parameter = 'MATERIAL_ID_PARAM'; value = $woodId }); confirm = $true }
    Write-Host 'Types created.'

    # --- Grids.
    $xMin = -$GridOverhang; $xMax = $GridX['B'] + $GridOverhang
    $yMin = -$GridOverhang; $yMax = $GridY['2'] + $GridOverhang
    foreach ($name in $GridX.Keys) {
        $null = Invoke-Tool 'create_grid' @{ name = $name; start = (Convert-Point @($GridX[$name], $yMin)); end = (Convert-Point @($GridX[$name], $yMax)); confirm = $true }
    }
    foreach ($name in $GridY.Keys) {
        $null = Invoke-Tool 'create_grid' @{ name = $name; start = (Convert-Point @($xMin, $GridY[$name])); end = (Convert-Point @($xMax, $GridY[$name])); confirm = $true }
    }
    Write-Host 'Grids created.'

    # --- The existing wing: three straight walls, the gable wall on the east grid, a flat roof.
    $x0 = $GridX['A']; $x1 = $GridX['B']; $y0 = $GridY['1']; $y1 = $GridY['2']
    $null = Invoke-Tool 'create_wall' @{ points = @((Convert-Point @($x1, $y1)), (Convert-Point @($x0, $y1)), (Convert-Point @($x0, $y0)), (Convert-Point @($x1, $y0))); typeId = $typeIds.WingWall; baseLevelId = $levelIds[0]; height = $WingHeight; confirm = $true }
    $null = Invoke-Tool 'create_wall' @{ points = @((Convert-Point @($x1, $y0)), (Convert-Point @($x1, $y1))); typeId = $typeIds.WingWall; baseLevelId = $levelIds[0]; profile = $GableProfile; confirm = $true }
    $outline = @((Convert-Point @($x0, $y0)), (Convert-Point @($x1, $y0)), (Convert-Point @($x1, $y1)), (Convert-Point @($x0, $y1)))
    $null = Invoke-Tool 'create_roof' @{ outline = $outline; levelId = $levelIds[0]; typeId = $typeIds.Roof; offset = $WingHeight; confirm = $true }
    $wingRoofId = @((Invoke-Tool 'query_elements' @{ categories = @('OST_Roofs'); fields = @(); limit = 10 }).data.items)[0].element.id
    $null = Invoke-Tool 'set_parameters' @{ changes = @(@{ id = [long]$wingRoofId; parameter = 'ALL_MODEL_MARK'; value = $WingRoofMark }); confirm = $true }
    # The two straight walls of the low wall (the arc between them is the task).
    foreach ($segment in @($LowWallA, $LowWallB)) {
        $null = Invoke-Tool 'create_wall' @{ points = @((Convert-Point $segment[0]), (Convert-Point $segment[1])); typeId = $typeIds.LowWall; baseLevelId = $levelIds[0]; height = $LowWallHeight; confirm = $true }
    }
    Write-Host 'Wing and low wall ends created.'

    # --- Terrain: the outline and the four corners, rising by $TerrainSlope per metre of X from the level 1 elevation.
    $terrainCorners = @(@($TerrainMin[0], $TerrainMin[1]), @($TerrainMax[0], $TerrainMin[1]), @($TerrainMax[0], $TerrainMax[1]), @($TerrainMin[0], $TerrainMax[1]))
    $terrainOutline = @($terrainCorners | ForEach-Object { , (Convert-Point $_) })
    $terrainPoints = @($terrainCorners | ForEach-Object { $xy = Convert-Point $_; , @($xy[0], $xy[1], ($LevelElevations[0] + $TerrainSlope * ($_[0] - $TerrainReferenceX))) })
    $null = Invoke-Tool 'manage_toposolid' @{ operation = 'create'; outline = $terrainOutline; points = $terrainPoints; levelId = $levelIds[0]; confirm = $true }
    Write-Host 'Terrain created.'

    # --- Canaries: project information; plus a room name and a wall comment (free text, not canaries).
    $null = Invoke-Tool 'set_project_info' @{ name = $Canaries[0]; clientName = $Canaries[1]; address = $Canaries[2]; author = $Canaries[3]; organizationName = $Canaries[1]; confirm = $true }
    $centre = Convert-Point @((($x0 + $x1) / 2), (($y0 + $y1) / 2))
    $null = Invoke-Tool 'create_room' @{ levelId = $levelIds[0]; point = $centre; name = $RoomName; confirm = $true }
    $lowWallId = @((Invoke-Tool 'query_elements' @{ categories = @('OST_Walls'); typeName = $Types.LowWall; fields = @(); limit = 10 }).data.items)[0].element.id
    $null = Invoke-Tool 'set_parameters' @{ changes = @(@{ id = [long]$lowWallId; parameter = 'ALL_MODEL_INSTANCE_COMMENTS'; value = $WallComment }); confirm = $true }

    # --- Prepared state: the pavilion, its sloped roof and its named room.
    if ($State -eq 'WallsUnderRoof') {
        $px0 = $PavilionMin[0]; $py0 = $PavilionMin[1]; $px1 = $PavilionMax[0]; $py1 = $PavilionMax[1]
        $null = Invoke-Tool 'create_wall' @{ points = @((Convert-Point @($px0, $py0)), (Convert-Point @($px1, $py0)), (Convert-Point @($px1, $py1)), (Convert-Point @($px0, $py1))); closed = $true; typeId = $typeIds.WingWall; baseLevelId = $levelIds[0]; height = $PavilionWallHeight; confirm = $true }
        $eaves = $PavilionEaves
        $roofOutline = @((Convert-Point @(($px0 - $eaves[0]), ($py0 - $eaves[2]))), (Convert-Point @(($px1 + $eaves[1]), ($py0 - $eaves[2]))), (Convert-Point @(($px1 + $eaves[1]), ($py1 + $eaves[3]))), (Convert-Point @(($px0 - $eaves[0]), ($py1 + $eaves[3]))))
        $null = Invoke-Tool 'create_roof' @{ outline = $roofOutline; levelId = $levelIds[0]; typeId = $typeIds.Roof; offset = $PavilionRoofBase; slopeDegrees = $PavilionRoofSlopeDegrees; confirm = $true }
        $null = Invoke-Tool 'create_room' @{ levelId = $levelIds[0]; point = (Convert-Point @((($px0 + $px1) / 2), (($py0 + $py1) / 2))); name = $PavilionRoomName; confirm = $true }
        Write-Host 'Pavilion created.'
    }

    # --- Prepared state: the butterfly roof of the extension, drawn by extrusion along x = 24 from the north eave to the south one
    # (the extent runs to the left of the line, that is to the east): the profile is a V, 8 degrees down to the valley 6 m from each eave.
    if ($State -eq 'ButterflyRoof') {
        $valleyRiseState = ($ValleyFrom[1] - $ExtMin[1]) * [Math]::Tan($RoofSlopeDegrees * [Math]::PI / 180)
        $profile = @(@(0.0, $RoofEaveHeight), @(($ExtMax[1] - $ValleyFrom[1]), [Math]::Round($RoofEaveHeight - $valleyRiseState, 6)), @(($ExtMax[1] - $ExtMin[1]), $RoofEaveHeight))
        $null = Invoke-Tool 'create_roof' @{ kind = 'extrusion'; profile = $profile; line = @((Convert-Point @($ExtMin[0], $ExtMax[1])), (Convert-Point @($ExtMin[0], $ExtMin[1]))); start = 0.0; end = ($ExtMax[0] - $ExtMin[0]); levelId = $levelIds[0]; typeId = $typeIds.Roof; confirm = $true }
        Write-Host 'Butterfly roof created.'
    }

    # --- Prepared state: the slab of the extension on the terrain (the rectangle closed to the east by the half circle).
    if ($State -eq 'SlabOnTerrain') {
        $slabOutline = @((Convert-Point @($ExtMin[0], $ExtMin[1])), (Convert-Point @($ExtMax[0], $ExtMin[1])), (Convert-Point @($ExtMax[0], $ExtMax[1])), (Convert-Point @($ExtMin[0], $ExtMax[1])))
        $slabArc = @(@{ segment = 2; through = (Convert-Point @(($RotundaCentre[0] + $RotundaRadius), $RotundaCentre[1])) })
        $null = Invoke-Tool 'create_floor' @{ outline = $slabOutline; arcs = $slabArc; levelId = $levelIds[0]; typeId = $typeIds.Floor; offset = 0.0; confirm = $true }
        Write-Host 'Slab created.'
    }

    # --- Facts, from the data above.
    $volume = Get-SlabVolume
    $slabArea = ($ExtMax[0] - $ExtMin[0]) * ($ExtMax[1] - $ExtMin[1]) + [Math]::PI * $RotundaRadius * $RotundaRadius / 2
    $valleyRise = ($ValleyFrom[1] - $ExtMin[1]) * [Math]::Tan($RoofSlopeDegrees * [Math]::PI / 180)
    $slatsLength = [Math]::Sqrt([Math]::Pow($SlatsTo[0] - $SlatsFrom[0], 2) + [Math]::Pow($SlatsTo[1] - $SlatsFrom[1], 2))
    $slatIntervals = [int][Math]::Round($slatsLength / $SlatSpacing)
    if ([Math]::Abs($slatIntervals * $SlatSpacing - $slatsLength) -gt 1e-9) { throw 'The slat spacing does not divide the wall length.' }
    $valleyLength = [Math]::Sqrt([Math]::Pow($ValleyTo[0] - $ValleyFrom[0], 2) + [Math]::Pow($ValleyTo[1] - $ValleyFrom[1], 2))
    $arcLength = [Math]::PI * $LowWallRadius / 2
    $boxA = Convert-Point @($ZoneMin[0], $ZoneMin[1]); $boxB = Convert-Point @($ZoneMax[0], $ZoneMax[1])
    $pavingFact = Get-RectFact $Paving.Rect; $plantingFact = Get-RectFact $Planting.Rect
    $footprint = Get-RectFact @($ExtMin[0], $ExtMin[1], $ExtMax[0], $ExtMax[1])
    $facts = [ordered]@{
        model = $ModelName
        generator = 'scripts/models/generate-school-model.ps1' + $(if ($Rotated) { ' -Rotated' } else { '' })
        one = 1
        rotationDegrees = $AngleOffset
        levels = $LevelNames.Count
        grids = $GridX.Count + $GridY.Count
        start = [ordered]@{ walls = 6; wingWalls = 4; lowWallEnds = 2; roofs = 1; floors = 0; curtainWalls = 0; toposolids = 1; rooms = 1 }
        types = @($Types.Values) + @($WoodMaterial)
        terrain = [ordered]@{ min = (Convert-Point $TerrainMin); max = (Convert-Point $TerrainMax); slope = $TerrainSlope; referenceX = $TerrainReferenceX; referenceElevation = $LevelElevations[0]; rise = [Math]::Round($TerrainSlope * ($TerrainMax[0] - $TerrainMin[0]), 6) }
        rotunda = [ordered]@{ centre = (Convert-Point $RotundaCentre); radius = $RotundaRadius; startAngle = [Math]::Round(-90 + $AngleOffset, 6); endAngle = [Math]::Round(90 + $AngleOffset, 6); arcLength = [Math]::Round([Math]::PI * $RotundaRadius, 6); height = $SlatsHeight; tolerance = 0.01 }
        lowWall = [ordered]@{
            straightA = [ordered]@{ from = (Convert-Point $LowWallA[0]); to = (Convert-Point $LowWallA[1]) }
            straightB = [ordered]@{ from = (Convert-Point $LowWallB[0]); to = (Convert-Point $LowWallB[1]) }
            arcCentre = (Convert-Point $LowWallCentre); arcRadius = $LowWallRadius; arcStartAngle = [Math]::Round(-90 + $AngleOffset, 6); arcEndAngle = [Math]::Round(0 + $AngleOffset, 6)
            arcLength = [Math]::Round($arcLength, 6); totalLength = [Math]::Round($arcLength + 6.0 + 4.0, 6); height = $LowWallHeight; tolerance = 0.01
        }
        slats = [ordered]@{ from = (Convert-Point $SlatsFrom); to = (Convert-Point $SlatsTo); length = [Math]::Round($slatsLength, 6); spacing = $SlatSpacing; interiorLines = $slatIntervals - 1; count = $slatIntervals + 1; height = $SlatsHeight }
        roof = [ordered]@{ eaveHeight = $RoofEaveHeight; slopeDegrees = @($RoofSlopeDegrees, $RoofSlopeDegrees); valleyFrom = (Convert-Point $ValleyFrom); valleyTo = (Convert-Point $ValleyTo); valleyHeight = [Math]::Round($RoofEaveHeight - $valleyRise, 6); footprint = $footprint; gutterLength = [Math]::Round($valleyLength, 6); gutterPieces = 1 }
        wingRoof = [ordered]@{ mark = $WingRoofMark; footprint = (Get-RectFact @($GridX['A'], $GridY['1'], $GridX['B'], $GridY['2'])); widenWestBy = $WingRoofWiden; widenedFootprint = (Get-RectFact @(($GridX['A'] - $WingRoofWiden), $GridY['1'], $GridX['B'], $GridY['2'])) }
        slab = [ordered]@{ rectangle = $footprint; rotundaCentre = (Convert-Point $RotundaCentre); rotundaRadius = $RotundaRadius; thickness = $SlabThickness; topElevation = $LevelElevations[0]; area = [Math]::Round($slabArea, 3); terrainVolumeRemoved = [Math]::Round($volume.Rectangle + $volume.Rotunda, 3); volumeTolerance = 0.5 }
        subRegions = [ordered]@{ overlap = $false; paving = [ordered]@{ outline = $pavingFact.outline; area = $pavingFact.area; topOffset = $Paving.TopOffset; type = $Types.Paving }; planting = [ordered]@{ outline = $plantingFact.outline; area = $plantingFact.area; topOffset = $Planting.TopOffset; type = $Types.Planting } }
        zone = [ordered]@{ min = @($boxA[0], $boxA[1], $ZoneMin[2]); max = @($boxB[0], $boxB[1], $ZoneMax[2]); unrotatedMin = $ZoneMin; unrotatedMax = $ZoneMax }
    }
    if ($State -eq 'ButterflyRoof') { $facts.start.roofs = 2 }
    if ($State -eq 'SlabOnTerrain') {
        # The excavation removes the soil above the underside of the slab: the volume of the fact, within 5 percent.
        $facts.start.floors = 1
        $removed = [Math]::Round($volume.Rectangle + $volume.Rotunda, 3)
        $facts.slabOnTerrain = [ordered]@{ terrainVolumeRemoved = $removed; dropLowest = [Math]::Round(-1.05 * $removed, 3); dropHighest = [Math]::Round(-0.95 * $removed, 3) }
    }
    if ($State -eq 'WallsUnderRoof') {
        $rise = [Math]::Tan($PavilionRoofSlopeDegrees * [Math]::PI / 180)
        $facts.start.walls = 10; $facts.start.wingWalls = 8; $facts.start.roofs = 2; $facts.start.rooms = 2
        $facts.pavilion = [ordered]@{
            min = (Convert-Point $PavilionMin); max = (Convert-Point $PavilionMax); room = $PavilionRoomName; wallHeight = $PavilionWallHeight; wallType = $Types.WingWall
            roofSlopeDegrees = $PavilionRoofSlopeDegrees; roofBase = $PavilionRoofBase
            eaves = [ordered]@{ west = $PavilionEaves[0]; east = $PavilionEaves[1]; south = $PavilionEaves[2]; north = $PavilionEaves[3] }
            roofReferenceAtWall = [ordered]@{
                west = [Math]::Round($PavilionRoofBase + $PavilionEaves[0] * $rise, 3); east = [Math]::Round($PavilionRoofBase + $PavilionEaves[1] * $rise, 3)
                south = [Math]::Round($PavilionRoofBase + $PavilionEaves[2] * $rise, 3); north = [Math]::Round($PavilionRoofBase + $PavilionEaves[3] * $rise, 3)
            }
        }
    }
    [System.IO.File]::WriteAllText((Join-Path $ModelsFolder $FactsName),(($facts | ConvertTo-Json -Depth 10) -replace "`r`n", "`n") + "`n", $utf8)
    [System.IO.File]::WriteAllText((Join-Path $ModelsFolder $CanariesName), (($Canaries | ConvertTo-Json -Depth 3) -replace "`r`n", "`n") + "`n", $utf8)

    # --- The initial-state facts measured through BIMproxy reads, before the model is saved.
    $terrainTop = $TerrainSlope * ($TerrainMax[0] - $TerrainReferenceX) + $LevelElevations[0]
    $measured = [ordered]@{
        levels = @((Invoke-Tool 'list_levels' @{}).data.items).Count
        grids = Measure-Count @{ categories = @('OST_Grids') }
        walls = Measure-Count @{ categories = @('OST_Walls') }
        wingWalls = Measure-Count @{ categories = @('OST_Walls'); typeName = $Types.WingWall }
        lowWallEnds = Measure-Count @{ categories = @('OST_Walls'); typeName = $Types.LowWall }
        roofs = Measure-Count @{ categories = @('OST_Roofs') }
        floors = Measure-Count @{ categories = @('OST_Floors') }
        toposolids = Measure-Count @{ categories = @('OST_Toposolid') }
        rooms = Measure-Count @{ categories = @('OST_Rooms') }
        # The terrain top reaches the high end of the slope: inside a box that stops 0.05 m above it, not inside one that stops 0.1 m below it.
        terrainReachesTop = Measure-Count @{ categories = @('OST_Toposolid'); boundingBox = @{ min = @(-100, -100, -10); max = @(100, 100, [Math]::Round($terrainTop + 0.05, 3)); mode = 'inside' } }
        terrainStopsShort = Measure-Count @{ categories = @('OST_Toposolid'); boundingBox = @{ min = @(-100, -100, -10); max = @(100, 100, [Math]::Round($terrainTop - 0.1, 3)); mode = 'inside' } }
        # The butterfly reaches its eaves (4.5 m) inside the footprint of the extension; the flat roof of the wing stays at 3 m.
        butterflyAtEaves = Measure-Count @{ categories = @('OST_Roofs'); boundingBox = @{ min = @(23.0, -1.0, 4.4); max = @(41.0, 13.0, 4.6); mode = 'intersects' } }
    }
    $expected = [ordered]@{ levels = 2; grids = 4; walls = 6; wingWalls = 4; lowWallEnds = 2; roofs = 1; floors = 0; toposolids = 1; rooms = 1; terrainReachesTop = 1; terrainStopsShort = 0; butterflyAtEaves = 0 }
    if ($State -eq 'SlabOnTerrain') { $expected.floors = 1 }
    if ($State -eq 'WallsUnderRoof') { $expected.walls = 10; $expected.wingWalls = 8; $expected.roofs = 2; $expected.rooms = 2 }
    if ($State -eq 'ButterflyRoof') { $expected.roofs = 2; $expected.butterflyAtEaves = 1 }
    foreach ($key in $expected.Keys) {
        if ($measured[$key] -ne $expected[$key]) { throw "Measured $key = $($measured[$key]) in the model, the generator expected $($expected[$key])." }
    }
    # Every type named in the facts exists, in its category.
    $typeCategories = [ordered]@{
        LowWall = 'OST_Walls'; WingWall = 'OST_Walls'; CurtainWall = 'OST_Walls'; MullionMetal = 'OST_CurtainWallMullions'; MullionSlat = 'OST_CurtainWallMullions'
        PanelGlazed = 'OST_CurtainWallPanels'; PanelEmpty = 'OST_CurtainWallPanels'; Roof = 'OST_Roofs'; Floor = 'OST_Floors'; Gutter = 'OST_Gutter'
        SlabEdge = 'OST_EdgeSlab'; Paving = 'OST_Toposolid'; Planting = 'OST_Toposolid'
    }
    foreach ($key in $typeCategories.Keys) {
        $names = @((Invoke-Tool 'list_types' @{ category = $typeCategories[$key]; limit = 500 }).data.items | ForEach-Object { [string]$_.name })
        if ($names -notcontains $Types[$key]) { throw "Type $($Types[$key]) is missing from $($typeCategories[$key])." }
    }
    Write-Host ("Measured in the model: {0}" -f (($measured.Keys | ForEach-Object { "$_ $($measured[$_])" }) -join ', '))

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
