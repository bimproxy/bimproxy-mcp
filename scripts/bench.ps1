# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Runs the BIMproxy BenchmarkDotNet suite in Release mode and writes results under BenchmarkDotNet.Artifacts/.
.EXAMPLE
  .\scripts\bench.ps1
  .\scripts\bench.ps1 -Filter *FrameCodec*
#>
param(
    [string]$Filter = '*',
    [string[]]$ExtraArgs = @()
)

. "$PSScriptRoot\common.ps1"

$project = Join-Path $RepoRoot 'benchmarks\BIMproxy.Benchmarks\BIMproxy.Benchmarks.csproj'
$artifacts = Join-Path $RepoRoot 'BenchmarkDotNet.Artifacts'

Write-Host '== Running BIMproxy benchmarks (Release.R27)'
$argsList = @(
    'run',
    '--project', $project,
    '-c', 'Release.R27',
    '--',
    '--filter', $Filter,
    '--artifacts', $artifacts
) + $ExtraArgs

Invoke-Native dotnet $argsList
