# Upgrades from the earlier (Foundry) build to this one, and proves that a failed upgrade leaves the earlier install running (#335 phase C, #412).
#
#   build/check-legacy-upgrade.ps1 -OldMsi <earlier msi> -OldSetup <earlier setup.exe> -NewMsi <msi> -NewSetup <setup.exe> -LogDir build/logs
#
# It INSTALLS and REMOVES the connector (services, files under Program Files and ProgramData, a local test user): run it only on a throw-away
# machine such as the installer workflow's windows-latest runner, elevated. Every scenario starts from a cleaned machine and stops at the first
# failed check. The files it reads or writes in the old install: the earlier install's data folder with a planted config\credential.bin.
#
# Scenarios (each through the MSI and through the setup.exe, except where noted):
#   good upgrade     old install, credential planted, upgrade: the new service runs on its virtual account, the old service, program folder and
#                    data folder are gone, the new data root is owned by Administrators with a protected ACL
#   forced failure   the new data folder is pre-created by a standard user, so the new install refuses it and the upgrade fails: the old
#                    service runs again, the credential is byte for byte the planted one, the pre-created folder is untouched (same owner, same
#                    file), no new service is left
#   injection        (MSI only) the same forced failure with LEGACYCLI and legacycli given on the msiexec command line: still only the real old
#                    program runs, a command line value for the rollback property is ignored

param(
    [Parameter(Mandatory = $true)] [string]$OldMsi,
    [Parameter(Mandatory = $true)] [string]$OldSetup,
    [Parameter(Mandatory = $true)] [string]$NewMsi,
    [Parameter(Mandatory = $true)] [string]$NewSetup,
    [Parameter(Mandatory = $true)] [string]$LogDir,
    [string]$NewVersion = "0.6.0"
)

$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogDir = (Resolve-Path $LogDir).Path
$OldMsi = (Resolve-Path $OldMsi).Path
$OldSetup = (Resolve-Path $OldSetup).Path
$NewMsi = (Resolve-Path $NewMsi).Path
$NewSetup = (Resolve-Path $NewSetup).Path

$oldService = "FoundryConnector"
$newService = "OccipLabConnector"
$oldProgram = Join-Path $env:ProgramFiles "Foundry Connector"
$newProgram = Join-Path $env:ProgramFiles "OccipLab Connector"
$oldData = Join-Path $env:ProgramData "FoundryConnector"
$newData = Join-Path $env:ProgramData "OccipLabConnector"
$credential = Join-Path $oldData "config\credential.bin"
$realLegacyCli = Join-Path $oldProgram "foundry-connector.exe"
$stdUser = "occiplabstd"
$deadline = 600

# ---- helpers ----------------------------------------------------------------------------------------------------------------------------

function Wait-Until([scriptblock]$Condition, [int]$Seconds, [string]$What) {
    $end = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $end) {
        if (& $Condition) { return }
        Start-Sleep -Seconds 2
    }
    throw "timed out after $Seconds seconds waiting for: $What"
}

function Test-ServiceRunning([string]$Name) {
    $s = Get-Service -Name $Name -ErrorAction SilentlyContinue
    return ($null -ne $s -and $s.Status -eq "Running")
}

function Test-ServiceGone([string]$Name) {
    return ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue))
}

# msiexec or a setup.exe, with a log file. Returns the exit code; the caller decides what a good one is.
function Invoke-Installer([string]$Exe, [string]$Arguments, [string]$LogName) {
    $log = Join-Path $LogDir $LogName
    $withLog = if ((Split-Path -Leaf $Exe) -ieq "msiexec.exe") { "$Arguments /l*v `"$log`"" } else { "$Arguments /log `"$log`"" }
    Write-Host "Running $(Split-Path -Leaf $Exe) $Arguments"
    $run = Start-Process -FilePath $Exe -ArgumentList $withLog -PassThru
    if (-not $run.WaitForExit($deadline * 1000)) {
        Stop-Process -Id $run.Id -Force -ErrorAction SilentlyContinue
        throw "$(Split-Path -Leaf $Exe) $Arguments did not finish in $deadline seconds and was stopped (log: $log)"
    }
    return $run.ExitCode
}

function Assert-Success([int]$Code, [string]$What) {
    # 0 is done; 3010 is "done, a restart is pending".
    if ($Code -notin 0, 3010) { throw "$What answered $Code" }
}

# Turns a privilege on in this process's token (an elevated administrator has it, switched off).
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class TokenPrivilege {
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attributes; }
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    public static void Enable(string name) {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) throw new System.ComponentModel.Win32Exception();
        TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES { Count = 1, Attributes = 2 };
        if (!LookupPrivilegeValue(null, name, out tp.Luid)) throw new System.ComponentModel.Win32Exception();
        if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
        if (Marshal.GetLastWin32Error() != 0) throw new System.ComponentModel.Win32Exception();
    }
}
"@

