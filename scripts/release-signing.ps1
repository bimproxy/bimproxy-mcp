# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  The file steps around code signing in a release build (docs/security/code-signing.md). One implementation for the signed
  release (.github/workflows/release.yml, signing by SignPath) and its rehearsal (.github/workflows/release-rehearsal.yml,
  signing with a throwaway test certificate).
.DESCRIPTION
  Order, between the phases of scripts/package.ps1:
    package.ps1 -Phase Stage; package.ps1 -Phase Uninstaller
    release-signing.ps1 -Step PrepareUninstaller        artifacts\uninstaller\uninst-*.e64 -> uninstaller.exe
    (sign artifacts\stage, artifacts\setup-files, artifacts\uninstaller: .signpath/artifact-configurations/payload.xml)
    release-signing.ps1 -Step PlaceSignedPayload -SignedDir <signed copy>
    package.ps1 -Phase Package -SignedUninstallerDir artifacts\uninstaller
    (sign the setup: .signpath/artifact-configurations/setup.xml)
    release-signing.ps1 -Step PlaceSignedSetup -SignedDir <signed copy> -Version <version>
  Every "Place" step checks that each file that must be signed carries a valid signature, and stops otherwise.
  TestSign signs a folder the way SignPath does for an artifact configuration (same parameters, same include patterns,
  same match counts, same product name and version checks), with a certificate of the current user's store. It also
  refuses a program without a product name and version check, which SignPath Foundation requires. Rehearsal only:
  never for a release.
.PARAMETER Parameter
  TestSign: the values of the artifact configuration's parameters, as name=value (the values release.yml sends to
  SignPath).
.EXAMPLE
  .\scripts\release-signing.ps1 -Step PlaceSignedPayload -SignedDir artifacts\signed-payload
#>
param(
    [Parameter(Mandatory)][ValidateSet('PrepareUninstaller', 'PlaceSignedPayload', 'PlaceSignedSetup', 'TestSign')][string]$Step,
    [string]$SignedDir,
    [string]$Version,
    [string]$Configuration,
    [string]$Root,
    [string]$CertificateThumbprint,
    [string[]]$Parameter = @()
)

. "$PSScriptRoot\common.ps1"

$artifacts = Join-Path $RepoRoot 'artifacts'
# The uninstaller keeps its Inno Setup name (uninst-<Inno version>-<hash>.e64) outside the folders that are signed.
$uninstallerNameFile = Join-Path $artifacts 'uninstaller-name.txt'

function Assert-Signed {
    param([Parameter(Mandatory)][System.IO.FileInfo[]]$Files, [Parameter(Mandatory)][string]$What)
    $bad = @($Files | Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -ne 'Valid' })
    if ($bad.Count -gt 0) {
        throw "Not signed ($What): $(($bad | ForEach-Object { $_.FullName }) -join ', ')"
    }
    Write-Host "$($Files.Count) files signed ($What)."
}

# Files of the payload that carry the BIMproxy signature: the BIMproxy binaries, every script, the uninstaller.
function Get-PayloadFilesToSign {
    $files = @(Get-ChildItem (Join-Path $artifacts 'stage') -Recurse -File -Include 'BIMproxy*.dll', 'BIMproxy*.exe', '*.ps1')
    $files += @(Get-ChildItem (Join-Path $artifacts 'setup-files') -File -Filter '*.ps1')
    return $files
}

function Move-Folder {
    param([Parameter(Mandatory)][string]$From, [Parameter(Mandatory)][string]$To)
    if (Test-Path -LiteralPath $To) { Remove-Item -LiteralPath $To -Recurse -Force }
    Move-Item -LiteralPath $From -Destination $To
}

