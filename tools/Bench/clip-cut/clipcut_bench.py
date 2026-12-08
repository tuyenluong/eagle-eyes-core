#!/usr/bin/env python3
"""
Clip-cut accuracy spike (architecture decision D5).

Question: if we do NOT keep a pre-event rolling buffer per camera, but record 24/7
into segment files and cut the event clip backwards out of those segments, how far
from the requested start time does the clip actually begin?

What this does, per configuration (keyframe interval x GOP mode):

  1. Generates a ~20 min synthetic source with libx265 and an exactly controlled
     keyframe interval, with a human-readable timecode burned into the picture.
  2. Builds a per-frame pixel fingerprint index of that source. This index, not the
     container timestamps, is the ground truth: it lets us identify EXACTLY which
     source frame any output frame is, independent of edit lists, timestamp
     rebasing and muxer quirks.
  3. Cuts the source into 60 s segments with `-c copy -f segment`, exactly the way
     the recorder will, keeping the segment list CSV as the recorder's index.
  4. Picks 20 requested clip start times spread over the timeline, deliberately
     including offsets just after a keyframe (worst case for backwards cutting)
     and offsets whose 10 s clip crosses a segment boundary.
  5. For each requested start, produces a 10 s clip two ways and measures the error:
        copy  : ffmpeg -ss <offset> -i <segment> -t 10 -c copy out.mp4
        reenc : accurately seeked re-encoded head + copied tail, joined with the
                concat demuxer
     error_seconds = actual_first_frame_time - requested_start_time
     negative = clip starts EARLIER than asked (extra footage, harmless)
     positive = footage is MISSING before the requested point (dangerous)
  6. Checks a segment-spanning clip frame by frame for dropped/duplicated frames
     and monotonic timestamps.
  7. Records wall-clock production time and output size for every cut.

Standard library only. Requires ffmpeg/ffprobe on PATH.
"""

import csv
import json
import math
import os
import random
import shutil
import statistics
import subprocess
import sys
import time

# ---------------------------------------------------------------- configuration

FPS = 15
WIDTH, HEIGHT = 1280, 720
SOURCE_SECONDS = int(os.environ.get("CLIPCUT_SECONDS", "1200"))   # 20 minutes
SEGMENT_SECONDS = 60
CLIP_SECONDS = 10
PRESET = "veryfast"
CRF = 28
SEED = 20261208

# fingerprint: luma, downscaled. 32x18 keeps the index small and the pure-python
# search fast while still being unique per frame (verified by self-check below).
FP_W, FP_H = 32, 18
FP_BYTES = FP_W * FP_H

MEDIA_ROOT = os.environ.get("CLIPCUT_MEDIA", "/tmp/clipcut")
OUT_DIR = os.environ.get("CLIPCUT_OUT", os.path.dirname(os.path.abspath(__file__)))

FFMPEG = shutil.which("ffmpeg") or "/opt/homebrew/bin/ffmpeg"
FFPROBE = shutil.which("ffprobe") or "/opt/homebrew/bin/ffprobe"


def run(cmd, capture=True):
    r = subprocess.run(cmd, stdout=subprocess.PIPE if capture else None,
                       stderr=subprocess.PIPE, text=False)
    if r.returncode != 0:
        sys.stderr.write(" ".join(cmd) + "\n")
        sys.stderr.write((r.stderr or b"").decode("utf-8", "replace")[-4000:] + "\n")
        raise SystemExit("ffmpeg/ffprobe failed")
    return r.stdout if capture else b""


def run_timed(cmds):
    """Run a list of commands, return wall-clock seconds for all of them."""
    t0 = time.perf_counter()
    for c in cmds:
        run(c)
    return time.perf_counter() - t0


# ------------------------------------------------------------------- generation

def x265_params(keyint, closed_gop):
    p = f"keyint={keyint}:min-keyint={keyint}:scenecut=0"
    if closed_gop:
        p += ":open-gop=0"
    return p + ":log-level=error"


