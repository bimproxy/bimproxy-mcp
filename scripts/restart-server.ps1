# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Rebuilds the MCP server into the stable development folder used by MCP clients, stopping running copies first.
  Revit is never touched. MCP clients restart the server on their next connection (reconnect in the client).
  Client configuration (stdio): command "dotnet", args ["%LOCALAPPDATA%\BIMproxy\dev\server\BIMproxy.Server.dll"].
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug'
)

. "$PSScriptRoot\common.ps1"

$running = @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe' OR Name = 'BIMproxy.Server.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine -like "*$ServerDevFolder*" })
foreach ($process in $running) {
    Write-Host "Stopping server process $($process.ProcessId)"
    Stop-Process -Id $process.ProcessId -Force
}

Invoke-Native dotnet @('publish', (Join-Path $RepoRoot 'src\BIMproxy.Server'), '-c', "$Configuration.R27", '-o', $ServerDevFolder, '-nologo', '-v', 'minimal')
Write-Host "Server ready: dotnet `"$ServerDevFolder\BIMproxy.Server.dll`""
