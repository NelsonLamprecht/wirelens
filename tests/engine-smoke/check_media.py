#!/usr/bin/env python3
"""Verify wirelens --media output.
usage: check_media.py SAVED_DIR CLI_LOG EXPECTED_FILES EXPECTED_PROTECTED EXPECTED_UNSUPPORTED DURATION...
"""
import json, os, re, subprocess, sys

saved_dir, log_path = sys.argv[1], sys.argv[2]
want_files, want_protected, want_unsupported = int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5])
want_durs = sorted(float(x) for x in sys.argv[6:])
ok = True


def bad(msg):
    global ok
    ok = False
    print("  media check: " + msg)


log = open(log_path, encoding="utf-8", errors="replace").read()
files = sorted(os.path.join(dp, f) for dp, _, fs in os.walk(saved_dir) for f in fs)
skipped = [l for l in log.splitlines() if l.strip().startswith("skipped:")]
protected = [l for l in skipped if re.search(r"protect|drm|encrypt", l, re.I)]
print(f"  saved files: {len(files)}; skipped lines: {len(skipped)} (protected: {len(protected)})")
for l in skipped:
    print("   ", l.strip())
if len(files) != want_files:
    bad(f"expected {want_files} saved files, found {len(files)}: {files}")
if len(protected) != want_protected or len(skipped) - len(protected) != want_unsupported:
    bad(f"expected {want_protected} items skipped as protected and {want_unsupported} as unsupported, "
        f"got {len(protected)} and {len(skipped) - len(protected)}")

durs = []
for f in files:
    p = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration:stream=codec_type,start_time",
                        "-of", "json", f], capture_output=True, text=True)
    try:
        info = json.loads(p.stdout)
        d = float(info["format"]["duration"])
        kinds = {s["codec_type"] for s in info.get("streams", [])}
    except Exception as e:
        bad(f"{os.path.basename(f)}: ffprobe failed ({e}) {p.stderr.strip()}")
        continue
    durs.append(d)
    if "sabr_Middle" in f:
        # Captured audio starts 4 s before captured video; the saved file must keep that distance.
        start = {s["codec_type"]: float(s["start_time"]) for s in info["streams"]}
        if abs(start["video"] - start["audio"] - 4) > 0.1:
            bad(f"{os.path.basename(f)}: audio and video are out of sync (start times {start})")
    if not {"video", "audio"} <= kinds:
        bad(f"{os.path.basename(f)}: streams {sorted(kinds)}, need video+audio")
    dec = subprocess.run(["ffmpeg", "-v", "error", "-i", f, "-f", "null", "-"], capture_output=True, text=True)
    # ffmpeg 8.0 prints this once for every Opus track in WebM, even in files it has just encoded itself,
    # and still decodes every packet. Real damage produces other messages as well.
    errors = [l for l in dec.stderr.splitlines() if l.strip() and not l.endswith("Error parsing Opus packet header.")]
    if errors or dec.returncode != 0:
        bad(f"{os.path.basename(f)}: ffmpeg decode errors: {' '.join(errors)[:300]}")
    print(f"  {os.path.basename(f)}: {d:.2f}s streams={sorted(kinds)}")

durs.sort()
if len(durs) == len(want_durs) and all(abs(a - b) <= 1.0 for a, b in zip(durs, want_durs)):
    pass
else:
    bad(f"durations {[round(x, 1) for x in durs]} != expected {want_durs} (+-1 s)")
sys.exit(0 if ok else 1)
