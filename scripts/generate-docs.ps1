# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Regenerates docs/tools.md and docs/data-by-tool.md from the tool catalog. CI fails when the committed file is out of date.
#>
. "$PSScriptRoot\common.ps1"

Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'src\BIMproxy.Server'), '-c', 'Debug.R27', '-nologo', '-v', 'q')
$exe = Join-Path $RepoRoot 'src\BIMproxy.Server\bin\Debug.R27\net10.0-windows\BIMproxy.Server.exe'
$target = Join-Path $RepoRoot 'docs\tools.md'
# The server writes the file itself (UTF-8 without BOM): the console code page never matters.
Invoke-Native -FilePath $exe -Arguments @('--print-tools-markdown', $target)
Write-Host 'docs/tools.md regenerated.'
$dataTarget = Join-Path $RepoRoot 'docs\data-by-tool.md'
Invoke-Native -FilePath $exe -Arguments @('--print-data-markdown', $dataTarget)
Write-Host 'docs/data-by-tool.md regenerated.'
