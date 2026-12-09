# Scripts

The run and install scripts for the POC land here.

## dev-up

`dev-up.sh` (macOS, Linux) and `dev-up.ps1` (Windows) start MediaMTX with `deploy/mediamtx/mediamtx.yml`
when `mediamtx` is on PATH, then run the backend with `dotnet run`. Without MediaMTX on PATH they print a
message and start the backend alone. Stopping the script stops MediaMTX too.

Neither script has been run against a real MediaMTX; `dev-up.ps1` has not been run at all.

## Health and logs

- `GET /health/recording` on the health port: one entry per camera with its recording state, restart
  count, last failure and last closed segment. It answers 200 when every enabled camera records and 503
  otherwise. With `Recording:Enabled` false it answers 200 with `recordingEnabled: false`.
- The service writes structured logs to the console and to `logs/eagleeyes-<date>.log` (compact JSON, a new
  file each day or at 50 MB, 14 files kept), relative to the working directory. Tune it in the `Serilog`
  section of `appsettings.json`.

## Runbook

All paths below are the defaults in `backend/EagleEyes.Service/appsettings.json`.

### Start and stop (console)

- `deploy/scripts/dev-up.sh` or `dev-up.ps1` (see above), or `dotnet run --project backend/EagleEyes.Service`.
- Ctrl+C stops it. Ports: gRPC `http://localhost:5080`, health `http://localhost:5081`.

### Install as a Windows service

Publish, then from an elevated PowerShell:

    dotnet publish backend/EagleEyes.Service -c Release -o C:\EagleEyes
    deploy\scripts\install-service.ps1 -ExePath C:\EagleEyes\EagleEyes.Service.exe
    deploy\scripts\uninstall-service.ps1

The service is named `EagleEyes`, starts delayed-automatic, and restarts after a crash (5 s, 15 s, then
60 s). The same binary runs as a console app when started by hand. As a service the working directory and
content root are the install folder, so `appsettings.json`, `logs/` and `vms.db` live there. Settings can
be overridden by environment variables (`Recording__Enabled=true`). These scripts have not been run on
Windows. Whether recording survives log-off and reboot is not yet proven.

### Where things are

- Logs: `logs/eagleeyes-<date>.log` in the working directory (the install folder as a service), compact JSON.
  Search for `Recording gap opened`: one warning per outage with `Camera`, `Reason` (`CameraUnreachable`: FFmpeg's last
  stderr line says the source refused, timed out or could not be resolved; `ProcessExited`: FFmpeg ended
  any other way, such as being killed; `StartFailed`: FFmpeg could not be started), `GapStart`, `ExitCode` and `Detail`. Gaps are also stored in the database.
- Footage: `Recording:OutputRoot` (must be an absolute path), one sub-folder per camera id. Recording only
  runs with `Recording:Enabled` true, and needs `Recording:FfmpegPath` (default `ffmpeg` on PATH) and
  MediaMTX serving the camera path (`Recording:MediaServerRtspBaseUrl`). Segments are `Recording:SegmentSeconds` long.

### Add a camera

- `Cameras:Source` unset (default): add an entry to `Cameras:Items` in `appsettings.json`
  (`Id`, `DisplayName`, `StreamPath`, `Enabled`), then restart the service.
- `Cameras:Source` = `Database`: use the `AddCamera` gRPC call; the recorder picks it up without a restart.
  Needs the `EventBus:DatabasePath` database.
- Either way the camera's stream path must exist in MediaMTX (`deploy/mediamtx/mediamtx.yml`).

### Check recording

`curl http://localhost:5081/health/recording` (see Health and logs above). 503 means at least one enabled
camera is not recording; its entry shows the last failure.
