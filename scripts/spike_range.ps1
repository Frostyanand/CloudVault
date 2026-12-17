# Phase 0 spike S4 (spec Phase 0 item 4): sequential read throughput of a 1 GB Drive file for different parallel-stream
# counts and chunk sizes. Uses a TEST account. Restarts the Core that THIS script starts; restores config.json afterwards.
# Usage: scripts\spike_range.ps1 -Folder 'Y:\darknessanonymous37' [-SizeMb 1024]
param([Parameter(Mandatory)][string]$Folder, [int]$SizeMb = 1024)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$core = Join-Path $root 'src\CloudVault.Core\bin\Debug\net10.0-windows\CloudVault.Core.exe'
$cfgPath = Join-Path $env:LOCALAPPDATA 'CloudVault\config.json'
$bak = "$cfgPath.spikebak"
function Rpc([string[]]$a) { & $core --rpc @a 2>$null }

function Restart-Core($streams, $chunk) {
    $cfg = if (Test-Path $bak) { Get-Content $bak -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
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

if (Test-Path $cfgPath) { Copy-Item $cfgPath $bak -Force } else { '{}' | Set-Content $bak }
$work = Join-Path $Folder 'cv-spike-range'
try {
    Restart-Core 4 16
    New-Item -ItemType Directory -Force $work | Out-Null
    $local = Join-Path $env:TEMP 'cv-spike-range.bin'
    if (-not (Test-Path $local) -or (Get-Item $local).Length -ne $SizeMb * 1MB) {
        $fs = [IO.File]::Create($local); $rng = New-Object Random; $buf = New-Object byte[] (4MB)
        for ($i = 0; $i -lt $SizeMb / 4; $i++) { $rng.NextBytes($buf); $fs.Write($buf, 0, $buf.Length) }
        $fs.Dispose()
    }
    $dst = Join-Path $work 'big.bin'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Copy-Item $local $dst -Force
    "copy into the drive: $([int]$sw.Elapsed.TotalSeconds) s (local staging only)"
    $quiet = 0
    for ($t = 0; $t -lt 600 -and $quiet -lt 4; $t++) {   # up to 30 min of upload
        Start-Sleep 3
        $q = (Rpc 'status') -join "`n" | ConvertFrom-Json
        if (($q.OpsRunning + $q.OpsQueued) -eq 0) { $quiet++ } else { $quiet = 0 }
    }
    "upload finished after about $([int]($t * 3 / 60)) min"
    Start-Sleep 75   # staging -> cache adoption

    foreach ($combo in @(@(1, 16), @(2, 16), @(4, 16), @(4, 64), @(4, 256))) {
        $streams, $chunk = $combo
        Restart-Core $streams $chunk
        Rpc 'free', $dst | Out-Null; Start-Sleep 3
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $fs = [IO.File]::Open($dst, 'Open', 'Read', 'Read'); $buf = New-Object byte[] (1MB); $total = 0L
        while (($n = $fs.Read($buf, 0, $buf.Length)) -gt 0) { $total += $n }
        $fs.Dispose(); $s = $sw.Elapsed.TotalSeconds
        "RESULT streams=$streams chunk=${chunk}MiB  {0:N0} MB in {1:N1} s = {2:N1} MB/s" -f ($total / 1MB), $s, ($total / 1MB / $s)
    }
    Remove-Item $work -Recurse -Force   # to Drive trash
}
finally {
    if (Test-Path $bak) { Move-Item $bak $cfgPath -Force }
}
