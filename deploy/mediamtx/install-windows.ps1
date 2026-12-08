<#
 Installs MediaMTX v1.22.1 as a start-at-boot task running as SYSTEM, restarted on failure.
 NOT RUN ON WINDOWS YET: written from the documented Task Scheduler API, untested.
 mediamtx.exe is not a Windows service binary, so New-Service/sc.exe cannot host it directly;
 a boot-triggered scheduled task avoids adding NSSM/WinSW. Run elevated.
 Usage: .\install-windows.ps1 -InstallDir C:\EagleEyes\mediamtx
 InstallDir must contain mediamtx.exe (from the pinned release, checksum verified) and mediamtx.yml (from this folder).
#>
param([Parameter(Mandatory)][string]$InstallDir)
$ErrorActionPreference = 'Stop'
foreach ($f in 'mediamtx.exe', 'mediamtx.yml') {
  if (-not (Test-Path (Join-Path $InstallDir $f))) { throw "$f not found in $InstallDir" }
}
$action   = New-ScheduledTaskAction -Execute (Join-Path $InstallDir 'mediamtx.exe') -Argument 'mediamtx.yml' -WorkingDirectory $InstallDir
$trigger  = New-ScheduledTaskTrigger -AtStartup
$settings = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
            -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -RunLevel Highest
Register-ScheduledTask -TaskName 'EagleEyes-MediaMTX' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force
Start-ScheduledTask -TaskName 'EagleEyes-MediaMTX'
