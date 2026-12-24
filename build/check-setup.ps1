# Installs, upgrades and uninstalls OccipLabConnectorSetup.exe on a Windows machine and checks the result (design 25 section 12.2 and 12.7).
#
#   build/check-setup.ps1 -OldSetup build/OccipLabConnectorSetup-0.0.1.exe -NewSetup build/OccipLabConnectorSetup-0.1.0.exe `
#                         -OldMsi build/OccipLabConnector-0.0.1.msi -LogDir build/logs
#
# It INSTALLS the connector (a service, files under Program Files and ProgramData) and removes it again: run it only on a throw-away machine
# such as the installer workflow's windows-latest runner, elevated, with no OccipLab Connector installed. It stops at the first failed check.
#
# Scenarios, every one with the setup.exe's own quiet mode and a log file in -LogDir:
#   1. install the older setup.exe              -> one Apps and features entry at the older version, service running
#   2. upgrade with the newer setup.exe         -> one entry at the newer version, the data marker kept, service running
#   3. /uninstall /quiet                        -> no entry, no service, no program folder, only the logs left in the data folder
#   4. install the older MSI by itself, then the newer setup.exe -> the setup.exe takes the MSI over: one entry (the bundle's), newer version, data kept
#   5. /uninstall /quiet again, same checks as 3

param(
    [Parameter(Mandatory = $true)] [string]$OldSetup,
    [Parameter(Mandatory = $true)] [string]$NewSetup,
    [Parameter(Mandatory = $true)] [string]$OldMsi,
    [Parameter(Mandatory = $true)] [string]$LogDir,
    [string]$OldVersion = "0.0.1",
    [string]$NewVersion = "0.1.0"
)

$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogDir = (Resolve-Path $LogDir).Path
$OldSetup = (Resolve-Path $OldSetup).Path
$NewSetup = (Resolve-Path $NewSetup).Path
$OldMsi = (Resolve-Path $OldMsi).Path
$dataDir = Join-Path $env:ProgramData "OccipLabConnector"
$programDir = Join-Path $env:ProgramFiles "OccipLab Connector"
$marker = Join-Path $dataDir "upgrade-marker.txt"

# The entries Windows lists for the product, in both registry views (the Burn engine is 32-bit, the MSI 64-bit).
function Get-ConnectorEntries {
    $keys = @("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*", "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*")
    Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq "OccipLab Connector" }
}

# Apps and features hides an entry marked SystemComponent: the MSI, when it is installed by the setup.exe, is one of those.
function Get-VisibleEntries { @(Get-ConnectorEntries | Where-Object { $_.SystemComponent -ne 1 }) }

# The longest a quiet setup may take.
$SetupDeadlineSeconds = 600

function Invoke-Setup([string]$Exe, [string]$Switches, [string]$LogName) {
    $log = Join-Path $LogDir $LogName
    Write-Host "Running $(Split-Path -Leaf $Exe) $Switches"
    $run = Start-Process -FilePath $Exe -ArgumentList "$Switches /norestart /log `"$log`"" -PassThru
    # A setup that never ends must not hold the job: after the deadline it is stopped and the check fails.
    if (-not $run.WaitForExit($SetupDeadlineSeconds * 1000)) {
        Stop-Process -Id $run.Id -Force -ErrorAction SilentlyContinue
        throw "$(Split-Path -Leaf $Exe) $Switches did not finish in $SetupDeadlineSeconds seconds and was stopped (log: $log)"
    }
    # 0 is done; 3010 is "done, a restart is pending", which a quiet setup may answer.
    if ($run.ExitCode -notin 0, 3010) { throw "$(Split-Path -Leaf $Exe) $Switches answered $($run.ExitCode) (log: $log)" }
}

function Assert-Installed([string]$Version, [string]$What) {
    $entries = Get-VisibleEntries
    if ($entries.Count -ne 1) { throw "$What : Apps and features shows $($entries.Count) OccipLab Connector entries, expected one" }
    if ($entries[0].DisplayVersion -ne $Version) { throw "$What : the entry is version $($entries[0].DisplayVersion), expected $Version" }
    if ((Get-Service -Name OccipLabConnector).Status -ne "Running") { throw "$What : the service is not running" }
    if (-not (Test-Path (Join-Path $programDir "occiplab-connector.exe"))) { throw "$What : the program is not in $programDir" }
    & (Join-Path $programDir "occiplab-connector.exe") status
    if ($LASTEXITCODE -ne 0) { throw "$What : status answered $LASTEXITCODE" }
    Write-Host "OK: $What (one entry, version $Version, service running)"
}

function Assert-Removed([string]$What) {
    if (@(Get-ConnectorEntries).Count -ne 0) { throw "$What : an entry for OccipLab Connector is still registered" }
    if (Get-Service -Name OccipLabConnector -ErrorAction SilentlyContinue) { throw "$What : the service is still there" }
    if (Test-Path $programDir) { throw "$What : the program folder is still there" }
    # Nothing is left except the logs: the credential, caches and layers are gone, the logs stay.
    if (Test-Path $dataDir) {
        $unexpected = Get-ChildItem $dataDir | Select-Object -ExpandProperty Name | Where-Object { $_ -ne "logs" }
        if ($unexpected) { throw "$What : left behind in the data folder: $($unexpected -join ', ')" }
    }
    Write-Host "OK: $What (no entry, no service, no program folder, only the logs left)"
}

if (@(Get-ConnectorEntries).Count -ne 0 -or (Get-Service -Name OccipLabConnector -ErrorAction SilentlyContinue)) {
    throw "OccipLab Connector is already installed on this machine; this check needs a clean one"
}

# 1 and 2: setup.exe, then the newer setup.exe.
Invoke-Setup $OldSetup "/quiet" "1-install-old-setup.log"
Assert-Installed $OldVersion "install of the $OldVersion setup.exe"
Set-Content $marker "kept"
Invoke-Setup $NewSetup "/quiet" "2-upgrade-new-setup.log"
Assert-Installed $NewVersion "upgrade to the $NewVersion setup.exe"
if (-not (Test-Path $marker)) { throw "the upgrade did not keep the data folder" }

# 3: uninstall.
Invoke-Setup $NewSetup "/uninstall /quiet" "3-uninstall.log"
Assert-Removed "uninstall after the setup.exe upgrade"
if (Test-Path $marker) { Remove-Item $marker -Force }

# 4 and 5: an MSI installed on its own, then taken over by the newer setup.exe.
Write-Host "Installing the $OldVersion MSI by itself"
$msi = Start-Process msiexec.exe -ArgumentList "/i `"$OldMsi`" /qn /norestart /l*v `"$(Join-Path $LogDir '4-install-old-msi.log')`"" -Wait -PassThru
if ($msi.ExitCode -ne 0) { throw "msiexec answered $($msi.ExitCode) for the $OldVersion MSI" }
if ((Get-Service -Name OccipLabConnector).Status -ne "Running") { throw "the service is not running after the MSI install" }
Set-Content $marker "kept"
Invoke-Setup $NewSetup "/quiet" "4-upgrade-msi-to-new-setup.log"
Assert-Installed $NewVersion "upgrade from the $OldVersion MSI to the $NewVersion setup.exe"
if (-not (Test-Path $marker)) { throw "the MSI to setup.exe upgrade did not keep the data folder" }
Invoke-Setup $NewSetup "/uninstall /quiet" "5-uninstall.log"
Assert-Removed "uninstall after the MSI to setup.exe upgrade"

Write-Host "All setup.exe checks passed."
