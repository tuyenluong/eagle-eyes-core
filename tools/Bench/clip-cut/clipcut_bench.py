#!/usr/bin/env python3
"""
Clip-cut accuracy spike for architecture decision D5.

D5 says: the recorder keeps NO pre-event buffer. When an AI event arrives at an
absolute time T, the clip around T is cut BACKWARDS out of the 24/7 segment
files that are already on disk. This harness measures how far the real first
frame of such a clip lands from T.

Design
------
Recording is produced the way the product will produce it: one continuous
ffmpeg process decodes a looped sample, stamps a frame counter into the
picture, encodes with a fixed keyframe interval and writes fixed-length
segments through the `segment` muxer, with a segment list CSV that plays the
role of the recorder's index. Recording start is treated as absolute time 0.0
(the real wall clock of the start is also recorded in meta.json), so an
absolute requested time maps to (segment file, offset inside it).

Two INDEPENDENT ways of saying where a clip really starts
---------------------------------------------------------
M1, metadata only: read the segment's keyframe table with
    ffprobe -skip_frame nokey -show_entries frame=pts_time
    and the segment list start offset, and compute where the cut must land.
    For a stream copy that is the keyframe at or before the requested offset;
    for the re-encoded head it is the frame grid point at or after it.
    This never looks at a pixel.

M2, content only: every recorded frame carries its own global frame index
    painted into the top-left corner as a 20-bit binary code (20 cells of
    CELL x CELL pixels, luma 0 or 255, bit 0 leftmost). The clip's first frame
    is decoded, the strip is cropped and area-averaged down to 20x1 pixels,
    and the index is read back and divided by the frame rate. This never looks
    at a timestamp, so a wrong-frame bug cannot hide behind correct metadata.

The decoder is self-checked before it is trusted: every frame of every segment
is read back and compared against the index it must carry.

A third reading, M3, is taken from the pixels with the mp4 edit list HONOURED
rather than ignored: `-ss` + `-c copy` writes an edit list that tells a player
to skip the keyframe snap-back, so the data in the file starts early (M2) while
a compliant player starts exactly on time (M3). Both are reported, because
which one the product gets depends on the player.

error_seconds = actual_start - requested_start
    negative -> the clip starts EARLY, extra footage, harmless
    positive -> footage BEFORE the requested point is MISSING, evidence lost

Cutting methods compared
------------------------
copy  : -ss before the input with -c copy. Single file when the clip fits in
        one segment; concat demuxer over the segment and its successor when
        the clip crosses a segment boundary.
reenc : a short re-encoded head covering [requested, next keyframe), then the
        rest copied, joined with the concat demuxer through mpegts (mpegts
        carries in-band parameter sets, so joining a freshly encoded head to
        copied GOPs is safe).

Standard library only. Needs ffmpeg and ffprobe on PATH.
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

# ------------------------------------------------------------------ configuration

FPS = 15
WIDTH, HEIGHT = 960, 540
SAMPLE_SECONDS = 20                 # the looped "camera" sample
REC_SECONDS = int(os.environ.get("CLIPCUT_SECONDS", "600"))
SEGMENT_SECONDS = int(os.environ.get("CLIPCUT_SEGMENT", "60"))
CLIP_SECONDS = 10
PRESET = "veryfast"
CRF = 23
SEED = 20261208

# A discontinuity this close to the end of a clip is attributed to truncation in
# decode order (a dropped B-frame), not to the segment join.
TAIL_GUARD_FRAMES = 3

# keyframe intervals to compare, in frames (2.0 s and 8.0 s at 15 fps)
KEYINTS = [int(x) for x in os.environ.get("CLIPCUT_KEYINTS", "30,120").split(",")]

# frame-index stamp: 20 bits -> 1,048,575 frames -> 19.4 h at 15 fps
BITS = 20
CELL = 24
STAMP_W = BITS * CELL

MEDIA_ROOT = os.environ.get("CLIPCUT_MEDIA", "/tmp/clipcut")
OUT_DIR = os.environ.get("CLIPCUT_OUT", os.path.dirname(os.path.abspath(__file__)))

FFMPEG = shutil.which("ffmpeg") or "ffmpeg"
FFPROBE = shutil.which("ffprobe") or "ffprobe"

LOG = None          # opened in main()


def log(msg):
    print(msg, flush=True)
    if LOG:
        LOG.write(msg + "\n")
        LOG.flush()


def run(cmd, label=""):
    """Run a command. On failure print the real stderr verbatim and stop."""
    r = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    if r.returncode != 0:
        err = r.stderr.decode("utf-8", "replace")
        log("COMMAND FAILED %s: %s" % (label, " ".join(cmd)))
        log("STDERR VERBATIM:\n" + err)
        raise SystemExit("aborting: %s failed" % (label or cmd[0]))
    return r.stdout, r.stderr.decode("utf-8", "replace")


def run_timed(cmds, label=""):
    t0 = time.perf_counter()
    for c in cmds:
        run(c, label)
    return time.perf_counter() - t0


# -------------------------------------------------------------------- generation

def build_sample(path):
    """A short synthetic 'camera' clip that the recorder will loop."""
    if os.path.exists(path):
        return
    run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i",
         "testsrc2=size=%dx%d:rate=%d:duration=%d" % (WIDTH, HEIGHT, FPS, SAMPLE_SECONDS),
         "-c:v", "libx264", "-preset", PRESET, "-crf", "18",
         "-pix_fmt", "yuv420p", "-an", path], "build_sample")


STAMP_FILTER = (
    "[1:v]format=gray,"
    "geq=lum='255*bitand(floor(N/pow(2,X)),1)',"
    "scale=%d:%d:flags=neighbor,format=yuv420p[st];"
    "[0:v][st]overlay=0:0:shortest=1[v]" % (STAMP_W, CELL)
)


def record(sample, segdir, keyint):
    """One continuous recorder process: looped sample -> stamped -> segments."""
    os.makedirs(segdir, exist_ok=True)
    listcsv = os.path.join(segdir, "segments.csv")
    if os.path.exists(listcsv):
        return listcsv, None, None
    t_wall = time.time()
    t0 = time.perf_counter()
    run([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
         "-stream_loop", "-1", "-i", sample,
         "-f", "lavfi", "-i", "nullsrc=size=%dx1:rate=%d" % (BITS, FPS),
         "-filter_complex", STAMP_FILTER, "-map", "[v]",
         "-t", str(REC_SECONDS),
         "-c:v", "libx264", "-preset", PRESET, "-crf", str(CRF),
         "-g", str(keyint), "-keyint_min", str(keyint), "-sc_threshold", "0",
         "-pix_fmt", "yuv420p", "-an",
         "-f", "segment", "-segment_time", str(SEGMENT_SECONDS),
         "-segment_list_type", "csv", "-segment_list", listcsv,
         "-reset_timestamps", "1",
         os.path.join(segdir, "seg_%05d.mp4")], "record")
    return listcsv, time.perf_counter() - t0, t_wall


def read_segment_list(listcsv, segdir):
    segs = []
    with open(listcsv) as fh:
        for row in csv.reader(fh):
            if len(row) >= 3:
                segs.append({"path": os.path.join(segdir, os.path.basename(row[0])),
                             "list_start": float(row[1]),
                             "list_end": float(row[2])})
    return segs


# ------------------------------------------------------- content-based readout (M2)

def read_stamps(path, limit=None, ignore_editlist=True):
    """Decode the frame-index stamp of every frame (or the first `limit`).

    ignore_editlist=True  -> what is really stored in the file.
    ignore_editlist=False -> what a player that honours the mp4 edit list shows.
    The two differ for the `copy` method, and that difference is a result.
    """
    cmd = [FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error"]
    if ignore_editlist:
        cmd += ["-ignore_editlist", "1"]
    cmd += ["-i", path]
    if limit:
        cmd += ["-frames:v", str(limit)]
    cmd += ["-vf", "crop=%d:%d:0:0,scale=%d:1:flags=area" % (STAMP_W, CELL, BITS),
            "-pix_fmt", "gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-"]
    raw, _ = run(cmd, "read_stamps")
    out, amb = [], 0
    for i in range(len(raw) // BITS):
        row = raw[i * BITS:(i + 1) * BITS]
        amb += sum(1 for b in row if 40 < b < 215)
        out.append(sum(1 << b for b in range(BITS) if row[b] >= 128))
    return out, amb


# ------------------------------------------------------- metadata-based readout (M1)

def keyframe_times(path):
    out, _ = run([FFPROBE, "-v", "error", "-select_streams", "v:0",
                  "-skip_frame", "nokey", "-show_entries", "frame=pts_time",
                  "-of", "csv=p=0", path], "keyframe_times")
    ts = []
    for line in out.decode().splitlines():
        line = line.strip().strip(",")
        if line and line != "N/A":
            ts.append(float(line))
    return sorted(ts)


def probe_first_frame_pts(path, ignore_editlist):
    cmd = [FFPROBE, "-v", "error"]
    if ignore_editlist:
        cmd += ["-ignore_editlist", "1"]
    cmd += ["-select_streams", "v:0", "-show_entries", "frame=pts_time,key_frame",
            "-read_intervals", "%+0.5", "-of", "csv=p=0", path]
    out, _ = run(cmd, "probe_first_frame_pts")
    lines = [l for l in out.decode().splitlines() if l.strip()]
    return lines[0] if lines else "n/a"


def count_frames(path, ignore_editlist):
    cmd = [FFPROBE, "-v", "error"]
    if ignore_editlist:
        cmd += ["-ignore_editlist", "1"]
    cmd += ["-select_streams", "v:0", "-count_frames",
            "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path]
    out, _ = run(cmd, "count_frames")
    v = out.decode().strip().strip(",")
    return int(v) if v.isdigit() else -1


def frame_times_el(path):
    """Frame pts as `-ss` sees them: edit list applied, same view as ffprobe
    default and the same view the keyframe table above is read in."""
    out, _ = run([FFPROBE, "-v", "error", "-select_streams", "v:0",
                  "-show_entries", "frame=pts_time", "-of", "csv=p=0",
                  "-read_intervals", "%+0.5", path], "frame_times_el")
    v = [float(x.strip().strip(",")) for x in out.decode().splitlines()
         if x.strip().strip(",") not in ("", "N/A")]
    if not v:
        raise SystemExit("no pts read from " + path)
    return v


def frame_times(path):
    out, _ = run([FFPROBE, "-v", "error", "-ignore_editlist", "1",
                  "-select_streams", "v:0", "-show_entries", "frame=pts_time",
                  "-of", "csv=p=0", path], "frame_times")
    return [float(x.strip().strip(",")) for x in out.decode().splitlines()
            if x.strip().strip(",") not in ("", "N/A")]


# -------------------------------------------------------------------- cut methods

def concat_list(path, parts):
    with open(path, "w") as fh:
        for p in parts:
            fh.write("file '%s'\n" % p["file"])
            if "inpoint" in p:
                fh.write("inpoint %.6f\n" % p["inpoint"])
            if "outpoint" in p:
                fh.write("outpoint %.6f\n" % p["outpoint"])


def cut_copy(segs, pts0, i, local, seg_dur, spans, kfs_i, work, tag):
    """-ss before the input with -c copy.

    Single file when the clip fits inside one segment. When it crosses a
    boundary, the concat demuxer is used with `inpoint` set to the keyframe at
    or before the requested offset. inpoint must land exactly on a keyframe:
    the concat demuxer discards packets before inpoint, so an inpoint in the
    middle of a GOP would hand the muxer a stream with no leading keyframe.

    NOTE: `-ss` placed before a `-f concat` input does NOT work for this; see
    pitfall_ss_before_concat() and the README. The seek is silently ignored.
    """
    out = os.path.join(work, "%s_copy.mp4" % tag)
    if not spans:
        cmd = [FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
               "-ss", "%.6f" % local, "-i", segs[i]["path"],
               "-t", str(CLIP_SECONDS), "-c", "copy", out]
        return out, run_timed([cmd], "cut_copy"), " ".join(cmd)

    prior = [k for k in kfs_i if k <= local + 1e-9]
    kf = prior[-1] if prior else 0.0
    in_this = min(float(CLIP_SECONDS), seg_dur - kf)
    # inpoint/outpoint are ABSOLUTE timestamps in the file, not offsets from the
    # file's start_time. Segment files do not all start at pts 0, so the file's
    # own pts0 has to be added or the cut silently lands one whole GOP early.
    parts = [{"file": segs[i]["path"], "inpoint": pts0[i] + kf,
              "outpoint": pts0[i] + kf + in_this}]
    left = CLIP_SECONDS - in_this
    if left > 1e-6 and i + 1 < len(segs):
        parts.append({"file": segs[i + 1]["path"], "outpoint": pts0[i + 1] + left})
    lst = os.path.join(work, "%s_copy_list.txt" % tag)
    concat_list(lst, parts)
    cmd = [FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
           "-f", "concat", "-safe", "0", "-i", lst, "-c", "copy", out]
    return out, run_timed([cmd], "cut_copy"), " ".join(cmd)


def pitfall_ss_before_concat(segs, i, local, work, tag):
    """Record what `-ss` before a `-f concat` input actually does, with -c copy.

    Kept in the harness on purpose: it is the obvious way to write a
    boundary-spanning stream copy, it exits 0, it produces a playable file, and
    it ignores the seek. Returns the content-measured absolute start.
    """
    out = os.path.join(work, "%s_copy_ssconcat.mp4" % tag)
    lst = os.path.join(work, "%s_ssconcat_list.txt" % tag)
    concat_list(lst, [{"file": segs[i]["path"]}, {"file": segs[i + 1]["path"]}])
    cmd = [FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
           "-f", "concat", "-safe", "0", "-ss", "%.6f" % local, "-i", lst,
           "-t", str(CLIP_SECONDS), "-c", "copy", out]
    run(cmd, "pitfall_ss_before_concat")
    idxs, _ = read_stamps(out, limit=1)
    return {"command": " ".join(cmd),
            "requested_local_offset_s": round(local, 6),
            "content_first_frame_index": idxs[0] if idxs else None,
            "content_abs_start_s": round(idxs[0] / FPS, 6) if idxs else None}


def cut_reenc(segs, pts0, i, local, seg_dur, kfs_i, keyint, work, tag):
    """Re-encoded head [requested, next keyframe) + copied tail, joined via mpegts."""
    out = os.path.join(work, "%s_reenc.mp4" % tag)
    head_ts = os.path.join(work, "%s_head.ts" % tag)
    tail_ts = os.path.join(work, "%s_tail.ts" % tag)

    nxt = [k for k in kfs_i if k > local + 1e-6]
    head_end = min(nxt[0], local + CLIP_SECONDS) if nxt else min(seg_dur, local + CLIP_SECONDS)
    n_head = int(round(head_end * FPS)) - int(math.ceil(local * FPS - 1e-4))
    n_head = max(0, n_head)

    cmds, inputs = [], []
    if n_head:
        cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                     "-ss", "%.6f" % local, "-i", segs[i]["path"],
                     "-frames:v", str(n_head),
                     "-c:v", "libx264", "-preset", PRESET, "-crf", str(CRF),
                     "-g", str(keyint), "-keyint_min", str(keyint),
                     "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-an",
                     "-f", "mpegts", head_ts])
        inputs.append(head_ts)

    remaining = CLIP_SECONDS - (head_end - local)
    parts = []
    if remaining > 1e-6:
        in_this = min(remaining, seg_dur - head_end)
        if in_this > 1e-6:
            # absolute file timestamps; see the note in cut_copy()
            parts.append({"file": segs[i]["path"], "inpoint": pts0[i] + head_end,
                          "outpoint": pts0[i] + head_end + in_this})
        left = remaining - max(in_this, 0.0)
        if left > 1e-6 and i + 1 < len(segs):
            parts.append({"file": segs[i + 1]["path"], "outpoint": pts0[i + 1] + left})
    if parts:
        lst = os.path.join(work, "%s_tail_list.txt" % tag)
        concat_list(lst, parts)
        cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                     "-f", "concat", "-safe", "0", "-i", lst, "-c", "copy",
                     "-f", "mpegts", tail_ts])
        inputs.append(tail_ts)

    joinlst = os.path.join(work, "%s_join.txt" % tag)
    concat_list(joinlst, [{"file": p} for p in inputs])
    cmds.append([FFMPEG, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                 "-f", "concat", "-safe", "0", "-i", joinlst, "-c", "copy",
                 "-fflags", "+genpts", out])
    elapsed = run_timed(cmds, "cut_reenc")
    return out, elapsed, " | ".join(" ".join(c) for c in cmds)


# ------------------------------------------------------------------- start points

def pick_starts(true_start, seg_dur, kfs_abs, rnd):
    """Random offsets, deliberately including the cases that break.

    All times are absolute on the true content timeline (recording start = 0).
    """
    last = true_start[-1] + seg_dur[-1]
    hi = last - CLIP_SECONDS - 2.0
    starts = []

    for _ in range(8):                                     # uniformly random
        starts.append(("random", round(rnd.uniform(2.0, hi), 3)))

    cands = [k for k in kfs_abs if 2.0 < k < hi]
    for k in rnd.sample(cands, min(5, len(cands))):        # just AFTER a keyframe
        starts.append(("just_after_kf", round(k + 1.0 / FPS, 6)))
    for k in rnd.sample(cands, min(4, len(cands))):        # just BEFORE a keyframe
        starts.append(("just_before_kf", round(k - 1.0 / FPS, 6)))

    bounds = [true_start[i] + seg_dur[i] for i in range(len(seg_dur) - 1)]
    bounds = [b for b in bounds if 2.0 < b < hi]
    for n in range(5):                                     # clip crosses a boundary
        b = bounds[n % len(bounds)]
        starts.append(("crosses_boundary", round(b - rnd.uniform(0.4, 9.2), 3)))

    starts.sort(key=lambda x: x[1])
    return starts


def plan(segs, true_start, seg_dur, requested):
    """Resolve an absolute requested time to (segment, offset inside it).

    The offset is taken from the segment's REAL first picture (true_start,
    measured from the pixels), not from the segment list's list_start. The gap
    between those two is a separate, measured finding
    (segment_list_start_minus_real_picture_start_s): the segment muxer writes
    its list on the output pts timeline, which here sits a constant ~0.133 s
    ahead of frame 0 of the recording. Folding that index bias into the cut
    error would misattribute a recorder-index bug to the cutting method, so it
    is reported on its own instead.
    """
    for i in range(len(segs)):
        if true_start[i] <= requested < true_start[i] + seg_dur[i]:
            local = requested - true_start[i]
            spans = (local + CLIP_SECONDS) > seg_dur[i] + 1e-6
            return i, local, seg_dur[i], spans
    raise ValueError("requested %.3f outside the recording" % requested)


# ---------------------------------------------------------------------- one config

def run_config(keyint, rows, probe_log):
    label = "keyint%d" % keyint
    work = os.path.join(MEDIA_ROOT, label)
    cuts = os.path.join(work, "cuts")
    os.makedirs(cuts, exist_ok=True)
    sample = os.path.join(MEDIA_ROOT, "sample.mp4")

    log("[%s] building looped sample ..." % label)
    build_sample(sample)

    log("[%s] recording %d s into %d s segments ..." % (label, REC_SECONDS, SEGMENT_SECONDS))
    listcsv, rec_s, t_wall = record(sample, os.path.join(work, "segments"), keyint)
    segs = read_segment_list(listcsv, os.path.join(work, "segments"))
    seg_bytes = [os.path.getsize(s["path"]) for s in segs]
    log("[%s] %d segments, %.1f MB total, record wall-clock %s" %
        (label, len(segs), sum(seg_bytes) / 1e6,
         ("%.1f s" % rec_s) if rec_s else "cached"))

    # ---- decoder self-check on data whose answer we know: segment k frame j
    #      must carry global index round(list_start*FPS)+j
    #      Two things are checked here, and they are different things:
    #      (a) the decoder itself: every segment's stamps must be strictly
    #          consecutive, +1 per frame, with no ambiguous pixel reads. The
    #          whole recording must cover 0..N-1 exactly once.
    #      (b) the recorder's index: the offset between the segment list's
    #          list_start and the segment's real first picture. This is NOT a
    #          decoder error, it is a property of the segment muxer, and it is
    #          reported, not corrected away.
    log("[%s] self-checking the content decoder on every segment ..." % label)
    selfcheck = {"segments_checked": 0, "frames_checked": 0,
                 "non_consecutive_frames": 0, "ambiguous_bytes": 0,
                 "global_coverage_exact": None}
    seg_frames, true_start, list_offset = [], [], []
    seen = []
    for i, s in enumerate(segs):
        idxs, amb = read_stamps(s["path"])
        seg_frames.append(len(idxs))
        bad = sum(1 for a, b in zip(idxs, idxs[1:]) if b != a + 1)
        selfcheck["segments_checked"] += 1
        selfcheck["frames_checked"] += len(idxs)
        selfcheck["non_consecutive_frames"] += bad
        selfcheck["ambiguous_bytes"] += amb
        seen.extend(idxs)
        true_start.append(idxs[0] / FPS)
        list_offset.append(round(s["list_start"] - idxs[0] / FPS, 6))
    selfcheck["global_coverage_exact"] = (seen == list(range(len(seen))))
    log("[%s] self-check: %d frames, %d non-consecutive, %d ambiguous bytes, "
        "global coverage exact=%s" %
        (label, selfcheck["frames_checked"], selfcheck["non_consecutive_frames"],
         selfcheck["ambiguous_bytes"], selfcheck["global_coverage_exact"]))
    log("[%s] segment_list start minus real picture start, per segment: %s" %
        (label, list_offset))
    if selfcheck["non_consecutive_frames"] or selfcheck["ambiguous_bytes"] \
            or not selfcheck["global_coverage_exact"]:
        raise SystemExit("content decoder self-check FAILED; refusing to report numbers")

    # Keyframe times, expressed relative to each segment file's own start_time.
    # `-ss X` on an input seeks to (start_time + X), and these files do NOT start
    # at pts 0 even with -reset_timestamps 1, so the raw pts of a keyframe is not
    # the number to compare an -ss offset against.
    seg_pts0, kfs, kfs_rel = [], [], []
    for s in segs:
        k = keyframe_times(s["path"])
        p0 = frame_times_el(s["path"])[0]
        seg_pts0.append(p0)
        kfs.append(k)
        kfs_rel.append([round(x - p0, 9) for x in k])
    seg_dur = [n / FPS for n in seg_frames]         # true content duration

    kfs_abs = sorted(t + k for t, ks in zip(true_start, kfs_rel) for k in ks)
    kf_gaps = [b - a for a, b in zip(kfs_abs, kfs_abs[1:])]

    rnd = random.Random(SEED + keyint)
    starts = pick_starts(true_start, seg_dur, kfs_abs, rnd)

    span_examples = {}
    pitfall = None
    for n, (kind, requested) in enumerate(starts):
        i, local, sdur, spans = plan(segs, true_start, seg_dur, requested)
        base = int(round(true_start[i] * FPS))
        tag = "c%02d" % n
        if spans and pitfall is None and i + 1 < len(segs):
            pitfall = pitfall_ss_before_concat(segs, i, local, cuts, tag)
            pitfall["requested_abs_s"] = requested
            pitfall["correct_abs_start_would_be_s"] = round(requested, 6)
        for method in ("copy", "reenc"):
            if method == "copy":
                out, elapsed, cmdtxt = cut_copy(segs, seg_pts0, i, local, sdur,
                                                spans, kfs_rel[i], cuts, tag)
                # M1 (metadata only): a stream copy must start at the keyframe at
                # or before `local`, per the ffprobe keyframe table
                prior = [k for k in kfs_rel[i] if k <= local + 1e-9]
                snap = prior[-1] if prior else 0.0
            else:
                out, elapsed, cmdtxt = cut_reenc(segs, seg_pts0, i, local, sdur,
                                                 kfs_rel[i], keyint, cuts, tag)
                # M1 (metadata only): an accurate seek must start at the frame
                # grid point at or after `local`
                snap = math.ceil(local * FPS - 1e-4) / FPS
            m1_local = snap

            idxs, amb = read_stamps(out, limit=1)
            if not idxs:
                log("NO FRAMES DECODED from %s" % out)
                raise SystemExit("clip produced no decodable frame: %s" % out)
            # M2 (content only): which recorded frame is this, really
            m2_local = (idxs[0] - base) / FPS
            size = os.path.getsize(out)

            # M3 (content, edit list honoured): which frame a compliant player
            # actually shows first. `-ss` + `-c copy` into mp4 writes an edit
            # list that hides the keyframe snap-back, so M3 can be frame-exact
            # while M2 is up to one keyframe interval early.
            idxs_el, _ = read_stamps(out, limit=1, ignore_editlist=False)
            m3_local = ((idxs_el[0] - base) / FPS) if idxs_el else float("nan")
            n_stored = count_frames(out, ignore_editlist=True)
            n_played = count_frames(out, ignore_editlist=False)

            pts_raw = probe_first_frame_pts(out, ignore_editlist=True)
            pts_el = probe_first_frame_pts(out, ignore_editlist=False)
            probe_log.write(
                "%s %s %s kind=%s requested=%.6f seg=%s seg_pts0=%.6f local=%.6f spans=%s\n"
                "    M1 metadata local_start=%.6f  err=%+.6f  (ffprobe keyframe table)\n"
                "    M2 content   local_start=%.6f  err=%+.6f  frame_index=%d  ambiguous_bytes=%d\n"
                "    M3 content   local_start=%.6f  err=%+.6f  frame_index=%s  (edit list honoured)\n"
                "    frames stored=%d  frames played=%d\n"
                "    clip first frame ffprobe, -ignore_editlist 1 : %s\n"
                "    clip first frame ffprobe, edit list applied  : %s\n"
                "    cmd: %s\n" % (
                    label, tag, method, kind, requested, os.path.basename(segs[i]["path"]),
                    seg_pts0[i], local, spans, m1_local, m1_local - local,
                    m2_local, m2_local - local, idxs[0], amb,
                    m3_local, m3_local - local,
                    idxs_el[0] if idxs_el else "none", n_stored, n_played,
                    pts_raw, pts_el, cmdtxt))

            rows.append({
                "keyint_frames": keyint,
                "keyint_seconds": "%.4f" % (keyint / FPS),
                "segment_seconds": "%.4f" % sdur,
                "cut_n": n, "offset_kind": kind, "method": method,
                "requested_abs_s": "%.6f" % requested,
                "segment_file": os.path.basename(segs[i]["path"]),
                "local_offset_s": "%.6f" % local,
                "spans_boundary": "yes" if spans else "no",
                "m1_metadata_start_s": "%.6f" % (true_start[i] + m1_local),
                "m1_error_s": "%+.6f" % (m1_local - local),
                "m2_content_start_s": "%.6f" % (true_start[i] + m2_local),
                "m2_error_s": "%+.6f" % (m2_local - local),
                "m1_m2_agree": "yes" if abs(m1_local - m2_local) < 0.5 / FPS else "NO",
                "m3_played_error_s": "%+.6f" % (m3_local - local),
                "frames_stored": n_stored,
                "frames_played": n_played,
                "first_frame_index": idxs[0],
                "wall_clock_s": "%.4f" % elapsed,
                "output_bytes": size,
            })
            if spans:
                span_examples.setdefault(method, []).append(
                    {"out": out, "seg": i, "requested": requested})
        log("[%s] cut %d/%d (%s) done" % (label, n + 1, len(starts), kind))

    # ---- segment-spanning continuity, frame by frame, from the pixels
    span_report = {}
    for method, items in span_examples.items():
        reports = []
        for it in items:
            path = it["out"]
            idxs, amb = read_stamps(path)
            d = [b - a for a, b in zip(idxs, idxs[1:])]
            t = frame_times(path)
            # the global frame index of the first frame of the NEXT segment: the
            # clip must contain frames from both sides of it
            boundary = int(round(true_start[it["seg"] + 1] * FPS))
            # Where is each discontinuity? Position is counted in frames from
            # the END of the clip, because the two causes are different:
            #   - at the seam  -> the join is broken, this would sink D5
            #   - in the last few frames -> the clip was truncated in DECODE
            #     order, so a B-frame that displays near the end is dropped
            #     while a later P-frame is kept. A tail artifact, not a seam
            #     one, and it costs nothing at the START of the clip.
            n = len(idxs)
            anomalies = []
            for j, x in enumerate(d):
                if x != 1:
                    anomalies.append({
                        "kind": ("duplicate" if x == 0
                                 else "out_of_order" if x < 0 else "gap"),
                        "missing_frames": max(0, x - 1),
                        "between_source_frames": [idxs[j], idxs[j + 1]],
                        "frames_from_clip_end": n - 1 - j,
                        "at_segment_seam": abs(idxs[j + 1] - boundary) <= 1,
                    })
            seam = [a for a in anomalies
                    if a["frames_from_clip_end"] > TAIL_GUARD_FRAMES]
            tail = [a for a in anomalies
                    if a["frames_from_clip_end"] <= TAIL_GUARD_FRAMES]
            reports.append({
                "clip": os.path.basename(path),
                "requested_abs_s": it["requested"],
                "frames_decoded": n,
                "source_frame_range": [idxs[0], idxs[-1]] if idxs else None,
                "frames_spanned_by_that_range": (idxs[-1] - idxs[0] + 1) if idxs else 0,
                "boundary_frame_index": boundary,
                "frames_from_earlier_segment": sum(1 for x in idxs if x < boundary),
                "frames_from_later_segment": sum(1 for x in idxs if x >= boundary),
                "clip_actually_reached_the_boundary":
                    sum(1 for x in idxs if x >= boundary) > 0,
                "seam_anomalies": seam,
                "tail_truncation_anomalies": tail,
                "ambiguous_stamp_bytes": amb,
                "timestamps_strictly_increasing": all(b > a for a, b in zip(t, t[1:])),
                "non_increasing_pts_pairs": [
                    [round(a, 6), round(b, 6)] for a, b in zip(t, t[1:]) if b <= a][:8],
                "n_timestamps": len(t),
            })
        crossed = [r for r in reports if r["clip_actually_reached_the_boundary"]]
        seam_bad = [r for r in crossed
                    if r["seam_anomalies"] or r["ambiguous_stamp_bytes"]
                    or not r["timestamps_strictly_increasing"]]
        tail_bad = [r for r in reports if r["tail_truncation_anomalies"]]
        span_report[method] = {
            "clips_checked": len(reports),
            "clips_that_really_crossed_the_boundary": len(crossed),
            "clips_with_a_seam_defect": len(seam_bad),
            "clips_with_a_tail_truncation_hole": len(tail_bad),
            "tail_guard_frames": TAIL_GUARD_FRAMES,
            "per_clip": reports}
        log("[%s] boundary-spanning %s: %d clips, %d really crossed the boundary, "
            "%d with a SEAM defect, %d with a tail-truncation hole"
            % (label, method, len(reports), len(crossed), len(seam_bad), len(tail_bad)))

    meta = {
        "label": label,
        "keyint_frames": keyint,
        "keyint_seconds": keyint / FPS,
        "segment_target_seconds": SEGMENT_SECONDS,
        "segment_actual_seconds_from_list": [
            round(s["list_end"] - s["list_start"], 3) for s in segs],
        "segment_actual_seconds_from_frames": [round(d, 4) for d in seg_dur],
        "segment_first_frame_pts_s": [round(p, 6) for p in seg_pts0],
        "n_segments": len(segs),
        "segment_bytes_total": sum(seg_bytes),
        "recorded_seconds": round(sum(seg_dur), 4),
        "bitrate_kbps": round(sum(seg_bytes) * 8 / sum(seg_dur) / 1000, 1),
        "segment_frames": seg_frames,
        "frames_total": sum(seg_frames),
        "record_wall_clock_s": round(rec_s, 2) if rec_s else "cached",
        "record_started_unix": t_wall,
        "keyframe_interval_measured_s": {
            "median": round(statistics.median(kf_gaps), 6),
            "min": round(min(kf_gaps), 6), "max": round(max(kf_gaps), 6)},
        "content_decoder_selfcheck": selfcheck,
        "segment_list_start_minus_real_picture_start_s": list_offset,
        "segment_real_picture_start_s": [round(t, 6) for t in true_start],
        "segment_span_check": span_report,
        "pitfall_ss_before_concat_input": pitfall,
    }
    return meta


# ----------------------------------------------------------------------- summary

def summarise(rows):
    out = []
    for keyint in sorted({int(r["keyint_frames"]) for r in rows}):
        for method in ("copy", "reenc"):
            sel = [r for r in rows if int(r["keyint_frames"]) == keyint
                   and r["method"] == method]
            if not sel:
                continue
            for field, name in (("m2_error_s", "content"), ("m1_error_s", "metadata"),
                                ("m3_played_error_s", "played")):
                e = sorted(float(r[field]) for r in sel)
                out.append({
                    "keyint_frames": keyint, "keyint_seconds": round(keyint / FPS, 4),
                    "method": method, "measured_by": name, "n": len(e),
                    "min_error_s": e[0],
                    "median_error_s": statistics.median(e),
                    "max_error_s": e[-1],
                    "mean_error_s": round(statistics.fmean(e), 6),
                    "n_positive_late": sum(1 for x in e if x > 1e-9),
                    "n_negative_early": sum(1 for x in e if x < -1e-9),
                    "n_zero": sum(1 for x in e if abs(x) <= 1e-9),
                    "max_abs_error_s": max(abs(e[0]), abs(e[-1])),
                    "mean_wall_clock_s": round(
                        statistics.fmean(float(r["wall_clock_s"]) for r in sel), 4),
                    "max_wall_clock_s": round(
                        max(float(r["wall_clock_s"]) for r in sel), 4),
                    "mean_output_bytes": round(
                        statistics.fmean(int(r["output_bytes"]) for r in sel)),
                    "m1_m2_disagreements": sum(1 for r in sel if r["m1_m2_agree"] == "NO"),
                    "max_m1_m2_gap_s": round(max(
                        abs(float(r["m1_error_s"]) - float(r["m2_error_s"]))
                        for r in sel), 6),
                })
    return out


FIELDS = ["keyint_frames", "keyint_seconds", "segment_seconds", "cut_n",
          "offset_kind", "method", "requested_abs_s", "segment_file",
          "local_offset_s", "spans_boundary", "m1_metadata_start_s", "m1_error_s",
          "m2_content_start_s", "m2_error_s", "m1_m2_agree", "m3_played_error_s",
          "frames_stored", "frames_played",
          "first_frame_index", "wall_clock_s", "output_bytes"]


def main():
    global LOG
    os.makedirs(MEDIA_ROOT, exist_ok=True)
    os.makedirs(OUT_DIR, exist_ok=True)
    LOG = open(os.path.join(OUT_DIR, "run.log"), "w")

    _, ver = run([FFMPEG, "-version"], "version")
    log("ffmpeg: " + subprocess.run([FFMPEG, "-version"], stdout=subprocess.PIPE)
        .stdout.decode().splitlines()[0])
    log("config: %dx%d @%d fps, crf %d preset %s, recording %d s, segments %d s, clips %d s"
        % (WIDTH, HEIGHT, FPS, CRF, PRESET, REC_SECONDS, SEGMENT_SECONDS, CLIP_SECONDS))
    log("keyframe intervals under test (frames): %s" % KEYINTS)

    rows, metas = [], []
    plog = open(os.path.join(OUT_DIR, "measurements.log"), "w")
    try:
        for keyint in KEYINTS:
            metas.append(run_config(keyint, rows, plog))
            # write partial results after every config, so a kill still leaves data
            with open(os.path.join(OUT_DIR, "results.csv"), "w", newline="") as fh:
                w = csv.DictWriter(fh, fieldnames=FIELDS)
                w.writeheader()
                w.writerows(rows)
            with open(os.path.join(OUT_DIR, "meta.json"), "w") as fh:
                json.dump({"configs": metas, "summary": summarise(rows)}, fh, indent=2)
    finally:
        plog.close()

    log("\n=== SUMMARY (error = actual_start - requested_start; "
        "negative = starts EARLY, positive = starts LATE) ===")
    for s in summarise(rows):
        log("keyint=%3d (%.2fs) %-5s by %-9s n=%2d  min=%+.4f  median=%+.4f  max=%+.4f  "
            "late=%d early=%d exact=%d  wall=%.3fs(mean) %.3fs(max)"
            % (s["keyint_frames"], s["keyint_seconds"], s["method"], s["measured_by"],
               s["n"], s["min_error_s"], s["median_error_s"], s["max_error_s"],
               s["n_positive_late"], s["n_negative_early"], s["n_zero"],
               s["mean_wall_clock_s"], s["max_wall_clock_s"]))
    for s in summarise(rows):
        if s["measured_by"] == "content":
            log("agreement keyint=%d %-5s: M1 (ffprobe keyframe table) vs M2 (pixels) "
                "disagree on %d/%d cuts, largest gap %.6f s"
                % (s["keyint_frames"], s["method"], s["m1_m2_disagreements"],
                   s["n"], s["max_m1_m2_gap_s"]))
    for m in metas:
        log("storage keyint=%d (%.2fs): %.1f MB for %.1f s = %.1f kbps, segments %s s"
            % (m["keyint_frames"], m["keyint_seconds"], m["segment_bytes_total"] / 1e6,
               m["recorded_seconds"], m["bitrate_kbps"],
               sorted(set(m["segment_actual_seconds_from_frames"]))))
    log("\nwrote: results.csv, meta.json, measurements.log, run.log in " + OUT_DIR)
    LOG.close()


if __name__ == "__main__":
    main()