def build_source(path, keyint, closed_gop):
    if os.path.exists(path):
        return
    # drawtext is not compiled into this ffmpeg build (no libfreetype), so the
    # readable timecode comes from the `testsrc` pattern, which renders its own
    # HH:MM:SS.mmm readout, overlaid on testsrc2 at the same corner.
    run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", f"testsrc2=size={WIDTH}x{HEIGHT}:rate={FPS}:duration={SOURCE_SECONDS}",
         "-f", "lavfi", "-i", f"testsrc=size=600x340:rate={FPS}:duration={SOURCE_SECONDS}",
         "-filter_complex", "[0:v][1:v]overlay=x=20:y=20[v]", "-map", "[v]",
         "-c:v", "libx265", "-preset", PRESET, "-crf", str(CRF),
         "-x265-params", x265_params(keyint, closed_gop),
         "-pix_fmt", "yuv420p", "-tag:v", "hvc1", "-an", path])


def build_segments(source, segdir):
    os.makedirs(segdir, exist_ok=True)
    listcsv = os.path.join(segdir, "segments.csv")
    if not os.path.exists(listcsv):
        run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
             "-i", source, "-c", "copy", "-f", "segment",
             "-segment_time", str(SEGMENT_SECONDS), "-reset_timestamps", "1",
             "-segment_list", listcsv,
             os.path.join(segdir, "seg_%05d.mp4")])
    segs = []
    with open(listcsv) as fh:
        for row in csv.reader(fh):
            if len(row) >= 3:
                segs.append({"path": os.path.join(segdir, os.path.basename(row[0])),
                             "list_start": float(row[1]),
                             "list_end": float(row[2])})
    return listcsv, segs


def build_index(source, idxpath):
    """Per-frame downscaled luma fingerprints of the whole source."""
    if not os.path.exists(idxpath):
        run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
             "-i", source, "-vf", f"scale={FP_W}:{FP_H}", "-pix_fmt", "gray",
             "-fps_mode", "passthrough", "-f", "rawvideo", idxpath])
    data = open(idxpath, "rb").read()
    n = len(data) // FP_BYTES
    return [data[i * FP_BYTES:(i + 1) * FP_BYTES] for i in range(n)]


def keyframe_times(path):
    out = run([FFPROBE, "-v", "error", "-select_streams", "v:0", "-skip_frame", "nokey",
               "-show_entries", "frame=best_effort_timestamp_time",
               "-of", "csv=p=0", path]).decode()
    ts = []
    for line in out.splitlines():
        line = line.strip().strip(",")
        if line and line != "N/A":
            ts.append(float(line))
    return sorted(ts)


def frame_count(path):
    out = run([FFPROBE, "-v", "error", "-ignore_editlist", "1", "-count_frames",
               "-select_streams", "v:0", "-show_entries", "stream=nb_read_frames",
               "-of", "csv=p=0", path]).decode().strip().strip(",")
    return int(out) if out.isdigit() else -1


# -------------------------------------------------------------------- matching

def sad(a, b):
    s = 0
    for x, y in zip(a, b):
        s += x - y if x > y else y - x
    return s


def first_frame_fp(path):
    """Fingerprint of the genuine first decoded frame (edit lists ignored)."""
    raw = run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error",
               "-ignore_editlist", "1", "-i", path, "-frames:v", "1",
               "-vf", f"scale={FP_W}:{FP_H}", "-pix_fmt", "gray",
               "-fps_mode", "passthrough", "-f", "rawvideo", "-"])
    return raw[:FP_BYTES] if len(raw) >= FP_BYTES else None


def all_frame_fps(path):
    raw = run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error",
               "-ignore_editlist", "1", "-i", path,
               "-vf", f"scale={FP_W}:{FP_H}", "-pix_fmt", "gray",
               "-fps_mode", "passthrough", "-f", "rawvideo", "-"])
    n = len(raw) // FP_BYTES
    return [raw[i * FP_BYTES:(i + 1) * FP_BYTES] for i in range(n)]


