# Generates the two bitmaps the setup wizard shows (WiX WixUI format):
#   installer/banner.bmp  493 x 58   top strip of the inner pages
#   installer/dialog.bmp  493 x 312  background of the welcome and finish pages
param([string]$OutDir = (Join-Path $PSScriptRoot '..\installer'))

Add-Type -AssemblyName System.Drawing
$icon = [System.Drawing.Image]::FromFile((Join-Path $PSScriptRoot '..\src\PingMeNow\Assets\app-256.png'))

function Save-Bmp([System.Drawing.Bitmap]$bmp, [string]$path) {
    # Windows Installer wants plain 24-bit BMP files.
    $flat = New-Object System.Drawing.Bitmap $bmp.Width, $bmp.Height, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($flat)
    $g.DrawImage($bmp, 0, 0, $bmp.Width, $bmp.Height)
    $g.Dispose()
    $flat.Save($path, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $flat.Dispose()
}

# ---- banner: white, icon on the right (the wizard prints its own title text on the left)
$banner = New-Object System.Drawing.Bitmap 493, 58
$g = [System.Drawing.Graphics]::FromImage($banner)
$g.InterpolationMode = 'HighQualityBicubic'
$g.Clear([System.Drawing.Color]::White)
$g.DrawImage($icon, 441, 8, 42, 42)
$g.Dispose()
Save-Bmp $banner (Join-Path $OutDir 'banner.bmp')
$banner.Dispose()

# ---- dialog: dark panel on the left with the icon and a faint route line; the right side stays white for the text
$dialog = New-Object System.Drawing.Bitmap 493, 312
$g = [System.Drawing.Graphics]::FromImage($dialog)
$g.SmoothingMode = 'AntiAlias'
$g.InterpolationMode = 'HighQualityBicubic'
$g.Clear([System.Drawing.Color]::White)
$panel = New-Object System.Drawing.Rectangle 0, 0, 164, 312
# the meNOW! navy, from panel (#1A2030) down to canvas (#111522)
$brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $panel, ([System.Drawing.Color]::FromArgb(255, 0x1A, 0x20, 0x30)), ([System.Drawing.Color]::FromArgb(255, 0x11, 0x15, 0x22)), 90
$g.FillRectangle($brush, $panel)

[System.Drawing.PointF[]]$pts = @(
    (New-Object System.Drawing.PointF 22, 262),
    (New-Object System.Drawing.PointF 58, 226),
    (New-Object System.Drawing.PointF 96, 244),
    (New-Object System.Drawing.PointF 140, 196)
)
$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(110, 0xF6, 0x94, 0x2C)), 3
$pen.LineJoin = 'Round'
$g.DrawLines($pen, $pts)
foreach ($p in $pts) {
    $dot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(190, 0xFD, 0xB0, 0x62))
    $g.FillEllipse($dot, $p.X - 4, $p.Y - 4, 8, 8)
}
$g.DrawImage($icon, 36, 34, 92, 92)
$g.Dispose()
Save-Bmp $dialog (Join-Path $OutDir 'dialog.bmp')
$dialog.Dispose()
$icon.Dispose()
"wrote banner.bmp and dialog.bmp to $OutDir"
