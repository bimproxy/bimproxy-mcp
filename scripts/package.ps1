# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds the package: artifacts\bimproxy-<version>-win-x64.zip, artifacts\bimproxy-<version>-setup.exe,
  artifacts\SHA256SUMS.txt and the filled install prompt (artifacts\install-prompt.md).
  The version is the VersionPrefix of Directory.Build.props (the single place of the product version) unless -Version is given.
  A failed Release build stops the script. A package of a dirty working tree, or of a version with a "dev" suffix, is
  refused unless -AllowDev is given.
.EXAMPLE
  .\scripts\package.ps1    # the install prompt links to the GitHub Release v<version>
  .\scripts\package.ps1 -AllowDev
.PARAMETER AllowDev
  Allows packaging a dirty working tree or a "dev" version (local tests only, never published).
.PARAMETER Release
  Public build: refuses to build unless LICENSE (Apache-2.0 text) and NOTICE (copyright line) are at the repository
  root, and requires Inno Setup (throws instead of skipping the setup .exe). Without it (dev builds) the zip is built and the setup is skipped with a
  warning when ISCC is missing.
#>
param(
    [string]$Version,
    [string]$BaseUrl = '',
    [switch]$Release,
    [switch]$AllowDev
)

. "$PSScriptRoot\common.ps1"

# Single source of the product version: VersionPrefix in Directory.Build.props.
if (-not $Version) {
    $propsText = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'Directory.Build.props'))
    $versionMatch = [regex]::Match($propsText, '<VersionPrefix>(\d+\.\d+\.\d+)</VersionPrefix>')
    if (-not $versionMatch.Success) { throw 'VersionPrefix not found in Directory.Build.props.' }
    $Version = $versionMatch.Groups[1].Value
}

if ($Version -notmatch '^(\d+\.\d+\.\d+)(?:-([0-9A-Za-z.-]+))?$') { throw "Invalid version '$Version' (expected 1.2.3 or 1.2.3-rc.1)." }
$prefix = $Matches[1]
$suffix = if ($Matches.Count -gt 2) { $Matches[2] } else { '' }
$versionProps = @("-p:VersionPrefix=$prefix", "-p:VersionSuffix=$suffix")

# A published package is built from a clean tree and carries no dev suffix.
if (-not $AllowDev) {
    if ($suffix -match 'dev') { throw "Refusing to package the development version '$Version'. Use -AllowDev for a local test package." }
    $dirty = & git -C $RepoRoot status --porcelain
    if ($LASTEXITCODE -ne 0) { throw 'git status failed.' }
    if ($dirty) { throw 'Refusing to package a dirty working tree (commit first). Use -AllowDev for a local test package.' }
}