def match_frame(fp, index, centre_idx, halfwidth):
    """Return (best_index, best_sad, second_best_sad) searching a window."""
    lo = max(0, centre_idx - halfwidth)
    hi = min(len(index), centre_idx + halfwidth + 1)
    best, best_s, second = -1, None, None
    for i in range(lo, hi):
        s = sad(fp, index[i])
        if best_s is None or s < best_s:
            second, best_s, best = best_s, s, i
        elif second is None or s < second:
            second = s
    return best, best_s, second


# ------------------------------------------------------------------ cut methods

def plan_segment(segs, requested, duration):
    """Locate the requested start using the segment LIST (what the recorder has)."""
    for i, s in enumerate(segs):
        if s["list_start"] <= requested < s["list_end"]:
            local = requested - s["list_start"]
            seg_dur = s["list_end"] - s["list_start"]
            spans = (local + duration) > seg_dur + 1e-6
            return i, local, seg_dur, spans
    raise ValueError(f"requested start {requested} not covered by segment list")


def write_concat_list(path, parts):
    with open(path, "w") as fh:
        for p in parts:
            fh.write("file '%s'\n" % p["file"])
            if "inpoint" in p:
                fh.write("inpoint %.6f\n" % p["inpoint"])
            if "outpoint" in p:
                fh.write("outpoint %.6f\n" % p["outpoint"])


def cut_copy(segs, idx, local, seg_dur, spans, work, tag):
    """Pure stream copy. Non-spanning uses the plain documented command."""
    out = os.path.join(work, f"{tag}_copy.mp4")
    if not spans:
        cmds = [[FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                 "-ss", f"{local:.6f}", "-i", segs[idx]["path"],
                 "-t", str(CLIP_SECONDS), "-c", "copy", out]]
    else:
        rest = local + CLIP_SECONDS - seg_dur
        lst = os.path.join(work, f"{tag}_copy_list.txt")
        write_concat_list(lst, [{"file": segs[idx]["path"], "inpoint": local},
                                {"file": segs[idx + 1]["path"], "outpoint": rest}])
        cmds = [[FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                 "-f", "concat", "-safe", "0", "-i", lst, "-c", "copy", out]]
    return out, run_timed(cmds)


def cut_reenc(segs, idx, local, seg_dur, spans, kfs, keyint, closed_gop, work, tag):
    """Accurately seeked re-encoded head + copied tail, joined with concat.

    The parts are carried through mpegts (in-band parameter sets) and the result
    is tagged hev1, because a plain mp4 concat of two differently encoded HEVC
    streams keeps only the first parameter set and produces a corrupt file.
    """
    out = os.path.join(work, f"{tag}_reenc.mp4")
    head_ts = os.path.join(work, f"{tag}_head.ts")
    tail_ts = os.path.join(work, f"{tag}_tail.ts")

    nxt = [k for k in kfs[idx] if k > local + 1e-4]
    if nxt:
        head_end = min(nxt[0], local + CLIP_SECONDS)
    else:
        head_end = min(seg_dur, local + CLIP_SECONDS)
    head_dur = head_end - local

    # exact number of frames lying in [local, head_end) on the segment's frame
    # grid; 0 means the requested point is already inside the next keyframe's
    # frame, so there is nothing to re-encode and the tail copy starts there.
    n_head = int(round(head_end * FPS)) - int(math.ceil(local * FPS - 1e-9))
    n_head = max(0, n_head)

    cmds = []
    if n_head:
        cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                     "-ss", f"{local:.6f}", "-i", segs[idx]["path"],
                     "-frames:v", str(n_head),
                     "-c:v", "libx265", "-preset", PRESET, "-crf", str(CRF),
                     "-x265-params", x265_params(keyint, closed_gop),
                     "-pix_fmt", "yuv420p", "-an", "-f", "mpegts", head_ts])
    else:
        head_end = min(nxt[0], local + CLIP_SECONDS) if nxt else head_end
        head_dur = head_end - local

    remaining = CLIP_SECONDS - head_dur
    parts = []
    if remaining > 1e-6:
        in_this = min(remaining, seg_dur - head_end)
        if in_this > 1e-6:
            parts.append({"file": segs[idx]["path"], "inpoint": head_end,
                          "outpoint": head_end + in_this})
        left = remaining - max(in_this, 0.0)
        if left > 1e-6:
            parts.append({"file": segs[idx + 1]["path"], "outpoint": left})

    final_inputs = [head_ts] if n_head else []
    if parts:
        lst = os.path.join(work, f"{tag}_tail_list.txt")
        write_concat_list(lst, parts)
        cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                     "-f", "concat", "-safe", "0", "-i", lst, "-c", "copy",
                     "-bsf:v", "hevc_mp4toannexb", "-f", "mpegts", tail_ts])
        final_inputs.append(tail_ts)

    joinlst = os.path.join(work, f"{tag}_join.txt")
    write_concat_list(joinlst, [{"file": p} for p in final_inputs])
    cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                 "-f", "concat", "-safe", "0", "-i", joinlst, "-c", "copy",
                 "-tag:v", "hev1", out])
    elapsed = run_timed(cmds)
    if n_head and os.path.getsize(head_ts) == 0:
        raise SystemExit("re-encoded head produced no data: " + head_ts)
    return out, elapsed


