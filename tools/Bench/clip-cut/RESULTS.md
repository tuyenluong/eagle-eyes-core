# D5 clip-cut accuracy: measured results

Measured 2026-12-08 on an Apple M4 Pro (24 GB, macOS), ffmpeg 8.1.2 from
`/opt/homebrew/bin`. Every number below comes from the run recorded in
`results.csv`, `meta.json`, `measurements.log` and `run.log` in this directory.
Reproduce with `./run.sh` (see `README.md`).

The run below was repeated from completely clean media (fresh encode, fresh
segments, fresh cuts) and reproduced **bit-identically in every accuracy field**
across all 88 rows: 0 differences in `m1_error_s`, `m2_error_s`,
`m3_played_error_s`, `first_frame_index`, `frames_stored` or `frames_played`.

## Configuration, identical for both keyframe intervals

| Setting | Value |
| --- | --- |
| Source | looped 20 s `testsrc2` sample, 960x540, 15 fps |
| Codec | libx264, `-preset veryfast -crf 23`, B-frames present (221 B / 840 frames per segment) |
| Keyframes | `-g N -keyint_min N -sc_threshold 0`; measured interval exactly 2.000 s and 8.000 s (min = median = max) |
| Recording | 600.0 s continuous, one ffmpeg process, `segment` muxer + `segment_list` CSV |
| Target segment length | 60 s |
| Clip length requested | 10 s |
| Cuts per configuration | 22 (8 uniform random, 5 just after a keyframe, 4 just before a keyframe, 5 crossing a segment boundary) |

## 1. Start error, 22 cuts per cell

`error = actual_start - requested_start`.
Negative = clip starts **early** (harmless pre-roll).
Positive = clip starts **late** (evidence before the requested point is gone).

Two readings are given per cell, because they are genuinely different numbers:

* **stored** - the first frame of video data actually in the file
  (`-ignore_editlist 1`). This is what cannot be lost.
* **played** - the first frame a player that honours the mp4 edit list shows.
  `-ss` before `-i` with `-c copy` writes an edit list that tells the player to
  skip the keyframe snap-back.

| keyframe interval | segment length | method | reading | n | min | p25 | median | p75 | max | mean abs | late | early | exact |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2.0 s (g=30) | 60.0 s | copy | stored | 22 | -1.9930 | -1.7520 | -0.9215 | -0.0800 | -0.0667 | 0.9383 | 0 | 22 | 0 |
| 2.0 s (g=30) | 60.0 s | copy | played | 22 | -1.7520 | -0.2420 | +0.0000 | +0.0070 | +0.0533 | 0.2616 | 7 | 8 | 7 |
| 2.0 s (g=30) | 60.0 s | reenc | stored = played | 22 | +0.0000 | -0.0000 | +0.0098 | +0.0380 | +0.0600 | 0.0193 | 13 | 0 | 9 |
| 8.0 s (g=120) | 56.0 / 64.0 s | copy | stored | 22 | -7.9333 | -6.3210 | -2.8240 | -0.1500 | -0.0667 | 3.5253 | 0 | 22 | 0 |
| 8.0 s (g=120) | 56.0 / 64.0 s | copy | played | 22 | -7.9333 | -1.9040 | +0.0000 | +0.0080 | +0.0557 | 1.6446 | 7 | 9 | 6 |
| 8.0 s (g=120) | 56.0 / 64.0 s | reenc | stored = played | 22 | -0.0000 | +0.0000 | +0.0102 | +0.0500 | +0.0650 | 0.0232 | 13 | 0 | 9 |

### The `copy` method's two code paths behave differently, and it matters

| keyframe interval | copy path | n | stored error | played error | frames stored | frames played |
| --- | --- | --- | --- | --- | --- | --- |
| 2.0 s | single file, `-ss` before `-i` | 14 | -1.9930 .. -0.0667 | +0.0000 .. +0.0533 | 153 .. 182 | always 152 |
| 2.0 s | concat demuxer, `inpoint` at keyframe | 8 | -1.7520 .. -0.0667 | -1.7520 .. -0.0667 | 150 / 152 | 150 / 152 |
| 8.0 s | single file, `-ss` before `-i` | 13 | -7.9333 .. -0.0667 | -0.0000 .. +0.0557 | 153 .. 271 | always 152 |
| 8.0 s | concat demuxer, `inpoint` at keyframe | 9 | -7.9333 .. -0.0667 | -7.9333 .. -0.0667 | 152 | 152 |

