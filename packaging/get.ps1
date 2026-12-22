# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Downloads, checks and installs BIMproxy in one command. Telecharge, verifie et installe BIMproxy en une commande.
.DESCRIPTION
  Run it with: irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1 | iex
  It is a release asset, so what runs is the copy published with a release, never the repository's current file.
  1. Refuses inside a packaged app (exit 4) and when Windows Smart App Control is on (exit 6), like install.ps1.
  2. Downloads the release zip and SHA256SUMS.txt into a new temp folder (Invoke-WebRequest sets no Internet mark).
  3. Checks the zip's SHA-256 against SHA256SUMS.txt and stops on any difference (exit 7, nothing installed).
  4. Unblocks and extracts the zip, then runs install.ps1, which connects every AI assistant it finds.
  5. Deletes the temp folder. The exit code is install.ps1's (see install.ps1), or 7 for a download or check failure.
  The release is the one this file was published with ({{VERSION}} is filled by package.ps1); a copy where it is not
  filled asks GitHub for the latest release. The update notice stays off unless -UpdateNotice on is given (a previous
  choice is kept). With parameters: & ([scriptblock]::Create((irm <url>))) -UpdateNotice on
.PARAMETER Client
  Passed to install.ps1 -Client. Default: all (every assistant found on this PC).
.PARAMETER UpdateNotice
  Passed to install.ps1 -UpdateNotice (on or off). Omitted: the previous choice is kept; never chosen means off.
.PARAMETER Version
  The version to install (for example 0.4.0). Default: the release this file comes from.
.PARAMETER ContinueWithSmartAppControl
  TEST ONLY: installs even when Smart App Control is on; passed to install.ps1, which shows the warning.
.PARAMETER BaseUrl
  TEST ONLY: a folder (or URL) that holds the zip and SHA256SUMS.txt, instead of the GitHub release.
.PARAMETER InstallArguments
  TEST ONLY: extra arguments for install.ps1 (sandbox roots), separated by spaces (paths without spaces).
.PARAMETER SimulatePackaged
  TEST ONLY: behaves as if the script ran inside a package container.
.PARAMETER SmartAppControlState
  TEST ONLY: replaces the Smart App Control registry read with 'on', 'evaluation', 'off' or 'absent'.
#>
[CmdletBinding()]
param(
    [string[]]$Client = @('all'),
    [ValidateSet('', 'on', 'off')][string]$UpdateNotice = '',
    [string]$Version = '{{VERSION}}',
    [switch]$ContinueWithSmartAppControl,
    [string]$BaseUrl = '',
    [string]$InstallArguments = '',
    [switch]$SimulatePackaged,
    [ValidateSet('', 'on', 'evaluation', 'off', 'absent')][string]$SmartAppControlState = ''
)

