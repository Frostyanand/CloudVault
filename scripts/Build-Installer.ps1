# Publishes the app and builds installer\CloudVault.Installer\bin\x64\Release\CloudVault.msi
param([string]$Version = '1.0.1')
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\Publish.ps1"
dotnet build "$PSScriptRoot\..\installer\CloudVault.Installer" -c Release -p:ProductVersion=$Version
if ($LASTEXITCODE -ne 0) { throw 'installer build failed' }
Get-FileHash "$PSScriptRoot\..\installer\CloudVault.Installer\bin\x64\Release\CloudVault.msi" -Algorithm SHA256 | Format-List Hash, Path

# Setup bundle: installs WinFsp when missing (one admin prompt), then CloudVault
& "$PSScriptRoot\Get-WinFsp.ps1"
dotnet build "$PSScriptRoot\..\installer\CloudVault.Bundle" -c Release -p:ProductVersion=$Version
if ($LASTEXITCODE -ne 0) { throw 'bundle build failed' }
$exe = "$PSScriptRoot\..\installer\CloudVault.Bundle\bin\Release\CloudVault-Setup.exe"
Get-FileHash $exe -Algorithm SHA256 | Format-List Hash, Path
"SHA-256 for SHA256SUMS.txt:  $((Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())  CloudVault-Setup-$Version.exe"