$iscc = @($env:BIMPROXY_ISCC,
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

# The package ships the Apache-2.0 LICENSE and the NOTICE of the repository root (docs/adr/0026-licence-and-ownership.md).
# -Release: a public build. It refuses a missing or altered licence file and requires the setup .exe (no silent skip).
if ($Release) {
    $licensePath = Join-Path $RepoRoot 'LICENSE'
    $noticePath = Join-Path $RepoRoot 'NOTICE'
    if (-not (Test-Path $licensePath) -or -not ((Get-Content $licensePath -Raw) -match 'Apache License\s+Version 2\.0')) {
        throw 'Release build refused: LICENSE is missing or is not the Apache-2.0 text.'
    }
    if (-not (Test-Path $noticePath) -or -not ((Get-Content $noticePath -Raw) -match 'Copyright 2026 The BIMproxy Authors')) {
        throw 'Release build refused: NOTICE is missing or does not carry the copyright line.'
    }
    if (-not $iscc) { throw 'Release build refused: Inno Setup (ISCC.exe) not found. Set BIMPROXY_ISCC or install Inno Setup 6.' }
}

$artifacts = Join-Path $RepoRoot 'artifacts'
$stage = Join-Path $artifacts 'stage'
$zipName = "bimproxy-$Version-win-x64.zip"
$zipPath = Join-Path $artifacts $zipName
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

# 1. Add-in per Revit year (Release), Loader included.
foreach ($year in @('24', '25', '26', '27')) {
    $config = "Release.R$year"
    Write-Host "== Building $config"
    Invoke-Native dotnet (@('build', (Join-Path $RepoRoot 'BIMproxy.slnx'), '-c', $config, '-nologo', '-v', 'minimal') + $versionProps)
    $target = Join-Path $stage "revit\20$year"
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $output = Get-ChildItem (Join-Path $RepoRoot "src\BIMproxy.Revit\bin\$config") -Directory | Select-Object -First 1
    $loader = Get-ChildItem (Join-Path $RepoRoot "src\BIMproxy.Revit.Loader\bin\$config") -Directory | Select-Object -First 1
    Copy-Item (Join-Path $output.FullName '*') $target -Recurse -Force -Exclude 'BIMproxy.addin'
    Copy-Item (Join-Path $loader.FullName 'BIMproxy.Revit.Loader.dll') $target -Force
    # Local OCR helper of the vision tools (same for every year), in an 'ocr' subfolder like deploy.ps1.
    $ocr = Get-ChildItem (Join-Path $RepoRoot "src\BIMproxy.Ocr\bin\$config") -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($ocr) {
        New-Item -ItemType Directory -Path (Join-Path $target 'ocr') -Force | Out-Null
        Copy-Item (Join-Path $ocr.FullName '*') (Join-Path $target 'ocr') -Recurse -Force
    }
}
Copy-Item (Join-Path $RepoRoot 'packaging\BIMproxy.addin') (Join-Path $stage 'revit\BIMproxy.addin') -Force
# Documentation XML files are not needed at run time. Symbols are not shipped either (about 12 MB of the zip): the package is
# for users; the build keeps them next to the binaries for the developers.
Get-ChildItem (Join-Path $stage 'revit') -Recurse -Include '*.pdb', 'BIMproxy*.xml' | Remove-Item -Force

# 2. Server, self-contained win-x64.
Write-Host '== Publishing the server (self-contained win-x64)'
Invoke-Native dotnet (@('publish', (Join-Path $RepoRoot 'src\BIMproxy.Server'), '-c', 'Release.R27', '-r', 'win-x64', '--self-contained', 'true',
        '-o', (Join-Path $stage 'server'), '-nologo', '-v', 'minimal') + $versionProps)

Get-ChildItem (Join-Path $stage 'server') -Recurse -Include '*.pdb', 'BIMproxy*.xml' | Remove-Item -Force

# 3. Scripts and texts.
foreach ($f in @('install.ps1', 'uninstall.ps1', 'install-lib.ps1', 'README.txt')) {
    Copy-Item (Join-Path $RepoRoot "packaging\$f") $stage -Force
}
foreach ($f in @('LICENSE', 'NOTICE', 'THIRD-PARTY-NOTICES.txt')) {
    Copy-Item (Join-Path $RepoRoot $f) $stage -Force
}
[System.IO.File]::WriteAllText((Join-Path $stage 'VERSION'), "$Version`n", (New-Object System.Text.UTF8Encoding($false)))

# 4. Zip (forward-slash entries), hash.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
# Entries are written one by one so that every name uses forward slashes, whatever the PowerShell edition.
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $stageRoot = (Resolve-Path $stage).Path.TrimEnd([char]92) + [string][char]92
    foreach ($file in Get-ChildItem $stage -Recurse -File) {
        $entryName = $file.FullName.Substring($stageRoot.Length).Replace([string][char]92, '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
finally {
    $zip.Dispose()
}
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$sums = "$hash  $zipName`n"

# 5. Install prompt (English only): packaging\install-prompt.md after its first comment line.
# Default: the GitHub Release of this version, where the zip is published.
if (-not $BaseUrl) { $BaseUrl = "https://github.com/bimproxy/bimproxy-mcp/releases/download/v$Version" }
$zipUrl = ($BaseUrl.TrimEnd('/')) + '/' + $zipName
$promptSource = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'packaging\install-prompt.md'))
$text = ($promptSource -replace '(?s)^<!--.*?-->\s*', '').Trim().Replace('{{ZIP_URL}}', $zipUrl).Replace('{{SHA256}}', $hash)
if ($text.Contains('{{')) { throw 'install-prompt.md has a placeholder that package.ps1 does not fill.' }
[System.IO.File]::WriteAllText((Join-Path $artifacts 'install-prompt.md'), $text + "`n", (New-Object System.Text.UTF8Encoding($false)))

# 6. Unsigned setup .exe (Inno Setup, packaging\BIMproxy.iss): same payload as the zip. Skipped with a warning
# when ISCC is not found (BIMPROXY_ISCC, then the per-user and Program Files locations).
$setupPath = Join-Path $artifacts "bimproxy-$Version-setup.exe"
if (Test-Path $setupPath) { Remove-Item $setupPath -Force }
if ($iscc) {
    Write-Host '== Compiling the setup (Inno Setup)'
    # Size shown by Windows "Installed apps": the unpacked payload (server, add-ins), in KB, plus the few files Inno copies.
    $sizeKB = [int][Math]::Ceiling(((Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum) / 1KB)
    Invoke-Native $iscc @('/Qp', "/DAppVersion=$Version", "/DNumericVersion=$prefix.0", "/DEstimatedSizeKB=$sizeKB", "/DPayloadDir=$stage", "/DPayloadZip=$zipPath", "/DOutputDir=$artifacts", (Join-Path $RepoRoot 'packaging\BIMproxy.iss'))
    $setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $sums += "$setupHash  bimproxy-$Version-setup.exe`n"
}
else {
    Write-Warning 'Inno Setup (ISCC.exe) not found: the setup .exe is skipped. Set BIMPROXY_ISCC or install Inno Setup 6.'
}
[System.IO.File]::WriteAllText((Join-Path $artifacts 'SHA256SUMS.txt'), $sums, (New-Object System.Text.UTF8Encoding($false)))

Remove-Item $stage -Recurse -Force
$size = (Get-Item $zipPath).Length
Write-Host ("Package: {0} ({1:N1} MB)" -f $zipPath, ($size / 1MB))
Write-Host "SHA-256: $hash"
if ($iscc) {
    Write-Host ("Setup:   {0} ({1:N1} MB)" -f $setupPath, ((Get-Item $setupPath).Length / 1MB))
    Write-Host "SHA-256: $setupHash"
}
