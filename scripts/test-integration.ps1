# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Runs the Revit integration tests on several Revit 2027 instances at once.
  Builds and deploys once, starts the instances one after the other, splits the tests between them by their measured
  duration (tests/BIMproxy.Revit.IntegrationTests/integration-timings.json, updated after each run), runs one
  dotnet test per instance and prints one summary. Each instance has its own working copy of the model, output folder
  and fresh BIMproxy data folder (BIMPROXY_DATA_DIR: settings, alias tables, audit journal, sessions, logs). Closes
  only the Revit instances it started (never forced: a refusal leaves it open) and removes the add-in only if there was
  none before.
.EXAMPLE
  .\scripts\test-integration.ps1 -Instances 4
  .\scripts\test-integration.ps1 -Instances 2 -Filter 'LeakInventory*', 'Walls*.Wall_*'
#>
param(
    [ValidateRange(1, 16)][int]$Instances = 6,
    [string]$Model = 'BIMproxy-Test-Building.rvt',
    # Wildcards on Class.Method (without namespace); a test runs when it matches one of them.
    [string[]]$Filter = @(),
    # Settings file copied for every instance; without it each instance starts from the BIMproxy defaults.
    [string]$Settings = '',
    # Delay before the next instance starts, unless the previous one is ready sooner.
    [int]$StaggerSeconds = 30,
    [int]$StartTimeoutSeconds = 600,
    [switch]$NoBuild,
    [switch]$NoDeploy
)

. "$PSScriptRoot\common.ps1"

$config = 'Debug.R27'
$TestNamespace = 'BIMproxy.Revit.IntegrationTests'
$project = Join-Path $RepoRoot 'tests\BIMproxy.Revit.IntegrationTests'
$testExe = Join-Path $project "bin\$config\net10.0-windows\BIMproxy.Revit.IntegrationTests.exe"
$timingsPath = Join-Path $project 'integration-timings.json'
$runFolder = Join-Path ([IO.Path]::GetTempPath()) ('bimproxy-integration\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$invariant = [Globalization.CultureInfo]::InvariantCulture
$pinVariables = @('BIMPROXY_INTEGRATION', 'BIMPROXY_REVIT_PID', 'BIMPROXY_TEST_OUTPUT', 'BIMPROXY_DATA_DIR',
    'BIMPROXY_SETTINGS_PATH', 'BIMPROXY_SESSIONS_DIR', 'BIMPROXY_LOG_DIR')
$savedEnvironment = @{}
foreach ($name in $pinVariables) { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }

if ($Settings -and -not (Test-Path $Settings)) {
    throw "Settings file not found: $Settings"
}

function Read-Timings {
    $timings = @{}
    if (Test-Path $timingsPath) {
        foreach ($entry in (Get-Content $timingsPath -Raw | ConvertFrom-Json).PSObject.Properties) {
            $timings[$entry.Name] = [double]$entry.Value
        }
    }
    return $timings
}

function Write-Timings([hashtable]$Timings) {
    [string[]]$keys = @($Timings.Keys)
    [Array]::Sort($keys, [StringComparer]::Ordinal)
    $lines = @($keys | ForEach-Object { '  "{0}": {1}' -f $_, $Timings[$_].ToString('0.0', $invariant) })
    $json = if ($lines.Count -eq 0) { "{}`n" } else { "{`n" + ($lines -join ",`n") + "`n}`n" }
    [IO.File]::WriteAllText($timingsPath, $json, (New-Object Text.UTF8Encoding $false))
}

# Splits the tests into one list of --filter-method values per instance (longest first onto the least loaded).
# A class stays whole unless it is long enough to unbalance the split or only some of its tests are selected.
function Split-Tests([string[]]$Selected, [string[]]$All, [hashtable]$Timings, [int]$Count) {
    $known = @($Timings.Values | Sort-Object)
    $default = if ($known.Count -gt 0) { $known[[int][Math]::Floor($known.Count / 2)] } else { 10.0 }
    $seconds = @{}
    foreach ($test in $Selected) { $seconds[$test] = if ($Timings.ContainsKey($test)) { $Timings[$test] } else { $default } }
    $total = ($Selected | ForEach-Object { $seconds[$_] } | Measure-Object -Sum).Sum
    $target = $total / $Count

    $units = New-Object System.Collections.Generic.List[object]
    foreach ($class in ($Selected | Group-Object { $_.Split('.')[0] })) {
        $cost = ($class.Group | ForEach-Object { $seconds[$_] } | Measure-Object -Sum).Sum
        $whole = @($All | Where-Object { $_.Split('.')[0] -eq $class.Name }).Count -eq $class.Count
        if ($whole -and ($class.Count -eq 1 -or $cost -le $target / 2)) {
            $units.Add([pscustomobject]@{ Filter = "$TestNamespace.$($class.Name).*"; Seconds = $cost })
        }
        else {
            foreach ($test in $class.Group) { $units.Add([pscustomobject]@{ Filter = "$TestNamespace.$test"; Seconds = $seconds[$test] }) }
        }
    }

    $bins = @(1..([Math]::Min($Count, $units.Count)) | ForEach-Object {
            [pscustomobject]@{ Index = $_; Seconds = 0.0; Filters = (New-Object System.Collections.Generic.List[string]) }
        })
    foreach ($unit in ($units | Sort-Object -Property @{ Expression = 'Seconds'; Descending = $true }, 'Filter')) {
        $bin = $bins | Sort-Object Seconds, Index | Select-Object -First 1
        $bin.Filters.Add($unit.Filter)
        $bin.Seconds += $unit.Seconds
    }
    return $bins
}

function ConvertTo-ArgumentLine([string[]]$Arguments) {
    return ($Arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
}

# The add-in publishes its session in the data folder of its instance: the dev tool looks there.
function Use-Instance($Instance) {
    $env:BIMPROXY_REVIT_PID = [string]$Instance.Pid
    $env:BIMPROXY_DATA_DIR = $Instance.DataRoot
}

function Wait-RevitReady($Instance, [int]$Seconds) {
    Use-Instance $Instance
    return (Invoke-DevTool @('wait-ready', "$Seconds")) -eq 0
}

function Start-TestRun($Instance) {
    $arguments = @('test', '--project', $project, '-c', $config, '--no-build', '--results-directory', $Instance.Results,
        '--report-xunit-xml', '--report-xunit-xml-filename', 'results.xml')
    foreach ($filter in $Instance.Filters) { $arguments += @('--filter-method', $filter) }
    $env:BIMPROXY_INTEGRATION = '1'
    $env:BIMPROXY_TEST_OUTPUT = $Instance.Output
    Use-Instance $Instance
    $process = Start-Process -FilePath 'dotnet' -ArgumentList (ConvertTo-ArgumentLine $arguments) -NoNewWindow -PassThru `
        -RedirectStandardOutput (Join-Path $Instance.Folder 'console.log') -RedirectStandardError (Join-Path $Instance.Folder 'console-error.log')
    # Reading the handle now keeps the exit code readable after the process ends.
    $null = $process.Handle
    return $process
}

function Read-Results($Instance) {
    $file = Join-Path $Instance.Results 'results.xml'
    if (-not (Test-Path $file)) { return $null }
    [xml]$xml = Get-Content $file -Raw -Encoding UTF8
    return @($xml.SelectNodes('//test') | ForEach-Object {
            $message = $_.SelectSingleNode('failure/message')
            [pscustomobject]@{
                Name    = ($_.type.Split('.')[-1] + '.' + $_.method)
                Display = $_.name -replace ('^' + [regex]::Escape($TestNamespace) + '\.'), ''
                Result  = $_.result
                Seconds = if ($_.time) { [double]::Parse($_.time, $invariant) } else { 0.0 }
                Message = if ($message) { ($message.InnerText -split "`n")[0].Trim() } else { '' }
            }
        })
}

