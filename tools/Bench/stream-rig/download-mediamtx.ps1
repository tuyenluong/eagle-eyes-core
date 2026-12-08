# Windows download script (not yet run on Windows). Verifies SHA-256 against the published checksums.sha256.
$ErrorActionPreference = 'Stop'
$ver = 'v1.22.1'
$repo = (Resolve-Path "$PSScriptRoot\..\..\..").Path
$dl = "$repo\.tools\downloads\$ver"; New-Item -ItemType Directory -Force $dl | Out-Null
$base = "https://github.com/bluenviron/mediamtx/releases/download/$ver"
Invoke-WebRequest "$base/checksums.sha256" -OutFile "$dl\checksums.sha256"
$f = "mediamtx_${ver}_windows_amd64.zip"
Invoke-WebRequest "$base/$f" -OutFile "$dl\$f"
$line = Get-Content "$dl\checksums.sha256" | Where-Object { $_ -match [regex]::Escape($f) }
if (-not $line) { throw "no checksum published for $f" }
$expected = ($line -split '\s+')[0].ToLower()
$actual = (Get-FileHash "$dl\$f" -Algorithm SHA256).Hash.ToLower()
if ($expected -ne $actual) { Remove-Item "$dl\$f"; throw "CHECKSUM MISMATCH: expected $expected got $actual" }
Write-Host "checksum OK $actual"
$out = "$repo\.tools\mediamtx\$ver\windows_amd64"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Expand-Archive "$dl\$f" -DestinationPath $out
