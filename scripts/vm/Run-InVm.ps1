<#
.SYNOPSIS
  Runs a guest script inside the CloudVault test VM from a clean snapshot and brings the results back.
.DESCRIPTION
  Needs scripts\vm\vm.local.json (copy vm.local.json.example; git-ignored). The VM must be Windows 11 x64 with VMware Tools and a snapshot
  named in the file (default "clean-base"), taken while logged in as the guest user. Nothing here touches your real PC.
.EXAMPLE
  .\scripts\vm\Run-InVm.ps1 -GuestScript .\scripts\vm\guest\Test-Installer.ps1
#>
param(
    [Parameter(Mandatory)][string]$GuestScript,
    [switch]$KeepRunning,
    [int]$TimeoutMinutes = 30
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$cfgPath = Join-Path $PSScriptRoot 'vm.local.json'
if (-not (Test-Path $cfgPath)) { throw "Create $cfgPath from vm.local.json.example first." }
$cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
$vmrun = if ($cfg.vmrun) { $cfg.vmrun } else { 'C:\Program Files (x86)\VMware\VMware Workstation\vmrun.exe' }
$vp = if ($cfg.vmEncryptionPassword) { @('-vp', $cfg.vmEncryptionPassword) } else { @() }   # encrypted VMs (Win11 TPM) need this
function Vm { & $vmrun -T ws @vp @args; if ($LASTEXITCODE -ne 0) { throw "vmrun $($args -join ' ') failed ($LASTEXITCODE)" } }
function Guest { Vm -gu $cfg.guestUser -gp $cfg.guestPassword @args }

$msi = Join-Path $root 'installer\CloudVault.Installer\bin\x64\Release\CloudVault.msi'
if (-not (Test-Path $msi)) { throw 'Build the installer first: scripts\Build-Installer.ps1' }
$out = Join-Path $root ('artifacts\vm-results\' + (Get-Date -Format 'yyyyMMdd-HHmmss')); New-Item $out -ItemType Directory -Force | Out-Null

Write-Host 'Reverting to snapshot and starting the VM...'
Vm revertToSnapshot $cfg.vmx $cfg.snapshot
Vm start $cfg.vmx gui
try {
    # checkToolsState is unreliable on encrypted VMs (stays 'installed'), so probe the guest itself until it answers
    $deadline = (Get-Date).AddMinutes(6); $ready = $false
    do {
        Start-Sleep 5
        & $vmrun -T ws @vp -gu $cfg.guestUser -gp $cfg.guestPassword listProcessesInGuest $cfg.vmx *> $null
        $ready = ($LASTEXITCODE -eq 0)
    } until ($ready -or (Get-Date) -gt $deadline)
    if (-not $ready) { throw 'The VM did not answer (VMware Tools or the guest login is not working).' }
    Start-Sleep 20   # let the desktop finish loading

    $g = 'C:\CloudVaultTest'
    Guest createDirectoryInGuest $cfg.vmx $g
    Guest copyFileFromHostToGuest $cfg.vmx $msi "$g\CloudVault.msi"
    Guest copyFileFromHostToGuest $cfg.vmx (Resolve-Path $GuestScript) "$g\run.ps1"
    $setup = Join-Path $root 'installer\CloudVault.Bundle\bin\Release\CloudVault-Setup.exe'
    if (Test-Path $setup) { Guest copyFileFromHostToGuest $cfg.vmx $setup "$g\CloudVault-Setup.exe" }
    $helper = Join-Path $PSScriptRoot 'guest\Common.ps1'
    Guest copyFileFromHostToGuest $cfg.vmx $helper "$g\Common.ps1"

    # WinFsp is a per-machine install. A non-interactive vmrun program runs elevated (no UAC prompt), the interactive one does not, so install it here.
    $winfsp = Get-ChildItem (Join-Path $root 'installer\prereq') -Filter 'winfsp-*.msi' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($winfsp) {
        Write-Host 'Installing WinFsp in the VM (elevated)...'
        Guest copyFileFromHostToGuest $cfg.vmx $winfsp.FullName "$g\winfsp.msi"
        Guest copyFileFromHostToGuest $cfg.vmx (Join-Path $PSScriptRoot 'guest\Install-Prereqs.ps1') "$g\Install-Prereqs.ps1"
        Guest runProgramInGuest $cfg.vmx 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' '-NoProfile' '-ExecutionPolicy' 'Bypass' '-File' "$g\Install-Prereqs.ps1"
    }

    Write-Host "Running $(Split-Path $GuestScript -Leaf) in the VM..."
    # -interactiveGuest so the tray and drive are visible to the logged-in user session
    $job = Start-Job { param($v, $c, $g) & $v -T ws $(if ($c.vmEncryptionPassword) { '-vp'; $c.vmEncryptionPassword }) -gu $c.guestUser -gp $c.guestPassword runProgramInGuest $c.vmx -activeWindow -interactive 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -NoProfile -ExecutionPolicy Bypass -File "$g\run.ps1" } -ArgumentList $vmrun, $cfg, $g
    if (-not (Wait-Job $job -Timeout ($TimeoutMinutes * 60))) { Stop-Job $job; Write-Warning 'Timed out.' }
    Receive-Job $job -ErrorAction SilentlyContinue | Out-Null

    Guest copyFileFromGuestToHost $cfg.vmx "$g\results.txt" "$out\results.txt"
    try { Guest copyFileFromGuestToHost $cfg.vmx "$g\screens.zip" "$out\screens.zip" } catch { }
    Get-Content "$out\results.txt"
    if (Select-String -Path "$out\results.txt" -Pattern '^FAIL' -Quiet) { $script:failed = $true }
}
finally {
    if (-not $KeepRunning) { & $vmrun -T ws @vp stop $cfg.vmx hard | Out-Null }
}
Write-Host "Results in $out"
if ($script:failed) { exit 1 }
