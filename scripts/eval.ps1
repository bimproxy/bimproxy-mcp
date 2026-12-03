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
  .\scripts\eval.ps1 -Run                  # run the 20 tasks (quota)
#>
param(
    [string]$Task = '*',
    [switch]$Run,
    [int]$TaskTimeoutSeconds = 900,
    [string]$ClaudeModel = ''
)

. "$PSScriptRoot\common.ps1"

$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8

$tasksFolder = Join-Path $RepoRoot 'evals\tasks'
$tasks = @(Get-ChildItem $tasksFolder -Filter "$Task.json" | Sort-Object Name | ForEach-Object {
    [System.IO.File]::ReadAllText($_.FullName, $utf8) | ConvertFrom-Json
})
if ($tasks.Count -eq 0) { throw "No task matches '$Task' in $tasksFolder." }

$settingsPath = Join-Path $env:LOCALAPPDATA 'BIMproxy\settings.json'
$privacy = if (Test-Path $settingsPath) { ([System.IO.File]::ReadAllText($settingsPath) | ConvertFrom-Json).privacyLevel } else { 'protected' }
if ($privacy -ne 'protected') {
    throw "Evaluations run in the Protected privacy level; BIMproxy is set to '$privacy'. Change it in the BIMproxy window first."
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$resultsFolder = Join-Path $RepoRoot "evals\results\$stamp"
New-Item -ItemType Directory -Path $resultsFolder -Force | Out-Null
$devTool = Get-DevToolPath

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
    $json = (@{ folders = $entries } | ConvertTo-Json -Depth 5 -Compress).Replace('"', '\"')
    & $devTool dev files $json | Out-Null
}

function Exit-EvalFolders {
    if ($null -ne $script:EvalPreviousFolders) {
        $json = (@{ folders = @($script:EvalPreviousFolders) } | ConvertTo-Json -Depth 5 -Compress).Replace('"', '\"')
        & $devTool dev files $json | Out-Null
        $script:EvalPreviousFolders = $null
    }
    foreach ($path in $script:EvalFolders.Values) {
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }
    $script:EvalFolders = @{}
}

# Expert mode (task field 'expert', ADR 0027): the user's switch, set through the Debug dev method for the task only and put back
# to what it was afterwards (in real life only the user changes it, in the panel; the AI has no tool for it).
$script:EvalPreviousExpert = $null

function Enter-EvalExpert {
    param($TaskDefinition)
    $wanted = Get-Prop $TaskDefinition 'expert'
    if ($null -eq $wanted) { return }
    $script:EvalPreviousExpert = (& $devTool dev expertMode '{}') -join "`n" | ConvertFrom-Json
    $json = ($wanted | ConvertTo-Json -Depth 5 -Compress).Replace('"', '\"')
    & $devTool dev expertMode $json | Out-Null
}

