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
