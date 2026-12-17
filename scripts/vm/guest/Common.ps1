# Helpers shared by guest test scripts (run inside the VM).
$script:Results = 'C:\CloudVaultTest\results.txt'
Set-Content $script:Results "CloudVault VM test $(Get-Date -Format s)"
function Check([string]$Name, [scriptblock]$Test) {
    try { if (& $Test) { Add-Content $script:Results "PASS $Name" } else { Add-Content $script:Results "FAIL $Name" } }
    catch { Add-Content $script:Results "FAIL $Name -- $($_.Exception.Message)" }
}
function Wait-Until([scriptblock]$Cond, [int]$Seconds = 60) {
    $end = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $end) { if (& $Cond) { return $true }; Start-Sleep 1 }
    return $false
}
function Install-WinFsp {
    if (Test-Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp') { return }
    $rel = Invoke-RestMethod 'https://api.github.com/repos/winfsp/winfsp/releases/latest' -Headers @{ 'User-Agent' = 'CloudVault-test' }
    $asset = $rel.assets | Where-Object name -like 'winfsp-*.msi' | Select-Object -First 1
    $msi = "C:\CloudVaultTest\$($asset.name)"
    Invoke-WebRequest $asset.browser_download_url -OutFile $msi
    Start-Process msiexec.exe -ArgumentList '/i', $msi, '/qn', 'ADDLOCAL=F.Main,F.User' -Wait
}

# Start-Process -Wait also waits for every process the installer started (CloudVault.Core launched by the MSI keeps running), so wait for the installer process only.
function Run-Wait($file, [string[]]$arguments) {
    $p = [System.Diagnostics.Process]::Start((New-Object System.Diagnostics.ProcessStartInfo($file, ($arguments -join ' '))))
    $p.WaitForExit(); $p
}
