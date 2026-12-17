# Live app-compat check: VLC (portable zip in artifacts\vlc) reading, seeking and writing on a mounted CloudVault drive.
# Usage: scripts\test_vlc.ps1 -Folder 'Y:\darknessanonymous37'   (use a TEST account only; deletes go to Drive Trash)
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$vlc = Join-Path $root 'artifacts\vlc\vlc-3.0.24\vlc.exe'
$work = Join-Path $Folder 'cv-vlc-test'
New-Item -ItemType Directory -Force $work | Out-Null
$fail = 0
function Check($name, $ok, $info = '') { if ($ok) { "PASS $name $info" } else { "FAIL $name $info"; $script:fail++ } }

# 1. make a 30 s 44.1 kHz stereo 16-bit sine WAV (~5 MB) directly on the mounted drive
$wav = Join-Path $work 'tone.wav'
$rate = 44100; $secs = 30; $n = $rate * $secs
$ms = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $ms
$bw.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $bw.Write([int](36 + $n * 4)); $bw.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
$bw.Write([int]16); $bw.Write([int16]1); $bw.Write([int16]2); $bw.Write([int]$rate); $bw.Write([int]($rate * 4)); $bw.Write([int16]4); $bw.Write([int16]16)
$bw.Write([Text.Encoding]::ASCII.GetBytes('data')); $bw.Write([int]($n * 4))
for ($i = 0; $i -lt $n; $i++) { $s = [int16](12000 * [Math]::Sin(2 * [Math]::PI * 440 * $i / $rate)); $bw.Write($s); $bw.Write($s) }
$bw.Flush(); [IO.File]::WriteAllBytes($wav, $ms.ToArray())
$sz = (Get-Item $wav).Length
Check 'write 5 MB wav to the drive' ($sz -eq 36 + 8 + $n * 4) "$sz bytes"

# VLC 3.0's dummy interface never quits after a --sout job (it hangs on a plain local disk too), so a run is
# finished when its output file has stopped growing for 6 s; the process is then ended.
function RunVlc($vargs, $out) {
    $p = Start-Process $vlc -ArgumentList $vargs -PassThru -WindowStyle Hidden
    $last = -1; $same = 0; $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($p.WaitForExit(2000)) { return $p.ExitCode }
        $len = if (Test-Path $out) { (Get-Item $out).Length } else { 0 }
        if ($len -gt 0 -and $len -eq $last) { $same += 2 } else { $same = 0 }
        $last = $len
        if ($same -ge 6) { $p.Kill(); $p.WaitForExit(); return 0 }
    }
    $p.Kill(); return -1
}
# 2. play from the middle (random access), transcode to mp3 on the drive (read + write through the mount)
$mp3 = Join-Path $work 'out.mp3'
$a = @('-I', 'dummy', '--no-video', '--no-media-library', "`"$wav`"", '--start-time=10', '--run-time=8',
       "--sout=#transcode{acodec=mp3,ab=128,channels=2}:std{access=file,mux=raw,dst=`"$mp3`"}", '--play-and-exit')
$rc = RunVlc $a $mp3
Check 'vlc read + seek + write finished' ($rc -eq 0) "exit $rc"
$mp3Len = if (Test-Path $mp3) { (Get-Item $mp3).Length } else { 0 }
# 8 s at 128 kbit/s is about 128 KB
Check 'transcoded mp3 has a plausible size' ($mp3Len -gt 100000 -and $mp3Len -lt 200000) "$mp3Len bytes"

# 3. re-read the mp3 back through VLC to make sure the stored bytes decode
$wav2 = Join-Path $work 'back.wav'
$a = @('-I', 'dummy', '--no-video', '--no-media-library', "`"$mp3`"",
       "--sout=#transcode{acodec=s16l,channels=2}:std{access=file,mux=wav,dst=`"$wav2`"}", '--play-and-exit')
$rc = RunVlc $a $wav2
$len2 = if (Test-Path $wav2) { (Get-Item $wav2).Length } else { 0 }
Check 'vlc decodes its own output from the drive' ($rc -eq 0 -and $len2 -gt 1000000) "exit $rc, $len2 bytes"

# 4. the data must be byte-stable when read twice
$h1 = (Get-FileHash $mp3).Hash; $h2 = (Get-FileHash $mp3).Hash
Check 'two reads of the mp3 are identical' ($h1 -eq $h2)

Remove-Item $work -Recurse -Force   # goes to Drive trash via CloudVault
Check 'test folder removed' (-not (Test-Path $work))
"failures: $fail"
exit $fail


