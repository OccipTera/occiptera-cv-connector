# Builds OccipLabConnectorSetup.exe (the Burn bundle) around an MSI that already exists (design 25 section 12).
#
#   build/build-bundle.ps1 -Version 1.2.3 -MsiPath build/OccipLabConnector-1.2.3.msi
#
# build/publish.ps1 calls this after it builds the MSI; the workflows call it themselves when they sign the MSI first, because the bundle
# records the MSI's hash: the MSI is signed, then the bundle is built from the signed file.
#
# Signing happens only when a certificate is present (OCCIPLAB_SIGN_PFX names an existing .pfx, see build/sign.ps1). Without one the setup.exe is
# built unsigned and this script says so. With one, the WiX SDK detaches the Burn engine, signs it, reattaches it, and the bundle is signed too;
# both signatures are timestamped and checked with signtool verify /pa.
#
# The result is build/OccipLabConnectorSetup-<version>.exe. The bootstrapper application is published (self-contained, single file, win-x64)
# into build/setup/ first, by the bundle project.

param(
    [string]$Version = "0.1.0",
    [Parameter(Mandatory = $true)]
    [string]$MsiPath,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo "build"
$msi = (Resolve-Path -LiteralPath $MsiPath).Path
# global.json (the SDK version) is found from the repository, whatever folder the script is started from.
Set-Location $repo
$setupDir = (Join-Path $build "setup").Replace("\", "/") + "/"

$sign = [bool]($env:OCCIPLAB_SIGN_PFX -and (Test-Path -LiteralPath $env:OCCIPLAB_SIGN_PFX))
if ($sign) { Write-Host "A signing certificate is present: the Burn engine and the setup.exe will be signed." }
else { Write-Host "UNSIGNED: no signing certificate (OCCIPLAB_SIGN_PFX): OccipLabConnectorSetup.exe is built unsigned." }

New-Item -ItemType Directory -Force -Path (Join-Path $build "setup") | Out-Null

Write-Host "Building the setup.exe (bootstrapper application and bundle)..."
$msbuildArgs = @("-c", $Configuration, "-p:Version=$Version", "-p:MsiPath=$msi", "-p:BootstrapperAppDir=$setupDir")
if ($sign) { $msbuildArgs += "-p:SignOutput=true" }
dotnet build (Join-Path $repo "installer/OccipLab.Connector.Bundle") @msbuildArgs
if ($LASTEXITCODE -ne 0) { throw "the setup.exe build failed" }

$built = Join-Path (Join-Path $repo "installer/OccipLab.Connector.Bundle/bin/$Configuration") "OccipLabConnectorSetup.exe"
if (-not (Test-Path $built)) { throw "the setup.exe was not produced at $built" }
$setup = Join-Path $build "OccipLabConnectorSetup-$Version.exe"
Copy-Item $built $setup -Force

if ($sign) {
    # The engine survives the reattach only when the bundle's own signature is valid: check the finished file.
    & (Join-Path $PSScriptRoot "sign.ps1") -Path $setup -VerifyOnly
}

# The size cap (design 25 section 12.7): the setup.exe is the MSI plus the self-contained bootstrapper application; more than 80 MB over the MSI is a regression.
$msiMb = (Get-Item $msi).Length / 1MB
$setupMb = (Get-Item $setup).Length / 1MB
Write-Host ("Sizes: MSI {0:N1} MB, setup.exe {1:N1} MB (the setup.exe may be at most the MSI + 80 MB = {2:N1} MB)" -f $msiMb, $setupMb, ($msiMb + 80))
if ($setupMb -gt $msiMb + 80) { throw ("the setup.exe is {0:N1} MB: more than the MSI ({1:N1} MB) + 80 MB" -f $setupMb, $msiMb) }

Write-Host "Done: $setup"
