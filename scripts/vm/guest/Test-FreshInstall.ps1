# Runs inside a CLEAN VM (no WinFsp, no CloudVault): the exact first-time experience of a user who downloads CloudVault-Setup.exe.
. C:\CloudVaultTest\Common.ps1
$install = Join-Path $env:LOCALAPPDATA 'Programs\CloudVault'
$task = "CloudVault\Core ($env:USERNAME)"

Check 'setup program runs and installs WinFsp and CloudVault' {
    $p = Run-Wait 'C:\CloudVaultTest\CloudVault-Setup.exe' '/quiet','/log','C:\CloudVaultTest\bundle.log'
    ($p.ExitCode -in 0, 3010) -and (Test-Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp') -and (Test-Path "$install\CloudVault.Core.exe") }
Check 'tray icon process is running right after the first install' { Wait-Until { Get-Process CloudVault.Tray -ErrorAction SilentlyContinue } 40 }
Check 'drive service is running right after the first install' { Wait-Until { Get-Process CloudVault.Core -ErrorAction SilentlyContinue } 60 }
Check 'the drive is mounted' { Wait-Until { Get-PSDrive -PSProvider FileSystem | Where-Object { $_.DisplayRoot -like '\\cloudvault*' } } 90 }
Check 'the app window opens by itself on first run' {
    Add-Type -AssemblyName UIAutomationClient
    Wait-Until { [bool]([System.Windows.Automation.AutomationElement]::RootElement.FindFirst('Children', (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'CloudVault')))) } 30 }
Check 'desktop shortcut exists' { Test-Path (Join-Path ([Environment]::GetFolderPath('Desktop')) 'CloudVault.lnk') }
Check 'start menu shortcut exists' { Test-Path (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\CloudVault\CloudVault.lnk') }
Check 'start at sign-in is registered' { schtasks /Query /TN $task 2>$null | Out-Null; $LASTEXITCODE -eq 0 }
Check 'drive service is NOT running elevated' {
    $c = Get-Process CloudVault.Core -ErrorAction SilentlyContinue | Select-Object -First 1
    $o = (Get-CimInstance Win32_Process -Filter "ProcessId=$($c.Id)")
    $owner = Invoke-CimMethod -InputObject $o -MethodName GetOwner
    $owner.User -eq $env:USERNAME }
Check 'everything still runs after a sign-out style restart of the tray' {
    Get-Process CloudVault.Tray | Stop-Process -Force; Start-Sleep 2
    Start-Process "$install\CloudVault.Tray.exe"; Wait-Until { Get-Process CloudVault.Tray -ErrorAction SilentlyContinue } 15 }
