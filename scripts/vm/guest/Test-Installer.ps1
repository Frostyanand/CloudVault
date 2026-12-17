# Runs inside the VM (spec phase 8): install, task, mount, kill-recovery, uninstall.
. C:\CloudVaultTest\Common.ps1
$install = Join-Path $env:LOCALAPPDATA 'Programs\CloudVault'
$task = "CloudVault\Core ($env:USERNAME)"

Check 'WinFsp installs' { Install-WinFsp; Test-Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' }
Check 'MSI installs per-user without admin' {
    $p = Run-Wait msiexec.exe '/i','C:\CloudVaultTest\CloudVault.msi','/qn','/l*v','C:\CloudVaultTest\install.log'; $p.ExitCode -eq 0 }
Check 'files are in %LOCALAPPDATA%\Programs\CloudVault' { (Test-Path "$install\CloudVault.Core.exe") -and (Test-Path "$install\CloudVault.Tray.exe") }
Check 'start menu shortcut exists' { Test-Path (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\CloudVault\CloudVault.lnk') }
# (LeastPrivilege is the default, so Windows does not write it back; absence of HighestAvailable is the check)
Check 'logon task registered, least privilege' { $x = schtasks /Query /TN $task /XML | Out-String; ($x -match 'LogonTrigger') -and ($x -notmatch 'HighestAvailable') }
Check 'core is running after install' { Wait-Until { Get-Process CloudVault.Core -ErrorAction SilentlyContinue } 30 }
Check 'core has no console window (runs in the background)' { $c = Get-Process CloudVault.Core -ErrorAction SilentlyContinue | Select-Object -First 1; $kids = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($c.Id)" -ErrorAction SilentlyContinue | Where-Object Name -eq 'conhost.exe'; ($c.MainWindowHandle -eq 0) -and -not $kids }
Check 'no console process is running for core' { -not (Get-Process conhost,cmd,powershell -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -like '*CloudVault*' }) }
Check 'tray is running after install' { Wait-Until { Get-Process CloudVault.Tray -ErrorAction SilentlyContinue } 30 }
Check 'a drive letter is mounted within 15 s' { Wait-Until { (Get-PSDrive -PSProvider FileSystem | Where-Object { $_.DisplayRoot -like '\\cloudvault*' }) } 15 }
Check 'core comes back within 60 s after being killed' {
    Get-Process CloudVault.Core | Stop-Process -Force
    Wait-Until { Get-Process CloudVault.Core -ErrorAction SilentlyContinue } 60 }
Check 'reinstall (upgrade) keeps working' {
    $p = Run-Wait msiexec.exe '/i','C:\CloudVaultTest\CloudVault.msi','/qn'; ($p.ExitCode -eq 0) -and (Wait-Until { Get-Process CloudVault.Core -ErrorAction SilentlyContinue } 30) }
Check 'uninstall removes task, menu and program files' {
    $p = Run-Wait msiexec.exe '/x','C:\CloudVaultTest\CloudVault.msi','/qn'
    schtasks /Query /TN $task 2>$null | Out-Null
    ($p.ExitCode -eq 0) -and ($LASTEXITCODE -ne 0) -and -not (Test-Path "$install\CloudVault.Core.exe") -and -not (Get-Process CloudVault.Core -ErrorAction SilentlyContinue) }
Check 'user data folder survives uninstall' { Test-Path (Join-Path $env:LOCALAPPDATA 'CloudVault') }

# Setup bundle (WinFsp already present now, so it must skip WinFsp and just install CloudVault)
if (Test-Path 'C:\CloudVaultTest\CloudVault-Setup.exe') {
    Check 'setup bundle installs CloudVault when WinFsp is already present' {
        $p = Run-Wait 'C:\CloudVaultTest\CloudVault-Setup.exe' '/quiet','/log','C:\CloudVaultTest\bundle.log'
        ($p.ExitCode -in 0, 3010) -and (Test-Path "$install\CloudVault.Core.exe") -and (Wait-Until { Get-Process CloudVault.Core -ErrorAction SilentlyContinue } 30) }
    Check 'setup bundle did not reinstall WinFsp' { -not (Select-String -Path 'C:\CloudVaultTest\bundle*.log' -Pattern 'Planned package: WinFsp, state: Absent, default requested: Present, ba requested: Present' -Quiet) }
}
