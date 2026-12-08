# Eagle Eyes (POC)

Video management POC: a .NET backend service, a WPF client, shared contracts and tools.

## Two repositories

- Code (this repo): `eagle-eyes-core`
- Documentation and the kanban board: `eagle-eyes-doc`, cloned beside this one

## Layout

| Folder | What it holds |
|---|---|
| `backend/EagleEyes.Contracts` | `.proto` files and the shared event schema types |
| `backend/EagleEyes.Core` | Domain types and the four seam interfaces (`IAiEventSource`, `IObjectStore`, `IMediaServerControl`, `IRecorder`) |
| `backend/EagleEyes.Data` | EF Core model and migrations |
| `backend/EagleEyes.Service` | The backend host: console on any OS, Windows service on Windows; `GET /health` |
| `client/EagleEyes.Client` | WPF desktop client (**Windows only**). It references Core and Contracts. Those two stay in `backend/` so there is one schema. |
| `tools/FakeAiPublisher` | AI event simulator (stub) |
| `tools/Bench` | Spikes and measurement scripts |
| `tests/EagleEyes.Core.Tests` | xunit.v3 tests for Core |
| `deploy/mediamtx` | MediaMTX config and path templates (lands later) |
| `deploy/scripts` | Run and install scripts (land later) |
| `.tools/` | Downloaded binaries such as MediaMTX. Git-ignored, never committed |

Package versions live only in `Directory.Packages.props`. Shared build settings are in `Directory.Build.props`.

## Build and test

Requires the .NET SDK 11.0 (see `global.json` for the test runner setting).

### macOS (and Linux)

> **`EagleEyes.Client` is Windows-only to run.** It is WPF (`net11.0-windows`). It compiles on macOS because
> the project sets `EnableWindowsTargeting`, but it cannot be launched there.

```
dotnet build
dotnet test
```

These pick up `EagleEyes.sln`, including the WPF project (compile check only). For a faster day-to-day build
that skips the client, use the solution filter:

```
dotnet build EagleEyes.NonWindows.slnf
dotnet test EagleEyes.NonWindows.slnf
```

If dotnet is not on your PATH: `export PATH="$HOME/.dotnet:$PATH"`.

Run the service as a console: `dotnet run --project backend/EagleEyes.Service`, then `GET /health`.

### Windows

- Backend: [docs/windows-backend.md](docs/windows-backend.md).
- WPF client and the AI mock: [docs/windows-client-and-mock.md](docs/windows-client-and-mock.md).

```
dotnet build EagleEyes.sln
dotnet test --solution EagleEyes.sln
```

## CI

`.github/workflows/ci.yml`: the `windows` job builds the full solution and runs the tests (the real gate);
the `macos` job builds `EagleEyes.NonWindows.slnf` and runs the tests.
