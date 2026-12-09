#!/usr/bin/env bash
# Starts MediaMTX (when on PATH) and the backend for development. Ctrl+C stops both.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
config="$root/deploy/mediamtx/mediamtx.yml"
export PATH="$HOME/.dotnet:$PATH"

media_pid=""
cleanup() {
  if [ -n "$media_pid" ]; then kill "$media_pid" 2>/dev/null || true; fi
}
trap cleanup EXIT INT TERM

if command -v mediamtx >/dev/null 2>&1; then
  mediamtx "$config" &
  media_pid=$!
  echo "MediaMTX started (pid $media_pid) with $config"
else
  echo "mediamtx is not on PATH: starting the backend without it. Install MediaMTX and re-run to get live video." >&2
fi

echo "Health: http://localhost:5081/health  /health/media  /health/recording"
dotnet run --project "$root/backend/EagleEyes.Service/EagleEyes.Service.csproj"
