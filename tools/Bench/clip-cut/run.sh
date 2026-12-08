#!/usr/bin/env bash
# Clip-cut accuracy spike (architecture decision D5).
#
# Regenerates the whole experiment from scratch: synthetic 20 min source with a
# controlled keyframe interval, 60 s segments written the way the recorder will
# write them, 20 clip cuts per keyframe interval with two cutting methods, and a
# frame-exact measurement of how far each clip's real first frame lands from the
# requested start time.
#
#   ./run.sh              both GOP modes (x265 default open GOP, and closed GOP)
#   ./run.sh opengop      only the x265 default (open GOP)
#   ./run.sh closedgop    only the closed-GOP control
#
# Large media go to /tmp/clipcut (gigabytes; never inside the repo).
# Results land next to this script: results.csv, results-closedgop.csv,
# meta.json, meta-closedgop.json, ffprobe-first-frames.log
#
# Environment overrides (for a quick smoke test):
#   CLIPCUT_SECONDS=120 CLIPCUT_MEDIA=/tmp/clipcut-smoke CLIPCUT_OUT=/tmp/out ./run.sh

set -euo pipefail

export PATH="/opt/homebrew/bin:$PATH"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for bin in ffmpeg ffprobe python3; do
  command -v "$bin" >/dev/null || { echo "missing: $bin" >&2; exit 1; }
done

ffmpeg -hide_banner -encoders 2>/dev/null | grep -q libx265 \
  || { echo "this ffmpeg has no libx265" >&2; exit 1; }

mkdir -p "${CLIPCUT_MEDIA:-/tmp/clipcut}"

echo "ffmpeg:  $(ffmpeg -version | head -1)"
echo "media:   ${CLIPCUT_MEDIA:-/tmp/clipcut}"
echo "results: ${CLIPCUT_OUT:-$HERE}"
echo

exec python3 -I "$HERE/clipcut_bench.py" "${1:-both}"
