<#
.SYNOPSIS
  Builds Ping.meNOW! and its Windows installer.

.DESCRIPTION
  1. Publishes the app self-contained for win-x64 (no .NET runtime needed on the target PC).
  2. Packs the publish folder into an MSI with the WiX Toolset.
  3. Also writes a portable single-file build.

  Output goes to .\artifacts:
    PingMeNow-<version>-x64.msi          the installer
    PingMeNow-<version>-portable.exe     runs without installing

  Requirements: .NET 8 SDK, WiX Toolset v6 (dotnet tool install -g wix) with the
  WixToolset.UI.wixext and WixToolset.Util.wixext extensions.

.EXAMPLE
  .\build.ps1
  .\build.ps1 -SkipPortable
#>
[CmdletBinding()]
param(
    [switch]$SkipPortable,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publishDir = Join-Path $artifacts 'publish'
$project = Join-Path $root 'src\PingMeNow\PingMeNow.csproj'
$icon = Join-Path $root 'src\PingMeNow\Assets\app.ico'

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
Write-Host "Building Ping.meNOW! $version" -ForegroundColor Cyan

function Invoke-Step([string]$Name, [scriptblock]$Action) {
    Write-Host "== $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$Name failed (exit code $LASTEXITCODE)" }
}

if (-not (Test-Path $icon)) {
    Invoke-Step 'Generate icon' { & (Join-Path $root 'tools\make-icon.ps1'); $global:LASTEXITCODE = 0 }
}

if (-not (Test-Path (Join-Path $root 'installer\banner.bmp'))) {
    Invoke-Step 'Generate installer artwork' { & (Join-Path $root 'tools\make-installer-art.ps1'); $global:LASTEXITCODE = 0 }
}

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force $artifacts | Out-Null

Invoke-Step 'Publish (self-contained, win-x64)' {
    dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $publishDir -v q -nologo
}

if (-not $SkipInstaller) {
    $msi = Join-Path $artifacts "PingMeNow-$version-x64.msi"
    Invoke-Step 'Build installer (MSI)' {
        wix build (Join-Path $root 'installer\Package.wxs') -arch x64 `
            -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext `
            -d "Version=$version" -d "PublishDir=$publishDir" -d "IconFile=$icon" `
            -o $msi
    }
    Remove-Item (Join-Path $artifacts '*.wixpdb') -ErrorAction SilentlyContinue
    Write-Host ("Installer: {0} ({1:N1} MB)" -f $msi, ((Get-Item $msi).Length / 1MB)) -ForegroundColor Green
}

if (-not $SkipPortable) {
    $portableDir = Join-Path $artifacts 'portable'
    if (Test-Path $portableDir) { Remove-Item $portableDir -Recurse -Force }
    Invoke-Step 'Publish portable single-file build' {
        dotnet publish $project -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
            -o $portableDir -v q -nologo
    }
    $portable = Join-Path $artifacts "PingMeNow-$version-portable.exe"
    Copy-Item (Join-Path $portableDir 'PingMeNow.exe') $portable -Force
    Remove-Item $portableDir -Recurse -Force
    Write-Host ("Portable:  {0} ({1:N1} MB)" -f $portable, ((Get-Item $portable).Length / 1MB)) -ForegroundColor Green
}
