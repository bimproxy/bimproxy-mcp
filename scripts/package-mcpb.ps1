# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds the MCP Registry package: <OutDir>\bimproxy-<version>.mcpb (the server, LICENSE, NOTICE and
  packaging\mcpb\manifest.json) and <OutDir>\server.json (packaging\mcpb\server.json with the version and the .mcpb hash),
  the file "mcp-publisher publish" sends. Called by package.ps1; also runs alone on the server folder of a published zip.
.EXAMPLE
  .\scripts\package-mcpb.ps1 -ServerDir C:\tmp\bimproxy-0.4.1\server -LicenseDir C:\tmp\bimproxy-0.4.1 -Version 0.4.1 -OutDir C:\tmp\out
#>
param(
    [Parameter(Mandatory)][string]$ServerDir,
    [Parameter(Mandatory)][string]$LicenseDir,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$utf8 = New-Object System.Text.UTF8Encoding($false)

if (-not (Test-Path (Join-Path $ServerDir 'BIMproxy.Server.exe'))) { throw "BIMproxy.Server.exe not found in $ServerDir." }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

function Expand-Template([string]$Name, [hashtable]$Values) {
    $text = [System.IO.File]::ReadAllText((Join-Path $repoRoot "packaging\mcpb\$Name"))
    foreach ($key in $Values.Keys) { $text = $text.Replace("{{$key}}", $Values[$key]) }
    if ($text.Contains('{{')) { throw "packaging\mcpb\$Name has a placeholder that package-mcpb.ps1 does not fill." }
    $null = $text | ConvertFrom-Json
    return $text
}

$mcpbName = "bimproxy-$Version.mcpb"
$mcpbPath = Join-Path $OutDir $mcpbName
if (Test-Path $mcpbPath) { Remove-Item $mcpbPath -Force }

# A .mcpb is a zip with manifest.json at its root. Entries use forward slashes.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$level = [System.IO.Compression.CompressionLevel]::Optimal
$zip = [System.IO.Compression.ZipFile]::Open($mcpbPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $manifest = $zip.CreateEntry('manifest.json', $level)
    $writer = New-Object System.IO.StreamWriter($manifest.Open(), $utf8)
    try { $writer.Write((Expand-Template 'manifest.json' @{ VERSION = $Version })) } finally { $writer.Dispose() }
    foreach ($f in @('LICENSE', 'NOTICE')) {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $LicenseDir $f), $f, $level)
    }
    $serverRoot = (Resolve-Path $ServerDir).Path.TrimEnd([char]92) + [string][char]92
    foreach ($file in Get-ChildItem $ServerDir -Recurse -File) {
        $entryName = 'server/' + $file.FullName.Substring($serverRoot.Length).Replace([string][char]92, '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entryName, $level)
    }
}
finally {
    $zip.Dispose()
}

# .NET rather than Get-FileHash: its module does not always load in Windows PowerShell started from PowerShell 7.
$sha = [System.Security.Cryptography.SHA256]::Create()
$stream = [System.IO.File]::OpenRead($mcpbPath)
try { $hash = -join ($sha.ComputeHash($stream) | ForEach-Object { $_.ToString('x2') }) } finally { $stream.Dispose(); $sha.Dispose() }
[System.IO.File]::WriteAllText((Join-Path $OutDir 'server.json'), (Expand-Template 'server.json' @{ VERSION = $Version; SHA256 = $hash }), $utf8)
return $hash