function Remove-Tree([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    # The protected folders are not ours by owner or by ACL: take them, then delete. Best effort, the next check sees what is left.
    & takeown.exe /f $Path /r /d y 2>&1 | Out-Null
    & icacls.exe $Path /grant "*S-1-5-32-544:(OI)(CI)F" /t /c /q 2>&1 | Out-Null
    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
}

# The state every scenario starts from: neither product installed, neither service, neither folder, no test user.
function Reset-Machine {
    Get-Process -Name "OccipLab.Connector.Tray", "FoundryConnector.Tray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $keys = @("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*", "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*")
    $entries = @(Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -in "OccipLab Connector", "Foundry Connector" })
    # Bundles first (their own uninstall removes their MSI), then any MSI left on its own.
    foreach ($e in $entries | Where-Object { $_.QuietUninstallString }) {
        Write-Host "Reset: removing the bundle $($e.DisplayName) $($e.DisplayVersion)"
        Start-Process -FilePath "cmd.exe" -ArgumentList "/c $($e.QuietUninstallString)" -Wait | Out-Null
    }
    $entries = @(Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -in "OccipLab Connector", "Foundry Connector" })
    foreach ($e in $entries | Where-Object { $_.PSChildName -match '^\{[0-9A-Fa-f-]{36}\}$' }) {
        Write-Host "Reset: removing the MSI $($e.DisplayName) $($e.DisplayVersion)"
        Start-Process -FilePath "msiexec.exe" -ArgumentList "/x $($e.PSChildName) /qn /norestart" -Wait | Out-Null
    }
    foreach ($name in $oldService, $newService) {
        if (Get-Service -Name $name -ErrorAction SilentlyContinue) {
            & sc.exe stop $name 2>&1 | Out-Null
            Start-Sleep -Seconds 3
            & sc.exe delete $name 2>&1 | Out-Null
        }
    }
    Remove-Tree $oldProgram
    Remove-Tree $newProgram
    Remove-Tree $oldData
    Remove-Tree $newData
    if (Get-LocalUser -Name $stdUser -ErrorAction SilentlyContinue) { Remove-LocalUser -Name $stdUser }
    $run = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
    foreach ($n in "OccipLabConnectorTray", "FoundryConnectorTray") { Remove-ItemProperty -Path $run -Name $n -ErrorAction SilentlyContinue }
    Wait-Until { (Test-ServiceGone $oldService) -and (Test-ServiceGone $newService) } 60 "both services removed by the reset"
}

