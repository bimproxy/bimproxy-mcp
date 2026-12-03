# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Renders the setup brand images from the vector mark of the add-in (Icon.BimproxyMark in
  src\BIMproxy.Revit.UI\Themes\Icons.xaml): packaging\assets\*.png and BIMproxy.ico. The results are committed;
  run this script again only when the mark or the colours change.
.DESCRIPTION
  Uses WPF (Windows PowerShell 5.1, no extra dependency). The mark is black in the light images; the dark images use
  the accent of the dark UI tokens (Themes\Tokens.Dark.xaml: Bn.Color.Accent, read at run time). The icon keeps its blue
  (it is shown on light and dark taskbars alike).
  Files, one set per appearance (light, dark) and per scale (100, 150, 200 percent):
    wizard-<appearance>-<scale>.png   large image of the welcome and done pages (164x314 at 100 percent)
    small-<appearance>-<scale>.png    small image of the inner pages (55x55 at 100 percent)
    BIMproxy.ico                      setup, uninstaller, "Installed apps", server exe, title bar (16 to 256 px)
#>
[CmdletBinding()]
param(
    [string]$OutputDir = $PSScriptRoot,
    [string]$RenderDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# WPF rendering needs a single-threaded apartment: relaunch once in an STA process when needed.
if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    $relaunch = @('-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-OutputDir', $OutputDir)
    if ($RenderDir) { $relaunch += @('-RenderDir', $RenderDir) }
    & powershell.exe @relaunch
    exit $LASTEXITCODE
}

Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$themes = Join-Path $repoRoot 'src\BIMproxy.Revit.UI\Themes'

function Get-XamlValue {
    param([string]$File, [string]$Pattern)
    $m = [regex]::Match([System.IO.File]::ReadAllText($File), $Pattern)
    if (-not $m.Success) { throw "Pattern not found in ${File}: $Pattern" }
    return $m.Groups[1].Value
}

$markData = Get-XamlValue (Join-Path $themes 'Icons.xaml') 'x:Key="Icon\.BimproxyMark">([^<]+)<'
$markGeometry = [System.Windows.Media.Geometry]::Parse($markData)
$markGeometry.Freeze()
$bounds = $markGeometry.Bounds

$appearances = @{
    # The mark of the setup images is black on the light variants; the dark variants keep the light accent of the dark
    # theme (Bn.Color.Accent in Tokens.Dark.xaml) so that the mark stays visible on a dark background.
    light = [System.Windows.Media.ColorConverter]::ConvertFromString('#000000')
    dark  = [System.Windows.Media.ColorConverter]::ConvertFromString((Get-XamlValue (Join-Path $themes 'Tokens.Dark.xaml') 'x:Key="Bn\.Color\.Accent">(#[0-9A-Fa-f]{6})<'))
}
$wordColors = @{
    light = [System.Windows.Media.ColorConverter]::ConvertFromString('#5F6368')
    dark  = [System.Windows.Media.ColorConverter]::ConvertFromString('#C5C5C5')
}

# Draws the mark centred in the box (x, y, size) of a drawing context, as large as the box allows.
function Add-Mark {
    param($Context, [double]$X, [double]$Y, [double]$Size, $Color)
    $scale = $Size / [Math]::Max($bounds.Width, $bounds.Height)
    $offsetX = $X + ($Size - $bounds.Width * $scale) / 2 - $bounds.X * $scale
    $offsetY = $Y + ($Size - $bounds.Height * $scale) / 2 - $bounds.Y * $scale
    $brush = New-Object System.Windows.Media.SolidColorBrush $Color
    $transform = New-Object System.Windows.Media.MatrixTransform ([System.Windows.Media.Matrix]::new($scale, 0, 0, $scale, $offsetX, $offsetY))
    $Context.PushTransform($transform)
    $Context.DrawGeometry($brush, $null, $markGeometry)
    $Context.Pop()
}

function Save-Png {
    param($Visual, [int]$Width, [int]$Height, [string]$Path)
    $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $Width, $Height, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($Visual)
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [System.IO.File]::Create($Path)
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}

