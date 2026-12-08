#!/usr/bin/env bash
# Generate the sample recordings: 1280x720, 12 fps, H.265, 120 s, about 1 Mbps (Hardware Sizing sub stream).
# One file per camera (cam01..cam09) so each stream is visibly different: camera N shows N white
# squares along the bottom and its own colour cast. Every file has a large burned-in timestamp and
# frame counter (ffmpeg's testsrc2 clock, enlarged), because this ffmpeg build has no drawtext.
# All nine files have identical codec, resolution, fps and bitrate, so the decode load is the same
# as nine copies of one file.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
. "$HERE/rig.env"
MEDIA="$(cd "$HERE/../../.." && pwd)/.tools/media"
mkdir -p "$MEDIA"
DUR=${DURATION:-120}
for n in $(seq 1 "$CAM_COUNT"); do
  id=$(printf 'cam%02d' "$n")
  out="$MEDIA/$id.mp4"
  boxes=""
  for i in $(seq 1 "$n"); do
    boxes="$boxes,drawbox=x=$((20+(i-1)*60)):y=660:w=40:h=40:color=white:t=fill"
  done
  vf="hue=h=$((n*37)):s=1.2,noise=alls=10:allf=t,split[a][b];[b]crop=104:40:0:0,scale=416:160:flags=neighbor[c];[a][c]overlay=0:0${boxes}"
  ffmpeg -hide_banner -loglevel error -y \
    -f lavfi -i "testsrc2=size=1280x720:rate=12:duration=$DUR" \
    -filter_complex "[0:v]$vf,format=yuv420p" \
    -c:v libx265 -preset medium -b:v 1000k -maxrate 1200k -bufsize 2400k \
    -x265-params "keyint=24:min-keyint=24:no-open-gop=1:repeat-headers=1:bframes=0:log-level=error" \
    -an -movflags +faststart "$out"
  echo "$id: $(ffprobe -v error -show_entries format=duration,bit_rate -of csv=p=0 "$out")"
done
