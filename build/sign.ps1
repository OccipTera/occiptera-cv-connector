# Signs files with the code-signing certificate, timestamped, and checks the signature (signtool verify /pa).
#
#   build/sign.ps1 -Path build/OccipLabConnector-1.2.3.msi
#
# This script only runs when a certificate was asked for: the callers (the workflows and build/build-bundle.ps1) decide that from the
# certificate secret, and a build without the secret never reaches it. It therefore fails when no certificate is given, rather than
# silently leaving a file unsigned.
#
# The certificate comes from the environment, never from an argument (no secret on a command line that is echoed):
#   OCCIPLAB_SIGN_PFX            path of the .pfx file (the workflow writes it to the runner's temp folder and deletes it afterwards)
#   OCCIPLAB_SIGN_PFX_PASSWORD   its password (from the secret WINDOWS_CODE_SIGNING_CERT_PASSWORD)
#   OCCIPLAB_SIGN_TIMESTAMP      optional; the timestamp server, http://timestamp.digicert.com by default

param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path,
    # The Burn engine is signed apart from the bundle and has no signature of its own to check at that point; build/build-bundle.ps1 checks the finished file.
    [switch]$NoVerify,
    # Only checks the signatures (signtool verify /pa); needs no certificate.
    [switch]$VerifyOnly
)

$ErrorActionPreference = "Stop"

$pfx = $env:OCCIPLAB_SIGN_PFX
if (-not $VerifyOnly -and (-not $pfx -or -not (Test-Path -LiteralPath $pfx))) { throw "no signing certificate: OCCIPLAB_SIGN_PFX is not set or the file does not exist" }
$timestamp = if ($env:OCCIPLAB_SIGN_TIMESTAMP) { $env:OCCIPLAB_SIGN_TIMESTAMP } else { "http://timestamp.digicert.com" }

# signtool is part of the Windows SDK; it is not always on the PATH.
$signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
if (-not $signtool) {
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    $signtool = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $signtool) { throw "signtool.exe was not found (install the Windows SDK or put signtool on the PATH)" }

if ($VerifyOnly) {
    foreach ($file in $Path) {
        & $signtool verify /pa $file
        if ($LASTEXITCODE -ne 0) { throw "signtool verify /pa failed for ${file}" }
    }
    return
}

$importArgs = @{ FilePath = $pfx; CertStoreLocation = "Cert:\CurrentUser\My" }
if ($env:OCCIPLAB_SIGN_PFX_PASSWORD) { $importArgs.Password = ConvertTo-SecureString $env:OCCIPLAB_SIGN_PFX_PASSWORD -AsPlainText -Force }
$thumbprint = (Import-PfxCertificate @importArgs).Thumbprint

foreach ($file in $Path) {
    if (-not (Test-Path -LiteralPath $file)) { throw "cannot sign ${file}: it does not exist" }
    Write-Host "Signing $file (timestamp $timestamp)"
    # signtool picks the certificate by thumbprint from this user's store: the password never appears on a command line, where any process could read it.
    $signArgs = @("sign", "/sha1", $thumbprint, "/fd", "SHA256", "/tr", $timestamp, "/td", "SHA256")
    # The timestamp server is a network call that now and then fails: three tries, then the build fails.
    $signed = $false
    for ($try = 1; $try -le 3 -and -not $signed; $try++) {
        & $signtool @signArgs $file
        if ($LASTEXITCODE -eq 0) { $signed = $true } else { Write-Host "signtool answered $LASTEXITCODE (try $try of 3)"; Start-Sleep -Seconds (5 * $try) }
    }
    if (-not $signed) { throw "signing $file failed" }
    if (-not $NoVerify) {
        & $signtool verify /pa $file
        if ($LASTEXITCODE -ne 0) { throw "signtool verify /pa failed for ${file}" }
    }
}
