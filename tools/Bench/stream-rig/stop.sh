#!/usr/bin/env bash
# Stop publishers first, then MediaMTX. Escalates to SIGKILL only if SIGTERM is ignored.
HERE="$(cd "$(dirname "$0")" && pwd)"
RUN="$HERE/run"
[ -f "$RUN/pids" ] || { echo "nothing recorded as running"; exit 0; }
pids="$(tail -r "$RUN/pids")"   # reverse order: ffmpeg first, MediaMTX last
for p in $pids; do kill -TERM "$p" 2>/dev/null || true; done
for i in $(seq 1 50); do
  alive=0; for p in $pids; do kill -0 "$p" 2>/dev/null && alive=1; done
  [ $alive = 0 ] && break; sleep 0.2
done
for p in $pids; do kill -0 "$p" 2>/dev/null && { echo "SIGKILL $p"; kill -KILL "$p" 2>/dev/null; }; done
rm -f "$RUN/pids"
echo "stopped"
