# Windows start script (NOT yet run on Windows; only the bash version was verified, on macOS).
# Prereqs: ffmpeg + ffprobe on PATH, .tools\mediamtx\<ver>\windows_amd64\mediamtx.exe (download-mediamtx.ps1),
# and the sample files in .tools\media (copy them from the Mac, or run make-sample.sh under Git Bash / WSL).
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$ver = 'v1.22.1'
$repo = (Resolve-Path "$here\..\..\..").Path
$run = Join-Path $here 'run'; New-Item -ItemType Directory -Force $run | Out-Null
$pidFile = Join-Path $run 'pids.txt'
if (Test-Path $pidFile) { throw 'already started; run stop.ps1 first' }
$bin = "$repo\.tools\mediamtx\$ver\windows_amd64\mediamtx.exe"
if (-not (Test-Path $bin)) { throw 'run download-mediamtx.ps1 first' }
$mtx = Start-Process -FilePath $bin -ArgumentList "`"$here\mediamtx.yml`"" -PassThru -WindowStyle Hidden `
  -RedirectStandardOutput "$run\mediamtx.log" -RedirectStandardError "$run\mediamtx.err.log"
$ids = @($mtx.Id)
for ($i = 0; $i -lt 50; $i++) {
  try { Invoke-RestMethod http://127.0.0.1:9997/v3/paths/list | Out-Null; break } catch { Start-Sleep -Milliseconds 200 }
}
for ($n = 1; $n -le 9; $n++) {
  $id = 'cam{0:00}' -f $n
  $a = "-hide_banner -loglevel warning -nostdin -stream_loop -1 -re -i `"$repo\.tools\media\$id.mp4`" -c copy -f rtsp -rtsp_transport tcp rtsp://127.0.0.1:8554/$id"
  $p = Start-Process -FilePath ffmpeg -ArgumentList $a -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput "$run\$id.log" -RedirectStandardError "$run\$id.err.log"
  $ids += $p.Id
}
$ids | Set-Content $pidFile
Write-Host 'started MediaMTX + 9 publishers: rtsp://127.0.0.1:8554/cam01 .. cam09'
