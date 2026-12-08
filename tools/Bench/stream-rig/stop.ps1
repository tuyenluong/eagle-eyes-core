# Windows stop script (not yet run on Windows). Stops publishers, then MediaMTX, then checks for orphans.
$pidFile = Join-Path $PSScriptRoot 'run\pids.txt'
if (Test-Path $pidFile) {
  $ids = Get-Content $pidFile | ForEach-Object { [int]$_ }
  [array]::Reverse($ids)
  foreach ($i in $ids) { Stop-Process -Id $i -Force -ErrorAction SilentlyContinue }
  Remove-Item $pidFile
}
Start-Sleep -Seconds 1
$left = Get-Process ffmpeg, mediamtx -ErrorAction SilentlyContinue
if ($left) { Write-Warning ("still running: " + ($left | ForEach-Object { "$($_.Name) $($_.Id)" })) } else { Write-Host 'stopped, nothing left' }
