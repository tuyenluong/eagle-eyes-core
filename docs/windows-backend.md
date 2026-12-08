# Build and run the backend on Windows

The backend is `backend/EagleEyes.Service`. It is a console program on any OS. On Windows the same
binary can sit under the Service Control Manager with the name `EagleEyes`, but this repo does not
ship a script that registers that service. Run it as a console, as this guide does.

These steps are taken from the project files. They have not been walked through on a Windows
machine from this repo. A green build is not a green run.

The WPF client and the AI mock have their own guide: [windows-client-and-mock.md](windows-client-and-mock.md).

## What you need

- Windows.
- The .NET SDK that can build `net11.0`. Check with `dotnet --version`.
- Optional, for camera paths: MediaMTX v1.22.1. The download and install notes are in
  `deploy/mediamtx/README.md`. The Windows install script has not been run.
- Optional, for AI events: a broker, as in the client and mock guide. Without one, leave the
  event consumer off. It is off in the committed settings.

Run every PowerShell command from the repo root.

## Build

```powershell
dotnet build backend/EagleEyes.Service/EagleEyes.Service.csproj
```

To build the whole solution, including the client and the mock:

```powershell
dotnet build EagleEyes.sln
```

A folder you can copy onto a machine that already has the .NET runtime:

```powershell
dotnet publish backend/EagleEyes.Service -c Release -o publish/service
```

The program in that folder is `publish\service\EagleEyes.Service.exe`. Do not commit `publish/`.

## Run it as a console

```powershell
dotnet run --project backend/EagleEyes.Service
```

Or, after publish, from the repo root:

```powershell
.\publish\service\EagleEyes.Service.exe
```

Leave the window open. Stop it with Ctrl+C. A missing MediaMTX does not stop the process. The
reconcile loop logs a warning and tries again every 30 seconds.

Two ports, on purpose. Plaintext HTTP/2 and HTTP/1.1 do not share one port.

| What | Where |
|---|---|
| gRPC, camera list | `http://localhost:5080` |
| Health | `http://localhost:5081/health` |
| MediaMTX reachability | `http://localhost:5081/health/media` |
| Event consumer counters | `http://localhost:5081/health/events` |

`/health` returns `status: ok`. `/health/media` returns 503 until MediaMTX answers on
`http://127.0.0.1:9997/`. `/health/events` reports `enabled: false` until you turn the consumer on.

## Cameras

The list the client sees is the `Cameras` section of `backend/EagleEyes.Service/appsettings.json`.
The committed rows are `cam01` Front Door, `cam02` Parking Lot, and `cam03` Warehouse (disabled).

A camera that MediaMTX should pull has `SourceUrl` set to an RTSP URL with no user name and no
password in it. `rtsp://someone:secret@10.0.0.5/stream` is refused. Put the login in the
environment, not in the file:

```powershell
$env:CameraCredentials__cam01__Username = "<user>"
$env:CameraCredentials__cam01__Password = "<password>"
```

For a local run you can use user-secrets instead. The project id is `eagleeyes-service-poc`.

```powershell
dotnet user-secrets set "CameraCredentials:cam01:Username" "<user>" --project backend/EagleEyes.Service
dotnet user-secrets set "CameraCredentials:cam01:Password" "<password>" --project backend/EagleEyes.Service
```

Do not commit either value.

## Database

The service does not create or migrate the database on startup. The default file is `vms.db` in
the working directory of the process. Started from the repo root, that is `.\vms.db`.

Apply the schema once:

```powershell
dotnet tool restore
dotnet ef migrations bundle --project backend/EagleEyes.Data --self-contained -r win-x64 --output $env:TEMP\efbundle.exe --force
& $env:TEMP\efbundle.exe --connection "Data Source=$pwd\vms.db"
```

The tool is pinned in `.config/dotnet-tools.json`. Do not commit `efbundle.exe`. Running the
bundle again applies nothing new.

The tables start empty. The camera list in `appsettings.json` is not copied into them. An event
for a camera id that has no row is counted as `StoreRefused` on `/health/events`. There is no
seed command in this repo.

## Event consumer

Off by default (`EventBus:Enabled` is false), so the process starts when no broker is there.
The mock guide shows how to start the local broker and the publisher. For the backend, set the
consumer side of the line that script prints, then start the service in the same window:

```powershell
$env:EventBus__Enabled = "true"
$env:EventBus__Username = "vms-consumer"
$env:EventBus__Password = "<password from the broker script>"
$env:EventBus__CaFile = "<ca.pem path from the broker script>"
dotnet run --project backend/EagleEyes.Service
```

User-secrets work for the same keys: `EventBus:Username` and `EventBus:Password`. The CA path
and `EventBus:Enabled` can stay as environment variables. No password goes into `appsettings.json`.

`/health/events` then shows `enabled: true`, the broker, and the outcome counts. `Stored` stays 0
until the schema is applied and the camera id exists in the `cameras` table.

## MediaMTX

Not required to boot the service or to serve the camera list. Required only when you want the
service to own media paths.

The committed config is `deploy/mediamtx/mediamtx.yml`: API on `127.0.0.1:9997` only, RTSP on
port 8554, no camera paths (the backend adds those). `deploy/mediamtx/install-windows.ps1`
registers a start-at-boot task. That script has not been run on Windows. Read
`deploy/mediamtx/README.md` before using it.

Set `MediaServer:ReconcileEnabled` to false only when you want the loop quiet. The committed
value is true.

## What this guide does not do

- It does not register `EagleEyes` with the Service Control Manager. The code is ready to be
  hosted that way. The installer is not in the repo.
- It does not prove the Windows CI test job. That job has built the solution and then exited 1
  from `dotnet test`, and the public log does not name the failing test.
