# Stream rig: nine fake cameras for the camera-wall decode spike

> ## PERFORMANCE NUMBERS MUST BE TAKEN ON THE WINDOWS TARGET MACHINE, NEVER ON A MAC
> This rig was built and proven on an Apple M4 Pro Mac. A Mac has a different GPU, a different hardware
> decoder (VideoToolbox, not D3D11VA/NVDEC) and a different UI framework (no WPF). Any CPU, GPU or
> frame-rate figure from this machine says nothing about the Windows PC with the target GPU. Use the rig on
> the Mac only to check that it works.

## What it is for

The card "Spike camera wall decode" must find out whether a Windows PC can decode and draw 9 sub streams at
once in a WPF client. No real cameras are available, so this rig stands in for them: MediaMTX plus nine
`ffmpeg -stream_loop -1 -re -c copy` publishers, each looping one recorded sample into its own path. A client
sees nine independent RTSP streams and takes the same decode load as nine cameras. The publishers never
re-encode (`-c copy`), so the rig itself costs almost nothing.

Sample profile (Hardware Sizing sub stream): 1280x720, 12 fps, H.265 (Main, yuv420p), 120 s, about 1.0 Mbps,
keyframe every 24 frames (2 s) with parameter sets repeated so clients can join mid-stream.
There is one file per camera (`cam01.mp4`..`cam09.mp4`) with identical specs, so each tile is visibly distinct:
camera N shows N white squares at the bottom left and its own colour cast, plus an enlarged burned-in
timestamp and frame counter (top left) that tick while the stream is live. The counter restarts every 120 s
when the loop wraps. (This ffmpeg build has no `drawtext`, so the clock is ffmpeg's `testsrc2` clock, enlarged.)

## URLs

`rtsp://127.0.0.1:8554/cam01` ... `rtsp://127.0.0.1:8554/cam09` (cam01, cam02, cam03, cam04, cam05, cam06,
cam07, cam08, cam09). No credentials. API: `http://127.0.0.1:9997/v3/paths/list`.

## macOS (Apple Silicon)

```
cd tools/Bench/stream-rig
./download-mediamtx.sh   # pinned v1.22.1, darwin_arm64 + windows_amd64 into ../../../.tools, SHA-256 verified
./make-sample.sh         # about 2 minutes of CPU; writes ../../../.tools/media/cam01..09.mp4
./start.sh               # MediaMTX, then 9 ffmpeg publishers; PIDs in run/pids, logs in run/
./stop.sh                # stops publishers, then MediaMTX; escalates to SIGKILL only if needed
```
Check: `pgrep -fl "ffmpeg|mediamtx"` prints nothing after `stop.sh`.

## Windows (the real target)

Not yet run on Windows; the `.ps1` files are written from the verified bash scripts but untested.
1. Install ffmpeg (and ffprobe) on PATH.
2. `.\download-mediamtx.ps1` (or run the bash script under Git Bash; it also fetches the Windows zip).
3. Put the nine sample files in `<repo>\.tools\media\`. Copy them from the Mac, or run `make-sample.sh` under
   Git Bash/WSL. Encoding the samples on a different machine is fine: the decode load depends on the stream, not on who encoded it.
4. `.\start.ps1`, and `.\stop.ps1` when done (it warns if any ffmpeg/mediamtx is left).
5. If the client runs on another PC, edit `rtspAddress`/firewall for port 8554 and use the rig PC's IP in the URLs.
   Prefer running the rig on a second machine or keep it lightweight; it uses `-c copy`, so it is cheap, but note it in the result.

## Files

`rig.env` (version/ports), `download-mediamtx.sh|ps1`, `make-sample.sh`, `mediamtx.yml`, `start.sh|ps1`, `stop.sh|ps1`.
Binaries and samples live in `<repo>/.tools/` (gitignored). `run/` holds PIDs and logs (ignored).

## Known behaviour

A reader that decodes from the very first packet logs "Could not find ref with POC" for up to about one
GOP (2 s) when it joins between keyframes, then decodes cleanly. This is normal for joining a live stream; a
player should discard frames until the first keyframe.
