# Publishes the connector and builds the Windows MSI (Q33, 04 section 1 and 2a).
#
#   build/publish.ps1 -Version 1.2.3 -ApiUrl https://<the environment's API address>
#
# What it does:
#   1. publishes the CLI (occiplab-connector.exe) and the tray (OccipLab.Connector.Tray.exe) as
#      self-contained win-x64 single-file executables into build/win-x64/
#   2. builds the MSI from installer/OccipLab.Connector.Installer into build/OccipLabConnector-<version>.msi
#   3. builds OccipLabConnectorSetup.exe (the Burn bundle around that MSI, with the setup window) into build/OccipLabConnectorSetup-<version>.exe
#      through build/build-bundle.ps1, and prints the sizes of both files; -SkipBundle keeps the MSI-only build
#
# The plain zip of the executables is made by the CI job from the same build folder. Signing is a pipeline step and runs only when the
# certificate secret exists: this script alone builds unsigned files. A pipeline that signs calls it with -SkipBundle, signs the MSI
# (build/sign.ps1), and then runs build/build-bundle.ps1, because the bundle must be built from the signed MSI. build/build-bundle.ps1 itself
# signs the Burn engine and the setup.exe when OCCIPLAB_SIGN_PFX names a certificate.

param(
    [string]$Version = "0.1.0",
    # The API address this build pairs with (one build per environment). It is written into the program, so it is inside the signed file.
    # Required: a build with no real address would only ever fail at the pairing window.
    [Parameter(Mandatory = $true)]
    [string]$ApiUrl,
    [string]$Configuration = "Release",
    # Builds the MSI only (the pipelines that sign the MSI before the bundle is built, and a quick local MSI build).
    [switch]$SkipBundle
)

$ErrorActionPreference = "Stop"

# The address must be a real one: https, not on this computer, not the placeholder a plain build keeps.
$ApiUrl = $ApiUrl.Trim().TrimEnd("/")
$apiUri = $null
if (-not [Uri]::TryCreate($ApiUrl, [UriKind]::Absolute, [ref]$apiUri) -or $apiUri.Scheme -ne "https") {
    throw "-ApiUrl must be an https address; got '$ApiUrl'"
}
if ($ApiUrl -match '[;\s"]') { throw "-ApiUrl must not hold spaces, quotes or semicolons" }
if ($apiUri.Host -match '(^|\.)example$' -or $apiUri.Host -in @("localhost", "127.0.0.1", "[::1]", "::1", "0.0.0.0")) {
    throw "-ApiUrl '$ApiUrl' is a placeholder or a local address; give the real API address of the environment"
}
$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo "build"
# global.json (the SDK version) is found from the repository, whatever folder the script is started from.
Set-Location $repo
$winX64 = Join-Path $build "win-x64"

New-Item -ItemType Directory -Force -Path $winX64 | Out-Null

Write-Host "Publishing the CLI (win-x64, self-contained, single file)..."
dotnet publish (Join-Path $repo "src/OccipLab.Connector.Cli") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:Version=$Version -p:ConnectorApiUrl=$ApiUrl `
    -o $winX64
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the CLI failed" }

# The check that matters: the address given is the one written into the program (the placeholder constant is always present as a fallback).
$exeBytes = [IO.File]::ReadAllBytes((Join-Path $winX64 "occiplab-connector.exe"))
$exeText = [Text.Encoding]::GetEncoding(28591).GetString($exeBytes)
if (-not $exeText.Contains($ApiUrl)) { throw "the built occiplab-connector.exe does not carry the API address $ApiUrl" }
Write-Host "The program carries the API address $ApiUrl"

Write-Host "Publishing the tray (win-x64, self-contained, single file)..."
dotnet publish (Join-Path $repo "src/OccipLab.Connector.Tray") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:Version=$Version -p:ConnectorApiUrl=$ApiUrl `
    -o $winX64
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the tray failed" }

Write-Host "Building the MSI..."
dotnet build (Join-Path $repo "installer/OccipLab.Connector.Installer") `
    -c $Configuration -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "the MSI build failed" }

$msi = Join-Path $build "OccipLabConnector-$Version.msi"
$built = Join-Path (Join-Path $repo "installer/OccipLab.Connector.Installer/bin/$Configuration") "OccipLab.Connector.Installer.msi"
if (-not (Test-Path $built)) { throw "the MSI was not produced at $built" }
Copy-Item $built $msi -Force

Write-Host ("The MSI: {0} ({1:N1} MB)" -f $msi, ((Get-Item $msi).Length / 1MB))

if ($SkipBundle) {
    Write-Host "Done (MSI only, -SkipBundle): $msi"
    return
}

& (Join-Path $PSScriptRoot "build-bundle.ps1") -Version $Version -MsiPath $msi -Configuration $Configuration
Write-Host "Done: $msi and $(Join-Path $build "OccipLabConnectorSetup-$Version.exe")"
