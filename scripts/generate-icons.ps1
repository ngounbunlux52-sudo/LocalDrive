param(
    [string]$OutputDir = "$PSScriptRoot\..\src\LocalDrive.App\Assets",
    [string]$InstallerDir = "$PSScriptRoot\..\installer"
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
New-Item -ItemType Directory -Force -Path $InstallerDir | Out-Null

function New-RoundedRectPath {
    param(
        [float]$X,
        [float]$Y,
        [float]$Width,
        [float]$Height,
        [float]$Radius
    )
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $Radius * 2.0
    if ($d -gt $Width) { $d = $Width }
    if ($d -gt $Height) { $d = $Height }
    $path.AddArc($X, $Y, $d, $d, 180, 90)
    $path.AddArc($X + $Width - $d, $Y, $d, $d, 270, 90)
    $path.AddArc($X + $Width - $d, $Y + $Height - $d, $d, $d, 0, 90)
    $path.AddArc($X, $Y + $Height - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-LocalDriveBitmap {
    param([int]$Size)

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$Size

    # Colors from specification
    $darkOrange      = [System.Drawing.Color]::FromArgb(255, 194, 65, 12)    # #C2410C
    $deepOrange      = [System.Drawing.Color]::FromArgb(255, 154, 52, 18)    # #9A3412
    $secondaryOrange = [System.Drawing.Color]::FromArgb(255, 234, 88, 12)    # #EA580C
    $warmCream       = [System.Drawing.Color]::FromArgb(255, 255, 247, 237)  # #FFF7ED
    $pureWhite       = [System.Drawing.Color]::FromArgb(255, 255, 255, 255)  # #FFFFFF
    $slateDark       = [System.Drawing.Color]::FromArgb(255, 31, 41, 55)     # #1F2937

    # 1. Background rounded squircle badge (#C2410C dark orange with clean border)
    $pad = [math]::Max(1.0, $s * 0.04)
    $bgRectSize = $s - ($pad * 2.0)
    $bgRadius = $s * 0.22
    $bgPath = New-RoundedRectPath -X $pad -Y $pad -Width $bgRectSize -Height $bgRectSize -Radius $bgRadius
    $bgBrush = New-Object System.Drawing.SolidBrush($darkOrange)
    $g.FillPath($bgBrush, $bgPath)

    # Subtle inner border ring (#9A3412)
    $borderPen = New-Object System.Drawing.Pen($deepOrange, [math]::Max(1.0, $s * 0.025))
    $g.DrawPath($borderPen, $bgPath)

    # 2. White Cloud Silhouette (upper-middle region)
    $whiteBrush = New-Object System.Drawing.SolidBrush($pureWhite)
    $creamBrush = New-Object System.Drawing.SolidBrush($warmCream)

    # Cloud puffs
    $g.FillEllipse($whiteBrush, $s * 0.20, $s * 0.31, $s * 0.26, $s * 0.25)
    $g.FillEllipse($whiteBrush, $s * 0.35, $s * 0.19, $s * 0.32, $s * 0.31)
    $g.FillEllipse($whiteBrush, $s * 0.56, $s * 0.29, $s * 0.24, $s * 0.24)
    # Cloud flat base joining puffs
    $cloudBase = New-RoundedRectPath -X ($s * 0.19) -Y ($s * 0.39) -Width ($s * 0.62) -Height ($s * 0.17) -Radius ($s * 0.08)
    $g.FillPath($whiteBrush, $cloudBase)

    # 3. Storage Drive Unit integrated cleanly at the lower half
    # Dark orange gap cutout separating cloud top from drive bay for crisp readability even at 16px
    $gapY = $s * 0.54
    $driveY = $s * 0.58
    $driveH = $s * 0.23
    $driveX = $s * 0.17
    $driveW = $s * 0.66
    $driveRadius = $s * 0.07

    # Outer cutout halo in #C2410C so cloud and drive have crisp separation
    $haloPath = New-RoundedRectPath -X ($driveX - $s * 0.025) -Y ($gapY) -Width ($driveW + $s * 0.05) -Height ($driveH + $s * 0.07) -Radius ($driveRadius + $s * 0.02)
    $g.FillPath($bgBrush, $haloPath)

    # Storage Drive enclosure in warm white
    $drivePath = New-RoundedRectPath -X $driveX -Y $driveY -Width $driveW -Height $driveH -Radius $driveRadius
    $g.FillPath($creamBrush, $drivePath)

    # Drive inner bay slot & activity LED
    $slotBrush = New-Object System.Drawing.SolidBrush($slateDark)
    $ledBrush = New-Object System.Drawing.SolidBrush($secondaryOrange)

    $slotH = [math]::Max(1.5, $s * 0.055)
    $slotY = $driveY + ($driveH - $slotH) / 2.0
    $slotPath = New-RoundedRectPath -X ($driveX + $s * 0.08) -Y $slotY -Width ($driveW * 0.54) -Height $slotH -Radius ($slotH * 0.5)
    $g.FillPath($slotBrush, $slotPath)

    # Glowing dark-orange Drive Status LED circle on right side of drive enclosure
    $ledSize = [math]::Max(2.0, $s * 0.085)
    $ledX = $driveX + $driveW - $s * 0.09 - $ledSize
    $ledY = $driveY + ($driveH - $ledSize) / 2.0
    $g.FillEllipse($ledBrush, $ledX, $ledY, $ledSize, $ledSize)

    $ledBrush.Dispose()
    $slotBrush.Dispose()
    $drivePath.Dispose()
    $haloPath.Dispose()
    $cloudBase.Dispose()
    $creamBrush.Dispose()
    $whiteBrush.Dispose()
    $borderPen.Dispose()
    $bgBrush.Dispose()
    $bgPath.Dispose()
    $g.Dispose()

    return $bmp
}

# Save 512x512 master PNG
$png512 = Render-LocalDriveBitmap -Size 512
$pngPath = Join-Path $OutputDir "LocalDrive.png"
$png512.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$png512.Dispose()

# Build multi-resolution .ico with PNG-encoded frames (supported since Windows Vista+, crisp at all DPIs)
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngBuffers = New-Object System.Collections.Generic.List[byte[]]

foreach ($sz in $sizes) {
    $bmp = Render-LocalDriveBitmap -Size $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBuffers.Add($ms.ToArray())
    $ms.Dispose()
    $bmp.Dispose()
}

$icoPath = Join-Path $OutputDir "LocalDrive.ico"
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)

# ICONDIR header
$bw.Write([uint16]0)              # Reserved
$bw.Write([uint16]1)              # Type 1 = ICO
$bw.Write([uint16]$sizes.Count)   # Image count

$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    $buf = $pngBuffers[$i]
    $wByte = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
    $hByte = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
    $bw.Write($wByte)             # Width
    $bw.Write($hByte)             # Height
    $bw.Write([byte]0)            # Palette count
    $bw.Write([byte]0)            # Reserved
    $bw.Write([uint16]1)          # Color planes
    $bw.Write([uint16]32)         # Bits per pixel
    $bw.Write([uint32]$buf.Length)# Image byte size
    $bw.Write([uint32]$offset)    # Image offset
    $offset += $buf.Length
}

for ($i = 0; $i -lt $sizes.Count; $i++) {
    $bw.Write($pngBuffers[$i])
}

$bw.Flush()
$bw.Dispose()
$fs.Dispose()

Copy-Item -Path $icoPath -Destination (Join-Path $InstallerDir "LocalDrive.ico") -Force
Write-Output "Generated LocalDrive.png and multi-resolution LocalDrive.ico ($((Get-Item $icoPath).Length) bytes)."