# 32-bit BMP with a premultiplied alpha channel (Inno's TBitmapImage reads BMP only, not PNG).
function Save-Bmp32 {
    param($Visual, [int]$Width, [int]$Height, [string]$Path)
    $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $Width, $Height, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($Visual)
    $pixels = New-Object byte[] ($Width * $Height * 4)
    $bitmap.CopyPixels($pixels, $Width * 4, 0)
    $stream = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $stream
    $w.Write([byte[]][char[]]'BM'); $w.Write([uint32](54 + $pixels.Length)); $w.Write([uint32]0); $w.Write([uint32]54)
    $w.Write([uint32]40); $w.Write([int32]$Width); $w.Write([int32]$Height); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]0); $w.Write([uint32]$pixels.Length); $w.Write([int32]2835); $w.Write([int32]2835); $w.Write([uint32]0); $w.Write([uint32]0)
    for ($y = $Height - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $Width * 4, $Width * 4) }
    $w.Flush()
    [System.IO.File]::WriteAllBytes($Path, $stream.ToArray())
}

function New-Visual {
    param([scriptblock]$Draw)
    $visual = New-Object System.Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    try { & $Draw $context } finally { $context.Close() }
    return $visual
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$typeface = New-Object System.Windows.Media.Typeface 'Segoe UI Semibold'

foreach ($appearance in @('light', 'dark')) {
    $accent = $appearances[$appearance]
    foreach ($percent in @(100, 150, 200)) {
        $k = $percent / 100.0

        # Large image: transparent, the mark in the upper third, the word below it. Wizard back colour shows through.
        $width = [int][Math]::Round(164 * $k)
        $height = [int][Math]::Round(314 * $k)
        $wizard = New-Visual {
            param($c)
            $markSize = 84 * $k
            Add-Mark -Context $c -X (($width - $markSize) / 2) -Y (74 * $k) -Size $markSize -Color $accent
            $text = New-Object System.Windows.Media.FormattedText 'BIMproxy', ([System.Globalization.CultureInfo]::InvariantCulture), ([System.Windows.FlowDirection]::LeftToRight), $typeface, (17 * $k), (New-Object System.Windows.Media.SolidColorBrush $wordColors[$appearance]), 96
            $c.DrawText($text, (New-Object System.Windows.Point -ArgumentList (($width - $text.Width) / 2), (170 * $k)))
        }
        Save-Png -Visual $wizard -Width $width -Height $height -Path (Join-Path $OutputDir "wizard-$appearance-$percent.png")

        # Small image (inner pages header): the mark alone.
        $small = [int][Math]::Round(55 * $k)
        $smallVisual = New-Visual {
            param($c)
            Add-Mark -Context $c -X (8 * $k) -Y (8 * $k) -Size (39 * $k) -Color $accent
        }
        Save-Png -Visual $smallVisual -Width $small -Height $small -Path (Join-Path $OutputDir "small-$appearance-$percent.png")
        # The same mark as a BMP with alpha, for the window of the uninstaller.
        Save-Bmp32 -Visual $smallVisual -Width $small -Height $small -Path (Join-Path $OutputDir "mark-$appearance-$percent.bmp")
    }
}

# Icon: PNG-compressed frames (Windows Vista and later) of the light accent mark on a transparent background.
# Frames of 24 px and more draw the vector mark. The 16 and 20 px frames draw a simplified padlock laid out on the
# pixel grid (2 px strokes on whole pixels, no thin gaps) so that it stays sharp and readable in the taskbar corner,
# the title bar and the "Installed apps" list.
# Icon blue: lighter than the UI accent (#0067C0, 2.8:1 on a dark taskbar) so that it keeps at least 3:1 on both the
# light (#F3F3F3) and the dark (#202020) taskbar.
$iconColor = [System.Windows.Media.ColorConverter]::ConvertFromString('#1A82DC')
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)

