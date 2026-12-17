# Fetches the official WinFsp MSI used by the setup bundle and verifies its SHA-256 (published by the WinFsp release on GitHub).
param([string]$Version = '2.2.26323', [string]$Tag = 'v2.2', [string]$Sha256 = '36ce01f9eedbbe6842b7fb4bedc79d7d4f71983e8aceb6877b46a07b331c7e19')
$ErrorActionPreference = 'Stop'
$dir = Join-Path $PSScriptRoot '..\installer\prereq'; New-Item $dir -ItemType Directory -Force | Out-Null
$file = Join-Path $dir "winfsp-$Version.msi"
if (-not (Test-Path $file)) { Invoke-WebRequest "https://github.com/winfsp/winfsp/releases/download/$Tag/winfsp-$Version.msi" -OutFile $file }
$actual = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $Sha256) { Remove-Item $file -Force; throw "WinFsp MSI hash mismatch ($actual); deleted." }
"WinFsp $Version OK ($file)"
