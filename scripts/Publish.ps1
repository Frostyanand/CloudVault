# Publishes Core and Tray into one self-contained folder (artifacts\publish). See docs/DECISIONS_LOG.md D-020.
param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'artifacts\publish'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
foreach ($p in 'Core', 'Tray') {
    dotnet publish "$root\src\CloudVault.$p" -c $Configuration -r win-x64 --self-contained true -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish $p failed" }
}
Get-ChildItem $out -Filter *.pdb | Remove-Item
"{0:N0} MB in {1} files" -f ((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB), (Get-ChildItem $out -Recurse -File).Count
