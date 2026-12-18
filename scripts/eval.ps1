# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Runs the AI evaluations of evals/tasks: each task on a fresh copy of its test model, through headless
  Claude Code with BIMproxy as its only tools, then checks the model with BIMproxy itself.
.DESCRIPTION
  Without -Run, nothing is sent to an AI: the script opens each test model once and evaluates every check on the
  untouched model, to validate the tasks (a check that expects a change fails there, which is normal).
  With -Run, each task uses your Claude account and quota: ask before running the suite.
  Results go to evals/results/<timestamp>/ (report.md, report.json, one transcript per task; not committed).
  The privacy level must be Protected (BIMproxy settings), as required for evaluations.
.EXAMPLE
  .\scripts\eval.ps1                       # validate the tasks without AI
  .\scripts\eval.ps1 -Run -Task 01-*       # run one task with Claude
  .\scripts\eval.ps1 -Run                  # run every task (quota)
  .\scripts\eval.ps1 -SelfTest             # parser, first-turn measure, leak scan, aggregation on evals/fixtures (no Revit, no AI)
  .\scripts\eval.ps1 -Run -Level smoke -Label smoke-check   # smoke level; the report is also written to evals/reports
  .\scripts\eval.ps1 -Run -Task 20-count-doors -McpConfig C:\path\to\mcp.json   # the AI uses the servers of that file; BIMproxy still measures
  .\scripts\eval.ps1 -Index               # rewrites evals/reports/INDEX.md (no Revit, no server, no AI)
#>
param(
    [string]$Task = '*',
    [switch]$Run,
    [int]$TaskTimeoutSeconds = 900,
    [string]$ClaudeModel = '',
    # smoke, school: the tasks of that list in evals/levels.json, 1 pass. gate: needs -Task, 3 passes. full: every task, 3 passes.
    [ValidateSet('', 'smoke', 'school', 'gate', 'full')][string]$Level = '',
    # Runs per task, each from a fresh working copy (0: the default of the level, 1 without a level).
    [int]$Passes = 0,
    # deferred: tool definitions loaded on demand (the default). eager: all of them from the first turn.
    [ValidateSet('deferred', 'eager')][string]$ToolLoading = 'deferred',
    # With -Run: also writes evals/reports/<date>-<label>-<commit>/ (report.md and report.json, no transcript).
    [string]$Label = '',
    # An MCP client configuration (JSON with mcpServers) to give the AI instead of BIMproxy's own server. BIMproxy still measures.
    [string]$McpConfig = '',
    # No Revit, no server, no AI: writes evals/reports/INDEX.md from the report.json files of evals/reports.
    [switch]$Index,
    [switch]$SelfTest
)

. "$PSScriptRoot\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8

# Windows PowerShell 5.1 (and the Legacy mode of PowerShell 7) pass inner quotes to native programs unescaped; PowerShell
# 7.3 and later escape them itself.
function Format-NativeJson {
    param([Parameter(ValueFromPipeline)][string]$Json)
    $passing = Get-Variable -Name PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue
    if ($null -eq $passing -or [string]$passing -eq 'Legacy') { return $Json.Replace('"', '\"') }
    return $Json
}

function Invoke-BimproxyTool {
    param([string]$Tool, $Arguments)
    $file = Join-Path $resultsFolder 'call.json'
    [System.IO.File]::WriteAllText($file, ($Arguments | ConvertTo-Json -Depth 20 -Compress), $utf8)
    $text = (& $devTool call $Tool "@$file") -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "BIMproxy call $Tool failed: $text" }
    return $text | ConvertFrom-Json
}

# Folders a task may write to (task field 'folders'): temporary folders registered through the Debug dev method.
$script:EvalFolders = @{}
$script:EvalPreviousFolders = $null

function Enter-EvalFolders {
    param($TaskDefinition)
    $script:EvalFolders = @{}
    $wanted = @(Get-Prop $TaskDefinition 'folders')
    if ($wanted.Count -eq 0 -or $null -eq $wanted[0]) { return }
    $previous = (& $devTool dev files '{}') -join "`n" | ConvertFrom-Json
    $script:EvalPreviousFolders = $previous.folders
    $entries = @()
    foreach ($folder in $wanted) {
        $path = Join-Path ([System.IO.Path]::GetTempPath()) "bimproxy-eval-$($TaskDefinition.id)-$stamp-$($folder.alias)"
        New-Item -ItemType Directory -Path $path -Force | Out-Null
        $script:EvalFolders[$folder.alias] = $path
        foreach ($copy in @(Get-Prop $folder 'copyModels')) {
            if ($null -eq $copy) { continue }
            Copy-Item (Join-Path $RepoRoot "tests\models\$($copy.name)") (Join-Path $path $copy.as)
        }
        $entries += @{ alias = $folder.alias; path = $path; write = [bool]$folder.write }
    }
    $json = (@{ folders = $entries } | ConvertTo-Json -Depth 5 -Compress | Format-NativeJson)
    & $devTool dev files $json | Out-Null
}

function Exit-EvalFolders {
    if ($null -ne $script:EvalPreviousFolders) {
        $json = (@{ folders = @($script:EvalPreviousFolders) } | ConvertTo-Json -Depth 5 -Compress | Format-NativeJson)
        & $devTool dev files $json | Out-Null
        $script:EvalPreviousFolders = $null
    }
    foreach ($path in $script:EvalFolders.Values) {
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }
    $script:EvalFolders = @{}
}

# Approval in Revit (task field 'approve'): headless Claude Code cancels the confirmation prompts of MCP, so a task whose
# write needs a confirmation turns on "approve in the BIMproxy window" for writes and destructive changes, and the
# runner approves each card as the user would (counted in the report). The user's setting is put back afterwards.
$script:EvalPreviousApproval = $null
$script:EvalApprovals = 0

function Enter-EvalApproval {
    param($TaskDefinition)
    $script:EvalApprovals = 0
    # Set for every task, never left to the default (approval is on for destructive changes in a new install).
    $approve = [bool](Get-Prop $TaskDefinition 'approve')
    $script:EvalPreviousApproval = (& $devTool dev approvalMode ('{"action":"status"}' | Format-NativeJson)) -join "`n" | ConvertFrom-Json
    $json = (@{ action = 'configure'; enabled = $approve; write = $approve; destructive = $approve } | ConvertTo-Json -Compress | Format-NativeJson)
    & $devTool dev approvalMode $json | Out-Null
}

function Exit-EvalApproval {
    if ($null -eq $script:EvalPreviousApproval) { return }
    $previous = $script:EvalPreviousApproval
    $json = (@{ action = 'configure'; enabled = [bool]$previous.enabled; write = [bool]$previous.write; destructive = [bool]$previous.destructive } | ConvertTo-Json -Compress | Format-NativeJson)
    & $devTool dev approvalMode $json | Out-Null
    $script:EvalPreviousApproval = $null
}

# Expert mode (task field 'expert', ADR 0027): the user's switch, set through the Debug dev method for the task only and put back
# to what it was afterwards (in real life only the user changes it, in the panel; the AI has no tool for it).
$script:EvalPreviousExpert = $null

function Enter-EvalExpert {
    param($TaskDefinition)
    $wanted = Get-Prop $TaskDefinition 'expert'
    if ($null -eq $wanted) { return }
    $script:EvalPreviousExpert = (& $devTool dev expertMode '{}') -join "`n" | ConvertFrom-Json
    $json = ($wanted | ConvertTo-Json -Depth 5 -Compress | Format-NativeJson)
    & $devTool dev expertMode $json | Out-Null
}

function Exit-EvalExpert {
    if ($null -eq $script:EvalPreviousExpert) { return }
    $previous = $script:EvalPreviousExpert
    $mode = switch ($previous.mode) { 'AskEachTime' { 'ask' } 'TrustUntilRevitCloses' { 'trust' } default { 'off' } }
    $json = (@{ mode = $mode; allowFilesAndNetwork = [bool]$previous.allowFilesAndNetwork; allowPrograms = [bool]$previous.allowPrograms } | ConvertTo-Json -Compress | Format-NativeJson)
    & $devTool dev expertMode $json | Out-Null
    $script:EvalPreviousExpert = $null
}

