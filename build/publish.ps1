# Publishes the connector and builds the Windows MSI (Q33, 04 section 1 and 2a).
#
#   build/publish.ps1 -Version 1.2.3
#
# What it does:
#   1. publishes the CLI (foundry-connector.exe) and the tray (FoundryConnector.Tray.exe) as
#      self-contained win-x64 single-file executables into build/win-x64/
#   2. builds the MSI from installer/FoundryConnector.Installer into build/FoundryConnector-<version>.msi
#
# The publish and MSI steps only: the plain zip of the executables is made by the CI job from the
# same build folder. Signing is a pipeline step (it runs only when the certificate secret exists)
# and is not done here.

param(
    [string]$Version = "0.1.0",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo "build"
$winX64 = Join-Path $build "win-x64"

New-Item -ItemType Directory -Force -Path $winX64 | Out-Null

Write-Host "Publishing the CLI (win-x64, self-contained, single file)..."
dotnet publish (Join-Path $repo "src/FoundryConnector.Cli") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:Version=$Version `
    -o $winX64
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the CLI failed" }

Write-Host "Publishing the tray (win-x64, self-contained, single file)..."
dotnet publish (Join-Path $repo "src/FoundryConnector.Tray") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:Version=$Version `
    -o $winX64
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the tray failed" }

Write-Host "Building the MSI..."
dotnet build (Join-Path $repo "installer/FoundryConnector.Installer") `
    -c $Configuration -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "the MSI build failed" }

$msi = Join-Path $build "FoundryConnector-$Version.msi"
$built = Join-Path (Join-Path $repo "installer/FoundryConnector.Installer/bin/$Configuration") "FoundryConnector.Installer.msi"
if (-not (Test-Path $built)) { throw "the MSI was not produced at $built" }
Copy-Item $built $msi -Force

Write-Host "Done: $msi"
