# Draws the Modbus Tool Box icon: a bus line with three devices on it, on a blue tile.
# Writes src/ModbusToolBox.App/Assets/app.ico (16-256 px) and the MSIX logos in build/msix/Assets.
# Run with Windows PowerShell 5.1 (System.Drawing):  powershell -File build/make-icons.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot

function New-IconBitmap([int]$width, [int]$height, [double]$pad = 0) {
    $bmp = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $size = [Math]::Min($width, $height) * (1 - 2 * $pad)
    $x0 = ($width - $size) / 2
    $y0 = ($height - $size) / 2
    $s = $size / 64.0   # design grid is 64 x 64

    # Rounded tile
    $r = 12 * $s
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($x0, $y0, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($x0 + $size - 2 * $r, $y0, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($x0 + $size - 2 * $r, $y0 + $size - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($x0, $y0 + $size - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $tile = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF $x0, $y0), (New-Object System.Drawing.PointF $x0, ($y0 + $size)), ([System.Drawing.Color]::FromArgb(255, 37, 99, 175)), ([System.Drawing.Color]::FromArgb(255, 22, 64, 122))
    $g.FillPath($tile, $path)

    $white = [System.Drawing.Color]::White
    $amber = [System.Drawing.Color]::FromArgb(255, 255, 193, 7)
    $line = [Math]::Max(1.5, 4 * $s)
    $pen = New-Object System.Drawing.Pen $white, $line
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

    # The bus, and a drop to each device
    $busY = $y0 + 22 * $s
    $g.DrawLine($pen, $x0 + 10 * $s, $busY, $x0 + 54 * $s, $busY)
    foreach ($cx in 16, 32, 48) {
        $g.DrawLine($pen, $x0 + $cx * $s, $busY, $x0 + $cx * $s, $y0 + 36 * $s)
        $w = 11 * $s
        $box = New-Object System.Drawing.RectangleF ($x0 + $cx * $s - $w / 2), ($y0 + 36 * $s), $w, (14 * $s)
        $fill = if ($cx -eq 32) { New-Object System.Drawing.SolidBrush $amber } else { New-Object System.Drawing.SolidBrush $white }
        $g.FillRectangle($fill, $box)
    }
    # The master at the top left
    $m = New-Object System.Drawing.SolidBrush $amber
    $g.FillEllipse($m, $x0 + 5 * $s, $busY - 5 * $s, 10 * $s, 10 * $s)

    $g.Dispose()
    return $bmp
}

function Save-Png([System.Drawing.Bitmap]$bmp, [string]$path) {
    New-Item -ItemType Directory -Force (Split-Path -Parent $path) | Out-Null
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
}

# ---- app.ico: PNG-compressed entries ----
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($n in $sizes) {
    $bmp = New-IconBitmap $n $n
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
$ico = Join-Path $root 'src/ModbusToolBox.App/Assets/app.ico'
New-Item -ItemType Directory -Force (Split-Path -Parent $ico) | Out-Null
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i]
    $w.Write([byte]($(if ($n -ge 256) { 0 } else { $n })))
    $w.Write([byte]($(if ($n -ge 256) { 0 } else { $n })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$pngs[$i].Length); $w.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Flush()
[System.IO.File]::WriteAllBytes($ico, $out.ToArray())
Write-Host "Wrote $ico"

# ---- MSIX logos ----
$assets = Join-Path $root 'build/msix/Assets'
$logos = @(
    @{ Name = 'StoreLogo.png'; W = 50; H = 50; Pad = 0 },
    @{ Name = 'Square44x44Logo.png'; W = 44; H = 44; Pad = 0 },
    @{ Name = 'Square44x44Logo.targetsize-256_altform-unplated.png'; W = 256; H = 256; Pad = 0 },
    @{ Name = 'Square150x150Logo.png'; W = 150; H = 150; Pad = 0.12 },
    @{ Name = 'Wide310x150Logo.png'; W = 310; H = 150; Pad = 0.12 }
)
foreach ($l in $logos) {
    $bmp = New-IconBitmap $l.W $l.H $l.Pad
    Save-Png $bmp (Join-Path $assets $l.Name)
    $bmp.Dispose()
}
Write-Host "Wrote MSIX logos to $assets"
