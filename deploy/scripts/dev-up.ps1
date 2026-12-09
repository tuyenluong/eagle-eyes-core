# Starts MediaMTX (when on PATH) and the backend for development. Ctrl+C stops the backend, then MediaMTX.
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$config = Join-Path $root 'deploy\mediamtx\mediamtx.yml'
$media = $null

try {
    $cmd = Get-Command mediamtx -ErrorAction SilentlyContinue
    if ($cmd) {
        $media = Start-Process -FilePath $cmd.Source -ArgumentList $config -PassThru
        Write-Host "MediaMTX started (pid $($media.Id)) with $config"
    } else {
        Write-Warning 'mediamtx is not on PATH: starting the backend without it. Install MediaMTX and re-run to get live video.'
    }
    Write-Host 'Health: http://localhost:5081/health  /health/media  /health/recording'
    dotnet run --project (Join-Path $root 'backend\EagleEyes.Service\EagleEyes.Service.csproj')
} finally {
    if ($media -and -not $media.HasExited) { Stop-Process -Id $media.Id -Force }
}
