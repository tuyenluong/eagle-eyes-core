# Stops and removes the Windows service installed by install-service.ps1. Run from an elevated PowerShell.
# Not run on Windows yet.
param([string]$Name = 'EagleEyes')
$ErrorActionPreference = 'Stop'

sc.exe stop $Name | Out-Null   # fails harmlessly when it is not running
Start-Sleep -Seconds 3
sc.exe delete $Name
if ($LASTEXITCODE -ne 0) { throw "sc delete failed ($LASTEXITCODE)" }