The single-file path keeps the whole snap-back GOP as data (up to 271 frames
stored for a 10 s clip) but presents exactly 152 frames starting, across all 27
such cuts, between **+0.000000 and +0.055667 s** of the requested instant -
inside one frame interval (0.0667 s). Worked example, keyint 2.0 s, requested
local 13.933333 s: the data starts at the 12.000 s keyframe (181 frames,
`start_time=0.133333`, `duration=12.066667` with `-ignore_editlist 1`), while
with the edit list honoured the file reports `start_time=0.000000`,
`duration=10.133984`, 152 frames, and the first frame decoded is recorded frame
209 = **13.933333 s, the requested instant exactly**.

The boundary-spanning path does not get this for free: `inpoint` is deliberately
placed on a keyframe, so there is nothing for an edit list to trim, and stored
and played are identical and early. **Not measured:** whether an edit list could
be added to the spanning path to match (for example with `-ss` applied to the
concatenated output, or by re-muxing); that is an implementation question this
spike did not test.

### Worst case per offset class, `copy` method

| offset class | keyint 2.0 s | keyint 8.0 s |
| --- | --- | --- |
| just after a keyframe (n=5) | -0.0667 | -0.0667 |
| just before a keyframe (n=4) | -1.9333 | -7.9333 |
| uniform random (n=8) | -1.9930 .. -0.0800 | -6.9260 .. -0.1500 |
| crosses a segment boundary (n=5) | -1.7520 .. -0.2420 | -6.2150 .. -1.0300 |

The relationship is exact, not statistical: `copy` error is bounded by
`-(keyframe_interval - 1 frame)` and is never positive. One frame = 0.0667 s.

### `reenc` method, worst case per offset class

| offset class | keyint 2.0 s | keyint 8.0 s |
| --- | --- | --- |
| just after / just before a keyframe (n=9) | 0.0000 | 0.0000 |
| uniform random (n=8) | +0.0037 .. +0.0600 | +0.0073 .. +0.0650 |
| crosses a segment boundary (n=5) | +0.0213 .. +0.0523 | +0.0293 .. +0.0587 |

Every `reenc` error is smaller than one frame interval (0.0667 s), i.e. the
clip starts at the first recorded frame at or after the requested instant. That
is the best any cut can do on a 15 fps grid; no frame that existed before the
requested instant is lost.

## 2. Keyframe interval vs storage

| keyframe interval | bytes for 600.0 s | bitrate | relative | segment durations actually produced |
| --- | --- | --- | --- | --- |
| 2.0 s (g=30) | 72,720,424 | 969.6 kbps | 1.000 | all exactly 60.0 s |
| 8.0 s (g=120) | 70,912,312 | 945.5 kbps | 0.975 | alternating 64.0 s / 56.0 s |

Quadrupling the keyframe interval bought **2.5 % storage** on this content, and
cost up to 7.93 s of `copy` start error instead of 1.99 s.

It also stopped the segments being fixed length: the `segment` muxer can only
cut at a keyframe, so with an 8 s keyframe interval and a 60 s target the files
came out 64 / 56 / 64 / 56 s, swinging by half a keyframe interval.

**Caveat, stated because it limits the conclusion:** the source is `testsrc2`,
which is high-detail and in constant motion, so P-frames are expensive relative
to I-frames and the keyframe interval barely matters. Real CCTV is mostly
static, where I-frames dominate the bitrate and a longer keyframe interval
saves substantially more. The 2.5 % figure is a **lower bound** on the saving
and should be re-measured on real camera footage before being used to size
storage. The accuracy numbers do not depend on content and are unaffected.

## 3. Cuts across a segment boundary

34 boundary-spanning clips were checked frame by frame from the decoded picture
(17 per keyframe interval, both methods):

| keyframe interval | method | clips | really crossed the boundary | **seam defects** | tail-truncation holes |
| --- | --- | --- | --- | --- | --- |
| 2.0 s | copy | 8 | 7 | **0** | 2 |
| 2.0 s | reenc | 8 | 8 | **0** | 1 |
| 8.0 s | copy | 9 | 9 | **0** | 6 |
| 8.0 s | reenc | 9 | 9 | **0** | 3 |

Zero seam defects: no duplicated frame, no dropped frame, no out-of-order
frame and no non-monotonic timestamp anywhere at or near a segment join, and
every crossing clip contains frames from both files. Example (keyint 2.0 s,
`copy`, requested 55.752 s): 152 frames, source frames 810..961 consecutive,
boundary at frame 900, 90 frames from the earlier file and 62 from the later
one.

One `copy` clip (requested 230.881 s, keyint 2.0 s) never actually reached the
boundary: snapping back to the keyframe moved its 10 s window entirely into the
earlier segment, ending at frame 3599 with the boundary at 3600. That is the
`copy` method starting early, not a defect.

### The tail-truncation holes are real, and they are at the tail

