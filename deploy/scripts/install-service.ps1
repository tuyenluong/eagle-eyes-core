# Installs the published backend as a Windows service named EagleEyes. Run from an elevated PowerShell.
# Usage: .\install-service.ps1 -ExePath C:\EagleEyes\EagleEyes.Service.exe
# Not run on Windows yet.
param(
    [Parameter(Mandatory)][string]$ExePath,
    [string]$Name = 'EagleEyes'
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) { throw "Not found: $ExePath" }
$exe = (Resolve-Path -LiteralPath $ExePath).Path

# sc.exe needs "option= value" with the space after the equals sign.
sc.exe create $Name binPath= "`"$exe`"" start= delayed-auto DisplayName= 'Eagle-Eyes recording service'
if ($LASTEXITCODE -ne 0) { throw "sc create failed ($LASTEXITCODE)" }
sc.exe description $Name 'Records the cameras and serves the Eagle-Eyes API.' | Out-Null
# Restart after 5 s, 15 s, then 60 s; the failure count resets after one day.
sc.exe failure $Name reset= 86400 actions= restart/5000/restart/15000/restart/60000
if ($LASTEXITCODE -ne 0) { throw "sc failure failed ($LASTEXITCODE)" }
sc.exe start $Name
