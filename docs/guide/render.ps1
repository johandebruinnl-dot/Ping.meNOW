# Renders docs/guide/quick-start.html to docs/Ping.meNOW-quick-start.pdf (A4) with headless Chrome or Edge.
$ErrorActionPreference = 'Stop'
$chrome = @("$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe",
            "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $chrome) { throw 'Chrome or Edge is needed to render the guide.' }
$out = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..')) 'Ping.meNOW-quick-start.pdf'
$page = 'file:///' + ((Join-Path $PSScriptRoot 'quick-start.html') -replace '\\', '/')
& $chrome --headless=new --disable-gpu --allow-file-access-from-files --virtual-time-budget=5000 --no-pdf-header-footer "--print-to-pdf=$out" $page 2>$null | Out-Null
Start-Sleep -Milliseconds 500
if (Test-Path $out) { "wrote $out ({0:N0} KB)" -f ((Get-Item $out).Length / 1KB) } else { throw 'The PDF was not written.' }