12 of the 34 clips have a hole, and in all 12 it sits in the **very last frame
transition** of the clip (`frames_from_clip_end = 1`), never at the join
(`at_segment_seam = false` in all 12). 11 holes are 1 frame, one is 2 frames
(keyint 8.0 s, `reenc`, requested 62.215 s, between source frames 1084 and
1087). Measured example, keyint 8.0 s, `copy`, requested 62.215 s: the decoded
frame indices end `... 988, 989, 990, 992` - frame 991 is absent - and the
container timestamps show the same hole, ending
`9.933333(B), 10.000000(P), 10.066667(B), 10.133333(P), 10.266667(P)`.

Cause: the stream contains B-frames, and `-t` / concat `outpoint` truncate in
**decode** order. A B-frame whose display position is near the end of the clip
is dropped while a later P-frame is kept. `ffmpeg -v warning ... -f null -`
decodes the clip with no complaint, so nothing surfaces this except a
frame-by-frame check.

This is a tail artifact and costs nothing at the start of the clip, so it does
not affect D5. It does mean the last frame or two of an exported clip may be
short one frame. Mitigation (not implemented or measured here): ask for the
clip slightly long and trim, or re-encode the final GOP as well as the first.

**This confirms the unverified note from the earlier killed attempt.** That
attempt reported "anomalies at the clip TAIL rather than at the segment join"
and "one seam disorder in the re-encoded-head method". The tail finding is
confirmed independently here. The re-encoded-head seam disorder was also real,
but it was a **bug in the harness, not in the method**: concat `inpoint` was
being passed as an offset from the file's `start_time` instead of an absolute
timestamp, which made the copied tail overlap the re-encoded head by one GOP.
With that fixed, `reenc` has zero seam defects.

## 4. Cost of the two cutting methods

Wall clock to produce one 10 s clip, measured over 22 cuts each:

| keyframe interval | method | mean wall clock | max wall clock | mean output | ffmpeg invocations per clip |
| --- | --- | --- | --- | --- | --- |
| 2.0 s | copy | 0.0180 s | 0.0203 s | 1.32 MB | 1 |
| 2.0 s | reenc | 0.0765 s | 0.0862 s | 1.23 MB | 2-3 |
| 8.0 s | copy | 0.0185 s | 0.0203 s | 1.43 MB | 1 |
| 8.0 s | reenc | 0.1100 s | 0.1331 s | 1.15 MB | 2-3 |

`reenc` costs 4.2x (keyint 2 s) to 5.9x (keyint 8 s) the wall clock of `copy`,
but in absolute terms the worst observed clip took 0.133 s. The re-encoded head
is at most one keyframe interval long, so the cost grows with keyframe interval
and with resolution; at 960x540 it is negligible. **Not measured:** 1080p or
4 MP head re-encode cost, and the cost under N simultaneous exports.

## 5. The two measurement methods, and whether they agreed

* **M1, metadata only:** `ffprobe -skip_frame nokey -show_entries frame=pts_time`
  keyframe table plus the frame grid. No pixel read.
* **M2, content only:** the clip's first frame decoded with
  `-ignore_editlist 1`, and a 20-bit frame index read back out of the luma of a
  480x24 patch. No timestamp read.

**They agreed on all 88 cuts, to the exact frame: 0 disagreements, largest gap
0.000000 s.** (`m1_m2_agree` in `results.csv`, `max_m1_m2_gap_s` in
`meta.json`.)

A third reading, **M3**, uses the same pixel decoder but lets the mp4 edit list
apply. M3 differs from M2 for the 27 single-file `copy` cuts, by design and not
by error: M2 is the stored data start, M3 is the presented start. The pixel
decoder proves they are different frames, not just different timestamps. For
`reenc` and for the boundary-spanning `copy` path, M3 equals M2 on every cut.

The pixel decoder was validated before being trusted: all 18,000 recorded
frames (9,000 per configuration) read back as strictly consecutive indices
covering `0..8999` exactly once, with **0 ambiguous pixel bytes** - every
sampled stamp cell decoded as a clean 0 or 255, nowhere near the threshold. The
harness aborts without reporting numbers if that self-check fails.

Earlier iterations of this harness did **not** agree, and in each case the
disagreement was the finding - see section 6.

## 6. Three traps found while measuring

All three exit 0 and produce a playable file.

1. **`-ss` before a `-f concat` input with `-c copy` silently ignores the
   seek.** Reproduced on every run (`pitfall_ss_before_concat_input` in
   `meta.json`). Asking for an absolute start of 55.752 s gave a clip starting
   at **2.000 s**; asking for 62.215 s gave **8.000 s**. It lands on an early
   keyframe of the first listed file. No error, no warning. Use `inpoint` in
   the concat list instead.

2. **Concat `inpoint`/`outpoint` are absolute timestamps inside the file, not
   offsets from the file's `start_time`.** Segment files do not all start at
   pts 0 even with `-reset_timestamps 1` - here `seg_00000.mp4` started at
   0.133008 s and the rest at 0.0. Passing a `start_time`-relative inpoint put
   `copy` cuts one whole GOP (2.000 s) early and made the `reenc` copied tail
   overlap its re-encoded head by about 2 s.

