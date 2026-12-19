# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds the package: artifacts\bimproxy-<version>-win-x64.zip, artifacts\bimproxy-<version>-setup.exe,
  artifacts\SHA256SUMS.txt, the filled install prompt (artifacts\install-prompt.md), the one-command installer
  (artifacts\get.ps1) and the MCP Registry package (artifacts\bimproxy-<version>.mcpb, artifacts\server.json).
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
.PARAMETER Phase
  All (default): the whole package in one run, unsigned (local builds).
  The signed release (.github/workflows/release.yml) runs the same steps in three parts, with code signing in between:
  - Stage: builds the payload into artifacts\stage and the setup-only scripts into artifacts\setup-files, then stops.
  - Uninstaller: writes the unsigned uninstaller of this version into artifacts\uninstaller (Inno Setup aborts on
    purpose: "signature needed"), then stops.
  - Package: from the (signed) artifacts\stage, artifacts\setup-files and -SignedUninstallerDir, builds the zip, the
    install prompt, the setup .exe and SHA256SUMS.txt, without building again.
.PARAMETER SignedUninstallerDir
  Folder with the signed uninstaller written by the Uninstaller phase. The setup then embeds it (SignedUninstaller=yes).
#>
param(
    [string]$Version,
    [string]$BaseUrl = '',
    [switch]$Release,
    [switch]$AllowDev,
    [ValidateSet('All', 'Stage', 'Uninstaller', 'Package')][string]$Phase = 'All',
    [string]$SignedUninstallerDir = ''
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

if ($Phase -in @('Uninstaller', 'Package') -or $SignedUninstallerDir) {
    if (-not $iscc) { throw "Phase $Phase needs Inno Setup (ISCC.exe). Set BIMPROXY_ISCC or install Inno Setup 6." }
}

$artifacts = Join-Path $RepoRoot 'artifacts'
$stage = Join-Path $artifacts 'stage'
# Scripts the setup installs but the zip does not carry (signed with the payload in a release build).
$setupFiles = Join-Path $artifacts 'setup-files'
$zipName = "bimproxy-$Version-win-x64.zip"
$zipPath = Join-Path $artifacts $zipName
$numericVersion = "$prefix.0"

# Uninstaller phase: Inno Setup writes the unsigned uninstaller of this setup script and version into the folder, then
# stops with "signature needed". The release workflow signs that file; the Package phase embeds it.
if ($Phase -eq 'Uninstaller') {
    if (-not (Test-Path $stage)) { throw 'artifacts\stage not found: run the Stage phase first.' }
    if (-not (Test-Path $setupFiles)) { throw 'artifacts\setup-files not found: run the Stage phase first.' }
    $uninstallerDir = Join-Path $artifacts 'uninstaller'
    $probeDir = Join-Path $artifacts 'uninstaller-probe'
    foreach ($dir in @($uninstallerDir, $probeDir)) {
        if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    # The payload zip does not change the uninstaller: a placeholder is enough for this compile.
    $probeZip = Join-Path $probeDir 'payload.zip'
    [System.IO.File]::WriteAllBytes($probeZip, [byte[]]@(0))
    # The compile fails on purpose: its exit code and error output are expected, only the written file matters.
    $ErrorActionPreference = 'Continue'
    $output = & $iscc @('/Qp', "/DAppVersion=$Version", "/DNumericVersion=$numericVersion", "/DPayloadDir=$stage", "/DPayloadZip=$probeZip",
        "/DSetupFilesDir=$setupFiles", "/DOutputDir=$probeDir", "/DSignedUninstallerDir=$uninstallerDir", (Join-Path $RepoRoot 'packaging\BIMproxy.iss')) 2>&1
    $isccExit = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $written = @(Get-ChildItem $uninstallerDir -File -Filter 'uninst-*')
    if ($isccExit -eq 0 -or $written.Count -ne 1) {
        $output | Out-Host
        throw "Expected Inno Setup to stop for the signature and leave one unsigned uninstaller in $uninstallerDir (exit code $isccExit, $($written.Count) file(s))."
    }
    # The expected failure must not reach the caller (a CI step fails on the last native exit code).
    $global:LASTEXITCODE = 0
    Remove-Item $probeDir -Recurse -Force
    Write-Host "Unsigned uninstaller: $($written[0].FullName)"
    return
}

if ($Phase -eq 'Package') {
    if (-not (Test-Path $stage)) { throw 'artifacts\stage not found: run the Stage phase first.' }
    if (-not (Test-Path $setupFiles)) { throw 'artifacts\setup-files not found: run the Stage phase first.' }
}
else {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    if (Test-Path $setupFiles) { Remove-Item $setupFiles -Recurse -Force }
    New-Item -ItemType Directory -Path $setupFiles -Force | Out-Null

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
    foreach ($f in @('LICENSE', 'NOTICE')) {
        Copy-Item (Join-Path $RepoRoot $f) $stage -Force
    }
    [System.IO.File]::WriteAllText((Join-Path $stage 'VERSION'), "$Version`n", (New-Object System.Text.UTF8Encoding($false)))
    Copy-Item (Join-Path $RepoRoot 'packaging\restart-claude.ps1') $setupFiles -Force
    Copy-Item (Join-Path $RepoRoot 'packaging\restart-apps.ps1') $setupFiles -Force

    if ($Phase -eq 'Stage') {
        Write-Host "Stage: $stage"
        Write-Host "Setup files: $setupFiles"
        return
    }
}

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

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

# 6. Setup .exe (Inno Setup, packaging\BIMproxy.iss): same payload as the zip. Skipped with a warning
# when ISCC is not found (BIMPROXY_ISCC, then the per-user and Program Files locations).
$setupPath = Join-Path $artifacts "bimproxy-$Version-setup.exe"
if (Test-Path $setupPath) { Remove-Item $setupPath -Force }
if ($iscc) {
    Write-Host '== Compiling the setup (Inno Setup)'
    # Size shown by Windows "Installed apps": the unpacked payload (server, add-ins), in KB, plus the few files Inno copies.
    $sizeKB = [int][Math]::Ceiling(((Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum) / 1KB)
    $isccArgs = @('/Qp', "/DAppVersion=$Version", "/DNumericVersion=$numericVersion", "/DEstimatedSizeKB=$sizeKB", "/DPayloadDir=$stage", "/DPayloadZip=$zipPath",
        "/DSetupFilesDir=$setupFiles", "/DOutputDir=$artifacts")
    if ($SignedUninstallerDir) { $isccArgs += "/DSignedUninstallerDir=$((Resolve-Path $SignedUninstallerDir).Path)" }
    Invoke-Native $iscc ($isccArgs + @((Join-Path $RepoRoot 'packaging\BIMproxy.iss')))
    $setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $sums += "$setupHash  bimproxy-$Version-setup.exe`n"
}
else {
    Write-Warning 'Inno Setup (ISCC.exe) not found: the setup .exe is skipped. Set BIMPROXY_ISCC or install Inno Setup 6.'
}
# 7. One-command installer (packaging\get.ps1), published next to the zip: it installs the release it comes with.
$getSource = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'packaging\get.ps1'))
if (-not $getSource.Contains("'{{VERSION}}'")) { throw 'get.ps1 has no {{VERSION}} placeholder.' }
$getPath = Join-Path $artifacts 'get.ps1'
[System.IO.File]::WriteAllText($getPath, $getSource.Replace("'{{VERSION}}'", "'$Version'"), (New-Object System.Text.UTF8Encoding($false)))
$getHash = (Get-FileHash $getPath -Algorithm SHA256).Hash.ToLowerInvariant()
$sums += "$getHash  get.ps1`n"
# 8. MCP Registry package (scripts\package-mcpb.ps1): bimproxy-<version>.mcpb, published with the release, and the
# server.json that "mcp-publisher publish" sends (not a release file).
$mcpbHash = & (Join-Path $PSScriptRoot 'package-mcpb.ps1') -ServerDir (Join-Path $stage 'server') -LicenseDir $stage -Version $Version -OutDir $artifacts
$sums += "$mcpbHash  bimproxy-$Version.mcpb`n"
[System.IO.File]::WriteAllText((Join-Path $artifacts 'SHA256SUMS.txt'), $sums, (New-Object System.Text.UTF8Encoding($false)))

Remove-Item $stage, $setupFiles -Recurse -Force
$size = (Get-Item $zipPath).Length
Write-Host ("Package: {0} ({1:N1} MB)" -f $zipPath, ($size / 1MB))
Write-Host "SHA-256: $hash"
if ($iscc) {
    Write-Host ("Setup:   {0} ({1:N1} MB)" -f $setupPath, ((Get-Item $setupPath).Length / 1MB))
    Write-Host "SHA-256: $setupHash"
}
Write-Host "get.ps1: $getPath"
Write-Host "SHA-256: $getHash"
