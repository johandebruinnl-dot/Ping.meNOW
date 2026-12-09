# Generates the app icon from the same geometry as brand/ping-menow-icon.svg:
#   src/PingMeNow/Assets/app.ico      multi-size, PNG-encoded entries
#   src/PingMeNow/Assets/app-256.png  used inside the app and by the installer artwork
#
# The meNOW! family mark is an orange screen with a light corner; Ping.meNOW! puts a route of four
# hops on the screen. Small sizes get thicker lines and dots than a plain downscale would give,
# so the glyph stays readable in the taskbar.
param([string]$OutDir = (Join-Path $PSScriptRoot '..\src\PingMeNow\Assets'))

Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

$orange = [System.Drawing.Color]::FromArgb(255, 0xEF, 0x7D, 0x1C)
$light  = [System.Drawing.Color]::FromArgb(255, 0xFD, 0xB0, 0x62)
$white  = [System.Drawing.Color]::White

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 128.0   # the artwork is drawn on a 128-unit grid, like the SVG

    # light corner (drawn first: the screen sits in front of it)
    $corner = New-Object System.Drawing.Drawing2D.GraphicsPath
    $corner.AddLine([single](76 * $s), [single](13 * $s), [single](98 * $s), [single](13 * $s))
    $corner.AddBezier([single](98 * $s), [single](13 * $s), [single](109 * $s), [single](13 * $s), [single](116 * $s), [single](20 * $s), [single](116 * $s), [single](31 * $s))
    $corner.AddLine([single](116 * $s), [single](31 * $s), [single](116 * $s), [single](52 * $s))
    $pen = New-Object System.Drawing.Pen $light, ([single][Math]::Max(1.8, 11 * $s))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $g.DrawPath($pen, $corner)

    # screen, neck and foot
    $fill = New-Object System.Drawing.SolidBrush $orange
    $g.FillPath($fill, (New-RoundedRect (6 * $s) (27 * $s) (96 * $s) (70 * $s) (18 * $s)))
    $g.FillRectangle($fill, [single](44 * $s), [single](95 * $s), [single](20 * $s), [single](12 * $s))
    $g.FillPath($fill, (New-RoundedRect (28 * $s) (104 * $s) (52 * $s) (11 * $s) (5.5 * $s)))

    # route: four hops climbing like a latency trace, the last one the device being pinged
    [System.Drawing.PointF[]]$hops = @(
        (New-Object System.Drawing.PointF (24 * $s), (77 * $s)),
        (New-Object System.Drawing.PointF (43 * $s), (56 * $s)),
        (New-Object System.Drawing.PointF (62 * $s), (69 * $s)),
        (New-Object System.Drawing.PointF (83 * $s), (46 * $s))
    )
    $line = New-Object System.Drawing.Pen $white, ([single][Math]::Max(1.5, 6 * $s))
    $line.StartCap = 'Round'; $line.EndCap = 'Round'; $line.LineJoin = 'Round'
    $g.DrawLines($line, $hops)
    $dot = New-Object System.Drawing.SolidBrush $white
    for ($i = 0; $i -lt $hops.Count; $i++) {
        $r = [single][Math]::Max($(if ($i -eq 3) { 1.9 } else { 1.5 }), $(if ($i -eq 3) { 8.5 } else { 6.5 }) * $s)
        $g.FillEllipse($dot, $hops[$i].X - $r, $hops[$i].Y - $r, $r * 2, $r * 2)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($size -eq 256) { $bmp.Save((Join-Path $OutDir 'app-256.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    , $ms.ToArray()
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $OutDir 'app.ico'), $out.ToArray())
"wrote $(Join-Path $OutDir 'app.ico') ($($out.Length) bytes, sizes: $($sizes -join ', '))"
