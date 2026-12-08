#!/usr/bin/env bash
# Start MediaMTX, then nine ffmpeg publishers looping the samples (-stream_loop -1 -re -c copy).
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
. "$HERE/rig.env"
REPO="$(cd "$HERE/../../.." && pwd)"
RUN="$HERE/run"; mkdir -p "$RUN"
case "$(uname -s)-$(uname -m)" in Darwin-arm64) PLAT=darwin_arm64;; *) echo "unsupported platform; use start.ps1 on Windows" >&2; exit 1;; esac
BIN="$REPO/.tools/mediamtx/$MEDIAMTX_VERSION/$PLAT/mediamtx"
[ -x "$BIN" ] || { echo "run download-mediamtx.sh first" >&2; exit 1; }
[ -f "$REPO/.tools/media/cam01.mp4" ] || { echo "run make-sample.sh first" >&2; exit 1; }
if [ -f "$RUN/pids" ]; then echo "already started (run/pids exists); run stop.sh first" >&2; exit 1; fi

: > "$RUN/pids"
"$BIN" "$HERE/mediamtx.yml" > "$RUN/mediamtx.log" 2>&1 &
echo "$!" >> "$RUN/pids"
for i in $(seq 1 50); do
  curl -fs "http://127.0.0.1:$API_PORT/v3/paths/list" >/dev/null 2>&1 && break
  sleep 0.2
done
curl -fs "http://127.0.0.1:$API_PORT/v3/paths/list" >/dev/null || { echo "MediaMTX did not come up; see run/mediamtx.log" >&2; "$HERE/stop.sh"; exit 1; }

for n in $(seq 1 "$CAM_COUNT"); do
  id=$(printf 'cam%02d' "$n")
  ffmpeg -hide_banner -loglevel warning -nostdin -stream_loop -1 -re \
    -i "$REPO/.tools/media/$id.mp4" -c copy -f rtsp -rtsp_transport tcp \
    "rtsp://127.0.0.1:$RTSP_PORT/$id" > "$RUN/$id.log" 2>&1 &
  echo "$!" >> "$RUN/pids"
done
sleep 3
echo "started MediaMTX + $CAM_COUNT publishers. URLs: rtsp://127.0.0.1:$RTSP_PORT/cam01 .. cam09"