# SignPath path pattern (case-insensitive, / or \): "*" stays in a folder, "**" is a whole segment that matches any
# number of folders, "?" is one character, [abc] and [!abc] are character sets.
function ConvertTo-PathRegex {
    param([Parameter(Mandatory)][string]$Pattern)
    $segments = $Pattern.Replace('\', '/').Split('/')
    $regex = New-Object System.Text.StringBuilder
    [void]$regex.Append('^')
    for ($s = 0; $s -lt $segments.Count; $s++) {
        $segment = $segments[$s]
        $last = ($s -eq $segments.Count - 1)
        if ($segment -eq '**') {
            [void]$regex.Append($(if ($last) { '.*' } else { '(?:[^/]+/)*' }))
            continue
        }
        for ($i = 0; $i -lt $segment.Length; $i++) {
            $c = $segment[$i]
            if ($c -eq '*') { [void]$regex.Append('[^/]*') }
            elseif ($c -eq '?') { [void]$regex.Append('[^/]') }
            elseif ($c -eq '[') {
                $end = $segment.IndexOf(']', $i + 1)
                if ($end -lt 0) { throw "Unclosed '[' in the pattern '$Pattern'." }
                $set = $segment.Substring($i + 1, $end - $i - 1)
                if ($set.StartsWith('!')) { $set = '^' + $set.Substring(1) }
                [void]$regex.Append('[' + $set + ']')
                $i = $end
            }
            else { [void]$regex.Append([regex]::Escape([string]$c)) }
        }
        if (-not $last) { [void]$regex.Append('/') }
    }
    [void]$regex.Append('$')
    return New-Object System.Text.RegularExpressions.Regex($regex.ToString(), [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

# An attribute of the artifact configuration with each ${name} replaced by the value of that parameter.
function Expand-ConfigurationValue {
    param([AllowEmptyString()][string]$Text, [hashtable]$Values)
    $result = New-Object System.Text.StringBuilder
    $at = 0
    foreach ($match in [regex]::Matches($Text, '\$\{([^}]*)\}')) {
        $name = $match.Groups[1].Value
        if (-not $Values.ContainsKey($name)) { throw ('Unknown parameter ${' + $name + '} in "' + $Text + '".') }
        [void]$result.Append($Text, $at, $match.Index - $at).Append($Values[$name])
        $at = $match.Index + $match.Length
    }
    [void]$result.Append($Text, $at, $Text.Length - $at)
    return $result.ToString()
}

function Invoke-TestSign {
    if (-not $Configuration -or -not $Root -or -not $CertificateThumbprint) { throw 'TestSign needs -Configuration, -Root and -CertificateThumbprint.' }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    $rootFull = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\') + '\'
    $relative = @{}
    foreach ($file in Get-ChildItem -LiteralPath $rootFull -Recurse -File) {
        $relative[$file.FullName] = $file.FullName.Substring($rootFull.Length).Replace('\', '/')
    }

    [xml]$xml = Get-Content -LiteralPath $Configuration -Raw
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('sp', 'http://signpath.io/artifact-configuration/v1')
    $zip = $xml.SelectSingleNode('/sp:artifact-configuration/sp:zip-file', $ns)
    if (-not $zip) { throw "$Configuration has no <zip-file> root." }

    # User-defined parameters: names are case-sensitive, a required one needs a value, an undeclared one is refused.
    $given = New-Object System.Collections.Hashtable ([System.StringComparer]::Ordinal)
    foreach ($pair in $Parameter) {
        $equals = $pair.IndexOf('=')
        if ($equals -lt 1) { throw "The parameter '$pair' is not name=value." }
        $given[$pair.Substring(0, $equals)] = $pair.Substring($equals + 1)
    }
    $values = New-Object System.Collections.Hashtable ([System.StringComparer]::Ordinal)
    foreach ($declared in $xml.SelectNodes('/sp:artifact-configuration/sp:parameters/sp:parameter', $ns)) {
        $name = $declared.GetAttribute('name')
        if ($given.ContainsKey($name)) { $values[$name] = $given[$name] }
        elseif ($declared.HasAttribute('default-value')) { $values[$name] = $declared.GetAttribute('default-value') }
        if ($declared.GetAttribute('required') -eq 'true' -and -not $values[$name]) { throw "The parameter '$name' of $Configuration needs a value." }
    }
    foreach ($name in $given.Keys) {
        if (-not $values.ContainsKey($name)) { throw "$Configuration declares no parameter '$name'." }
    }

    # Every file element with a path (pe-file, powershell-file) and every include of a set.
    $rules = @()
    foreach ($node in $zip.SelectNodes('.//sp:pe-file | .//sp:powershell-file', $ns)) {
        $rules += [pscustomobject]@{ Node = $node; Owner = $node; Kind = $node.LocalName }
    }
    foreach ($node in $zip.SelectNodes('.//sp:pe-file-set/sp:include | .//sp:powershell-file-set/sp:include', $ns)) {
        $rules += [pscustomobject]@{ Node = $node; Owner = $node.ParentNode; Kind = $node.ParentNode.LocalName.Replace('-set', '') }
    }
    if ($rules.Count -eq 0) { throw "$Configuration lists no file to sign." }

    $signed = 0
    foreach ($rule in $rules) {
        $pattern = Expand-ConfigurationValue $rule.Node.GetAttribute('path') $values
        $min = if ($rule.Node.HasAttribute('min-matches')) { [int]$rule.Node.GetAttribute('min-matches') } else { 1 }
        $maxText = if ($rule.Node.HasAttribute('max-matches')) { $rule.Node.GetAttribute('max-matches') } else { '1' }
        $max = if ($maxText -eq 'unbounded') { [int]::MaxValue } else { [int]$maxText }
        $regex = ConvertTo-PathRegex $pattern
        $matched = @($relative.Keys | Where-Object { $regex.IsMatch($relative[$_]) } | Sort-Object)
        if ($matched.Count -lt $min -or $matched.Count -gt $max) {
            throw "'$pattern' matches $($matched.Count) file(s), expected $min to $maxText."
        }
        # Metadata restrictions: an attribute of the include wins over the one of its set.
        $expected = [ordered]@{}
        foreach ($attribute in 'product-name', 'product-version') {
            $source = if ($rule.Node.HasAttribute($attribute)) { $rule.Node } elseif ($rule.Owner.HasAttribute($attribute)) { $rule.Owner } else { $null }
            if ($source) { $expected[$attribute] = Expand-ConfigurationValue $source.GetAttribute($attribute) $values }
        }
        if ($rule.Kind -eq 'pe-file' -and $expected.Count -ne 2) {
            throw "'$pattern' has no product name or no product version check: SignPath Foundation requires both on every program."
        }
        foreach ($path in $matched) {
            if ($rule.Kind -eq 'pe-file') {
                $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($path)
                foreach ($attribute in $expected.Keys) {
                    $actual = if ($attribute -eq 'product-name') { $info.ProductName } else { $info.ProductVersion }
                    # Inno Setup pads its strings with spaces; SignPath compares them without the padding.
                    if ("$actual".Trim() -cne $expected[$attribute]) {
                        throw "The $attribute of $($relative[$path]) is '$actual', not '$($expected[$attribute])'."
                    }
                }
            }
            if ($rule.Kind -eq 'powershell-file' -and $path -notmatch '\.(ps1|psm1|psd1)$') { throw "$($relative[$path]) is not a PowerShell file." }
            $result = Set-AuthenticodeSignature -LiteralPath $path -Certificate $certificate -HashAlgorithm SHA256
            if ($result.Status -ne 'Valid') { throw "Signing $($relative[$path]) failed: $($result.Status) $($result.StatusMessage)" }
            $signed++
        }
        Write-Host ("{0,4}  {1}" -f $matched.Count, $pattern)
    }
    Write-Host "$signed files signed with the test certificate ($([System.IO.Path]::GetFileName($Configuration)))."
}

switch ($Step) {
    'PrepareUninstaller' {
        $written = @(Get-ChildItem (Join-Path $artifacts 'uninstaller') -File -Filter 'uninst-*')
        if ($written.Count -ne 1) { throw "Expected one uninstaller in artifacts\uninstaller (package.ps1 -Phase Uninstaller), found $($written.Count)." }
        [System.IO.File]::WriteAllText($uninstallerNameFile, $written[0].Name, (New-Object System.Text.UTF8Encoding($false)))
        # SignPath recognizes a PE file by its extension; PlaceSignedPayload restores the name Inno Setup looks for.
        Rename-Item -LiteralPath $written[0].FullName -NewName 'uninstaller.exe'
        Write-Host "Uninstaller to sign: artifacts\uninstaller\uninstaller.exe ($($written[0].Name))"
    }
    'PlaceSignedPayload' {
        if (-not $SignedDir) { throw 'PlaceSignedPayload needs -SignedDir.' }
        if (-not (Test-Path -LiteralPath $uninstallerNameFile)) { throw 'Run the PrepareUninstaller step first.' }
        $folders = 'stage', 'setup-files', 'uninstaller'
        # Nothing moves unless the signed copy is complete.
        foreach ($dir in $folders) {
            if (-not (Test-Path -LiteralPath (Join-Path $SignedDir $dir))) { throw "The signed copy has no folder $dir." }
        }
        foreach ($dir in $folders) {
            Move-Folder (Join-Path $SignedDir $dir) (Join-Path $artifacts $dir)
        }
        $uninstaller = Get-Item -LiteralPath (Join-Path $artifacts 'uninstaller\uninstaller.exe')
        Assert-Signed -Files (@(Get-PayloadFilesToSign) + @($uninstaller)) -What 'payload'
        Rename-Item -LiteralPath $uninstaller.FullName -NewName ([System.IO.File]::ReadAllText($uninstallerNameFile).Trim())
        Remove-Item -LiteralPath $uninstallerNameFile -Force
    }
    'PlaceSignedSetup' {
        if (-not $SignedDir -or -not $Version) { throw 'PlaceSignedSetup needs -SignedDir and -Version.' }
        $setupName = "bimproxy-$Version-setup.exe"
        $zipName = "bimproxy-$Version-win-x64.zip"
        $signedSetup = Join-Path $SignedDir $setupName
        if (-not (Test-Path -LiteralPath $signedSetup)) { throw "The signed copy has no $setupName." }
        Move-Item -LiteralPath $signedSetup -Destination (Join-Path $artifacts $setupName) -Force

        # What is published: the setup, and every BIMproxy binary and script inside the zip.
        $check = Join-Path ([System.IO.Path]::GetTempPath()) ('bimproxy-check-' + [guid]::NewGuid().ToString('N'))
        Expand-Archive -LiteralPath (Join-Path $artifacts $zipName) -DestinationPath $check
        try {
            $files = @(Get-Item -LiteralPath (Join-Path $artifacts $setupName)) +
                @(Get-ChildItem $check -Recurse -File -Include 'BIMproxy*.dll', 'BIMproxy*.exe', '*.ps1')
            Assert-Signed -Files $files -What 'published files'
        }
        finally {
            Remove-Item -LiteralPath $check -Recurse -Force
        }

        # The setup changed when it was signed: the checksums are written again, in the format of package.ps1.
        $sums = ''
        foreach ($name in $zipName, $setupName, 'get.ps1', "bimproxy-$Version.mcpb") {
            $sums += "$((Get-FileHash -LiteralPath (Join-Path $artifacts $name) -Algorithm SHA256).Hash.ToLowerInvariant())  $name`n"
        }
        [System.IO.File]::WriteAllText((Join-Path $artifacts 'SHA256SUMS.txt'), $sums, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host $sums
    }
    'TestSign' {
        Invoke-TestSign
    }
}