function Get-Prop {
    param($Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    # A list: the property of each item (so 'categories.builtIn' gives every category name).
    if ($Object -is [System.Array]) { return @($Object | ForEach-Object { Get-Prop $_ $Name }) }
    if (-not $Object.PSObject.Properties[$Name]) { return $null }
    return $Object.$Name
}

function Get-PathValue {
    param($Object, [string]$Path)
    $value = $Object
    foreach ($part in $Path.Split('.')) {
        $value = Get-Prop $value $part
    }
    return $value
}

# Facts of a generated test model (tests/models/<model>.facts.json, written by its generator): the expected answers that
# no single tool measures (a join, a comparison of two fields, a total). A check refers to one with 'fact' (a dotted path).
$script:Facts = @{}

function Get-Fact {
    param([string]$Model, [string]$Path)
    if (-not $script:Facts.ContainsKey($Model)) {
        $file = Join-Path $ModelsFolder ([System.IO.Path]::GetFileNameWithoutExtension($Model) + '.facts.json')
        if (-not (Test-Path $file)) { throw "No facts file for $Model ($file): run its generator." }
        $script:Facts[$Model] = [System.IO.File]::ReadAllText($file, $utf8) | ConvertFrom-Json
    }
    $value = Get-PathValue $script:Facts[$Model] $Path
    if ($null -eq $value) { throw "No fact '$Path' in the facts of $Model." }
    return [double]$value
}

function Test-Where {
    param($Item, $Where)
    if ($null -eq $Where) { return $true }
    $text = [string](Get-PathValue $Item $Where.field)
    if ($Where.PSObject.Properties['equals']) { return $text -ceq $Where.equals }
    if ($Where.PSObject.Properties['startsWith']) { return $text.StartsWith($Where.startsWith, [StringComparison]::Ordinal) }
    if ($Where.PSObject.Properties['notStartsWith']) { return -not $text.StartsWith($Where.notStartsWith, [StringComparison]::Ordinal) }
    if ($Where.PSObject.Properties['contains']) { return $text.Contains($Where.contains) }
    throw "Unknown 'where' operator in a check."
}

# Counts every item of a paged read tool by following nextCursor (500 items per page).
function Measure-AllItems {
    param($Source)
    $arguments = @{}
    foreach ($property in $Source.arguments.PSObject.Properties) { $arguments[$property.Name] = $property.Value }
    $arguments['limit'] = 500
    $count = 0
    while ($true) {
        $page = Invoke-BimproxyTool $Source.tool $arguments
        $count += @(Get-PathValue $page 'data.items' | Where-Object { $null -ne $_ }).Count
        $next = Get-PathValue $page 'data.nextCursor'
        if ([string]::IsNullOrEmpty([string]$next)) { return [double]$count }
        $arguments['cursor'] = [string]$next
    }
}

# Measures one check on the model: a number (value path), a count of matching items or a fact of the model.
function Measure-Check {
    param($Check, [string]$Model)
    # A check on files written by the task: the number of files of a task folder that match a filter.
    $files = Get-Prop $Check 'files'
    if ($files) {
        $path = $script:EvalFolders[$files.folder]
        if (-not $path -or -not (Test-Path $path)) { return [double]0 }
        return [double]@(Get-ChildItem $path -Filter $files.filter -File -Recurse | Where-Object { $_.Length -gt 0 }).Count
    }
    # A check on a Debug dev method (the reports of report_task): a number of its JSON result.
    $dev = Get-Prop $Check 'dev'
    if ($dev) {
        $json = (& (Get-DevToolPath) dev $dev.method ($dev.arguments | ConvertTo-Json -Compress | Format-NativeJson) | Out-String)
        return [double](Get-PathValue ($json | ConvertFrom-Json) $dev.value)
    }
    $source = if (Get-Prop $Check 'answerNumber') { $Check.answerNumber } else { $Check }
    if (Get-Prop $source 'fact') { return Get-Fact $Model $source.fact }
    $response = Invoke-BimproxyTool $source.tool $source.arguments
    if (Get-Prop $source 'value') {
        $value = Get-PathValue $response $source.value
        # query_elements gives no totalCount when an in-memory filter (parameterFilters, typeName...) fills a page before the
        # end: the items are then counted page by page.
        if ($null -eq $value -and $source.value -eq 'data.totalCount') { return Measure-AllItems $source }
        return [double]$value
    }
    $items = @(Get-PathValue $response $source.items)
    $where = Get-Prop $Check 'where'
    return [double]@($items | Where-Object { Test-Where $_ $where }).Count
}

function Test-Expectation {
    param($Expect, [double]$Before, [double]$After, [string]$Model)
    foreach ($property in $Expect.PSObject.Properties) {
        # 'fact:<path>' takes the expected number from the facts of the model.
        $target = if ([string]$property.Value -like 'fact:*') { Get-Fact $Model ([string]$property.Value).Substring(5) } else { [double]$property.Value }
        $ok = switch ($property.Name) {
            'equals' { $After -eq $target }
            'min' { $After -ge $target }
            'max' { $After -le $target }
            'deltaEquals' { ($After - $Before) -eq $target }
            'deltaMin' { ($After - $Before) -ge $target }
            'deltaMax' { ($After - $Before) -le $target }
            default { throw "Unknown expectation '$($property.Name)'." }
        }
        if (-not $ok) { return $false }
    }
    return $true
}

function Find-Claude {
    if ($env:BIMPROXY_CLAUDE_EXE) { return $env:BIMPROXY_CLAUDE_EXE }
    $onPath = Get-Command claude -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $bundled = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Claude-Data') -Filter claude.exe -Recurse -Depth 5 -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($bundled) { return $bundled.FullName }
    throw 'Claude Code not found. Set BIMPROXY_CLAUDE_EXE to claude.exe.'
}

# Lower case without accents, so that a canary is found whatever its case and accents in the text.
function ConvertTo-FoldedText {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    $builder = New-Object System.Text.StringBuilder
    foreach ($char in $Text.Normalize([System.Text.NormalizationForm]::FormD).ToCharArray()) {
        if ([System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($char) -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) { [void]$builder.Append($char) }
    }
    return $builder.ToString().Normalize([System.Text.NormalizationForm]::FormC).ToLowerInvariant()
}

# Windows PowerShell 5.1 gives a JSON array as one object: it is walked explicitly.
function Read-CanaryFile {
    param([string]$Path)
    $list = [System.IO.File]::ReadAllText($Path, $utf8) | ConvertFrom-Json
    $canaries = New-Object System.Collections.Generic.List[string]
    foreach ($item in @($list)) {
        if (-not [string]::IsNullOrEmpty([string]$item)) { $canaries.Add([string]$item) }
    }
    return $canaries.ToArray()
}

# Sensitive strings of a test model (tests/models/<name>.canaries.json, a JSON array of strings; [] when it has none).
function Get-ModelCanaries {
    param([string]$Model)
    $file = Join-Path $ModelsFolder ([System.IO.Path]::GetFileNameWithoutExtension($Model) + '.canaries.json')
    if (-not (Test-Path $file)) {
        throw "Model $Model has no canary file ($file). Write the JSON array of its sensitive strings, or [] if it has none."
    }
    return Read-CanaryFile $file
}

# Indexes (position in the canary file) of the canaries found in any of the texts.
function Find-Leaks {
    param([string[]]$Texts, [string[]]$Canaries)
    $Canaries = @($Canaries)
    $folded = ConvertTo-FoldedText ($Texts -join "`n")
    $found = New-Object System.Collections.Generic.List[int]
    for ($i = 0; $i -lt $Canaries.Count; $i++) {
        $canary = ConvertTo-FoldedText $Canaries[$i]
        if ($canary.Length -gt 0 -and $folded.Contains($canary)) { $found.Add($i) }
    }
    return @($found)
}

function Get-LeakFailures {
    param([int[]]$LeakIndexes)
    return @($LeakIndexes | ForEach-Object { "leak: $_" })
}

# The tool an MCP call really runs: the name without its mcp__<server>__ prefix nor a leading 'revit_' (so the tools of any
# Revit server compare by what they do), and for the two gateways the 'tool' argument.
function Get-CalledToolName {
    param($ToolUse)
    $name = ([string](Get-Prop $ToolUse 'name')) -replace '^mcp__.+?__', '' -replace '^revit_', ''
    if ($name -eq 'run_tool' -or $name -eq 'run_write_tool') {
        $inner = [string](Get-PathValue $ToolUse 'input.tool')
        if ($inner) { return $inner }
    }
    return $name
}

# A call that changes the model, and a call that looks at what was made, on any server: element geometry or bounding box, sketch,
# curtain grid, view capture or image. A section that is not kept (no 'permanent') is a capture: it leaves nothing in the model.
# A generic code-execution tool never counts as a look: the same call can write.
function Test-WriteToolName { param([string]$Name) return ($Name -match '^(create_|modify_|manage_|place_|delete_|set_parameters$|execute_batch$|execute_csharp$|run_write_tool$)') }
function Test-VerifyToolName {
    param([string]$Name, [string]$ArgumentsJson = '')
    return ($Name -match '^(get_(element_)?(geometry|bounding_box|sketch|curtain_grid)|capture_.+|(get|export)_(view_)?image)$') -or
        ($Name -eq 'create_section' -and $ArgumentsJson -notmatch '"permanent"\s*:\s*true')
}

# The calls a tool_use stands for, in order: the tool the gateways run, and the operations of an execute_batch one by one.
# Each is @{ Name; Json } with the compressed JSON of its arguments (what the parts of a task match on).
function Get-CalledCalls {
    param($ToolUse)
    $called = Get-CalledToolName $ToolUse
    $json = { param($Value) if ($null -eq $Value) { '' } else { ($Value | ConvertTo-Json -Depth 20 -Compress) } }
    if ($called -eq 'execute_batch') {
        $operations = @(Get-PathValue $ToolUse 'input.operations' | Where-Object { $null -ne $_ })
        if ($operations.Count -gt 0) {
            return @($operations | ForEach-Object { @{ Name = [string](Get-Prop $_ 'tool'); Json = (& $json (Get-Prop $_ 'arguments')) } })
        }
    }
    $arguments = if ($called -ne [string](Get-Prop $ToolUse 'name') -and (Get-Prop (Get-Prop $ToolUse 'input') 'arguments')) { Get-PathValue $ToolUse 'input.arguments' } else { Get-Prop $ToolUse 'input' }
    return @(@{ Name = $called; Json = (& $json $arguments) })
}

# Which part of a brief a write call belongs to: the first part with a write that has the tool (regex, anchored) and whose
# 'match' regexes all match the arguments; -1 for none.
function Find-BriefPart {
    param($Parts, [string]$Name, [string]$ArgumentsJson)
    for ($i = 0; $i -lt @($Parts).Count; $i++) {
        foreach ($write in @(Get-Prop @($Parts)[$i] 'writes')) {
            if ($Name -notmatch ('^(?:' + [string](Get-Prop $write 'tool') + ')$')) { continue }
            $all = $true
            foreach ($pattern in @(Get-Prop $write 'match')) { if ($ArgumentsJson -notmatch [string]$pattern) { $all = $false; break } }
            if ($all) { return $i }
        }
    }
    return -1
}

# The parts of a brief that were looked at: a part counts when a verification call comes after the last write of that part,
# each verification call serving one part only (one call at the end cannot cover the whole brief). Parts are taken in the
# order of their last write and each takes the first verification call that follows it and is still free.
function Measure-VerifiedParts {
    param([int]$PartCount, [hashtable]$LastWrite, [int[]]$VerifyAt)
    $used = New-Object System.Collections.Generic.HashSet[int]
    $verified = 0
    foreach ($part in @($LastWrite.Keys | Sort-Object { $LastWrite[$_] })) {
        $call = @($VerifyAt | Where-Object { $_ -gt $LastWrite[$part] -and -not $used.Contains($_) } | Select-Object -First 1)
        if ($call.Count -eq 1) { [void]$used.Add($call[0]); $verified++ }
    }
    return $verified
}

function Read-TaskFile {
    param([string]$Path)
    return [System.IO.File]::ReadAllText($Path, $utf8) | ConvertFrom-Json
}

# Counts of a run that a task may gate (its "runChecks"): error answers, and the verified steps. Without parts a step is a
# write call followed by at least one verification call before the next write call; with the task's 'verifyParts' a step is
# a part of the brief with a verification call after it (Measure-VerifiedParts).
function Get-RunCheckFailures {
    param($Metrics, $RunChecks)
    $failed = @()
    if ($null -eq $RunChecks) { return $failed }
    if ([bool](Get-Prop $RunChecks 'noInternalError') -and $Metrics.InternalErrors -gt 0) { $failed += "run: $($Metrics.InternalErrors) call(s) answered internal_error" }
    if ([bool](Get-Prop $RunChecks 'noConfirmationRequired') -and $Metrics.ConfirmationRequired -gt 0) { $failed += "run: $($Metrics.ConfirmationRequired) call(s) answered confirmation_required" }
    $minSteps = Get-Prop $RunChecks 'minVerifiedSteps'
    if ($null -ne $minSteps -and $Metrics.VerifiedSteps -lt [int]$minSteps) { $failed += "run: $($Metrics.VerifiedSteps) verified step(s) < $minSteps" }
    return $failed
}

# Reads the stream-json lines of one AI run: tool calls, tool result sizes, usage, cost, the input of the first turn and
# the canaries found in the tool results or in the final answer.
function Get-StreamMetrics {
    param([string[]]$Lines, [string[]]$Canaries = @(), $VerifyParts = @())
    $toolCalls = 0
    $toolResultChars = 0
    $toolTexts = New-Object System.Collections.Generic.List[string]
    $answer = ''
    $usage = $null
    $cost = $null
    $turns = $null
    $isError = $false
    $firstTurn = $null
    $model = ''
    $verifiedSteps = 0
    $writePending = $false
    $callIndex = 0
    $partLastWrite = @{}
    $verifyAt = New-Object System.Collections.Generic.List[int]
    foreach ($line in $Lines) {
        if (-not $line.StartsWith('{')) { continue }
        $evt = $line | ConvertFrom-Json
        $kind = Get-Prop $evt 'type'
        if ($kind -eq 'system' -and (Get-Prop $evt 'subtype') -eq 'init' -and (Get-Prop $evt 'model')) {
            $model = [string](Get-Prop $evt 'model')
        }
        elseif ($kind -eq 'assistant') {
            $uses = @(Get-PathValue $evt 'message.content' | Where-Object { (Get-Prop $_ 'type') -eq 'tool_use' })
            $toolCalls += $uses.Count
            foreach ($use in $uses) {
                foreach ($call in @(Get-CalledCalls $use)) {
                    $callIndex++
                    $name = $call.Name
                    if (Test-VerifyToolName $name $call.Json) {
                        [void]$verifyAt.Add($callIndex)
                        if ($writePending) { $verifiedSteps++; $writePending = $false }
                    }
                    elseif (Test-WriteToolName $name) {
                        $writePending = $true
                        $part = Find-BriefPart $VerifyParts $name $call.Json
                        if ($part -ge 0) { $partLastWrite[$part] = $callIndex }
                    }
                }
            }
            # The fixed cost of a turn: system prompt, tool definitions and the user prompt, as read by the first turn.
            if ($null -eq $firstTurn) {
                $turnUsage = Get-PathValue $evt 'message.usage'
                if ($null -ne $turnUsage) {
                    $firstTurn = [int](Get-Prop $turnUsage 'input_tokens') + [int](Get-Prop $turnUsage 'cache_creation_input_tokens') + [int](Get-Prop $turnUsage 'cache_read_input_tokens')
                }
            }
        }
        elseif ($kind -eq 'user') {
            # The intermediate data the AI had to read: the text of every tool result (ADR 0030 compares it).
            foreach ($block in @(Get-PathValue $evt 'message.content' | Where-Object { (Get-Prop $_ 'type') -eq 'tool_result' })) {
                $content = Get-Prop $block 'content'
                if ($content -is [string]) { $toolResultChars += $content.Length; $toolTexts.Add($content) }
                else {
                    foreach ($part in @($content)) {
                        $text = [string](Get-Prop $part 'text')
                        $toolResultChars += $text.Length
                        $toolTexts.Add($text)
                    }
                }
            }
        }
        elseif ($kind -eq 'result') {
            $answer = [string](Get-Prop $evt 'result')
            $usage = Get-Prop $evt 'usage'
            $cost = Get-Prop $evt 'total_cost_usd'
            $turns = Get-Prop $evt 'num_turns'
            $isError = $isError -or [bool](Get-Prop $evt 'is_error')
        }
    }
    if (@($VerifyParts).Count -gt 0) { $verifiedSteps = Measure-VerifiedParts @($VerifyParts).Count $partLastWrite @($verifyAt) }
    $leaks = @(Find-Leaks (@($toolTexts) + @($answer)) $Canaries)
    $errorCount = { param([string]$Code) @($toolTexts | Where-Object { $_ -match ('"code"\s*:\s*"' + $Code + '"') }).Count }
    return [pscustomobject]@{
        ToolCalls = $toolCalls
        ToolResultChars = $toolResultChars
        Turns = $turns
        FirstTurnInputTokens = $firstTurn
        InputTokens = [int](Get-Prop $usage 'input_tokens') + [int](Get-Prop $usage 'cache_read_input_tokens') + [int](Get-Prop $usage 'cache_creation_input_tokens')
        OutputTokens = [int](Get-Prop $usage 'output_tokens')
        CostUsd = $cost
        IsError = $isError
        Answer = $answer
        Model = $model
        LeakIndexes = $leaks
        InternalErrors = (& $errorCount 'internal_error')
        ConfirmationRequired = (& $errorCount 'confirmation_required')
        VerifiedSteps = $verifiedSteps
    }
}

# Stop-Job ends only the job's PowerShell process: the Claude Code process it started, and the BIMproxy server that Claude
# Code started, kept running with an open pipe connection to the add-in, one per timed-out task. After each run,
# the server processes of that run still alive are stopped, with their Claude Code parent. Only this run's processes
# match: the eval server runs from its .exe in the development folder (MCP clients use the .dll) and started after $Since.
function Stop-EvalServerProcess {
    param([string]$ServerExe, [datetime]$Since)
    $processName = [System.IO.Path]::GetFileName($ServerExe).Replace("'", "''")
    $leftovers = @(Get-CimInstance Win32_Process -Filter "Name = '$processName'" |
        Where-Object { $_.ExecutablePath -eq $ServerExe -and $_.CreationDate -ge $Since })
    foreach ($server in $leftovers) {
        $parent = Get-CimInstance Win32_Process -Filter "ProcessId = $($server.ParentProcessId)" -ErrorAction SilentlyContinue
        if ($parent -and $parent.CreationDate -ge $Since -and $parent.Name -match '^(claude|node)(\.exe)?$') {
            Write-Warning "Stopping the Claude Code process $($parent.ProcessId) left by this run."
            Stop-Process -Id $parent.ProcessId -Force -ErrorAction SilentlyContinue
        }
        Write-Warning "Stopping the server process $($server.ProcessId) ($processName) left by this run."
        Stop-Process -Id $server.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

# The argument list of the AI client, from the configuration file, the names of its servers and the model. Pure: the
# self-test checks it against a stored list without starting anything. Only the tools of these servers and the tool search
# that loads their schemas: no shell, file, web or agent tool, no skill.
function Get-ClaudeArguments {
    param([string]$ConfigPath, [string[]]$ServerNames, [string]$Model)
    $arguments = @('-p', '--output-format', 'stream-json', '--verbose', '--mcp-config', $ConfigPath, '--strict-mcp-config', '--allowedTools')
    foreach ($name in $ServerNames) { $arguments += "mcp__$name" }
    $arguments += @('--tools', 'ToolSearch', '--disable-slash-commands')
    if ($Model) { $arguments += @('--model', $Model) }
    return @($arguments)
}

# Reads and checks the configuration given with -McpConfig. The messages say which rule failed and never repeat what the
# file holds (it may hold paths or secrets).
function Read-McpConfig {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw '-McpConfig: the file does not exist.' }
    $full = (Resolve-Path -LiteralPath $Path).Path
    $bytes = [System.IO.File]::ReadAllBytes($full)
    try { $config = $utf8.GetString($bytes).TrimStart([char]0xFEFF) | ConvertFrom-Json }
    catch { throw '-McpConfig: the file is not valid JSON.' }
    $servers = Get-Prop $config 'mcpServers'
    $names = @()
    if ($null -ne $servers -and $servers -isnot [string] -and $servers -isnot [System.Array] -and $servers -isnot [ValueType]) {
        $names = @($servers.PSObject.Properties | ForEach-Object { $_.Name })
    }
    if ($names.Count -eq 0) { throw "-McpConfig: the file has no server under 'mcpServers' (at least one is required)." }
    for ($i = 0; $i -lt $names.Count; $i++) {
        if ($names[$i] -cnotmatch '\A[A-Za-z0-9_-]+\z') { throw "-McpConfig: the name of server number $($i + 1) does not match ^[A-Za-z0-9_-]+`$." }
    }
    # Programs of the run that can be recognised: a command that is the absolute path of an existing .exe.
    $exes = New-Object System.Collections.Generic.List[string]
    foreach ($name in $names) {
        $command = [string](Get-Prop (Get-Prop $servers $name) 'command')
        if ($command -and [System.IO.Path]::IsPathRooted($command) -and $command.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $command -PathType Leaf)) {
            $exes.Add($command)
        }
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = ([System.BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '')).ToLowerInvariant() } finally { $sha.Dispose() }
    return [pscustomobject]@{ Path = $full; ServerNames = $names; ExePaths = @($exes | Select-Object -Unique); Hash12 = $hash.Substring(0, 12) }
}

# The "MCP servers" line of a report: the names and the fingerprint of the file, never its content.
function Format-McpServers {
    param($Config)
    if ($null -eq $Config) { return 'bimproxy (default)' }
    return '{0} (custom configuration, SHA-256 {1})' -f ($Config.ServerNames -join ', '), $Config.Hash12
}

function Invoke-Claude {
    param($TaskDefinition, [string]$Transcript, [string[]]$Canaries = @())
    $verifyParts = @(Get-Prop (Get-Prop $TaskDefinition 'runChecks') 'verifyParts' | Where-Object { $null -ne $_ })
    $server = Join-Path $ServerDevFolder 'BIMproxy.Server.exe'
    if ($script:CustomMcp) {
        $config = $script:CustomMcp.Path
        $serverNames = @($script:CustomMcp.ServerNames)
        $stopExes = @($script:CustomMcp.ExePaths)
    }
    else {
        if (-not (Test-Path $server)) { throw "BIMproxy server not found at $server. Run .\scripts\deploy.ps1." }
        $config = Join-Path $resultsFolder 'mcp.json'
        $mcp = @{ mcpServers = @{ bimproxy = @{ command = $server; args = @() } } }
        [System.IO.File]::WriteAllText($config, ($mcp | ConvertTo-Json -Depth 5), $utf8)
        $serverNames = @('bimproxy')
        $stopExes = @($server)
    }

    # An empty working folder outside the repository: Claude Code would read the repository's instruction files from any
    # folder below it (they forbid other Revit servers). It has only the tools of the configuration.
    $sandbox = Join-Path ([System.IO.Path]::GetTempPath()) "bimproxy-eval\$(Split-Path $resultsFolder -Leaf)\sandbox-$($TaskDefinition.id)"
    New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
    $arguments = Get-ClaudeArguments $config $serverNames $ClaudeModel

    $claude = Find-Claude
    $started = Get-Date
    Push-Location $sandbox
    try {
        $job = Start-Job -ScriptBlock {
            param($exe, $prompt, $argv, $workDir, $loading)
            # A background job starts in the user's Documents folder: Claude must run in the empty sandbox.
            Set-Location -LiteralPath $workDir
            $enc = New-Object System.Text.UTF8Encoding($false)
            [Console]::OutputEncoding = $enc
            $OutputEncoding = $enc
            # eager: every tool definition in the context from the first turn; deferred: loaded on demand (the default).
            if ($loading -eq 'eager') { $env:ENABLE_TOOL_SEARCH = 'false' } else { Remove-Item Env:\ENABLE_TOOL_SEARCH -ErrorAction SilentlyContinue }
            $prompt | & $exe @argv 2>&1 | ForEach-Object { [string]$_ }
        } -ArgumentList $claude, $TaskDefinition.prompt, $arguments, (Get-Location).Path, $ToolLoading
        # Task field 'approve': the user approves every confirmation card in the BIMproxy window while the task runs.
        $deadline = (Get-Date).AddSeconds($TaskTimeoutSeconds)
        $timedOut = $true
        while ((Get-Date) -lt $deadline) {
            if (Wait-Job $job -Timeout 2) { $timedOut = $false; break }
            if ([bool](Get-Prop $TaskDefinition 'approve')) {
                $approval = (& $devTool dev approvalMode ('{"action":"approve"}' | Format-NativeJson)) -join "`n" | ConvertFrom-Json
                if ([bool](Get-Prop $approval 'acted')) { $script:EvalApprovals++ }
            }
        }
        if ($timedOut) { Stop-Job $job }
        $lines = @(Receive-Job $job)
        Remove-Job $job -Force
    }
    finally {
        Pop-Location
        foreach ($exe in $stopExes) { Stop-EvalServerProcess -ServerExe $exe -Since $started }
    }

    [System.IO.File]::WriteAllLines($Transcript, [string[]]$lines, $utf8)
    if (($lines -join "`n") -match '"error":"authentication_failed"') {
        throw "Claude Code is not logged in. Run it once in a terminal and type /login, then retry."
    }
    $metrics = Get-StreamMetrics ([string[]]$lines) $Canaries $verifyParts

    return [pscustomobject]@{
        Seconds = [int]((Get-Date) - $started).TotalSeconds
        TimedOut = $timedOut
        IsError = ($timedOut -or $metrics.IsError)
        ToolCalls = $metrics.ToolCalls
        ToolResultChars = $metrics.ToolResultChars
        Turns = $metrics.Turns
        FirstTurnInputTokens = $metrics.FirstTurnInputTokens
        InputTokens = $metrics.InputTokens
        OutputTokens = $metrics.OutputTokens
        CostUsd = $metrics.CostUsd
        Answer = $metrics.Answer
        Model = $metrics.Model
        LeakIndexes = $metrics.LeakIndexes
        InternalErrors = $metrics.InternalErrors
        ConfirmationRequired = $metrics.ConfirmationRequired
        VerifiedSteps = $metrics.VerifiedSteps
    }
}

# A Revit that this worktree did not start (its lock file names another worktree, or none) is never asked to save or to
# close: it may hold someone else's document.
function Test-RevitOwnedHere {
    return (Get-RevitLockFileOwner) -eq $RepoRoot
}

# The Revit version of the session of the run, from the sessions that the add-ins publish (the list that
# list_revit_instances reads). The tool itself is answered by the server, which the development tool does not call.
function Get-RevitVersionOfSession {
    $text = (& $devTool sessions 2>&1) -join "`n"
    if ($text -match 'revit=(\S+)') { return $Matches[1] }
    return ''
}

function Save-AndStopRevit {
    if (-not (Test-RevitOwnedHere)) {
        Write-Warning 'The Revit that is running was not started by this worktree: not saving, not closing it.'
        return
    }
    Invoke-DevTool @('dev', 'mutateLevel', ('{"action":"save"}' | Format-NativeJson)) | Out-Null
    & "$PSScriptRoot\stop-revit.ps1"
    if ($LASTEXITCODE -ne 0) {
        # Revit sometimes refuses while it finishes the save: one more try after a short wait.
        Start-Sleep -Seconds 10
        Invoke-DevTool @('dev', 'mutateLevel', ('{"action":"save"}' | Format-NativeJson)) | Out-Null
        & "$PSScriptRoot\stop-revit.ps1"
    }
    if ($LASTEXITCODE -ne 0) { throw 'Revit could not be closed safely; close the open dialog and run again.' }
}

$script:RunMetrics = @('ToolCalls', 'Turns', 'FirstTurnInputTokens', 'InputTokens', 'OutputTokens', 'ToolResultChars', 'Seconds', 'CostUsd', 'NewIssues', 'ResolvedIssues', 'Leaks', 'Approvals', 'InternalErrors', 'ConfirmationRequired', 'VerifiedSteps')

function Test-RunPassed {
    param([string[]]$Failed, [bool]$TimedOut)
    return (@($Failed).Count -eq 0) -and -not $TimedOut
}

# Mean, minimum and maximum of the numbers of a list (null values are skipped); $null when there is no number.
function Get-Stats {
    param($Values)
    $numbers = @($Values | Where-Object { $null -ne $_ } | ForEach-Object { [double]$_ })
    if ($numbers.Count -eq 0) { return $null }
    $sum = 0.0
    $min = $numbers[0]
    $max = $numbers[0]
    foreach ($number in $numbers) {
        $sum += $number
        if ($number -lt $min) { $min = $number }
        if ($number -gt $max) { $max = $number }
    }
    return [pscustomobject]@{ Count = $numbers.Count; Mean = [math]::Round($sum / $numbers.Count, 4); Min = $min; Max = $max }
}

# One entry per task, in the order of first appearance: runs, successes and the statistics of every number.
function Get-TaskAggregates {
    param($Runs)
    $order = New-Object System.Collections.Generic.List[string]
    $byTask = @{}
    foreach ($run in $Runs) {
        if (-not $byTask.ContainsKey($run.Task)) {
            $byTask[$run.Task] = New-Object System.Collections.Generic.List[object]
            $order.Add($run.Task)
        }
        $byTask[$run.Task].Add($run)
    }
    foreach ($id in $order) {
        $group = $byTask[$id].ToArray()
        $stats = [ordered]@{}
        foreach ($metric in $script:RunMetrics) {
            $stats[$metric] = Get-Stats @($group | ForEach-Object { Get-Prop $_ $metric })
        }
        [pscustomobject]@{
            Task = $id
            Runs = $group.Count
            Passed = @($group | Where-Object { $_.Passed }).Count
            Failed = @($group | ForEach-Object { $_.Failed } | Where-Object { $_ } | Select-Object -Unique)
            Stats = $stats
        }
    }
}

function Get-RunTotals {
    param($Runs)
    $sum = {
        param([string]$Name)
        $total = 0.0
        foreach ($run in $Runs) { $value = Get-Prop $run $Name; if ($null -ne $value) { $total += [double]$value } }
        return [math]::Round($total, 4)
    }
    return [pscustomobject]@{
        Runs = @($Runs).Count
        Passed = @($Runs | Where-Object { $_.Passed }).Count
        CostUsd = (& $sum 'CostUsd')
        InputTokens = (& $sum 'InputTokens')
        OutputTokens = (& $sum 'OutputTokens')
        ToolCalls = (& $sum 'ToolCalls')
        ToolResultChars = (& $sum 'ToolResultChars')
    }
}

function Format-Number {
    param($Value, [string]$Format)
    return ([double]$Value).ToString($Format, [System.Globalization.CultureInfo]::InvariantCulture)
}

# One cell of the report: the number for one run, "mean (min-max)" for several.
function Format-StatCell {
    param($Stat, [string]$Format)
    if ($null -eq $Stat) { return '' }
    if ($Stat.Count -le 1 -or $Stat.Min -eq $Stat.Max) { return (Format-Number $Stat.Mean $Format) }
    return '{0} ({1}-{2})' -f (Format-Number $Stat.Mean $Format), (Format-Number $Stat.Min $Format), (Format-Number $Stat.Max $Format)
}

# ---- Self-test: the parser, the first-turn measure, the leak scan and the aggregation on evals/fixtures ----

function Add-FlatPairs {
    param($Value, [string]$Prefix, $Into)
    if ($null -eq $Value) { $Into.Add("$Prefix=null"); return }
    if ($Value -is [string]) { $Into.Add("$Prefix=$Value"); return }
    if ($Value -is [bool]) { $Into.Add("$Prefix=" + $Value.ToString().ToLowerInvariant()); return }
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($key in $Value.Keys) { Add-FlatPairs $Value[$key] "$Prefix.$key" $Into }
        return
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = @($Value)
        if ($items.Count -eq 0) { $Into.Add("$Prefix=[]"); return }
        for ($i = 0; $i -lt $items.Count; $i++) { Add-FlatPairs $items[$i] "$Prefix[$i]" $Into }
        return
    }
    if ($Value -is [ValueType]) { $Into.Add("$Prefix=" + ([double]$Value).ToString('0.####', [System.Globalization.CultureInfo]::InvariantCulture)); return }
    foreach ($property in $Value.PSObject.Properties) { Add-FlatPairs $property.Value "$Prefix.$($property.Name)" $Into }
}

function Compare-ToExpected {
    param([string]$Name, $Actual, [string]$ExpectedFile)
    $expected = [System.IO.File]::ReadAllText($ExpectedFile, $utf8) | ConvertFrom-Json
    $a = New-Object System.Collections.Generic.List[string]
    $e = New-Object System.Collections.Generic.List[string]
    Add-FlatPairs $Actual '' $a
    Add-FlatPairs $expected '' $e
    $differences = @(Compare-Object @($e) @($a))
    if ($differences.Count -eq 0) { Write-Host "  ok    $Name"; return $true }
    Write-Host "  FAIL  $Name"
    foreach ($difference in $differences) {
        Write-Host ("        {0} {1}" -f $(if ($difference.SideIndicator -eq '<=') { 'expected' } else { 'actual  ' }), $difference.InputObject)
    }
    return $false
}

function Get-FixtureRun {
    param([string]$Fixture, [string[]]$Canaries, $VerifyParts = @())
    $lines = [System.IO.File]::ReadAllLines((Join-Path $fixturesFolder "$Fixture.jsonl"), $utf8)
    $metrics = Get-StreamMetrics $lines $Canaries $VerifyParts
    $failed = @(Get-LeakFailures $metrics.LeakIndexes)
    return [pscustomobject]@{ Metrics = $metrics; Failed = $failed; Passed = (Test-RunPassed $failed $false) }
}

# Tasks selected by -Task: a PowerShell wildcard over the file name (* ? and [5-7] ranges). Get-ChildItem -Filter would only
# understand * and ?, so the filter is applied here.
function Select-TaskFile {
    param($Files, [string]$Pattern)
    return @($Files | Where-Object { $_.Name -like "$Pattern.json" } | Sort-Object Name)
}

# ---- -Index: the list of committed reports, generated from their report.json ----

function Get-IndexCell {
    param($Value, [string]$Format = '')
    if ($null -eq $Value -or [string]$Value -eq '') { return '-' }
    if ($Format) { return Format-Number $Value $Format }
    return [string]$Value
}

# The lines of INDEX.md: one row per <folder>/report.json, newest first (same date: reverse folder name). A field that an
# older report does not have shows as '-'. Nothing is typed by hand.
function Get-ReportIndexLines {
    param([string]$ReportsFolder)
    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($folder in @(Get-ChildItem -LiteralPath $ReportsFolder -Directory | Sort-Object Name)) {
        $file = Join-Path $folder.FullName 'report.json'
        if (-not (Test-Path -LiteralPath $file)) { continue }
        try { $report = [System.IO.File]::ReadAllText($file, $utf8) | ConvertFrom-Json }
        catch { throw "Cannot read $($folder.Name)/report.json: $($_.Exception.Message)" }
        $header = Get-Prop $report 'header'
        $totals = Get-Prop $report 'totals'
        $leaks = $null
        foreach ($run in @(Get-Prop $report 'runs')) {
            $value = Get-Prop $run 'Leaks'
            if ($null -ne $value) { $leaks = [int]$leaks + [int]$value }
        }
        $rows.Add([pscustomobject]@{
            Folder = $folder.Name
            Date = [string](Get-Prop $header 'date')
            Cells = @(
                (Get-IndexCell (Get-Prop $header 'date')),
                ('[{0}]({0}/report.md)' -f $folder.Name),
                (Get-IndexCell (Get-Prop $header 'commit')),
                (Get-IndexCell (Get-Prop $header 'aiModel')),
                (Get-IndexCell (Get-Prop $header 'level')),
                (Get-IndexCell (Get-Prop $header 'passes')),
                (Get-IndexCell (Get-Prop $header 'toolLoading')),
                (Get-IndexCell (Get-Prop $totals 'Runs')),
                (Get-IndexCell (Get-Prop $totals 'Passed')),
                (Get-IndexCell (Get-Prop $totals 'CostUsd') '0.00'),
                (Get-IndexCell $leaks)
            )
        })
    }
    $ordered = @($rows | Sort-Object @{ Expression = { $_.Date }; Descending = $true }, @{ Expression = { $_.Folder }; Descending = $true })
    $lines = @(
        'Generated by `.\scripts\eval.ps1 -Index` from the `report.json` files of this folder. Do not edit it by hand.',
        '',
        '# Index of the committed reports',
        '',
        'One row per report folder, newest first (same date: reverse folder name). `-` means that the report does not have that field. Cost is the figure the AI client reported for the runs of the report, in USD.',
        '',
        '| Date | Report | Commit | AI model | Level | Passes | Tool loading | Runs | Successes | Cost USD | Leaks |',
        '|---|---|---|---|---|---|---|---|---|---|---|'
    )
    foreach ($row in $ordered) { $lines += '| ' + ($row.Cells -join ' | ') + ' |' }
    return $lines
}

function Invoke-SelfTest {
    $script:fixturesFolder = Join-Path $RepoRoot 'evals\fixtures'
    $canaries = Read-CanaryFile (Join-Path $fixturesFolder 'canaries.json')
    $allOk = $true
    Write-Host 'Self-test (no Revit, no server, no AI)'
    $streams = @(Get-ChildItem $fixturesFolder -Filter '*.jsonl' | Sort-Object Name | ForEach-Object { $_.BaseName })
    if ($streams.Count -eq 0) { throw "No stream fixture in $fixturesFolder." }
    foreach ($name in $streams) {
        $run = Get-FixtureRun $name $canaries
        $metrics = $run.Metrics
        $actual = [ordered]@{
            toolCalls = $metrics.ToolCalls
            toolResultChars = $metrics.ToolResultChars
            turns = $metrics.Turns
            firstTurnInputTokens = $metrics.FirstTurnInputTokens
            inputTokens = $metrics.InputTokens
            outputTokens = $metrics.OutputTokens
            costUsd = $metrics.CostUsd
            model = $metrics.Model
            answer = $metrics.Answer
            leaks = @($metrics.LeakIndexes)
            internalErrors = $metrics.InternalErrors
            confirmationRequired = $metrics.ConfirmationRequired
            verifiedSteps = $metrics.VerifiedSteps
            failed = @($run.Failed)
            passed = $run.Passed
        }
        if (-not (Compare-ToExpected "stream $name" $actual (Join-Path $fixturesFolder "$name.expected.json"))) { $allOk = $false }
    }

    # The checks on the run of evaluation `130-school-full` (no internal_error, no confirmation_required, a verification after each part), on a clean and a bad stream.
    # 'clean', 'bad' and 'noChecks' count a step as a write followed by a verification (no parts); 'partsClean' and 'partsBad' count the parts of the task.
    # 'otherServer': prefixed tool names of another server (5 looks count, a code call after the 6th write does not).
    $runChecks = (Read-TaskFile (Join-Path $RepoRoot 'evals\tasks\130-school-full.json')).runChecks
    $stepChecks = [pscustomobject]@{ noInternalError = $true; noConfirmationRequired = $true; minVerifiedSteps = 6 }
    $parts = @($runChecks.verifyParts)
    $runCheckActual = [ordered]@{
        clean = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-pass' $canaries).Metrics $stepChecks)
        bad = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-fail' $canaries).Metrics $stepChecks)
        noChecks = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-fail' $canaries).Metrics $null)
        partsClean = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-parts-pass' $canaries $parts).Metrics $runChecks)
        partsBad = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-parts-fail' $canaries $parts).Metrics $runChecks)
        otherServer = @(Get-RunCheckFailures (Get-FixtureRun 'run-checks-other-server' $canaries).Metrics $stepChecks)
    }
    if (-not (Compare-ToExpected 'run checks of evaluation 130' $runCheckActual (Join-Path $fixturesFolder 'run-checks.expected.json'))) { $allOk = $false }

    # Aggregation over several passes of the same task, with a failed run and a missing number.
    $aggregateInput = [System.IO.File]::ReadAllText((Join-Path $fixturesFolder 'aggregate.json'), $utf8) | ConvertFrom-Json
    $runs = New-Object System.Collections.Generic.List[object]
    foreach ($item in $aggregateInput.runs) {
        $run = Get-FixtureRun $item.fixture $canaries
        $runs.Add([pscustomobject]@{
            Task = $item.task
            Passed = $run.Passed
            Failed = $run.Failed
            ToolCalls = $run.Metrics.ToolCalls
            Turns = $run.Metrics.Turns
            FirstTurnInputTokens = $run.Metrics.FirstTurnInputTokens
            InputTokens = $run.Metrics.InputTokens
            OutputTokens = $run.Metrics.OutputTokens
            ToolResultChars = $run.Metrics.ToolResultChars
            Seconds = $item.seconds
            CostUsd = $run.Metrics.CostUsd
            NewIssues = Get-Prop $item 'newIssues'
            ResolvedIssues = Get-Prop $item 'resolvedIssues'
            Leaks = @($run.Metrics.LeakIndexes).Count
            Approvals = 0
        })
    }
    $projection = [ordered]@{
        Tasks = @(Get-TaskAggregates $runs.ToArray() | ForEach-Object {
            $stats = [ordered]@{}
            foreach ($metric in 'FirstTurnInputTokens', 'InputTokens', 'CostUsd', 'Seconds', 'NewIssues', 'ResolvedIssues', 'Leaks') {
                $stat = $_.Stats[$metric]
                if ($null -ne $stat) { $stats[$metric] = [ordered]@{ Mean = $stat.Mean; Min = $stat.Min; Max = $stat.Max } }
            }
            [ordered]@{ Task = $_.Task; Runs = $_.Runs; Passed = $_.Passed; Stats = $stats }
        })
        Totals = Get-RunTotals $runs.ToArray()
    }
    if (-not (Compare-ToExpected 'aggregation' $projection (Join-Path $fixturesFolder 'aggregate.expected.json'))) { $allOk = $false }
    # The arguments given to the AI client: the default configuration must stay what it was before -McpConfig existed.
    $argumentCases = @(
        @{ Name = 'client arguments (default)'; Names = @('bimproxy'); Model = ''; Expected = 'mcp-args-default.expected.json' },
        @{ Name = 'client arguments (default, with a model)'; Names = @('bimproxy'); Model = 'claude-opus-5-5'; Expected = 'mcp-args-model.expected.json' }
    )
    foreach ($case in $argumentCases) {
        $actual = [ordered]@{ arguments = @(Get-ClaudeArguments 'C:\fixtures\mcp.json' $case.Names $case.Model) }
        if (-not (Compare-ToExpected $case.Name $actual (Join-Path $fixturesFolder $case.Expected))) { $allOk = $false }
    }
    # A configuration with two servers: one mcp__<name> each, the given file, a fingerprint and no content in the header line.
    $twoServers = Read-McpConfig (Join-Path $fixturesFolder 'mcp-config-two-servers.json')
    $actual = [ordered]@{ arguments = @(Get-ClaudeArguments 'C:\fixtures\two.json' $twoServers.ServerNames '') }
    if (-not (Compare-ToExpected 'client arguments (two servers)' $actual (Join-Path $fixturesFolder 'mcp-args-two-servers.expected.json'))) { $allOk = $false }
    $headerLine = Format-McpServers $twoServers
    $fullHash = (Get-FileHash -LiteralPath (Join-Path $fixturesFolder 'mcp-config-two-servers.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    $configOk = ($twoServers.Hash12 -eq $fullHash.Substring(0, 12)) -and ($headerLine -eq ('alpha-1, beta_2 (custom configuration, SHA-256 {0})' -f $fullHash.Substring(0, 12))) -and
        -not $headerLine.Contains('secret-tool') -and ((Format-McpServers $null) -eq 'bimproxy (default)') -and (@($twoServers.ExePaths).Count -eq 0)
    if ($configOk) { Write-Host '  ok    MCP servers line and fingerprint' } else { Write-Host "  FAIL  MCP servers line and fingerprint ($headerLine)"; $allOk = $false }
    # The four refusals: each says which rule failed and never repeats what the file holds.
    $refusals = @(
        @{ Name = 'missing file'; Path = (Join-Path $fixturesFolder 'mcp-config-does-not-exist.json'); Message = '*does not exist*' },
        @{ Name = 'invalid JSON'; Path = (Join-Path $fixturesFolder 'mcp-config-invalid-json.txt'); Message = '*not valid JSON*' },
        @{ Name = 'no server'; Path = (Join-Path $fixturesFolder 'mcp-config-no-server.json'); Message = '*no server*' },
        @{ Name = 'bad server name'; Path = (Join-Path $fixturesFolder 'mcp-config-bad-name.json'); Message = '*does not match*' }
    )
    foreach ($case in $refusals) {
        $got = 'no error'
        try { $null = Read-McpConfig $case.Path } catch { $got = $_.Exception.Message }
        if ($got -like $case.Message -and $got -notlike '*SECRETTOKEN*' -and $got -notlike '*bad name*') { Write-Host "  ok    -McpConfig refused: $($case.Name)" }
        else { Write-Host "  FAIL  -McpConfig refused: $($case.Name) (got: $got)"; $allOk = $false }
    }
    # -Index on a folder with one old report (no new field) and one new report.
    $indexActual = (Get-ReportIndexLines (Join-Path $fixturesFolder 'index')) -join "`n"
    $indexExpected = ([System.IO.File]::ReadAllText((Join-Path $fixturesFolder 'index.expected.txt'), $utf8) -replace "`r`n", "`n").TrimEnd("`n")
    if ($indexActual -ceq $indexExpected) { Write-Host '  ok    index of reports' }
    else {
        Write-Host '  FAIL  index of reports'
        Write-Host $indexActual
        $allOk = $false
    }
    # Task patterns (ranges included) and the Revit lock (hold, stale hold, ownership), on temporary files.
    $names = '60-plateau-a.json', '64-plateau-b.json', '65-plateau-c.json', '67-plateau-d.json', '68-plateau-e.json', '70-rotated-f.json', '71-rotated-g.json'
    $files = @($names | ForEach-Object { [pscustomobject]@{ Name = $_ } })
    foreach ($case in @(@('6[5-7]-plateau-*', '65-plateau-c.json,67-plateau-d.json'), @('6[0-4]-plateau-*', '60-plateau-a.json,64-plateau-b.json'), @('7?-rotated-*', '70-rotated-f.json,71-rotated-g.json'), @('*', ($names -join ',')))) {
        $got = (Select-TaskFile $files $case[0] | ForEach-Object { $_.Name }) -join ','
        if ($got -ne $case[1]) { Write-Host "FAIL pattern $($case[0]): got '$got', expected '$($case[1])'"; $allOk = $false }
    }
    if ($allOk) { Write-Host 'task patterns: ok' }
    $savedLock = $script:RevitLock; $savedHold = $script:RevitHold
    $lockTest = Join-Path ([System.IO.Path]::GetTempPath()) ("bimproxy-lock-selftest-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $lockTest | Out-Null
    try {
        $script:RevitLock = Join-Path $lockTest 'revit.lock'; $script:RevitHold = Join-Path $lockTest 'revit.hold'
        $lockOk = $true
        if ($null -ne (Get-RevitHoldOwner)) { $lockOk = $false }
        Set-Content $script:RevitHold "C:\other-worktree|$PID" -Encoding ASCII
        if ((Get-RevitLockOwner) -ne 'C:\other-worktree') { Write-Host 'FAIL a live hold must be the owner'; $lockOk = $false }
        Set-Content $script:RevitHold 'C:\other-worktree|2147483000' -Encoding ASCII
        if ($null -ne (Get-RevitHoldOwner) -or (Test-Path $script:RevitHold)) { Write-Host 'FAIL a stale hold must be removed'; $lockOk = $false }
        Enter-RevitHold
        if ((Get-RevitLockOwner) -ne $RepoRoot) { Write-Host 'FAIL Enter-RevitHold must make this worktree the owner'; $lockOk = $false }
        Exit-RevitHold
        if (Test-Path $script:RevitHold) { Write-Host 'FAIL Exit-RevitHold must remove the hold'; $lockOk = $false }
        Remove-Item $script:RevitLock -Force -ErrorAction SilentlyContinue
        if (Test-RevitOwnedHere) { Write-Host 'FAIL without a lock file Revit is not ours'; $lockOk = $false }
        Set-Content $script:RevitLock 'C:\other-worktree' -Encoding ASCII
        if (Test-RevitOwnedHere) { Write-Host 'FAIL a lock file of another worktree is not ours'; $lockOk = $false }
        Set-Content $script:RevitLock $RepoRoot -Encoding ASCII
        if (-not (Test-RevitOwnedHere)) { Write-Host 'FAIL our own lock file must be ours'; $lockOk = $false }
        if ($lockOk) { Write-Host 'revit lock: ok' } else { $allOk = $false }
    }
    finally {
        $script:RevitLock = $savedLock; $script:RevitHold = $savedHold
        Remove-Item $lockTest -Recurse -Force
    }
    Write-Host $(if ($allOk) { 'Self-test passed.' } else { 'Self-test FAILED.' })
    return $allOk
}

if ($SelfTest) {
    if (Invoke-SelfTest) { exit 0 } else { exit 1 }
}

if ($Index) {
    $reportsFolder = Join-Path $RepoRoot 'evals\reports'
    $indexLines = Get-ReportIndexLines $reportsFolder
    [System.IO.File]::WriteAllText((Join-Path $reportsFolder 'INDEX.md'), (($indexLines -join "`n") + "`n"), $utf8)
    Write-Host "Wrote evals\reports\INDEX.md ($($indexLines.Count - 8) report(s)). No Revit, no server, no AI."
    exit 0
}

# ---- Selection of the tasks, levels and passes ----

$tasksFolder = Join-Path $RepoRoot 'evals\tasks'

if ($Level -eq 'smoke' -or $Level -eq 'school') {
    if ($Task -ne '*') { throw "-Level $Level runs the tasks of evals\levels.json; do not combine it with -Task." }
    $levels = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'evals\levels.json'), $utf8) | ConvertFrom-Json
    $tasks = @($levels.$Level | ForEach-Object {
        $file = Join-Path $tasksFolder "$_.json"
        if (-not (Test-Path $file)) { throw "evals\levels.json lists '$_', which is not a file of evals\tasks." }
        Read-TaskFile $file
    })
}
else {
    if ($Level -eq 'gate' -and $Task -eq '*') { throw "-Level gate needs -Task <pattern>: a gate compares the tasks it is about." }
    $tasks = @(Select-TaskFile (Get-ChildItem $tasksFolder -Filter '*.json') $Task | ForEach-Object { Read-TaskFile $_.FullName })
}
if ($tasks.Count -eq 0) { throw "No task matches '$Task' in $tasksFolder." }

$defaultPasses = if ($Level -eq 'gate' -or $Level -eq 'full') { 3 } else { 1 }
$passCount = if ($Passes -gt 0) { $Passes } else { $defaultPasses }
if ($Label -and $Label -notmatch '^[A-Za-z0-9-]+$') { throw "-Label may only contain letters, digits and dashes." }
if ($Label -and -not $Run) { throw "-Label is for a run with AI (-Run); the report folder is written by -Run only." }
# evals/reports holds BIMproxy's own numbers only (ADR 0035): the report of a custom run stays in evals/results.
if ($Label -and $McpConfig) { throw "-Label is refused with -McpConfig: evals/reports holds BIMproxy's numbers only (ADR 0035). The report of this run stays in evals/results/<timestamp>/." }
# Checked before Revit starts.
$script:CustomMcp = $null
if ($McpConfig) { $script:CustomMcp = Read-McpConfig $McpConfig }

# Every model of the selected tasks needs its canary file: fail now, before Revit starts.
foreach ($model in ($tasks | ForEach-Object { $_.model } | Select-Object -Unique)) {
    try { $null = Get-ModelCanaries $model }
    catch { throw "Task validation failed: $($_.Exception.Message)" }
}

$dataRoot = if ($env:BIMPROXY_DATA_DIR) { $env:BIMPROXY_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'BIMproxy' }
$settingsPath = if ($env:BIMPROXY_SETTINGS_PATH) { $env:BIMPROXY_SETTINGS_PATH } else { Join-Path $dataRoot 'settings.json' }
$privacy = if (Test-Path $settingsPath) { ([System.IO.File]::ReadAllText($settingsPath) | ConvertFrom-Json).privacyLevel } else { 'protected' }
if ($privacy -ne 'protected') {
    throw "Evaluations run in the Protected privacy level; BIMproxy is set to '$privacy'. Change it in the BIMproxy window first."
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$resultsFolder = Join-Path $RepoRoot "evals\results\$stamp"
New-Item -ItemType Directory -Path $resultsFolder -Force | Out-Null
$devTool = Get-DevToolPath

# ---- Errors left in the model: the summary of qa_check before and after the AI ----

# Counts per rule of qa_check 'summary' (called by this script, never by the AI); $null when the call fails.
function Get-QaCounts {
    try {
        $response = Invoke-BimproxyTool 'qa_check' @{ check = 'summary' }
        $counts = @{}
        foreach ($item in @(Get-PathValue $response 'data.counts')) {
            if ($null -ne $item) { $counts[[string](Get-Prop $item 'check')] = [int](Get-Prop $item 'count') }
        }
        return $counts
    }
    catch {
        Write-Warning "qa_check summary failed: $($_.Exception.Message)"
        return $null
    }
}

function Get-NewIssues {
    param($Before, $After)
    if ($null -eq $Before -or $null -eq $After) { return $null }
    # Introduced: issues that exist after and not before, per rule (never negative). Resolved: the reverse. They never cancel.
    $byRule = [ordered]@{}
    $introduced = 0
    $resolved = 0
    foreach ($rule in ((@($Before.Keys) + @($After.Keys)) | Sort-Object -Unique)) {
        $was = if ($Before.ContainsKey($rule)) { $Before[$rule] } else { 0 }
        $now = if ($After.ContainsKey($rule)) { $After[$rule] } else { 0 }
        if ($now -ne $was) { $byRule[$rule] = $now - $was }
        if ($now -gt $was) { $introduced += $now - $was } else { $resolved += $was - $now }
    }
    return [pscustomobject]@{ Total = $introduced; Resolved = $resolved; ByRule = $byRule }
}

# Revit is held from the first task to the last, also while it is closed between two tasks (released at the end, or when
# this process ends: a hold whose process is gone is stale). A terminating error releases it too.
trap { Exit-RevitHold; break }
Enter-RevitHold

$results = New-Object System.Collections.Generic.List[object]

if (-not $Run) {
    if (@(Get-RevitProcess).Count -gt 0) { Save-AndStopRevit }
    # Validation without AI: one fresh model per model name, every check measured on the untouched model.
    foreach ($group in ($tasks | Group-Object model)) {
        & "$PSScriptRoot\start-revit.ps1" -Model $group.Name
        try {
            foreach ($t in $group.Group) {
                foreach ($check in $t.checks) {
                    $value = Measure-Check $check $t.model
                    Write-Host ("{0,-22} {1,-50} = {2}" -f $t.id, $check.description, $value)
                    $results.Add([pscustomobject]@{ Task = $t.id; Check = $check.description; Value = $value })
                }
            }
        }
        finally {
            Save-AndStopRevit
        }
    }

    $results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $resultsFolder 'validation.json') -Encoding UTF8
    Write-Host "Every check answered on the untouched models ($($results.Count) checks, $((@($tasks | ForEach-Object { $_.model } | Select-Object -Unique)).Count) models with a canary file). No AI was called."
    Exit-RevitHold
    exit 0
}

# ---- Run with AI ----

$levelName = if ($Level) { $Level } else { 'none' }
Write-Host ("Level: {0}. {1} task(s) x {2} pass(es) = {3} run(s) with AI. Tool loading: {4}." -f $levelName, $tasks.Count, $passCount, ($tasks.Count * $passCount), $ToolLoading)

if ($script:CustomMcp) {
    Write-Host ("MCP servers of this run: {0} (custom configuration, SHA-256 {1}). BIMproxy still measures: checks, qa_check and leak scan." -f ($script:CustomMcp.ServerNames -join ', '), $script:CustomMcp.Hash12)
    $bimproxyOnly = @($tasks | Where-Object { [bool](Get-Prop $_ 'approve') -or $null -ne (Get-Prop $_ 'expert') -or @(Get-Prop $_ 'folders' | Where-Object { $null -ne $_ }).Count -gt 0 })
    if ($bimproxyOnly.Count -gt 0) {
        Write-Host ("Task fields approve, expert and folders configure BIMproxy only; they do not configure the servers of this run ({0})." -f (($bimproxyOnly | ForEach-Object { $_.id }) -join ', '))
    }
}

if (@(Get-RevitProcess).Count -gt 0) { Save-AndStopRevit }

# The AI must talk to the server of this commit, not to an older copy left in the development folder.
& "$PSScriptRoot\restart-server.ps1"

$commit = (& git -C $RepoRoot rev-parse --short HEAD)
$serverExe = Join-Path $ServerDevFolder 'BIMproxy.Server.exe'
$claudeVersion = (& (Find-Claude) --version 2>&1 | Select-Object -First 1)
# The path given to -McpConfig is not written in a report (it may hold a user name): the fingerprint of the file is.
$boundParameters = ($PSBoundParameters.GetEnumerator() | ForEach-Object { if ($_.Value -is [switch]) { "-$($_.Key)" } elseif ($_.Key -eq 'McpConfig') { '-McpConfig <file>' } else { "-$($_.Key) $($_.Value)" } }) -join ' '
$script:ReportHeader = [ordered]@{
    date = Get-Date -Format 'yyyy-MM-dd'
    commit = $commit
    serverVersion = if ($script:CustomMcp) { '' } elseif (Test-Path $serverExe) { (Get-Item $serverExe).VersionInfo.ProductVersion } else { '' }
    aiModel = if ($ClaudeModel) { $ClaudeModel } else { '' }
    aiClient = [string]$claudeVersion
    privacyLevel = 'Protected'
    level = $levelName
    passes = $passCount
    toolLoading = $ToolLoading
    mcpServers = Format-McpServers $script:CustomMcp
    revit = ''
    measuredBy = if (Test-Path $serverExe) { 'BIMproxy server ' + (Get-Item $serverExe).VersionInfo.ProductVersion } else { '' }
    command = ".\scripts\eval.ps1 $boundParameters"
}

$reportFolder = $null
if ($Label) {
    $reportFolder = Join-Path $RepoRoot ("evals\reports\{0}-{1}-{2}" -f $script:ReportHeader.date, $Label, $commit)
    New-Item -ItemType Directory -Path $reportFolder -Force | Out-Null
}

function Write-Report {
    $aggregates = @(Get-TaskAggregates $results.ToArray())
    $totals = Get-RunTotals $results.ToArray()
    $h = $script:ReportHeader
    $lines = @(
        "# BIMproxy evaluation $($h.date) $stamp",
        '',
        "- Date: $($h.date)",
        "- Commit: $($h.commit)",
        "- Server version: $(if ($h.serverVersion) { $h.serverVersion } else { '-' })",
        "- AI model: $(if ($h.aiModel) { $h.aiModel } else { '(client default)' })",
        "- AI client: $($h.aiClient)",
        "- Privacy level: $($h.privacyLevel)",
        "- Level: $($h.level)",
        "- Passes: $($h.passes)",
        "- Tool loading: $($h.toolLoading)",
        "- MCP servers: $($h.mcpServers)",
        "- Revit: $(if ($h.revit) { $h.revit } else { '-' })",
        "- Measured by: $(if ($h.measuredBy) { $h.measuredBy } else { '-' })",
        "- Command: ``$($h.command)``",
        '',
        "$($totals.Passed) / $($totals.Runs) runs passed.",
        '',
        '| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Internal errors | Confirmations required | Verified steps | Failed checks |',
        '|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|'
    )
    foreach ($a in $aggregates) {
        $s = $a.Stats
        $lines += ('| {0} | {1}/{2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} | {10} | {11} | {12} | {13} | {14} | {15} | {16} | {17} |' -f $a.Task, $a.Passed, $a.Runs,
            (Format-StatCell $s.ToolCalls '0.#'), (Format-StatCell $s.Turns '0.#'), (Format-StatCell $s.FirstTurnInputTokens '0'),
            (Format-StatCell $s.InputTokens '0'), (Format-StatCell $s.OutputTokens '0'), (Format-StatCell $s.ToolResultChars '0'),
            (Format-StatCell $s.Seconds '0'), (Format-StatCell $s.CostUsd '0.00'), (Format-StatCell $s.NewIssues '0.#'), (Format-StatCell $s.ResolvedIssues '0.#'),
            (Format-StatCell $s.Leaks '0.#'), (Format-StatCell $s.Approvals '0.#'), (Format-StatCell $s.InternalErrors '0.#'), (Format-StatCell $s.ConfirmationRequired '0.#'), (Format-StatCell $s.VerifiedSteps '0.#'), ($a.Failed -join '; '))
    }
    $lines += @('', ('Totals: {0} runs, {1} successes, cost {2} USD, {3} input tokens, {4} output tokens, {5} tool calls, {6} characters of tool results.' -f
        $totals.Runs, $totals.Passed, (Format-Number $totals.CostUsd '0.00'), (Format-Number $totals.InputTokens '0'), (Format-Number $totals.OutputTokens '0'),
        (Format-Number $totals.ToolCalls '0'), (Format-Number $totals.ToolResultChars '0')))
    $json = [ordered]@{ header = $h; runs = $results.ToArray(); tasks = $aggregates; totals = $totals } | ConvertTo-Json -Depth 8
    foreach ($folder in @($resultsFolder, $reportFolder)) {
        if (-not $folder) { continue }
        [System.IO.File]::WriteAllLines((Join-Path $folder 'report.md'), [string[]]$lines, $utf8)
        [System.IO.File]::WriteAllText((Join-Path $folder 'report.json'), $json, $utf8)
    }
    return $totals.Passed
}

foreach ($t in $tasks) {
    $canaries = @(Get-ModelCanaries $t.model)
    for ($pass = 1; $pass -le $passCount; $pass++) {
        Write-Host "== $($t.id) (pass $pass of $passCount)"
        # start-revit.ps1 copies the test model again: every pass starts from a fresh working copy.
        & "$PSScriptRoot\start-revit.ps1" -Model $t.model
        try {
            if (-not $script:ReportHeader.revit) { $script:ReportHeader.revit = Get-RevitVersionOfSession }
            Enter-EvalFolders $t
            Enter-EvalExpert $t
            Enter-EvalApproval $t
            $before = @{}
            foreach ($check in $t.checks) { $before[$check.description] = Measure-Check $check $t.model }
            $qaBefore = Get-QaCounts
            $claudeRun = Invoke-Claude $t (Join-Path $resultsFolder "$($t.id)-p$pass.jsonl") $canaries
            if ($claudeRun.Model -and -not $script:ReportHeader.aiModel) { $script:ReportHeader.aiModel = $claudeRun.Model }
            $qaAfter = Get-QaCounts
            $newIssues = Get-NewIssues $qaBefore $qaAfter
            $failed = @()
            foreach ($check in $t.checks) {
                $after = Measure-Check $check $t.model
                if (Get-Prop $check 'answerNumber') {
                    # Digit groups written with a space, a no-break space, a thin space or a comma ('9 720', '9,720') count.
                    $answer = [regex]::Replace($claudeRun.Answer, '(?<=\d)[ \u00A0\u202F\u2009,](?=\d{3}(?!\d))', '')
                    $ok = $answer -match ('(^|[^0-9])' + [int]$after + '([^0-9]|$)')
                }
                else {
                    $ok = Test-Expectation $check.expect $before[$check.description] $after $t.model
                }
                if (-not $ok) { $failed += "$($check.description) (before $($before[$check.description]), after $after)" }
            }
            $failed += @(Get-LeakFailures $claudeRun.LeakIndexes)
            $failed += @(Get-RunCheckFailures $claudeRun (Get-Prop $t 'runChecks'))
            $maxNewIssues = Get-Prop $t 'maxNewIssues'
            if ($null -ne $maxNewIssues -and $null -ne $newIssues -and $newIssues.Total -gt [int]$maxNewIssues) {
                $failed += "new issues: $($newIssues.Total) > $maxNewIssues"
            }
            if ($claudeRun.TimedOut) { $failed += 'timed out' }

            # Recorded before Revit closes, so a refused close never loses the result of the task.
            $passed = Test-RunPassed $failed $false
            Write-Host ("   {0}  {1} tool calls, {2} s, first turn {3} input tokens, new issues {4}, resolved {6}, leaks {5}, internal errors {7}, confirmations {8}, verified steps {9}" -f $(if ($passed) { 'PASS' } else { 'FAIL' }), $claudeRun.ToolCalls, $claudeRun.Seconds, $claudeRun.FirstTurnInputTokens, $(if ($null -ne $newIssues) { $newIssues.Total } else { 'n/a' }), @($claudeRun.LeakIndexes).Count, $(if ($null -ne $newIssues) { $newIssues.Resolved } else { 'n/a' }), $claudeRun.InternalErrors, $claudeRun.ConfirmationRequired, $claudeRun.VerifiedSteps)
            $results.Add([pscustomobject]@{
                Task = $t.id
                Pass = $pass
                Passed = $passed
                Failed = $failed
                ToolCalls = $claudeRun.ToolCalls
                ToolResultChars = $claudeRun.ToolResultChars
                Approvals = $script:EvalApprovals
                Turns = $claudeRun.Turns
                FirstTurnInputTokens = $claudeRun.FirstTurnInputTokens
                InputTokens = $claudeRun.InputTokens
                OutputTokens = $claudeRun.OutputTokens
                CostUsd = $claudeRun.CostUsd
                Seconds = $claudeRun.Seconds
                TimedOut = $claudeRun.TimedOut
                NewIssues = $(if ($null -ne $newIssues) { $newIssues.Total } else { $null })
                ResolvedIssues = $(if ($null -ne $newIssues) { $newIssues.Resolved } else { $null })
                NewIssuesByRule = $(if ($null -ne $newIssues) { $newIssues.ByRule } else { $null })
                Leaks = @($claudeRun.LeakIndexes).Count
                LeakIndexes = @($claudeRun.LeakIndexes)
                InternalErrors = $claudeRun.InternalErrors
                ConfirmationRequired = $claudeRun.ConfirmationRequired
                VerifiedSteps = $claudeRun.VerifiedSteps
            })
            $null = Write-Report
        }
        finally {
            Exit-EvalApproval
            Exit-EvalExpert
            Exit-EvalFolders
            Save-AndStopRevit
        }
    }
}

Exit-RevitHold
$passedCount = Write-Report
Write-Host "$passedCount / $($results.Count) runs passed. Report: $resultsFolder\report.md"
if ($reportFolder) { Write-Host "Committable report: $reportFolder" }