function Exit-EvalExpert {
    if ($null -eq $script:EvalPreviousExpert) { return }
    $previous = $script:EvalPreviousExpert
    $mode = switch ($previous.mode) { 'AskEachTime' { 'ask' } 'TrustUntilRevitCloses' { 'trust' } default { 'off' } }
    $json = (@{ mode = $mode; allowFilesAndNetwork = [bool]$previous.allowFilesAndNetwork; allowPrograms = [bool]$previous.allowPrograms } | ConvertTo-Json -Compress).Replace('"', '\"')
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

# Measures one check on the model: a number (value path) or a count of matching items.
function Measure-Check {
    param($Check)
    # A check on files written by the task: the number of files of a task folder that match a filter.
    $files = Get-Prop $Check 'files'
    if ($files) {
        $path = $script:EvalFolders[$files.folder]
        if (-not $path -or -not (Test-Path $path)) { return [double]0 }
        return [double]@(Get-ChildItem $path -Filter $files.filter -File -Recurse | Where-Object { $_.Length -gt 0 }).Count
    }
    $source = if (Get-Prop $Check 'answerNumber') { $Check.answerNumber } else { $Check }
    $response = Invoke-BimproxyTool $source.tool $source.arguments
    if (Get-Prop $source 'value') { return [double](Get-PathValue $response $source.value) }
    $items = @(Get-PathValue $response $source.items)
    $where = Get-Prop $Check 'where'
    return [double]@($items | Where-Object { Test-Where $_ $where }).Count
}

function Test-Expectation {
    param($Expect, [double]$Before, [double]$After)
    foreach ($property in $Expect.PSObject.Properties) {
        $target = [double]$property.Value
        $ok = switch ($property.Name) {
            'equals' { $After -eq $target }
            'min' { $After -ge $target }
            'max' { $After -le $target }
            'deltaEquals' { ($After - $Before) -eq $target }
            'deltaMin' { ($After - $Before) -ge $target }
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

function Invoke-Claude {
    param($TaskDefinition, [string]$Transcript)
    $server = Join-Path $ServerDevFolder 'BIMproxy.Server.exe'
    if (-not (Test-Path $server)) { throw "BIMproxy server not found at $server. Run .\scripts\deploy.ps1." }
    $config = Join-Path $resultsFolder 'mcp.json'
    $mcp = @{ mcpServers = @{ bimproxy = @{ command = $server; args = @() } } }
    [System.IO.File]::WriteAllText($config, ($mcp | ConvertTo-Json -Depth 5), $utf8)

    # An empty working folder: Claude Code reads no project file and has only BIMproxy's tools.
    $sandbox = Join-Path $resultsFolder "sandbox-$($TaskDefinition.id)"
    New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
    $arguments = @(
        '-p', '--output-format', 'stream-json', '--verbose',
        '--mcp-config', $config, '--strict-mcp-config',
        '--allowedTools', 'mcp__bimproxy',
        # Only BIMproxy and the tool search that loads its schemas: no shell, file, web or agent tool, no skill.
        '--tools', 'ToolSearch',
        '--disable-slash-commands'
    )
    if ($ClaudeModel) { $arguments += @('--model', $ClaudeModel) }

    $claude = Find-Claude
    $started = Get-Date
    Push-Location $sandbox
    try {
        $job = Start-Job -ScriptBlock {
            param($exe, $prompt, $argv, $workDir)
            # A background job starts in the user's Documents folder: Claude must run in the empty sandbox.
            Set-Location -LiteralPath $workDir
            $enc = New-Object System.Text.UTF8Encoding($false)
            [Console]::OutputEncoding = $enc
            $OutputEncoding = $enc
            $prompt | & $exe @argv 2>&1 | ForEach-Object { [string]$_ }
        } -ArgumentList $claude, $TaskDefinition.prompt, $arguments, (Get-Location).Path
        if (-not (Wait-Job $job -Timeout $TaskTimeoutSeconds)) {
            Stop-Job $job
            $lines = @(Receive-Job $job)
            $timedOut = $true
        }
        else {
            $lines = @(Receive-Job $job)
            $timedOut = $false
        }
        Remove-Job $job -Force
    }
    finally {
        Pop-Location
    }

    [System.IO.File]::WriteAllLines($Transcript, [string[]]$lines, $utf8)
    if (($lines -join "`n") -match '"error":"authentication_failed"') {
        throw "Claude Code is not logged in. Run it once in a terminal and type /login, then retry."
    }
    $toolCalls = 0
    $answer = ''
    $usage = $null
    $cost = $null
    $turns = $null
    $isError = $timedOut
    foreach ($line in $lines) {
        if (-not $line.StartsWith('{')) { continue }
        $evt = $line | ConvertFrom-Json
        $kind = Get-Prop $evt 'type'
        if ($kind -eq 'assistant') {
            $toolCalls += @(Get-PathValue $evt 'message.content' | Where-Object { (Get-Prop $_ 'type') -eq 'tool_use' }).Count
        }
        elseif ($kind -eq 'result') {
            $answer = [string](Get-Prop $evt 'result')
            $usage = Get-Prop $evt 'usage'
            $cost = Get-Prop $evt 'total_cost_usd'
            $turns = Get-Prop $evt 'num_turns'
            $isError = $isError -or [bool](Get-Prop $evt 'is_error')
        }
    }

    return [pscustomobject]@{
        Seconds = [int]((Get-Date) - $started).TotalSeconds
        TimedOut = $timedOut
        IsError = $isError
        ToolCalls = $toolCalls
        Turns = $turns
        InputTokens = [int](Get-Prop $usage 'input_tokens') + [int](Get-Prop $usage 'cache_read_input_tokens') + [int](Get-Prop $usage 'cache_creation_input_tokens')
        OutputTokens = [int](Get-Prop $usage 'output_tokens')
        CostUsd = $cost
        Answer = $answer
    }
}

function Save-AndStopRevit {
    Invoke-DevTool @('dev', 'mutateLevel', '{\"action\":\"save\"}') | Out-Null
    & "$PSScriptRoot\stop-revit.ps1"
    if ($LASTEXITCODE -ne 0) {
        # Revit sometimes refuses while it finishes the save: one more try after a short wait.
        Start-Sleep -Seconds 10
        Invoke-DevTool @('dev', 'mutateLevel', '{\"action\":\"save\"}') | Out-Null
        & "$PSScriptRoot\stop-revit.ps1"
    }
    if ($LASTEXITCODE -ne 0) { throw 'Revit could not be closed safely; close the open dialog and run again.' }
}

$results = New-Object System.Collections.Generic.List[object]
if (@(Get-RevitProcess).Count -gt 0) { Save-AndStopRevit }

if (-not $Run) {
    # Validation without AI: one fresh model per model name, every check measured on the untouched model.
    foreach ($group in ($tasks | Group-Object model)) {
        & "$PSScriptRoot\start-revit.ps1" -Model $group.Name
        try {
            foreach ($t in $group.Group) {
                foreach ($check in $t.checks) {
                    $value = Measure-Check $check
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
    Write-Host "Every check answered on the untouched models ($($results.Count) checks). No AI was called."
    exit 0
}

# The AI must talk to the server of this commit, not to an older copy left in the development folder.
& "$PSScriptRoot\restart-server.ps1"

function Write-Report {
    $passedCount = @($results | Where-Object { $_.Passed }).Count
    $version = (& git -C $RepoRoot rev-parse --short HEAD)
    $lines = @(
        "# BIMproxy evaluation $stamp",
        '',
        "Commit $version, privacy level Protected, $passedCount / $($results.Count) tasks passed.",
        '',
        '| Task | Result | Tool calls | Turns | Input tokens | Output tokens | Seconds | Failed checks |',
        '|---|---|---|---|---|---|---|---|'
    )
    foreach ($r in $results) {
        $lines += ('| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} |' -f $r.Task, $(if ($r.Passed) { 'pass' } else { 'FAIL' }), $r.ToolCalls, $r.Turns, $r.InputTokens, $r.OutputTokens, $r.Seconds, (($r.Failed + $(if ($r.TimedOut) { 'timed out' } else { @() })) -join '; '))
    }
    $totalCalls = ($results | Measure-Object ToolCalls -Sum).Sum
    $totalIn = ($results | Measure-Object InputTokens -Sum).Sum
    $totalOut = ($results | Measure-Object OutputTokens -Sum).Sum
    $lines += @('', "Total: $totalCalls tool calls, $totalIn input tokens, $totalOut output tokens.")
    [System.IO.File]::WriteAllLines((Join-Path $resultsFolder 'report.md'), [string[]]$lines, $utf8)
    $results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $resultsFolder 'report.json') -Encoding UTF8
    return $passedCount
}

foreach ($t in $tasks) {
    Write-Host "== $($t.id)"
    & "$PSScriptRoot\start-revit.ps1" -Model $t.model
    try {
        Enter-EvalFolders $t
        Enter-EvalExpert $t
        $before = @{}
        foreach ($check in $t.checks) { $before[$check.description] = Measure-Check $check }
        $claudeRun = Invoke-Claude $t (Join-Path $resultsFolder "$($t.id).jsonl")
        $failed = @()
        foreach ($check in $t.checks) {
            $after = Measure-Check $check
            if (Get-Prop $check 'answerNumber') {
                $ok = $claudeRun.Answer -match ('(^|[^0-9])' + [int]$after + '([^0-9]|$)')
            }
            else {
                $ok = Test-Expectation $check.expect $before[$check.description] $after
            }
            if (-not $ok) { $failed += "$($check.description) (before $($before[$check.description]), after $after)" }
        }

        # Recorded before Revit closes, so a refused close never loses the result of the task.
        $passed = ($failed.Count -eq 0) -and -not $claudeRun.TimedOut
        Write-Host ("   {0}  {1} tool calls, {2} s" -f $(if ($passed) { 'PASS' } else { 'FAIL' }), $claudeRun.ToolCalls, $claudeRun.Seconds)
        $results.Add([pscustomobject]@{
            Task = $t.id
            Passed = $passed
            Failed = $failed
            ToolCalls = $claudeRun.ToolCalls
            Turns = $claudeRun.Turns
            InputTokens = $claudeRun.InputTokens
            OutputTokens = $claudeRun.OutputTokens
            CostUsd = $claudeRun.CostUsd
            Seconds = $claudeRun.Seconds
            TimedOut = $claudeRun.TimedOut
        })
        $null = Write-Report
    }
    finally {
        Exit-EvalExpert
        Exit-EvalFolders
        Save-AndStopRevit
    }
}

$passedCount = Write-Report
Write-Host "$passedCount / $($results.Count) passed. Report: $resultsFolder\report.md"