function Install-Old([string]$Kind, [string]$Name) {
    if ($Kind -eq "msi") {
        Assert-Success (Invoke-Installer "msiexec.exe" "/i `"$OldMsi`" /qn /norestart" "$Name-1-install-old.log") "the earlier MSI"
    } else {
        Assert-Success (Invoke-Installer $OldSetup "/quiet /norestart" "$Name-1-install-old.log") "the earlier setup.exe"
    }
    Wait-Until { Test-ServiceRunning $oldService } 90 "the earlier $oldService service to run after its install"
    if (-not (Test-Path $realLegacyCli)) { throw "the earlier install is not in $oldProgram" }
    # Any bytes will do: the new program must not need to read them, and a failed upgrade must leave them exactly as they were.
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $credential) | Out-Null
    $bytes = New-Object byte[] 96
    (New-Object System.Random 4121).NextBytes($bytes)
    [IO.File]::WriteAllBytes($credential, $bytes)
    return (Get-FileHash -Algorithm SHA256 -Path $credential).Hash
}

function Assert-GoodUpgrade([string]$What) {
    Wait-Until { Test-ServiceRunning $newService } 90 "$What : the $newService service to run"
    $config = & sc.exe qc $newService | Out-String
    if ($config -notmatch 'NT SERVICE\\OccipLabConnector') { throw "$What : the new service is not on NT SERVICE\OccipLabConnector" }
    Wait-Until { Test-ServiceGone $oldService } 60 "$What : the $oldService service to be gone"
    # A running earlier tray may keep its folder until it exits: tolerated only for the program folder and only while such a process runs.
    $stillThere = Test-Path $oldProgram
    if ($stillThere) {
        $holders = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($oldProgram, [StringComparison]::OrdinalIgnoreCase) })
        if ($holders.Count -eq 0) { throw "$What : $oldProgram is still there" }
        Write-Host "::notice::$What : $oldProgram is a pending delete (an earlier program is still running)"
    }
    Wait-Until { -not (Test-Path $oldData) } 60 "$What : $oldData to be gone"
    $acl = Get-Acl $newData
    $admins = New-Object Security.Principal.SecurityIdentifier "S-1-5-32-544"
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $admins) { throw "$What : $newData is owned by $($acl.Owner), not Administrators" }
    if (-not $acl.AreAccessRulesProtected) { throw "$What : the ACL of $newData is not protected" }
    $ids = $acl.Access | ForEach-Object { $_.IdentityReference.ToString() }
    if ($ids | Where-Object { $_ -match 'BUILTIN\\Users|Everyone|Authenticated Users' }) { throw "$What : a broad group is on $newData ($($ids -join ', '))" }
    Write-Host "OK: $What (new service running on its virtual account, earlier service, program folder and data folder gone, new root owned by Administrators with a protected ACL)"
}

# The new data folder, pre-created by a local standard user: the new install must refuse it.
function New-PrecreatedFolder {
    $pw = ConvertTo-SecureString ("Aa1!" + [Guid]::NewGuid().ToString("N")) -AsPlainText -Force
    New-LocalUser -Name $stdUser -Password $pw -AccountNeverExpires -PasswordNeverExpires | Out-Null
    Add-LocalGroupMember -SID "S-1-5-32-545" -Member $stdUser -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $newData | Out-Null
    Set-Content -Path (Join-Path $newData "planted-by-user.txt") -Value "mine"
    [TokenPrivilege]::Enable("SeRestorePrivilege")
    [TokenPrivilege]::Enable("SeTakeOwnershipPrivilege")
    $sid = (New-Object Security.Principal.NTAccount("$env:COMPUTERNAME\$stdUser")).Translate([Security.Principal.SecurityIdentifier])
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetOwner($sid)
    [IO.FileSystemAclExtensions]::SetAccessControl((New-Object IO.DirectoryInfo $newData), $security)
    & icacls.exe $newData /grant "${stdUser}:(OI)(CI)F" /q | Out-Null
    $owner = (Get-Acl $newData).GetOwner([Security.Principal.SecurityIdentifier])
    if ($owner -ne $sid) { throw "could not make the standard user the owner of $newData (owner is $owner)" }
    return @{ Sid = $sid; FileHash = (Get-FileHash -Algorithm SHA256 -Path (Join-Path $newData "planted-by-user.txt")).Hash }
}

function Assert-FailedUpgradeRolledBack([string]$What, [string]$CredentialHash, $Pre, [string]$Log) {
    Wait-Until { Test-ServiceRunning $oldService } 90 "$What : the earlier $oldService service to run again after the rollback"
    if (-not (Test-Path $realLegacyCli)) { throw "$What : the earlier program is not back in $oldProgram" }
    if (-not (Test-Path $credential)) { throw "$What : the planted credential.bin is gone" }
    if ((Get-FileHash -Algorithm SHA256 -Path $credential).Hash -ne $CredentialHash) { throw "$What : the planted credential.bin changed" }
    if (-not (Test-ServiceGone $newService)) { throw "$What : a $newService service is left behind" }
    if (-not (Test-Path $newData)) { throw "$What : the pre-created folder $newData is gone" }
    if ((Get-Acl $newData).GetOwner([Security.Principal.SecurityIdentifier]) -ne $Pre.Sid) { throw "$What : the owner of $newData changed" }
    $planted = Join-Path $newData "planted-by-user.txt"
    if (-not (Test-Path $planted) -or (Get-FileHash -Algorithm SHA256 -Path $planted).Hash -ne $Pre.FileHash) { throw "$What : the file in the pre-created folder changed" }
    $others = @(Get-ChildItem -Force $newData | Where-Object { $_.Name -ne "planted-by-user.txt" })
    if ($others.Count -ne 0) { throw "$What : the install put $($others.Name -join ', ') into the pre-created folder" }
    if (Test-Path $newProgram) { throw "$What : $newProgram is left behind" }
    # The log, when it shows the rollback property at all, shows the real program and nothing a command line gave.
    if ($Log -and (Test-Path $Log)) {
        $values = @(Select-String -Path $Log -Pattern 'Property\(.\): legacycli = (.+)$' | ForEach-Object { $_.Matches[0].Groups[1].Value.Trim() })
        if ($values.Count -gt 0 -and $values[-1] -ine $realLegacyCli) { throw "$What : the rollback property ended as '$($values[-1])', not $realLegacyCli" }
    }
    Write-Host "OK: $What (earlier service running again, credential intact, pre-created folder untouched, no new service)"
}

# ---- scenarios ----------------------------------------------------------------------------------------------------------------------------

function Test-GoodUpgrade([string]$Kind) {
    $name = "$Kind-good"
    Write-Host "::group::Good upgrade through the $Kind"
    Reset-Machine
    [void](Install-Old $Kind $name)
    if ($Kind -eq "msi") {
        Assert-Success (Invoke-Installer "msiexec.exe" "/i `"$NewMsi`" /qn /norestart" "$name-2-upgrade.log") "the upgrade MSI"
    } else {
        Assert-Success (Invoke-Installer $NewSetup "/quiet /norestart" "$name-2-upgrade.log") "the upgrade setup.exe"
    }
    Assert-GoodUpgrade "good upgrade through the $Kind"
    if ($Kind -eq "setup") {
        $keys = @("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*", "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*")
        $visible = @(Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq "OccipLab Connector" -and $_.SystemComponent -ne 1 })
        if ($visible.Count -ne 1 -or $visible[0].DisplayVersion -ne $NewVersion) { throw "Apps and features shows $($visible.Count) entries ($($visible.DisplayVersion -join ', ')), expected one at $NewVersion" }
    }
    Write-Host "::endgroup::"
}