function Invoke-BimproxyGet {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    $repository = 'https://github.com/bimproxy/bimproxy-mcp'

    # 1. Same refusals as install.ps1, before anything is downloaded.
    # Refused only in a package whose writes Windows redirects (packaged Claude Desktop). A package that turns write
    # virtualization off (Microsoft Store PowerShell) installs for real. Same rule as Test-InPackageContainer.
    $packaged = $SimulatePackaged
    if (-not $packaged) {
        if (-not ('BimproxyPackageInfo' -as [type])) {
            Add-Type -TypeDefinition 'using System; using System.Text; using System.Runtime.InteropServices; public static class BimproxyPackageInfo { [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref int length, StringBuilder name); [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetCurrentPackagePath(ref int length, StringBuilder path); }'
        }
        $length = 512
        if ([BimproxyPackageInfo]::GetCurrentPackageFullName([ref]$length, (New-Object System.Text.StringBuilder 512)) -ne 15700) {
            $packaged = $true
            try {
                $length = 1024
                $path = New-Object System.Text.StringBuilder 1024
                if ([BimproxyPackageInfo]::GetCurrentPackagePath([ref]$length, $path) -eq 0) {
                    [xml]$manifest = [System.IO.File]::ReadAllText((Join-Path $path.ToString() 'AppxManifest.xml'))
                    $ns = New-Object System.Xml.XmlNamespaceManager $manifest.NameTable
                    $ns.AddNamespace('d6', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10/6')
                    $files = $manifest.SelectSingleNode('//d6:FileSystemWriteVirtualization', $ns)
                    $registry = $manifest.SelectSingleNode('//d6:RegistryWriteVirtualization', $ns)
                    $packaged = -not ($files -and $registry -and $files.InnerText.Trim() -eq 'disabled' -and $registry.InnerText.Trim() -eq 'disabled')
                }
            }
            catch { $packaged = $true }
        }
    }
    if ($packaged) {
        Write-Host 'This script runs inside a packaged app (Claude Desktop): files would go to a private copy of your user folders, not a real install. Nothing was changed. Run the setup (.exe), or this script from a normal Windows PowerShell window. / Ce script s''execute dans une application empaquetee (Claude Desktop) : les fichiers iraient dans une copie privee de vos dossiers. Rien n''a ete modifie. Lancez l''installeur (.exe), ou ce script depuis une fenetre Windows PowerShell normale.'
        return 4
    }
    $sac = $SmartAppControlState
    if (-not $sac) {
        try {
            $value = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -Name 'VerifiedAndReputablePolicyState' -ErrorAction Stop).VerifiedAndReputablePolicyState
            $sac = switch ([int]$value) { 1 { 'on' } 2 { 'evaluation' } 0 { 'off' } default { 'absent' } }
        }
        catch { $sac = 'absent' }
    }
    # With -ContinueWithSmartAppControl, install.ps1 shows the warning: said once.
    if (($sac -eq 'on') -and -not $ContinueWithSmartAppControl) {
        Write-Host 'Smart App Control is on in Windows. It blocks programs that are not code-signed, and this version of BIMproxy is not code-signed yet, so it cannot run on this PC. Nothing was changed. Options: wait for a signed version of BIMproxy, or turn Smart App Control off in Windows Security (App and browser control > Smart App Control settings). Turning it off lowers a Windows protection: it is your choice. / Smart App Control est active dans Windows. Il bloque les programmes non signes, et cette version de BIMproxy n''est pas encore signee : elle ne peut pas fonctionner sur ce PC. Rien n''a ete modifie. Options : attendre une version signee de BIMproxy, ou desactiver Smart App Control dans Securite Windows (Controle des applications et du navigateur > Parametres de Smart App Control). Le desactiver abaisse une protection de Windows : c''est votre choix.'
        return 6
    }

    $work = Join-Path ([IO.Path]::GetTempPath()) ('bimproxy-get-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    try {
        # 2. Which release, then the zip and its checksum list.
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $version = $Version
        if ($version -like '*{{*') {
            $latest = Invoke-RestMethod -Uri 'https://api.github.com/repos/bimproxy/bimproxy-mcp/releases/latest' -UseBasicParsing
            $version = ([string]$latest.tag_name).TrimStart('v')
        }
        if ($version -notmatch '^\d+\.\d+\.\d+([-.][0-9A-Za-z.-]+)?$') { throw "Unexpected release version '$version'." }
        $source = if ($BaseUrl) { $BaseUrl.TrimEnd('/', '\') } else { "$repository/releases/download/v$version" }
        $zipName = "bimproxy-$version-win-x64.zip"
        $zip = Join-Path $work $zipName
        $sums = Join-Path $work 'SHA256SUMS.txt'
        Write-Host "Downloading BIMproxy $version... / Telechargement de BIMproxy $version..."
        foreach ($name in @($zipName, 'SHA256SUMS.txt')) {
            $target = Join-Path $work $name
            if ($source -match '^https?://') { Invoke-WebRequest -Uri "$source/$name" -OutFile $target -UseBasicParsing }
            else { Copy-Item -LiteralPath (Join-Path $source $name) -Destination $target }
        }

        # 3. The checksum published with the release must match, or nothing is installed.
        $line = @(Get-Content -LiteralPath $sums | Where-Object { $_ -match ('^([0-9a-fA-F]{64})\s+\*?' + [regex]::Escape($zipName) + '\s*$') })
        if ($line.Count -ne 1) { throw "SHA256SUMS.txt has no line for $zipName." }
        $expected = ([regex]::Match($line[0], '^[0-9a-fA-F]{64}')).Value.ToLowerInvariant()
        # .NET rather than Get-FileHash and Expand-Archive: those come from script modules that a mixed PowerShell 5.1 / 7
        # module path can fail to load.
        $sha = [Security.Cryptography.SHA256]::Create()
        $stream = [IO.File]::OpenRead($zip)
        try { $actual = ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
        finally { $stream.Dispose(); $sha.Dispose() }
        if ($actual -ne $expected) {
            Write-Host "The download does not match its published SHA-256 (expected $expected, got $actual). Nothing was installed. / Le telechargement ne correspond pas a son SHA-256 publie. Rien n'a ete installe."
            return 7
        }
        Write-Host "SHA-256 checked: $actual"

        # 4. Extract and install. The zip has no Internet mark (Invoke-WebRequest sets none); unblock it all the same.
        Unblock-File -LiteralPath $zip
        $package = Join-Path $work 'package'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $package)
        $install = Join-Path $package 'install.ps1'
        if (-not (Test-Path -LiteralPath $install)) { throw 'The package has no install.ps1.' }
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $install, '-Client', ($Client -join ','), '-NoPause')
        if ($UpdateNotice) { $arguments += @('-UpdateNotice', $UpdateNotice) }
        if ($ContinueWithSmartAppControl) { $arguments += '-ContinueWithSmartAppControl' }
        if ($InstallArguments) { $arguments += @($InstallArguments -split '\s+' | Where-Object { $_ }) }
        $powershell = Join-Path $PSHOME 'powershell.exe'
        if (-not (Test-Path -LiteralPath $powershell)) { $powershell = Join-Path $PSHOME 'pwsh.exe' }
        & $powershell @arguments | Out-Host
        return $LASTEXITCODE
    }
    catch {
        Write-Host "Download or install failed: $($_.Exception.Message). Nothing was installed by this script; see docs/install.md. / Echec du telechargement ou de l'installation."
        return 7
    }
    finally {
        # 5. The temp folder goes in every case.
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$code = [int](Invoke-BimproxyGet | Select-Object -Last 1)
# Run as a file, exit with the code; run through iex, never close the user's window: set the code and return.
if ($PSCommandPath) { exit $code }
$global:LASTEXITCODE = $code