# ----------------------------------------------------------------- start points

def pick_starts(keyframes, segs):
    rnd = random.Random(SEED)
    last = segs[-1]["list_end"]
    starts = []

    # 8 uniformly random over the whole timeline
    while len(starts) < 8:
        starts.append(round(rnd.uniform(5.0, last - CLIP_SECONDS - 5.0), 3))

    # 6 just after a keyframe: worst case for a backwards stream copy
    cands = [k for k in keyframes if 5.0 < k < last - CLIP_SECONDS - 5.0]
    for k in rnd.sample(cands, 6):
        starts.append(round(k + 1.0 / FPS, 6))

    # 6 whose 10 s clip crosses a segment boundary
    bounds = [s["list_end"] for s in segs[:-1] if 5.0 < s["list_end"] < last - CLIP_SECONDS]
    for b in (rnd.sample(bounds, 6) if len(bounds) >= 6
              else [rnd.choice(bounds) for _ in range(6)]):
        starts.append(round(b - rnd.uniform(0.5, 9.0), 3))

    starts.sort()
    return starts


# ------------------------------------------------------------------- experiment

def run_config(keyint, closed_gop, probe_log):
    label = f"k{keyint}" + ("_closedgop" if closed_gop else "_opengop")
    work = os.path.join(MEDIA_ROOT, label)
    os.makedirs(work, exist_ok=True)
    cuts = os.path.join(work, "cuts")
    os.makedirs(cuts, exist_ok=True)
    source = os.path.join(work, "source.mp4")

    print(f"[{label}] generating source ...", flush=True)
    t0 = time.perf_counter()
    build_source(source, keyint, closed_gop)
    gen_s = time.perf_counter() - t0

    print(f"[{label}] building fingerprint index ...", flush=True)
    index = build_index(source, os.path.join(work, "index.gray"))

    print(f"[{label}] segmenting ...", flush=True)
    listcsv, segs = build_segments(source, os.path.join(work, "segments"))

    src_frames = frame_count(source)
    seg_frames = [frame_count(s["path"]) for s in segs]

    print(f"[{label}] keyframe index ...", flush=True)
    t0 = time.perf_counter()
    kfs = [keyframe_times(s["path"]) for s in segs]
    kf_probe_s = (time.perf_counter() - t0) / len(segs)
    src_kfs = keyframe_times(source)

    # true content start of each segment, by fingerprint; exposes any offset
    # between the recorder's segment index and the actual picture content.
    true_starts = []
    for i, s in enumerate(segs):
        fp = first_frame_fp(s["path"])
        centre = int(round(s["list_start"] * FPS))
        bi, bs, sb = match_frame(fp, index, centre, 60)
        true_starts.append(bi / FPS)

    starts = pick_starts(src_kfs, segs)
    rows = []
    span_examples = {}
    quality = {"copy": [], "reenc": []}

    for n, requested in enumerate(starts):
        idx, local, seg_dur, spans = plan_segment(segs, requested, CLIP_SECONDS)
        tag = f"c{n:02d}"
        for method in ("copy", "reenc"):
            if method == "copy":
                out, elapsed = cut_copy(segs, idx, local, seg_dur, spans, cuts, tag)
            else:
                out, elapsed = cut_reenc(segs, idx, local, seg_dur, spans, kfs,
                                         keyint, closed_gop, cuts, tag)
            size = os.path.getsize(out)

            fp = first_frame_fp(out)
            centre = int(round(requested * FPS))
            bi, bs, sb = match_frame(fp, index, centre, 12 * FPS)
            actual = bi / FPS
            err = actual - requested

            # the ffprobe reading the method asks for, recorded verbatim
            pres = run([FFPROBE, "-v", "error", "-select_streams", "v:0",
                        "-show_entries", "frame=best_effort_timestamp_time,key_frame",
                        "-read_intervals", "%+2", "-of", "csv", out]).decode().strip()
            genu = run([FFPROBE, "-v", "error", "-ignore_editlist", "1",
                        "-select_streams", "v:0",
                        "-show_entries", "frame=best_effort_timestamp_time,key_frame",
                        "-read_intervals", "%+2", "-of", "csv", out]).decode().strip()
            probe_log.write(
                f"{label} {tag} {method} requested={requested:.6f} seg={os.path.basename(segs[idx]['path'])} "
                f"local={local:.6f} spans={spans} matched_frame={bi} actual={actual:.6f} "
                f"err={err:+.6f} sad={bs} next_best_sad={sb}\n"
                f"    editlist-applied : {pres.splitlines()[0] if pres else 'n/a'}\n"
                f"    genuine-first    : {genu.splitlines()[0] if genu else 'n/a'}\n")

            quality[method].append((bs, sb))
            rows.append({"keyint": keyint, "requested_start": f"{requested:.6f}",
                         "method": method, "actual_start": f"{actual:.6f}",
                         "error_seconds": f"{err:+.6f}",
                         "spans_segment_boundary": "yes" if spans else "no",
                         "elapsed_seconds": f"{elapsed:.4f}", "output_bytes": size})

            if spans and method not in span_examples:
                span_examples[method] = {"out": out, "requested": requested,
                                         "start_frame": bi}
        print(f"[{label}] cut {n+1}/{len(starts)} done", flush=True)

    # ---- segment-spanning continuity, frame by frame
    span_report = {}
    for method, info in span_examples.items():
        fps_list = all_frame_fps(info["out"])
        matched, expect, worst = [], info["start_frame"], 0
        for f in fps_list:
            bi, bs, sb = match_frame(f, index, expect, 45)
            matched.append(bi)
            worst = max(worst, bs)
            expect = bi + 1
        diffs = [b - a for a, b in zip(matched, matched[1:])]
        ts = run([FFPROBE, "-v", "error", "-ignore_editlist", "1", "-select_streams", "v:0",
                  "-show_entries", "frame=best_effort_timestamp_time", "-of", "csv=p=0",
                  info["out"]]).decode().split()
        tvals = [float(x.strip(",")) for x in ts if x.strip(",") not in ("", "N/A")]
        span_report[method] = {
            "requested": info["requested"],
            "frames": len(matched),
            "source_frame_range": [matched[0], matched[-1]],
            "duplicate_frames": sum(1 for d in diffs if d == 0),
            "dropped_frames": sum(d - 1 for d in diffs if d > 1),
            "out_of_order": sum(1 for d in diffs if d < 0),
            "timestamps_monotonic": all(b > a for a, b in zip(tvals, tvals[1:])),
            "n_timestamps": len(tvals),
            "worst_match_sad": worst,
        }

    # ---- self-check: is the fingerprint unique enough to identify a frame?
    cons = [sad(index[i], index[i + 1]) for i in range(0, min(len(index) - 1, 3000), 7)]

    meta = {
        "label": label, "keyint": keyint, "closed_gop": closed_gop,
        "source_generation_seconds": round(gen_s, 2),
        "source_bytes": os.path.getsize(source),
        "source_frames": src_frames,
        "segment_frames_total": sum(seg_frames),
        "n_segments": len(segs),
        "segment_frames": seg_frames,
        "segment_list_csv": listcsv,
        "segment_list_start_vs_true_content_start": [
            round(s["list_start"] - t, 6) for s, t in zip(segs, true_starts)],
        "keyframe_probe_seconds_per_segment": round(kf_probe_s, 4),
        "source_keyframe_interval_measured_s": round(
            statistics.median([b - a for a, b in zip(src_kfs, src_kfs[1:])]), 6),
        "span_check": span_report,
        "fingerprint_min_consecutive_sad": min(cons),
        "fingerprint_median_consecutive_sad": statistics.median(cons),
        "match_worst_best_sad": {m: max(b for b, _ in v) for m, v in quality.items() if v},
        "match_smallest_margin": {m: min(n - b for b, n in v) for m, v in quality.items() if v},
    }
    return rows, meta


