#!/usr/bin/env bash
# Download the pinned MediaMTX release for darwin_arm64 and windows_amd64 into <repo>/.tools/
# and verify each archive against the checksums.sha256 the release publishes. Fails loudly.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
. "$HERE/rig.env"
REPO="$(cd "$HERE/../../.." && pwd)"
TOOLS="$REPO/.tools"
BASE="https://github.com/bluenviron/mediamtx/releases/download/$MEDIAMTX_VERSION"

die() { echo "FATAL: $*" >&2; exit 1; }

dl="$TOOLS/downloads/$MEDIAMTX_VERSION"
mkdir -p "$dl"
curl -fsSL -o "$dl/checksums.sha256" "$BASE/checksums.sha256" || die "cannot fetch checksums.sha256"

for plat in darwin_arm64.tar.gz windows_amd64.zip; do
  f="mediamtx_${MEDIAMTX_VERSION}_${plat}"
  curl -fsSL -o "$dl/$f" "$BASE/$f" || die "cannot download $f"
  expected="$(awk -v f="$f" '{n=$2; sub(/^\*/,"",n); if (n==f) print $1}' "$dl/checksums.sha256")"
  [ -n "$expected" ] || die "no checksum published for $f"
  actual="$(shasum -a 256 "$dl/$f" | awk '{print $1}')"
  if [ "$expected" != "$actual" ]; then
    rm -f "$dl/$f"
    die "CHECKSUM MISMATCH for $f: expected $expected, got $actual (file deleted)"
  fi
  echo "checksum OK  $f  $actual"
  out="$TOOLS/mediamtx/$MEDIAMTX_VERSION/${plat%%.*}"
  rm -rf "$out"; mkdir -p "$out"
  case "$plat" in
    *.tar.gz) tar -xzf "$dl/$f" -C "$out" ;;
    *.zip)    unzip -q -o "$dl/$f" -d "$out" ;;
  esac
  echo "extracted to $out"
done