function New-PadlockFrame {
    # grid: the frame size (16 or 20); every coordinate below is a whole pixel boundary.
    param([int]$Grid, $Color)
    $brush = New-Object System.Windows.Media.SolidColorBrush $Color
    $brush.Freeze()
    if ($Grid -eq 16) {
        $shackle = [System.Windows.Media.Geometry]::Parse('M5,8 L5,6 A3,3 0 0 1 11,6 L11,8')
        $bodyRect = New-Object System.Windows.Rect 3, 7, 10, 7
        $holeRect = New-Object System.Windows.Rect 7, 9, 2, 3
        $strokeWidth = 2
    }
    else {
        $shackle = [System.Windows.Media.Geometry]::Parse('M6,9 L6,7 A4,4 0 0 1 14,7 L14,9')
        $bodyRect = New-Object System.Windows.Rect 4, 9, 12, 9
        $holeRect = New-Object System.Windows.Rect 9, 12, 2, 4
        $strokeWidth = 2
    }
    $pen = New-Object System.Windows.Media.Pen $brush, $strokeWidth
    $pen.StartLineCap = [System.Windows.Media.PenLineCap]::Flat
    $pen.EndLineCap = [System.Windows.Media.PenLineCap]::Flat
    $pen.Freeze()
    $body = New-Object System.Windows.Media.GeometryGroup
    $body.FillRule = [System.Windows.Media.FillRule]::EvenOdd
    [void]$body.Children.Add((New-Object System.Windows.Media.RectangleGeometry $bodyRect, 1, 1))
    [void]$body.Children.Add((New-Object System.Windows.Media.RectangleGeometry $holeRect))
    return New-Visual {
        param($c)
        $c.DrawGeometry($null, $pen, $shackle)
        $c.DrawGeometry($brush, $null, $body)
    }
}

$images = @()
foreach ($size in $sizes) {
    if ($size -le 20) {
        $visual = New-PadlockFrame -Grid $size -Color $iconColor
    }
    else {
        $visual = New-Visual {
            param($c)
            Add-Mark -Context $c -X ($size * 0.04) -Y ($size * 0.04) -Size ($size * 0.92) -Color $iconColor
        }
    }
    $tmp = [System.IO.Path]::GetTempFileName()
    try {
        Save-Png -Visual $visual -Width $size -Height $size -Path $tmp
        $images += , [System.IO.File]::ReadAllBytes($tmp)
    }
    finally { Remove-Item $tmp -Force }
}
$ico = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $ico
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($bytes in $images) { $writer.Write($bytes) }
$writer.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $OutputDir 'BIMproxy.ico'), $ico.ToArray())

# Renders for the documentation: the real 16, 32 and 48 px frames at their true size and magnified 8 times
# (nearest neighbour), on the light and the dark taskbar colours. Only when -RenderDir is given.
if ($RenderDir) {
    New-Item -ItemType Directory -Path $RenderDir -Force | Out-Null
    $backgrounds = @{ light = '#F3F3F3'; dark = '#202020' }
    foreach ($name in @('light', 'dark')) {
        $bg = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($backgrounds[$name]))
        $width = 16 + 16 + 8 * 16 + 24 + 32 + 16 + 8 * 32 + 24 + 48 + 16 + 8 * 48 + 16
        $height = 8 * 48 + 32
        $visual = New-Visual {
            param($c)
            $c.DrawRectangle($bg, $null, (New-Object System.Windows.Rect 0, 0, $width, $height))
            $x = 16
            foreach ($px in @(16, 32, 48)) {
                $index = [array]::IndexOf($sizes, $px)
                $stream = [System.IO.MemoryStream]::new([byte[]]$images[$index])
                $decoder = [System.Windows.Media.Imaging.PngBitmapDecoder]::new($stream, [System.Windows.Media.Imaging.BitmapCreateOptions]::None, [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
                $frame = $decoder.Frames[0]
                $c.DrawImage($frame, (New-Object System.Windows.Rect $x, 16, $px, $px))
                $x += $px + 16
                # Magnified 8 times, one square per pixel (nearest neighbour, no smoothing).
                $bgra = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $frame, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
                $buffer = New-Object byte[] ($px * $px * 4)
                $bgra.CopyPixels($buffer, $px * 4, 0)
                for ($py = 0; $py -lt $px; $py++) {
                    for ($pxl = 0; $pxl -lt $px; $pxl++) {
                        $o = ($py * $px + $pxl) * 4
                        if ($buffer[$o + 3] -eq 0) { continue }
                        $color = [System.Windows.Media.Color]::FromArgb($buffer[$o + 3], $buffer[$o + 2], $buffer[$o + 1], $buffer[$o])
                        $c.DrawRectangle((New-Object System.Windows.Media.SolidColorBrush $color), $null, (New-Object System.Windows.Rect ($x + 8 * $pxl), (16 + 8 * $py), 8, 8))
                    }
                }                $x += 8 * $px + 24
            }
        }
        [System.Windows.Media.RenderOptions]::SetBitmapScalingMode($visual, [System.Windows.Media.BitmapScalingMode]::NearestNeighbor)
        Save-Png -Visual $visual -Width $width -Height $height -Path (Join-Path $RenderDir "icon-renders-$name.png")
    }
}

Write-Host "Assets written to $OutputDir"