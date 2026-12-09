<#
.SYNOPSIS
  Renders the Ping.meNOW! marketing images (1600x900 PNG) from slide.html with headless Chrome.

.DESCRIPTION
  The screenshots the slides use are taken by the app itself, on its built-in demo network:

    $env:PINGMENOW_DATA = "$env:TEMP\pingmenow-shots"     # keeps your own settings out of it
    PingMeNow.exe --demo --scale 2 --screenshots <folder>
    PingMeNow.exe --demo --empty --scale 2 --screenshots <folder>

  Copy the ones you want into marketing\<date>\screens (see the names slide.html expects), then run
  this script. Output goes to marketing\<date>\images.

.EXAMPLE
  .\render.ps1 -Edition 2026-12-09
#>
param(
    [string]$Edition = '2026-12-09',
    [int[]]$Slides = 1..6
)
$ErrorActionPreference = 'Stop'
$chrome = @("$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe",
            "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $chrome) { throw 'Chrome or Edge is needed to render the images.' }

$out = Join-Path $PSScriptRoot "..\$Edition\images"
New-Item -ItemType Directory -Force $out | Out-Null
$page = 'file:///' + ((Join-Path $PSScriptRoot 'slide.html') -replace '\\', '/')
foreach ($n in $Slides) {
    $file = Join-Path (Resolve-Path $out) ("ping-menow-{0:00}.png" -f $n)
    & $chrome --headless=new --disable-gpu --hide-scrollbars --allow-file-access-from-files --virtual-time-budget=4000 `
        "--screenshot=$file" --window-size=1600,900 "$page`?n=$n" 2>$null | Out-Null
    Start-Sleep -Milliseconds 300
    if (Test-Path $file) { "rendered $file" } else { Write-Warning "slide $n was not rendered" }
}
