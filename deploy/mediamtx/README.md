# MediaMTX for the real POC

The real service config (`mediamtx.yml` and per-camera path templates) is another card's job and is not here yet.
These are the notes that card starts from.

## Pinned version

**MediaMTX v1.22.1** (2026-12-03), from `Stack Version Baseline.md` in the docs repo. Do not use "latest".

## Where the binary comes from

GitHub releases: `https://github.com/bluenviron/mediamtx/releases/download/v1.22.1/`
- Windows VMS PC: `mediamtx_v1.22.1_windows_amd64.zip`
- macOS Apple Silicon (dev only): `mediamtx_v1.22.1_darwin_arm64.tar.gz`
- Verify against `checksums.sha256` from the same release before use.
`tools/Bench/stream-rig/download-mediamtx.sh` (and `.ps1`) already does this and puts the files in the gitignored `.tools/`. Binaries are never committed.

## What must differ from the rig config (`tools/Bench/stream-rig/mediamtx.yml`)

| Topic | Rig | Real per-camera config |
|---|---|---|
| Paths | `cam01`..`cam09`, empty (publisher pushes in) | One path per camera and stream (main / sub / third), each with `source: rtsp://<camera>/...` and `sourceOnDemand` chosen deliberately (the recorder needs main always on) |
| Source | ffmpeg `-stream_loop -1 -re -c copy` publisher | MediaMTX pulls from the camera itself; no ffmpeg publisher |
| Auth | Anyone may publish, read and use the API | Internal users with separate publish/read/api permissions, no `any` user, camera credentials kept out of git (secret store or env) |
| API | `127.0.0.1:9997`, open | Loopback only, authenticated |
| Listen address | `:8554` on all interfaces | Bind as the network design requires; firewall limited to the VMS PC and clients |
| Transport | udp, multicast, tcp all allowed | Decide (TCP is the safe default across the LAN) |
| Protocols | RTSP only | Enable only what is used; RTMP/HLS/WebRTC/SRT off unless needed |
| Recording | none (the recorder is a separate `-c copy` ffmpeg reader) | Same, reading over loopback |
| Run mode | foreground script | Windows service with restart-on-failure, log rotation, config under version control |
| Load | 9 streams, about 1 Mbps each | Sized per Hardware Sizing (main about 4 Mbps, sub about 1 Mbps, third about 1.5 Mbps per camera) |

---

## What is implemented (MediaMTX deployment and path control card)

- `mediamtx.yml`: the committed, credential-free service config. API on `127.0.0.1:9997` only, RTSP over TCP on `:8554`, every other protocol off, nobody may publish, paths are NOT listed (the backend owns them).
- `install-windows.ps1`: registers a start-at-boot scheduled task (SYSTEM, restart on failure). **Untested: never run on Windows.**
- Backend: `backend/EagleEyes.Service/MediaServer/` (`MediaMtxClient` is the `IMediaServerControl` over REST, `PathReconciler` + `MediaServerReconcileService` reconcile at startup and every 30 s, `/health/media` reports MediaMTX reachability and per-path readiness).
- Run locally (macOS): `cd "$(mktemp -d)" && <repo>/.tools/mediamtx/v1.22.1/darwin_arm64/mediamtx <repo>/deploy/mediamtx/mediamtx.yml` (run from a scratch directory, MediaMTX may drop files in its working directory).

## Cameras and credentials

Committed `appsettings.json` holds a camera's `SourceUrl` WITHOUT credentials, for example `rtsp://192.168.1.50/stream1`. The backend refuses a `SourceUrl` containing `user:pass@`.
Credentials come from configuration keys `CameraCredentials:<camera id>:Username` and `...:Password`, supplied by:
- environment variables, `CameraCredentials__cam01__Username` / `CameraCredentials__cam01__Password` (on Windows set them as machine variables or in the service's registry `Environment` value), or
- `dotnet user-secrets set "CameraCredentials:cam01:Username" "..."` in development (the project has a `UserSecretsId`).

MediaMTX returns credentials redacted from its API, so a changed password with an unchanged URL is not detected by reconcile; remove and re-add the path to apply it.
