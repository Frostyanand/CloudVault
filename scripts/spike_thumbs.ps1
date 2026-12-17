# Phase 0 spike S2 (spec 12.4): does FILE_ATTRIBUTE_OFFLINE / RECALL_ON_DATA_ACCESS stop Explorer-style thumbnail reads?
# Makes fresh JPEGs on a TEST account, evicts them from the local cache, asks the Windows shell for a thumbnail of each
# (IShellItemImageFactory.GetImage, which is what Explorer's large-icon view uses) and reports how many bytes CloudVault
# had to download. Restarts Core (the one this script starts) with the attribute mode under test; restores config after.
# Usage: scripts\spike_thumbs.ps1 -Mode offline|none|recall -Folder 'Y:\darknessanonymous37' [-Count 40]
param([Parameter(Mandatory)][ValidateSet('offline', 'none', 'recall')][string]$Mode, [Parameter(Mandatory)][string]$Folder, [int]$Count = 40)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$core = Join-Path $root 'src\CloudVault.Core\bin\Debug\net10.0-windows\CloudVault.Core.exe'
$cfgPath = Join-Path $env:LOCALAPPDATA 'CloudVault\config.json'
$bak = "$cfgPath.spikebak"

Add-Type -AssemblyName System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Thumb {
  [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
  [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm); }
  [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
  static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
  [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
  public static int Get(string path, int px) {
    var iid = new Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"); IShellItemImageFactory f;
    SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out f);
    IntPtr h; int hr = f.GetImage(new SIZE { cx = px, cy = px }, 0, out h);
    if (hr == 0 && h != IntPtr.Zero) DeleteObject(h);
    return hr;
  }
}
'@

function Rpc([string[]]$a) { & $core --rpc @a 2>$null }
function CacheBytes { ((Rpc 'cache') -join "`n" | ConvertFrom-Json).UsedBytes }

# --- set the attribute mode in config.json, restart Core ---
if (Test-Path $cfgPath) { Copy-Item $cfgPath $bak -Force }
try {
    $cfg = if (Test-Path $cfgPath) { Get-Content $cfgPath -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
    $attr = [pscustomobject]@{ markUncachedOffline = ($Mode -ne 'none'); useRecallOnDataAccess = ($Mode -eq 'recall') }
    if ($cfg.PSObject.Properties['attributes']) { $cfg.attributes = $attr } else { $cfg | Add-Member attributes $attr }
    $cfg | ConvertTo-Json -Depth 10 | Set-Content $cfgPath -Encoding utf8
    Get-Process CloudVault.Core, CloudVault.Tray -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 3
    Start-Process $core -ArgumentList '--background', '--dev', '--no-tray' -WindowStyle Hidden
    Start-Sleep 25
    if (-not (Test-Path $Folder)) { throw "mount $Folder not available" }

    # --- fresh JPEGs (random noise = poorly compressible, so each is a few hundred KB) ---
    $work = Join-Path $Folder ("cv-thumbs-" + $Mode + "-" + (Get-Random -Maximum 99999))
    New-Item -ItemType Directory $work | Out-Null
    $rng = New-Object Random
    for ($i = 0; $i -lt $Count; $i++) {
        $bmp = New-Object System.Drawing.Bitmap 640, 480
        $data = $bmp.LockBits((New-Object System.Drawing.Rectangle 0, 0, 640, 480), 'WriteOnly', 'Format32bppArgb')
        $buf = New-Object byte[] ($data.Stride * 480); $rng.NextBytes($buf)
        [Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length); $bmp.UnlockBits($data)
        $bmp.Save((Join-Path $work ("img{0:D3}.jpg" -f $i)), [Drawing.Imaging.ImageFormat]::Jpeg); $bmp.Dispose()
    }
    $total = (Get-ChildItem $work | Measure-Object Length -Sum).Sum
    "files: $Count, $([int]($total/1KB)) KB total"

    # --- wait for the uploads to finish, then evict the local copies so the files are 'not cached' ---
    $quiet = 0
    for ($t = 0; $t -lt 180 -and $quiet -lt 4; $t++) {
        Start-Sleep 3
        $q = (Rpc 'status') -join "`n" | ConvertFrom-Json
        if (($q.OpsRunning + $q.OpsQueued) -eq 0) { $quiet++ } else { $quiet = 0 }
    }
    # finished uploads stay in staging for 60 s before the cache adopts them; only then can they be freed
    Start-Sleep 75
    Rpc 'free', $work | Out-Null
    Start-Sleep 3
    $before = CacheBytes
    $attrs = (Get-Item (Join-Path $work 'img000.jpg')).Attributes
    "attributes of an uncached file: $attrs"
    $cached = (Get-ChildItem $work | ? { -not ($_.Attributes -band 0x1000) -and -not ($_.Attributes -band 0x400000) }).Count
    if ($Mode -ne 'none' -and $cached -gt 0) { throw "$cached of $Count files still look cached; the test would be meaningless" }

    # --- ask the shell for large-icon thumbnails of every file ---
    $ok = 0; $fail = 0; $sw = [Diagnostics.Stopwatch]::StartNew()
    foreach ($f in Get-ChildItem $work) { if ([Thumb]::Get($f.FullName, 256) -eq 0) { $ok++ } else { $fail++ } }
    Start-Sleep 2
    $after = CacheBytes
    "thumbnail calls: $ok returned an image, $fail failed, $([int]$sw.Elapsed.TotalSeconds) s"
    $dl = $after - $before
    "RESULT mode=$Mode downloaded_for_thumbnails=$([int]($dl/1KB)) KB of $([int]($total/1KB)) KB ($([int](100*$dl/[Math]::Max(1,$total)))%)"

    Remove-Item $work -Recurse -Force   # to Drive trash
}
finally {
    if (Test-Path $bak) { Move-Item $bak $cfgPath -Force }
}
