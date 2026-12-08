# clip-cut accuracy spike (decision D5)

## The question

D5 says the recorder keeps **no pre-event buffer**. When an AI event arrives at
absolute time `T`, the clip around `T` is cut *backwards* out of the 24/7
segment files that are already on disk. This harness measures how far the real
first frame of such a clip lands from `T`, under two keyframe intervals and two
cutting methods, including cuts that cross a segment boundary.

`error_seconds = actual_start - requested_start`

* **negative** -> the clip starts **early**: extra footage, harmless.
* **positive** -> footage before the requested point is **missing**: evidence lost.

## How to run

Requires `ffmpeg` and `ffprobe` (both with `libx264`) on `PATH`, and Python 3.8+.
No .NET, no third-party Python packages. Nothing is written into the solution.

### macOS / Linux

```sh
cd tools/Bench/clip-cut
./run.sh
```

### Windows (PowerShell)

`run.sh` is only a convenience wrapper. On Windows call the script directly:

```powershell
cd tools\Bench\clip-cut
# ffmpeg.exe and ffprobe.exe must be on PATH, e.g.:
#   $env:PATH = "C:\ffmpeg\bin;$env:PATH"
$env:CLIPCUT_MEDIA = "$env:TEMP\clipcut"      # working media, ~400 MB
python -I .\clipcut_bench.py
```

`python -I` is deliberate: it isolates the interpreter so nothing is imported
from the working directory.

### Environment overrides

| Variable | Default | Meaning |
| --- | --- | --- |
| `CLIPCUT_SECONDS` | `600` | length of the synthetic recording, seconds |
| `CLIPCUT_SEGMENT` | `60` | target segment length, seconds |
| `CLIPCUT_KEYINTS` | `30,120` | keyframe intervals to compare, in **frames** (15 fps, so 2.0 s and 8.0 s) |
| `CLIPCUT_MEDIA` | `/tmp/clipcut` | where the working media goes (hundreds of MB; never inside the repo) |
| `CLIPCUT_OUT` | the script's own directory | where the result files go |

Quick smoke test (about 45 s):

```sh
CLIPCUT_SECONDS=150 CLIPCUT_SEGMENT=30 CLIPCUT_KEYINTS=30 \
  CLIPCUT_MEDIA=/tmp/clipcut-smoke CLIPCUT_OUT=/tmp/cc-smoke ./run.sh
```

The media directory is reused if it already exists, so a second run reuses the
recording and only redoes the cuts. Delete it to regenerate from scratch.

## What it outputs

| File | Contents |
| --- | --- |
| `results.csv` | one row per (keyframe interval x requested offset x method), with the configuration beside every number |
| `meta.json` | per-configuration metadata: segment durations, storage, measured keyframe interval, decoder self-check, boundary-spanning checks, and the `-ss`-before-concat pitfall result |
| `measurements.log` | per cut: both measurement methods, the verbatim `ffprobe` first-frame readings with and without `-ignore_editlist 1`, and the exact ffmpeg command used |
| `run.log` | console transcript, including the summary table |
| `RESULTS.md` | the written-up conclusion for decision D5 |

`results.csv` columns:

`keyint_frames`, `keyint_seconds`, `segment_seconds`, `cut_n`, `offset_kind`,
`method`, `requested_abs_s`, `segment_file`, `local_offset_s`,
`spans_boundary`, `m1_metadata_start_s`, `m1_error_s`, `m2_content_start_s`,
`m2_error_s`, `m1_m2_agree`, `m3_played_error_s`, `frames_stored`,
`frames_played`, `first_frame_index`, `wall_clock_s`, `output_bytes`.

88 data rows: 2 keyframe intervals x 22 requested offsets x 2 cutting methods.

## How the recording is made

One continuous ffmpeg process, the way the recorder will do it:

1. A 20 s synthetic sample (`testsrc2`, 960x540, 15 fps) stands in for the
   camera and is looped with `-stream_loop -1`.
