# Phase 0 spike S4 (spec Phase 0 item 4): sequential read throughput of an existing Drive file for different
# parallel-stream counts and chunk sizes. The spec asks for a 1 GB file; uploading one is impractical on a slow uplink,
# so this uses any large file already on a TEST account (default 40 MB). Restarts the Core this script starts; restores config.json.
# Usage: scripts\spike_range.ps1 -File 'Y:\darknessanonymous37\cv-test-2\file_41943040.bin'
param([Parameter(Mandatory)][string]$File, [int]$Repeats = 2)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$core = Join-Path $root 'src\CloudVault.Core\bin\Debug\net10.0-windows\CloudVault.Core.exe'
$cfgPath = Join-Path $env:LOCALAPPDATA 'CloudVault\config.json'
$bak = "$cfgPath.spikebak"
function Rpc([string[]]$a) { & $core --rpc @a 2>$null }

function Restart-Core($streams, $chunk) {
    $cfg = Get-Content $bak -Raw | ConvertFrom-Json
    $cache = if ($cfg.PSObject.Properties['cache']) { $cfg.cache } else { $n = [pscustomobject]@{}; $cfg | Add-Member cache $n; $n }
    foreach ($kv in @{ streamsPerFile = $streams; initialChunkMb = $chunk; maxChunkMb = $chunk }.GetEnumerator()) {
        if ($cache.PSObject.Properties[$kv.Key]) { $cache.($kv.Key) = $kv.Value } else { $cache | Add-Member $kv.Key $kv.Value }
    }
    $cfg | ConvertTo-Json -Depth 10 | Set-Content $cfgPath -Encoding utf8
    Get-Process CloudVault.Core, CloudVault.Tray -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 3
    Start-Process $core -ArgumentList '--background', '--dev', '--no-tray' -WindowStyle Hidden
    Start-Sleep 25
}

Copy-Item $cfgPath $bak -Force
try {
    foreach ($combo in @(@(1, 16), @(2, 16), @(4, 16), @(8, 16), @(4, 4), @(4, 64))) {
        $streams, $chunk = $combo
        Restart-Core $streams $chunk
        $rates = @()
        for ($r = 0; $r -lt $Repeats; $r++) {
            Start-Sleep 65   # files read in the last 60 s are protected from "free up space"
            $used0 = ((Rpc 'cache') -join "`n" | ConvertFrom-Json).UsedBytes
            Rpc 'free', $File | Out-Null; Start-Sleep 3
            $used1 = ((Rpc 'cache') -join "`n" | ConvertFrom-Json).UsedBytes
            if ($used1 -ge $used0) { throw "free did not evict the file (cache $used0 -> $used1)" }
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $fs = [IO.File]::Open($File, 'Open', 'Read', 'Read'); $buf = New-Object byte[] (1MB); $total = 0L
            while (($n = $fs.Read($buf, 0, $buf.Length)) -gt 0) { $total += $n }
            $fs.Dispose(); $rates += ($total / 1MB / $sw.Elapsed.TotalSeconds)
        }
        "RESULT streams=$streams chunk=${chunk}MiB  {0:N0} MB, runs: {1}" -f ($total / 1MB), (($rates | % { '{0:N1} MB/s' -f $_ }) -join ', ')
    }
}
finally {
    if (Test-Path $bak) { Move-Item $bak $cfgPath -Force }
}