function Test-ForcedFailure([string]$Kind, [string]$Variant) {
    $name = "$Kind-$Variant"
    Write-Host "::group::Forced failure through the $Kind ($Variant)"
    Reset-Machine
    $hash = Install-Old $Kind $name
    $pre = New-PrecreatedFolder
    $log = Join-Path $LogDir "$name-2-upgrade.log"
    if ($Kind -eq "msi") {
        $extra = if ($Variant -eq "injection") { " LEGACYCLI=C:\Windows\System32\cmd.exe legacycli=C:\Windows\System32\cmd.exe" } else { "" }
        $code = Invoke-Installer "msiexec.exe" "/i `"$NewMsi`" /qn /norestart$extra" "$name-2-upgrade.log"
    } else {
        $code = Invoke-Installer $NewSetup "/quiet /norestart" "$name-2-upgrade.log"
        $log = $null
    }
    if ($code -in 0, 3010) { throw "$name : the upgrade was meant to fail and answered $code" }
    Write-Host "The upgrade failed as meant (exit code $code)"
    Assert-FailedUpgradeRolledBack "forced failure through the $Kind ($Variant)" $hash $pre $log
    Write-Host "::endgroup::"
}

try {
    Test-GoodUpgrade "msi"
    Test-GoodUpgrade "setup"
    Test-ForcedFailure "msi" "failure"
    Test-ForcedFailure "msi" "injection"
    Test-ForcedFailure "setup" "failure"
    Write-Host "All legacy upgrade checks passed."
} finally {
    # Leave the runner as found, whatever happened.
    try { Reset-Machine } catch { Write-Host "::warning::the final reset failed: $($_.Exception.Message)" }
}