$instancesStarted = New-Object System.Collections.Generic.List[object]
$addinDeployedHere = $false
$exitCode = 0
Enter-RevitHold
try {
    # Set in the shell, these would win over the data folder of each instance.
    $env:BIMPROXY_SETTINGS_PATH = $null
    $env:BIMPROXY_SESSIONS_DIR = $null
    $env:BIMPROXY_LOG_DIR = $null
    if (-not $NoBuild) {
        Invoke-Native dotnet @('build', $project, '-c', $config, '-nologo', '-v', 'minimal')
        Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'tests\BIMproxy.DevTool'), '-c', $config, '-nologo', '-v', 'q')
    }
    if (-not $NoDeploy) {
        $hadAddin = (Test-Path $AddinFolder) -or (Test-Path (Join-Path $AddinsRoot 'BIMproxy.addin'))
        & "$PSScriptRoot\deploy.ps1"
        $addinDeployedHere = -not $hadAddin
    }

    $listed = @(((& $testExe -list methods/json) -join "`n") | ConvertFrom-Json | ForEach-Object { $_ })
    if ($LASTEXITCODE -ne 0 -or $listed.Count -eq 0) { throw "Could not list the tests of $testExe." }
    [string[]]$allTests = @($listed | ForEach-Object { $_.Substring($TestNamespace.Length + 1) })
    # powershell -File passes an array as one comma-separated string.
    [string[]]$patterns = @($Filter | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    [string[]]$selected = @(if ($patterns.Count -gt 0) {
        $allTests | Where-Object { $test = $_; @($patterns | Where-Object { $test -like $_ }).Count -gt 0 }
    }
    else { $allTests })
    if ($selected.Count -eq 0) { throw "No test matches $($Filter -join ', ')." }

    $timings = Read-Timings
    $plan = @(Split-Tests $selected $allTests $timings $Instances)
    New-Item -ItemType Directory -Path $runFolder -Force | Out-Null
    Write-Host "== $($selected.Count) tests on $($plan.Count) Revit instance(s); results in $runFolder"
    $instancesPlanned = @(foreach ($bin in $plan) {
        $folder = Join-Path $runFolder "instance-$($bin.Index)"
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        $dataRoot = Join-Path $folder 'data'
        New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
        # Tests set what they need and count on limits of 50 and 500; approval in Revit (on for a new install) is off unless a test turns it on.
        if ($Settings) { Copy-Item $Settings (Join-Path $dataRoot 'settings.json') }
        else { Set-Content -LiteralPath (Join-Path $dataRoot 'settings.json') -Value '{ "approvalMode": { "enabled": false }, "thresholds": { "maxDeleteWithoutConfirm": 50, "maxModifyWithoutConfirm": 500 } }' -Encoding ASCII }
        Write-Host ("   instance {0}: {1} filter(s), about {2:0} s" -f $bin.Index, $bin.Filters.Count, $bin.Seconds)
        [pscustomobject]@{
            Index = $bin.Index; Filters = $bin.Filters; Folder = $folder; DataRoot = $dataRoot
            Output = (Join-Path $folder 'output'); Results = (Join-Path $folder 'results'); Pid = 0; Process = $null
        }
    })

    # Revit takes BIMPROXY_DATA_DIR from the environment it starts with: each instance gets its own.
    foreach ($instance in $instancesPlanned) {
        $env:BIMPROXY_DATA_DIR = $instance.DataRoot
        $instance.Pid = [int](& "$PSScriptRoot\start-revit.ps1" -Model $Model -Instance $instance.Index -NoWait)
        $instancesStarted.Add($instance)
        if ($instance.Index -lt $instancesPlanned.Count) {
            $null = Wait-RevitReady $instance $StaggerSeconds
        }
    }

    # Each instance starts its tests as soon as it is ready.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    foreach ($instance in $instancesStarted) {
        if (-not (Wait-RevitReady $instance $StartTimeoutSeconds)) {
            throw "BIMproxy did not become ready in Revit $($instance.Pid) (a dialog may be open, e.g. the add-in security prompt)."
        }
        Write-Host "== Instance $($instance.Index) (Revit $($instance.Pid)): tests started"
        $instance.Process = Start-TestRun $instance
    }
    foreach ($instance in $instancesStarted) {
        $instance.Process.WaitForExit()
        Write-Host ("== Instance {0} done after {1:0} s (exit code {2})" -f $instance.Index, $clock.Elapsed.TotalSeconds, $instance.Process.ExitCode)
    }

    $tests = New-Object System.Collections.Generic.List[object]
    $broken = New-Object System.Collections.Generic.List[string]
    foreach ($instance in $instancesStarted) {
        $results = Read-Results $instance
        if ($null -eq $results) {
            $broken.Add("instance $($instance.Index): no results (exit code $($instance.Process.ExitCode)), see $(Join-Path $instance.Folder 'console.log')")
            continue
        }
        $results | ForEach-Object { $tests.Add($_) }
    }

    # Timings: every test that ran, summed over its cases; tests that no longer exist are dropped.
    foreach ($group in ($tests | Where-Object { $_.Result -in 'Pass', 'Fail' } | Group-Object Name)) {
        $timings[$group.Name] = [Math]::Round(($group.Group | Measure-Object -Property Seconds -Sum).Sum, 1)
    }
    foreach ($name in @($timings.Keys | Where-Object { $_ -notin $allTests })) { $timings.Remove($name) }
    Write-Timings $timings

    $failed = @($tests | Where-Object { $_.Result -eq 'Fail' })
    Write-Host ''
    Write-Host ("== Total {0}, passed {1}, failed {2}, skipped {3} in {4:0} s" -f $tests.Count,
        @($tests | Where-Object { $_.Result -eq 'Pass' }).Count, $failed.Count,
        @($tests | Where-Object { $_.Result -in 'Skip', 'NotRun' }).Count, $clock.Elapsed.TotalSeconds)
    foreach ($test in $failed) { Write-Host "   FAILED $($test.Display): $($test.Message)" }
    foreach ($line in $broken) { Write-Host "   BROKEN $line" }
    if ($failed.Count -gt 0 -or $broken.Count -gt 0) { $exitCode = 1 }
}
finally {
    foreach ($instance in $instancesStarted) {
        if ($instance.Process -and -not $instance.Process.HasExited) {
            Write-Warning "Tests of instance $($instance.Index) still running: Revit $($instance.Pid) is left open."
            continue
        }
        Use-Instance $instance
        & "$PSScriptRoot\stop-revit.ps1" -ProcessId $instance.Pid
        if ($LASTEXITCODE -eq 3) { Write-Warning "Revit $($instance.Pid) was not closed (see above)." }
        if ($LASTEXITCODE -eq 4) { $exitCode = 1 }
    }
    foreach ($name in $pinVariables) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    if ($addinDeployedHere) {
        if (@(Get-RevitProcess).Count -eq 0) {
            Remove-Item $AddinFolder -Recurse -Force
            Remove-Item (Join-Path $AddinsRoot 'BIMproxy.addin') -Force
            Write-Host 'Removed the add-in deployed by this run.'
        }
        else {
            Write-Warning "Revit is still running: the add-in deployed by this run stays in $AddinFolder."
        }
    }
    Exit-RevitHold
}
exit $exitCode
