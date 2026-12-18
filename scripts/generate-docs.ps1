# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Regenerates docs/reference/tools (README.md index + one page per toolset) and docs/reference/data-by-tool.md
  from the tool catalog. Pages of toolsets that no longer exist are removed. CI fails when a committed file is out of date.
#>
. "$PSScriptRoot\common.ps1"

Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'src\BIMproxy.Server'), '-c', 'Debug.R27', '-nologo', '-v', 'q')
$exe = Join-Path $RepoRoot 'src\BIMproxy.Server\bin\Debug.R27\net10.0-windows\BIMproxy.Server.exe'
$toolsDir = Join-Path $RepoRoot 'docs\reference\tools'
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
# Start from an empty folder so no page of a removed toolset survives; the server rewrites every page.
Get-ChildItem -Path $toolsDir -Filter '*.md' -File | Remove-Item -Force
# The server writes the files itself (UTF-8 without BOM): the console code page never matters.
Invoke-Native -FilePath $exe -Arguments @('--print-tools-markdown', $toolsDir)
Write-Host 'docs/reference/tools regenerated.'
$dataTarget = Join-Path $RepoRoot 'docs\reference\data-by-tool.md'
Invoke-Native -FilePath $exe -Arguments @('--print-data-markdown', $dataTarget)
Write-Host 'docs/reference/data-by-tool.md regenerated.'
