# Build and run the client and the AI mock on Windows

The WPF client runs on Windows only. The mock is `tools/FakeAiPublisher`. It publishes AI events
to an MQTT broker. It does not draw them in the client window. The client talks to the backend
over gRPC and shows the camera list from configuration.

These steps are taken from the project files. The client has been compiled on a non-Windows host
and has not been launched on Windows from this repo. A green compile here is not a green run there.

## What you need

- Windows.
- The .NET SDK that can build `net11.0` and `net11.0-windows`. Check with `dotnet --version`.
- For the mock: Mosquitto (`mosquitto` and `mosquitto_passwd`) and OpenSSL. The broker starter in
  this repo is a bash script, so use Git Bash or WSL for that one command.

Clone this repo and run every command below from the repo root, in PowerShell, unless the step says Git Bash.

## Build

```powershell
dotnet build EagleEyes.sln
```

That builds the backend, the WPF client, the mock, and the tests.

```powershell
dotnet test --solution EagleEyes.sln
```

The Windows CI job has built this solution and then exited 1 from `dotnet test`. The public
annotation does not name the failing test. A local failure is a real result. Do not treat a
macOS run as a substitute.

## Run the backend, then the client

The client opens even when the backend is down. The status line then says Disconnected.
Start the backend first if you want the camera list. Ports, the database, the event consumer,
and MediaMTX are in [windows-backend.md](windows-backend.md).

```powershell
dotnet run --project backend/EagleEyes.Service
```

Leave that window open. In another window:

```powershell
dotnet run --project client/EagleEyes.Client
```

What comes up:

- Window title `Eagle Eyes`.
- Three pages: Cameras, Camera wall, Playback. A button opens a second window.
- The client calls `http://localhost:5080`, from `client/EagleEyes.Client/appsettings.json`
  (`Client:BackendAddress`). Change that value if the backend is on another machine.
- The camera list is the `Cameras` section of `backend/EagleEyes.Service/appsettings.json`:
  `cam01` Front Door, `cam02` Parking Lot, and `cam03` Warehouse (disabled).
- The picture area is a placeholder. Camera wall and Playback do not decode video yet.

Checks, in a browser or with `curl`:

- `http://localhost:5081/health` returns `status: ok`. gRPC stays on 5080. The two ports are
  separate because plaintext HTTP/2 and HTTP/1.1 do not share one port.
- `http://localhost:5081/health/media` answers 503 until MediaMTX is running. That is expected
  for this guide.
- `http://localhost:5081/health/events` shows the consumer. `enabled` is false until you turn it on below.

Stop each process with Ctrl+C.

## Run the mock

The mock sends events to a broker. The backend stores them only when the consumer is on, the
database has its tables, and the camera id already exists in that database. This repo does not
seed cameras into the database, and the service does not apply migrations on startup. You can
still publish, and you can see the counters, before any row is stored.

### 1. Start a local broker

From Git Bash or WSL, at the repo root:

```bash
deploy/mosquitto/run-local-tls.sh
```

The script generates a throwaway CA and two passwords in a temp directory, prints one `export`
line, and runs Mosquitto until Ctrl+C. Nothing it prints is committed. It has not been run on
Windows from this repo. Mosquitto and OpenSSL must be on `PATH` inside that shell. The script's
fallback paths are for a Mac install and will not be right on Windows.

The printed line names four values: `FAKEAI_MQTT_USER`, `FAKEAI_MQTT_PASSWORD`,
`FAKEAI_MQTT_CA_FILE`, and the matching `EventBus__*` values for the consumer account.

### 2. Point the mock at that broker

In PowerShell, set the three publisher variables from the printed line. Do not write them into a
file in the repo.

```powershell
$env:FAKEAI_MQTT_USER = "fake-ai-publisher"
$env:FAKEAI_MQTT_PASSWORD = "<password from the script>"
$env:FAKEAI_MQTT_CA_FILE = "<ca.pem path from the script>"
```

List the built-in scenarios, then send one:

```powershell
dotnet run --project tools/FakeAiPublisher -- --list
dotnet run --project tools/FakeAiPublisher -- --scenario valid-steady --cameras cam01
```

`--cameras` defaults to `cam-1`. The client list uses `cam01`, `cam02`, and `cam03`. Pass the id
you mean. Other flags, from the tool: `--host`, `--port`, `--classes`, `--rate`, `--burst`,
`--count`, `--seed`.

A local broker with no TLS is only for a test on this machine. Set `FAKEAI_MQTT_TLS` to `0`.
The mock then uses port 1883 unless you pass `--port`.

A refused login prints `broker refused the connection` and exits 2. A failed publish prints how
many messages went out and exits 3.

### 3. Let the backend consume

In the PowerShell window that will start the backend, set the consumer side of the same printed
line, then start the service again:

```powershell
$env:EventBus__Enabled = "true"
$env:EventBus__Username = "vms-consumer"
$env:EventBus__Password = "<consumer password from the script>"
$env:EventBus__CaFile = "<ca.pem path from the script>"
dotnet run --project backend/EagleEyes.Service
```

`EventBus:Enabled` is false in `appsettings.json` on purpose, so a machine with no broker still
starts. Leave the passwords out of that file.

Apply the schema once before expecting stored rows. The design-time factory points at a
throwaway file, so use the bundle and name the service database yourself. From the repo root:

```powershell
dotnet tool restore
dotnet ef migrations bundle --project backend/EagleEyes.Data --self-contained -r win-x64 --output $env:TEMP\efbundle.exe --force
& $env:TEMP\efbundle.exe --connection "Data Source=$pwd\vms.db"
```

The tool is pinned in `.config/dotnet-tools.json`. Do not commit `efbundle.exe`. The service
does not migrate on startup. Its default database file is `vms.db` in the working directory of
the process, which is the repo root when you start it as this guide says. A missing table shows
up as a store failure, not as a stored event.

The tables start empty. A valid event whose camera id is not a row in `cameras` is counted as
`StoreRefused`. There is no seed command in this repo. `http://localhost:5081/health/events`
shows `received` and the outcome counts. `Stored` stays 0 until a camera row exists.

Publishing does not change the client window. The client does not subscribe to the event bus.

## Fake cameras, if you need picture later

Nine looping RTSP streams live in `tools/Bench/stream-rig/`. That is a different stand-in from
the AI mock. The Windows scripts there are written and have not been run. Read that folder's
README before using them. The client control that would show a stream is still a placeholder.
