#!/usr/bin/env bash
# Clip-cut accuracy spike (architecture decision D5).
#
# Convenience wrapper around clipcut_bench.py. See README.md, which also gives
# the equivalent Windows (PowerShell) invocation.
#
#   ./run.sh
#
# Regenerates the whole experiment: a synthetic 10 min recording written as
# fixed-length segments with an exactly controlled keyframe interval, then 22
# clip cuts per keyframe interval with two cutting methods, each measured both
# from container metadata and from the decoded picture.
#
# Working media go to /tmp/clipcut (hundreds of MB; never inside the repo) and
# are reused on a second run. Delete that directory to regenerate from scratch.
# Results land next to this script: results.csv, meta.json, measurements.log,
# run.log.
#
# Environment overrides (for a quick smoke test, about 45 s):
#   CLIPCUT_SECONDS=150 CLIPCUT_SEGMENT=30 CLIPCUT_KEYINTS=30 \
#     CLIPCUT_MEDIA=/tmp/clipcut-smoke CLIPCUT_OUT=/tmp/cc-smoke ./run.sh

set -euo pipefail

export PATH="/opt/homebrew/bin:$PATH"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for bin in ffmpeg ffprobe python3; do
  command -v "$bin" >/dev/null || { echo "missing: $bin" >&2; exit 1; }
done

ffmpeg -hide_banner -encoders 2>/dev/null | grep -q libx264 \
  || { echo "this ffmpeg has no libx264" >&2; exit 1; }

mkdir -p "${CLIPCUT_MEDIA:-/tmp/clipcut}"

echo "ffmpeg:  $(ffmpeg -version | head -1)"
echo "media:   ${CLIPCUT_MEDIA:-/tmp/clipcut}"
echo "results: ${CLIPCUT_OUT:-$HERE}"
echo

# -I isolates the interpreter: nothing is imported from the working directory.
exec python3 -I "$HERE/clipcut_bench.py"