2. Each frame gets its **global frame index painted into the picture** as a
   20-bit binary code: 20 cells of 24x24 pixels across the top-left corner,
   luma 0 or 255, bit 0 leftmost. The code is generated cheaply by running
   `geq` on a 20x1 `nullsrc` and scaling it up with `flags=neighbor`, so `geq`
   evaluates 20 pixels per frame instead of half a million.
   (This build of ffmpeg has no `drawtext`, hence the binary code.)
3. libx264, crf 23, `-g N -keyint_min N -sc_threshold 0` for an exactly fixed
   keyframe interval.
4. The `segment` muxer writes fixed-length segments plus a `segment_list` CSV,
   which plays the role of the recorder's index.

Recording start is absolute time 0.0, so frame `n` is at `n / 15` s and any
absolute requested time maps to (segment file, offset inside it).

## The two measurement methods

They are deliberately independent, so that a wrong-frame bug cannot hide behind
correct-looking metadata.

* **M1, metadata only.** `ffprobe -skip_frame nokey -show_entries frame=pts_time`
  gives the segment's keyframe table. A stream copy must start at the keyframe
  at or before the requested offset; an accurately seeked re-encode must start
  at the frame-grid point at or after it. No pixel is read.
* **M2, content only.** The clip's first frame is decoded with
  `-ignore_editlist 1`, the stamp strip is cropped and area-averaged down to
  20x1 pixels, and the frame index is read back from the bits. No timestamp is
  read. This is the first frame of video data **stored** in the file.

A third reading, **M3**, runs the same pixel decoder with the mp4 edit list
**honoured**, which is the first frame a compliant player **shows**. `-ss`
before `-i` with `-c copy` writes an edit list that tells the player to skip
the keyframe snap-back, so M2 can be a whole keyframe interval early while M3
is frame-exact. Both are reported (`m2_error_s` and `m3_played_error_s`),
together with the frame counts each way (`frames_stored`, `frames_played`),
because which one the product gets depends on the player.

The pixel decoder is **self-checked before it is trusted**: every frame of every
segment is read back, the indices must be strictly consecutive with no
ambiguous pixel values, and the whole recording must cover `0..N-1` exactly
once. If that fails the harness refuses to report any number.

## The two cutting methods

* **`copy`** - `-ss` before the input with `-c copy`. A single file when the
  clip fits inside one segment; the concat demuxer over the segment and its
  successor when it crosses a boundary, with `inpoint` set to the keyframe at
  or before the requested offset.
* **`reenc`** - a short re-encoded head covering `[requested, next keyframe)`,
  then the remainder copied, joined with the concat demuxer through mpegts.
  mpegts carries in-band parameter sets, so joining a freshly encoded head to
  copied GOPs is safe; a plain mp4 concat of the two is not.

## Two traps this harness exists to document

Both were hit while building it. Both exit 0 and produce a playable file.

1. **`-ss` before a `-f concat` input with `-c copy` silently ignores the seek.**
   It does not error, it does not warn, and the clip starts near the beginning
   of the first listed file. `pitfall_ss_before_concat()` reproduces this on
   every run and records the result in `meta.json`, so it stays documented.
   Use `inpoint` in the concat list instead.
2. **Concat `inpoint`/`outpoint` are absolute timestamps inside the file, not
   offsets from the file's `start_time`.** Segment files do not all start at
   pts 0 even with `-reset_timestamps 1`, so forgetting to add the file's own
   first-frame pts puts the cut one whole GOP early, and in the `reenc` method
   it makes the copied tail overlap the re-encoded head at the seam.

Related: the `segment` muxer writes its `segment_list` on the output **pts**
timeline, which is not the same as "seconds since the first recorded frame".
The measured offset is reported per segment as
`segment_list_start_minus_real_picture_start_s` in `meta.json`. The harness
anchors the requested time on the real picture instead, and reports that offset
separately, so a recorder-index bias is not misattributed to the cutting
method. The recorder must not assume the two timelines coincide.