def summarise(rows):
    out = []
    for keyint in sorted({r["keyint"] for r in rows}):
        for method in ("copy", "reenc"):
            sel = [r for r in rows if r["keyint"] == keyint and r["method"] == method]
            if not sel:
                continue
            e = sorted(float(r["error_seconds"]) for r in sel)
            a = sorted(abs(x) for x in e)
            k = max(0, int(round(0.95 * len(e) + 0.5)) - 1)
            out.append({
                "keyint": keyint, "method": method, "n": len(e),
                "min": e[0], "max": e[-1], "mean": statistics.fmean(e),
                "p95": e[k], "p95_abs": a[k],
                "positive": sum(1 for x in e if x > 1e-9),
                "mean_elapsed": statistics.fmean(float(r["elapsed_seconds"]) for r in sel),
                "max_elapsed": max(float(r["elapsed_seconds"]) for r in sel),
                "mean_bytes": statistics.fmean(int(r["output_bytes"]) for r in sel),
            })
    return out


def main():
    os.makedirs(MEDIA_ROOT, exist_ok=True)
    only = sys.argv[1] if len(sys.argv) > 1 else "both"

    plans = []
    if only in ("both", "opengop"):
        plans.append(("results.csv", "meta.json", False))
    if only in ("both", "closedgop"):
        plans.append(("results-closedgop.csv", "meta-closedgop.json", True))

    with open(os.path.join(OUT_DIR, "ffprobe-first-frames.log"), "a") as plog:
        for csvname, metaname, closed in plans:
            allrows, metas = [], []
            for keyint in (15, 60):
                rows, meta = run_config(keyint, closed, plog)
                allrows += rows
                metas.append(meta)
            path = os.path.join(OUT_DIR, csvname)
            with open(path, "w", newline="") as fh:
                w = csv.DictWriter(fh, fieldnames=[
                    "keyint", "requested_start", "method", "actual_start",
                    "error_seconds", "spans_segment_boundary", "elapsed_seconds",
                    "output_bytes"])
                w.writeheader()
                w.writerows(allrows)
            summary = summarise(allrows)
            with open(os.path.join(OUT_DIR, metaname), "w") as fh:
                json.dump({"configs": metas, "summary": summary}, fh, indent=2)
            print("\n== " + csvname + " ==")
            for s in summary:
                print("keyint={keyint:3d} {method:5s} n={n:2d} min={min:+.3f} "
                      "max={max:+.3f} mean={mean:+.3f} p95={p95:+.3f} "
                      "p95|e|={p95_abs:.3f} positive={positive} "
                      "mean_elapsed={mean_elapsed:.3f}s "
                      "mean_bytes={mean_bytes:.0f}".format(**s))


if __name__ == "__main__":
    main()
