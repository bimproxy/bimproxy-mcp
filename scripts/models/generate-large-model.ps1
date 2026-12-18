# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Generates the large test model tests/models/BIMproxy-Test-Large.rvt and its facts file (ADR 0030).
.DESCRIPTION
  Starts Revit 2027 on a working copy of BIMproxy-Test-Link.rvt (the minimal model of the default template), builds a
  12-level office building through BIMproxy's own write tools (BIMproxy.DevTool call, the deployed Debug add-in), saves
  it, closes Revit and copies the result to tests/models. Run .\scripts\deploy.ps1 first; Revit must be closed.

  Revit writes the path of the saved file and the names of its temporary files into the model. Like the other test
  models, the working copy therefore lives in a neutral folder outside the user profile (-NeutralFolder, default
  C:\BIMproxy-models: the copy in its .work subfolder, Revit's TEMP in its tmp subfolder), and the result is scanned for
  the user profile path and the Windows user name before it is copied to tests/models.

  Deterministic: the layout, names, types, comments, programme areas, views and sheets follow fixed formulas below, so
  two runs give the same model (element ids follow from the base model). The expected answers of the evaluation tasks
  S1 to S7 (evals/tasks/50-*) are written to tests/models/BIMproxy-Test-Large.facts.json from the generator's own data,
  then checked against the model through BIMproxy reads before the model is saved.

  Takes about 15 to 30 minutes. See tests/models/README.md for the content.
.EXAMPLE
  .\scripts\models\generate-large-model.ps1
  .\scripts\models\generate-large-model.ps1 -LevelCount 1   # quick try of the generator, not the evaluation model
#>
param(
    [string]$BaseModel = 'BIMproxy-Test-Link.rvt',
    # Fewer levels only to try the generator quickly: the evaluation tasks expect 12.
    [ValidateRange(1, 12)][int]$LevelCount = 12,
    # Folder outside the user profile for the working copy and Revit's temporary files (see the description).
    [string]$NeutralFolder = 'C:\BIMproxy-models',
    [switch]$Minimized
)

. "$PSScriptRoot\..\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
$invariant = [System.Globalization.CultureInfo]::InvariantCulture

$ModelName = 'BIMproxy-Test-Large.rvt'
$FactsName = 'BIMproxy-Test-Large.facts.json'
$started = Get-Date

# ---------------------------------------------------------------------------------------------------------------------
# Layout (metres). Every level has the same grid of 10 x 5 cells (50 rooms); every cell edge is split into 3 walls.
$StoreyHeight = 3.5
$WallHeight = 3.0
$ColumnWidths = @(6, 6, 9, 6, 9, 6, 6, 9, 6, 6)
$RowDepths = @(6, 9, 6, 6, 9)
$SegmentsPerEdge = 3
$ExteriorType = 'LM Exterior 300'
$FireWallType = 'LM Fire Wall 200'
# Interior edge type: (edge * 7 + level * 3) mod 8 -> one of these (index 0 is the fire wall, about 1 interior edge in 8).
$InteriorTypes = @($FireWallType, 'LM Partition 100', 'LM Partition 100', 'LM Partition 100', 'LM Partition 140', 'LM Partition 140', 'LM Partition 190', 'LM Partition 190')
$WallTypeNames = @($ExteriorType, $FireWallType, 'LM Partition 100', 'LM Partition 140', 'LM Partition 190')
# Door type: (door * 5 + level) mod 3 -> one of these; the plain type has no fire rating.
$DoorTypes = @('LM Door Plain', 'LM Door EI30', 'LM Door EI60')
$FireRatings = @{ 'LM Door Plain' = $null; 'LM Door EI30' = 'EI 30'; 'LM Door EI60' = 'EI 60' }
# Wall comment: empty when (wall * 11 + level * 5) mod 69 < 25 (about 36 %), else 'Checked L<level>'.
# Programme area: room r of level k deviates by +6 % (even k) or -5 % (odd k) when (r * 13 + k * 7) mod 20 = 0 (5 %),
# else by one of these small deviations (within the 2 % tolerance of S3).
$SmallDeviations = @(0.0, 0.005, -0.01, 0.015, -0.015)
$ProgrammeParameter = 'Programme Area'
$ProgrammeGuid = 'c592e2a7-b25d-4c4d-9c34-8f10e54318ce'
# Views per level: the floor plan of the level, one ceiling plan, 24 floor plan copies and 10 ceiling plan copies (36).
$PlanCopies = 24
$CeilingCopies = 10
# Views placed on sheets, two per sheet: the first 10 + 2 * (k mod 5) views of the level in this order:
# floor plan, ceiling plan, then Plan 01, Ceiling 01, Plan 02, Ceiling 02... (copies alternate while both remain).

function Get-LevelName([int]$k) { return 'LM L{0:00}' -f $k }

# ---------------------------------------------------------------------------------------------------------------------
$devTool = Get-DevToolPath
# The dev save only accepts a document in a folder named .work.
$neutralWork = Join-Path $NeutralFolder '.work'
$neutralTemp = Join-Path $NeutralFolder 'tmp'
$scratch = Join-Path $NeutralFolder 'large-model'
$workingCopy = Join-Path $neutralWork $ModelName
if ($NeutralFolder.StartsWith($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-NeutralFolder must be outside the user profile ($env:USERPROFILE): Revit writes its path into the model."
}

# Every write carries its own idempotency key: without one, BIMproxy derives a key from the arguments and answers an
# identical call made in the last 3 minutes (also by an earlier run, on a fresh copy with the same document id) with the
# stored result, without changing the model.
$script:RunId = [Guid]::NewGuid().ToString('N')
$script:CallNumber = 0

function Invoke-Tool {
    param([string]$Tool, $Arguments)
    if ($Arguments -is [hashtable] -and $Arguments.ContainsKey('confirm')) {
        $script:CallNumber++
        $Arguments['idempotencyKey'] = "large-model-$($script:RunId)-$($script:CallNumber)"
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
    # Windows PowerShell 5.1 (and the Legacy mode of PowerShell 7) pass inner quotes to native programs unescaped.
    $passing = Get-Variable -Name PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue
    if ($null -eq $passing -or [string]$passing -eq 'Legacy') { $json = $json.Replace('"', '\"') }
    $text = (& $devTool dev $Method $json) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "BIMproxy dev $Method failed: $text" }
    return $text | ConvertFrom-Json
}

# Write operations are sent in execute_batch calls of at most 100 steps. A group of steps that reference each other
# ('$<step>.<path>') is never split between two batches.
$script:Operations = New-Object System.Collections.Generic.List[object]
$script:BatchCount = 0

function Submit-Batch {
    if ($script:Operations.Count -eq 0) { return $null }
    $response = Invoke-Tool 'execute_batch' @{ operations = $script:Operations.ToArray(); confirm = $true }
    $script:Operations = New-Object System.Collections.Generic.List[object]
    $script:BatchCount++
    return $response
}

function Add-Group {
    param([int]$Size)
    if ($script:Operations.Count + $Size -gt 100) { $null = Submit-Batch }
    return $script:Operations.Count
}

function Add-Operation {
    param([string]$Tool, $Arguments)
    $script:Operations.Add(@{ tool = $Tool; arguments = $Arguments })
}

function Get-Ref([int]$Step, [string]$Path) { return '$' + $Step + '.' + $Path }

# ---------------------------------------------------------------------------------------------------------------------
if (@(Get-RevitProcess).Count -gt 0) {
    throw 'Revit is running. Run .\scripts\stop-revit.ps1 first.'
}

# Revit is started here rather than by start-revit.ps1, on a copy in the neutral folder and with TEMP and TMP there.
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

# The programme area is a shared parameter: its definition file (fixed GUID) is written to a temporary folder that is
# allowed for the call only, then the user's folders are put back.
$parameterFolder = Join-Path $scratch 'parameters'
New-Item -ItemType Directory -Path $parameterFolder -Force | Out-Null
$sharedParameters = @(
    '# This is a Revit shared parameter file.',
    '# Do not edit manually.',
    "*META`tVERSION`tMINVERSION",
    "META`t2`t1",
    "*GROUP`tID`tNAME",
    "GROUP`t1`tBIMproxy",
    "*PARAM`tGUID`tNAME`tDATATYPE`tDATACATEGORY`tGROUP`tVISIBLE`tDESCRIPTION`tUSERMODIFIABLE`tHIDEWHENNOVALUE",
    "PARAM`t$ProgrammeGuid`t$ProgrammeParameter`tAREA`t`t1`t1`t`t1`t0"
)
[System.IO.File]::WriteAllText((Join-Path $parameterFolder 'LargeModel.txt'), (($sharedParameters -join "`r`n") + "`r`n"), [System.Text.Encoding]::ASCII)
$previousFolders = (Invoke-Dev 'files' @{}).folders

$saved = $false
try {
    # --- Levels: 12 new levels with their floor plan, then the levels of the template are deleted (with their views).
    $levelIds = @{}
    $floorPlanIds = @{}
    for ($k = 0; $k -lt $LevelCount; $k++) {
        $r = Invoke-Tool 'create_level' @{ name = (Get-LevelName $k); elevation = [Math]::Round($k * $StoreyHeight, 3); createFloorPlan = $true; confirm = $true }
        $levelIds[$k] = [long]$r.data.data.level.element.id
        $floorPlanIds[$k] = [long]$r.data.data.floorPlanView.id
    }
    # Revit refuses to delete a level whose plan is the active view: open the plan of LM L00 first.
    $firstPlan = @((Invoke-Tool 'list_views' @{ viewType = 'FloorPlan'; limit = 500 }).data.items) | Where-Object { $_.name -eq (Get-LevelName 0) } | Select-Object -First 1
    if ($null -eq $firstPlan) { throw "No floor plan named $(Get-LevelName 0) (created with id $($floorPlanIds[0]))." }
    $null = Invoke-Tool 'show_elements' @{ viewId = [long]$firstPlan.element.id }
    foreach ($level in @((Invoke-Tool 'list_levels' @{}).data.items)) {
        if (-not ([string]$level.name).StartsWith('LM ', [StringComparison]::Ordinal)) {
            $null = Invoke-Tool 'delete_level' @{ id = [long]$level.element.id; confirm = $true }
        }
    }
    Write-Host "Levels: $LevelCount created, template levels deleted."

    # --- Types. Wall types are copies of one basic wall type: the family with the most types is the basic wall family
    # in every template language; its type with the lowest id is the source. Door types copy the door type with the
    # lowest id.
    $wallTypes = @((Invoke-Tool 'list_types' @{ category = 'OST_Walls'; limit = 500 }).data.items)
    $basicFamily = ($wallTypes | Group-Object familyName | Sort-Object Count -Descending | Select-Object -First 1).Name
    $wallSource = $wallTypes | Where-Object { $_.familyName -eq $basicFamily } | Sort-Object { [long]$_.element.id } | Select-Object -First 1
    foreach ($name in $WallTypeNames) {
        $null = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = [long]$wallSource.element.id; newName = $name; confirm = $true }
    }
    $doorSource = @((Invoke-Tool 'list_types' @{ category = 'OST_Doors'; limit = 500 }).data.items) | Sort-Object { [long]$_.element.id } | Select-Object -First 1
    $doorTypeIds = @{}
    foreach ($name in $DoorTypes) {
        $r = Invoke-Tool 'manage_types' @{ operation = 'duplicate'; typeId = [long]$doorSource.element.id; newName = $name; confirm = $true }
        $doorTypeIds[$name] = [long]$r.data.data.types[0].id
        if ($null -ne $FireRatings[$name]) {
            $null = Invoke-Tool 'set_parameters' @{ changes = @(@{ id = $doorTypeIds[$name]; parameter = 'DOOR_FIRE_RATING'; value = $FireRatings[$name] }); confirm = $true }
        }
    }

    # --- Programme area: a shared instance parameter of the rooms.
    $null = Invoke-Dev 'files' @{ folders = @($previousFolders) + @(@{ alias = 'lmparams'; path = $parameterFolder; write = $true }) }
    try {
        $r = Invoke-Tool 'manage_project_parameters' @{ operation = 'create'; name = $ProgrammeParameter; dataType = 'area'; instance = $true; categories = @('OST_Rooms'); folder = 'lmparams'; path = 'LargeModel.txt'; confirm = $true }
        if ($r.data.data.sharedGuid -ne $ProgrammeGuid) { throw "The programme area parameter has GUID $($r.data.data.sharedGuid), expected $ProgrammeGuid." }
    }
    finally {
        $null = Invoke-Dev 'files' @{ folders = @($previousFolders) }
    }
    Write-Host 'Types and the programme area parameter created.'

    # --- Grid geometry, shared by every level.
    $xs = New-Object System.Collections.Generic.List[double]
    $xs.Add(0)
    foreach ($w in $ColumnWidths) { $xs.Add($xs[$xs.Count - 1] + $w) }
    $ys = New-Object System.Collections.Generic.List[double]
    $ys.Add(0)
    foreach ($d in $RowDepths) { $ys.Add($ys[$ys.Count - 1] + $d) }
    $edges = New-Object System.Collections.Generic.List[object]
    for ($j = 0; $j -lt $ys.Count; $j++) {
        for ($i = 0; $i -lt $ColumnWidths.Count; $i++) {
            $edges.Add([pscustomobject]@{ X0 = $xs[$i]; Y0 = $ys[$j]; X1 = $xs[$i + 1]; Y1 = $ys[$j]; Exterior = ($j -eq 0 -or $j -eq $ys.Count - 1) })
        }
    }
    for ($i = 0; $i -lt $xs.Count; $i++) {
        for ($j = 0; $j -lt $RowDepths.Count; $j++) {
            $edges.Add([pscustomobject]@{ X0 = $xs[$i]; Y0 = $ys[$j]; X1 = $xs[$i]; Y1 = $ys[$j + 1]; Exterior = ($i -eq 0 -or $i -eq $xs.Count - 1) })
        }
    }

    # Bookkeeping of what is generated: the facts of the evaluation tasks.
    $wallCount = 0
    $emptyComments = 0
    $doorCount = 0
    $doorsWithoutRating = 0
    $doorsWithoutRatingInFireWalls = 0
    $fireWallCount = 0
    $lengthByLevel = [ordered]@{}
    $roomCount = 0
    $roomsOff = 0
    $roomsOffByLevel = [ordered]@{}
    $plansNotOnSheet = [ordered]@{}
    $planCount = 0
    $sheetCount = 0

    for ($k = 0; $k -lt $LevelCount; $k++) {
        $levelName = Get-LevelName $k
        $lengths = [ordered]@{}
        foreach ($name in $WallTypeNames) { $lengths[$name] = 0 }
        $wallIndex = 0
        $doorIndex = 0
        $exteriorIndex = 0
        for ($e = 0; $e -lt $edges.Count; $e++) {
            $edge = $edges[$e]
            $typeName = if ($edge.Exterior) { $ExteriorType } else { $InteriorTypes[($e * 7 + $k * 3) % 8] }
            $hasDoor = $true
            if ($edge.Exterior) {
                $hasDoor = ($exteriorIndex % 2) -eq 0
                $exteriorIndex++
            }
            $points = New-Object System.Collections.Generic.List[object]
            for ($s = 0; $s -le $SegmentsPerEdge; $s++) {
                $t = $s / $SegmentsPerEdge
                $points.Add(@([Math]::Round($edge.X0 + ($edge.X1 - $edge.X0) * $t, 6), [Math]::Round($edge.Y0 + ($edge.Y1 - $edge.Y0) * $t, 6)))
            }
            $segmentLength = ([Math]::Abs($edge.X1 - $edge.X0) + [Math]::Abs($edge.Y1 - $edge.Y0)) / $SegmentsPerEdge

            $changes = New-Object System.Collections.Generic.List[object]
            $first = Add-Group -Size 3
            $wallStep = $first + 1
            Add-Operation 'create_wall' @{ points = $points.ToArray(); typeName = $typeName; baseLevelId = $levelIds[$k]; height = $WallHeight }
            for ($s = 0; $s -lt $SegmentsPerEdge; $s++) {
                if ((($wallIndex * 11 + $k * 5) % 69) -lt 25) {
                    $emptyComments++
                }
                else {
                    $changes.Add(@{ id = (Get-Ref $wallStep "data.walls[$s].element.id"); parameter = 'ALL_MODEL_INSTANCE_COMMENTS'; value = "Checked L$('{0:00}' -f $k)" })
                }
                $wallIndex++
                $wallCount++
                $lengths[$typeName] += $segmentLength
                if ($typeName -eq $FireWallType) { $fireWallCount++ }
            }
            if ($changes.Count -gt 0) {
                Add-Operation 'set_parameters' @{ changes = $changes.ToArray() }
            }
            if ($hasDoor) {
                $doorType = $DoorTypes[($doorIndex * 5 + $k) % 3]
                Add-Operation 'place_hosted_instance' @{ hostId = (Get-Ref $wallStep 'data.walls[1].element.id'); typeId = $doorTypeIds[$doorType]; distanceAlongWall = $segmentLength / 2 }
                if ($null -eq $FireRatings[$doorType]) {
                    $doorsWithoutRating++
                    if ($typeName -eq $FireWallType) { $doorsWithoutRatingInFireWalls++ }
                }
                $doorIndex++
                $doorCount++
            }
        }
        $null = Submit-Batch
        $lengthByLevel[$levelName] = $lengths

        # Rooms in every closed cell, numbered <k>01 to <k>50, then the programme area of each.
        $r = Invoke-Tool 'create_rooms_in_closed_areas' @{ levelId = $levelIds[$k]; namePrefix = 'LM Room'; startNumber = ($k * 100 + 1); confirm = $true }
        $rooms = @($r.data.data.rooms | Sort-Object { [int]$_.number })
        if ($rooms.Count -ne $ColumnWidths.Count * $RowDepths.Count) { throw "$levelName has $($rooms.Count) rooms, expected $($ColumnWidths.Count * $RowDepths.Count)." }
        $changes = New-Object System.Collections.Generic.List[object]
        $off = 0
        for ($i = 0; $i -lt $rooms.Count; $i++) {
            $area = [double]$rooms[$i].area
            if ((($i * 13 + $k * 7) % 20) -eq 0) {
                $deviation = if ($k % 2 -eq 0) { 0.06 } else { -0.05 }
                $off++
            }
            else {
                $deviation = $SmallDeviations[$i % $SmallDeviations.Count]
            }
            $changes.Add(@{ id = [long]$rooms[$i].element.id; parameter = $ProgrammeGuid; value = [Math]::Round($area * (1 + $deviation), 2) })
        }
        $null = Invoke-Tool 'set_parameters' @{ changes = $changes.ToArray(); confirm = $true }
        $roomCount += $rooms.Count
        $roomsOff += $off
        $roomsOffByLevel[$levelName] = $off

        # Views and sheets of the level, in one batch.
        $null = Add-Group -Size 100
        Add-Operation 'create_view' @{ kind = 'ceilingPlan'; levelId = $levelIds[$k]; name = "$levelName Ceiling" }
        $ceilingStep = 1
        $views = New-Object System.Collections.Generic.List[object]
        $views.Add($floorPlanIds[$k])
        $views.Add((Get-Ref $ceilingStep 'data.view.element.id'))
        $planSteps = @()
        for ($i = 1; $i -le $PlanCopies; $i++) {
            Add-Operation 'duplicate_view' @{ viewId = $floorPlanIds[$k]; mode = 'duplicate'; name = ('{0} Plan {1:00}' -f $levelName, $i) }
            $planSteps += $script:Operations.Count
        }
        $ceilingSteps = @()
        for ($i = 1; $i -le $CeilingCopies; $i++) {
            Add-Operation 'duplicate_view' @{ viewId = (Get-Ref $ceilingStep 'data.view.element.id'); mode = 'duplicate'; name = ('{0} Ceiling {1:00}' -f $levelName, $i) }
            $ceilingSteps += $script:Operations.Count
        }
        for ($i = 0; $i -lt [Math]::Max($PlanCopies, $CeilingCopies); $i++) {
            if ($i -lt $PlanCopies) { $views.Add((Get-Ref $planSteps[$i] 'data.view.element.id')) }
            if ($i -lt $CeilingCopies) { $views.Add((Get-Ref $ceilingSteps[$i] 'data.view.element.id')) }
        }
        $placed = 10 + 2 * ($k % 5)
        for ($v = 0; $v -lt $placed; $v += 2) {
            $sheetNumber = $v / 2 + 1
            Add-Operation 'create_sheet' @{ number = ('LM-{0:00}{1:00}' -f $k, $sheetNumber); name = ('{0} Sheet {1:00}' -f $levelName, $sheetNumber); noTitleBlock = $true }
            $sheetStep = $script:Operations.Count
            for ($slot = 0; $slot -lt 2 -and $v + $slot -lt $placed; $slot++) {
                Add-Operation 'place_view_on_sheet' @{ sheetId = (Get-Ref $sheetStep 'data.sheet.element.id'); viewId = $views[$v + $slot]; position = @((0.25 + 0.5 * $slot), 0.2) }
            }
            $sheetCount++
        }
        $null = Submit-Batch
        $planCount += $views.Count
        $plansNotOnSheet[$levelName] = $views.Count - $placed
        Write-Host ("{0}: {1} walls, {2} doors, {3} rooms ({4} off programme), {5} plans ({6} on sheets). {7:N0} s" -f $levelName, $wallIndex, $doorIndex, $rooms.Count, $off, $views.Count, $placed, ((Get-Date) - $started).TotalSeconds)
    }

    # --- Facts: the expected answers, from the bookkeeping above.
    $totalLength = 0
    foreach ($level in $lengthByLevel.Values) { foreach ($value in $level.Values) { $totalLength += $value } }
    $notOnSheet = 0
    foreach ($value in $plansNotOnSheet.Values) { $notOnSheet += $value }
    $facts = [ordered]@{
        model = $ModelName
        generator = 'scripts/models/generate-large-model.ps1'
        levels = $LevelCount
        walls = $wallCount
        doors = $doorCount
        rooms = $roomCount
        plans = $planCount
        sheets = $sheetCount
        s1 = [ordered]@{ wallType = $FireWallType; wallsOfType = $fireWallCount; doorsWithoutFireRating = $doorsWithoutRating; doorsWithoutFireRatingInWallType = $doorsWithoutRatingInFireWalls }
        s2 = [ordered]@{ plansNotOnSheet = $notOnSheet; plansNotOnSheetByLevel = $plansNotOnSheet }
        s3 = [ordered]@{ parameter = $ProgrammeParameter; tolerancePercent = 2; roomsOffProgramme = $roomsOff; roomsOffProgrammeByLevel = $roomsOffByLevel }
        s4 = [ordered]@{ totalWallLength = $totalLength; wallLengthByLevelAndType = $lengthByLevel }
        s5 = [ordered]@{ wallsWithEmptyComment = $emptyComments; wallsWithOtherComment = $wallCount - $emptyComments }
    }

    # --- The facts measured through BIMproxy reads, before the model is saved.
    # Counted page by page: 'totalCount' is absent when a page stops at the 2-second scan budget of query_elements.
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
    $measured = [ordered]@{
        walls = Measure-Count @{ categories = @('OST_Walls') }
        doors = Measure-Count @{ categories = @('OST_Doors') }
        rooms = Measure-Count @{ categories = @('OST_Rooms') }
        fireWalls = Measure-Count @{ categories = @('OST_Walls'); typeName = $FireWallType }
        plainDoors = Measure-Count @{ categories = @('OST_Doors'); typeName = 'LM Door Plain' }
        emptyComments = Measure-Count @{ categories = @('OST_Walls'); parameterFilters = @(@{ parameter = 'ALL_MODEL_INSTANCE_COMMENTS'; op = 'hasNoValue' }) }
    }
    $expected = [ordered]@{ walls = $wallCount; doors = $doorCount; rooms = $roomCount; fireWalls = $fireWallCount; plainDoors = $doorsWithoutRating; emptyComments = $emptyComments }
    # The plain door type must have no fire rating (it copies a template type, whose rating is not set by the generator).
    $plainRating = (Invoke-Tool 'get_parameters' @{ id = $doorTypeIds['LM Door Plain']; parameters = @('DOOR_FIRE_RATING') }).data
    Write-Host ('Fire rating of LM Door Plain: ' + ($plainRating | ConvertTo-Json -Depth 6 -Compress))
    foreach ($key in $expected.Keys) {
        if ($measured[$key] -ne $expected[$key]) { throw "Measured $key = $($measured[$key]) in the model, the generator expected $($expected[$key])." }
    }
    Write-Host ("Measured in the model: {0}" -f (($measured.Keys | ForEach-Object { "$_ $($measured[$_])" }) -join ', '))

    [System.IO.File]::WriteAllText((Join-Path $ModelsFolder $FactsName), (($facts | ConvertTo-Json -Depth 10) -replace "`r`n", "`n") + "`n", $utf8)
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

# Never copy a model that carries the user profile path (any case) or the Windows user name, in ASCII or UTF-16 (at
# either byte alignment), like the rule of RepositoryRulesTests for every tracked model.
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
Write-Host ("{0} generated in {1:N0} min with {2} batches: {3}" -f $ModelName, ((Get-Date) - $started).TotalMinutes, $script:BatchCount, (Join-Path $ModelsFolder $ModelName))
Get-Content (Join-Path $ModelsFolder $FactsName)