3. **The `segment` muxer writes its `segment_list` on the output pts timeline,
   which is not "seconds since the first recorded frame".** Measured offset
   between `list_start` and the real first picture:
   `[0.0, 0.1333, 0.1333, 0.1333, 0.1333, 0.1333, 0.1333, 0.1333, 0.1333, 0.1333]`
   - a constant 2-frame bias on every segment after the first, identical in
   both configurations. A recorder that resolves an event time with
   `local = T - list_start` therefore mis-locates it by 0.133 s. The direction
   happens to be safe (the cut lands early), but it is luck, not design.

## Verdict on D5

**D5 survives, with one stated caveat and one condition.**

Cutting the clip backwards out of the segments already on disk works. No
pre-event buffer is needed. Across 88 cuts at random offsets, including offsets
one frame after a keyframe, one frame before a keyframe, and offsets whose clip
crosses a segment boundary:

* The `copy` method's **stored data never started late** in any of the 44 cuts.
  It started early by at most `keyframe_interval - 1 frame`. Early costs disk
  and a little pre-roll; it loses no evidence. This is the property D5 depends
  on, and it held in every single cut.
* For the 27 single-file `copy` cuts, the mp4 edit list made the **presented**
  start frame-exact as well: +0.000000 to +0.055667 s, inside one frame
  interval. So the common case is both lossless and on time, at 0.018 s per
  clip, with no re-encoding at all.
* The `reenc` method is accurate to within one frame interval (max +0.065 s at
  15 fps) on every cut including the spanning ones, for 0.11 s of CPU, so if
  the requested start has to be honoured exactly and independently of the
  player, it can be.
* Boundary-spanning cuts are sound: 0 seam defects in 34 clips.

**The caveat:** the storage saving from a long keyframe interval was measured on
synthetic high-motion content, where it was only 2.5 %. On real CCTV footage it
will be larger. The recommendation below assumes the saving on real footage is
not so large that it outweighs a 4x worse worst-case cut error - that needs one
measurement on real camera footage before the keyframe interval is frozen.

**The condition:** the recorder must not resolve event times through the
`segment_list` timestamps as written by the `segment` muxer. They carry a
constant 2-frame bias here (trap 3) and are not anchored to the first recorded
frame. The recorder should stamp each segment with its own wall-clock open time
and frame count, and resolve `T` against that.

### What the recorder should therefore do

* **Keyframe interval: 2 s (g = 2 x fps).** It bounds the worst-case `copy`
  error at 1.99 s, keeps segment files exactly the requested length, and on
  this content cost 2.5 % storage. 8 s bought almost nothing and nearly
  quadrupled the worst-case error.
* **Segment length: 60 s is fine, and is independent of cut accuracy.** It
  never appeared in the error distribution. Choose it for index size, delete
  granularity and crash-loss window, not for cut accuracy. Note that it is only
  honoured exactly if the segment length is a whole multiple of the keyframe
  interval - 60 s with a 2 s keyframe interval gave exactly 60.0 s files; 60 s
  with 8 s gave 64 / 56 s files.
* **Default to `copy`, with a pre-roll allowance.** Ask for `event_time - 2 s`
  so that the keyframe snap-back lands inside the intended pre-roll instead of
  eating into it, and record the clip's true **stored** start in the event
  metadata rather than assuming it equals the requested start.
* **Do not rely on the mp4 edit list to hide the snap-back**, even though it
  did so frame-exactly here. It only applies on the single-file path, not the
  boundary-spanning one, and a player or downstream tool that ignores edit
  lists (ffmpeg with `-ignore_editlist 1` does, and so do several embedded
  players) will show the early start. Either accept the early start everywhere
  and state it in the UI, or use `reenc` when the start must be exact.
* **Use `reenc` only when the exact start matters** (for example an exported
  evidence clip with a stated start time). It costs about 5x the wall clock and
  0.11 s per clip at 960x540.
* **Never write `-ss` before a `-f concat` input** (trap 1), and always add the
  file's own first-frame pts to a concat `inpoint`/`outpoint` (trap 2).
* **Expect a 1-frame hole in the final frame transition** of any stream-copied
  clip while the source has B-frames. Cut long and trim if the exact clip
  length matters.

### Not measured, and why

* Only two keyframe intervals (2.0 s and 8.0 s) and one segment length (60 s)
  were run, to fit the time box. Segment length was held constant deliberately:
  it does not enter the cut error, as section 1 shows.
* Real camera footage, 1080p and above, audio, and concurrent exports were not
  measured at all. The storage trade-off in particular needs real footage.
* No fix for the tail-truncation hole was implemented or measured.
