"""Verify global Unity frames and compare with F02. See --help for input layouts."""
import argparse
import bisect
import hashlib
import io
import json
import re
import subprocess
import sys
from fractions import Fraction
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw
from task003_audio_clock import CALIBRATION, RATE, SAMPLES, load_clock

ROOT = Path(__file__).resolve().parents[2]
OUTPUT = ROOT / "render-out"
MOMENTS = (15, 150, 252, 297, 396, 555, 780)
PREVIEW = [(0, 300), (360, 810)]
SIZE = (1280, 544)
PIXELS = SIZE[0] * SIZE[1]
FF = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-n"]


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def probe(path, stream):
    return json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-select_streams", stream, "-show_entries",
        "stream=codec_name,width,height,time_base,start_pts,duration_ts,avg_frame_rate,sample_rate"
        ":packet=pts,duration", "-of", "json", path]))


def inventory(roots, windows, cuts):
    paths = {}
    expected = {i for start, end in windows for i in range(start, end)}
    for root in roots:
        require(root.is_dir(), f"missing directory {root}")
        files = sorted(root.rglob("frame-*.png"))
        require(files, f"no frame PNGs in {root}")
        for path in files:
            match = re.fullmatch(r"frame-(\d{4})\.png", path.name)
            require(match, f"invalid frame filename {path}")
            i = int(match[1])
            if i in paths:
                raise ValueError(f"duplicate frame {i}: {paths[i]} and {path}")
            paths[i] = path
    missing = sorted(expected - paths.keys())
    extra = sorted(paths.keys() - expected)
    require(not missing and not extra,
            f"missing {len(missing)} {missing[:8]}, extra {len(extra)} {extra[:8]}")
    boundaries = {i for i in paths if i-1 in paths and paths[i-1].parent != paths[i].parent}
    for i in cuts:
        require(i in paths and i-1 in paths, f"invalid join {i}")
        boundaries.add(i)
    return paths, sorted(boundaries)


def measure(paths, out, threshold):
    rows = {}
    with (out / "frames.jsonl").open("x", encoding="utf8") as log:
        for i in sorted(paths):
            data = paths[i].read_bytes()
            with Image.open(io.BytesIO(data)) as image:
                require(image.format == "PNG" and image.size == SIZE, f"bad PNG or size {paths[i]}")
                rgb = image.convert("RGB")
                y = float(np.asarray(rgb.convert("L")).mean())
                r, g, b = np.asarray(rgb).transpose(2, 0, 1)
                delta = y - rows[i-1]["YAVG"] if i-1 in rows else None
                row = dict(frame=i, path=str(paths[i]), sha256=hashlib.sha256(data).hexdigest(),
                           rgbSha256=hashlib.sha256(rgb.tobytes()).hexdigest(),
                           YAVG=y, delta=delta, jump=delta is not None and abs(delta) >= threshold,
                           magenta=int(((r > 200) & (b > 200) & (g < 40)).sum()),
                           white=int(((r > 250) & (g > 250) & (b > 250)).sum()),
                           black=int(((r < 8) & (g < 8) & (b < 8)).sum()))
                rows[i] = row
                print(json.dumps(row), file=log)
    return rows


def pixel_summary(rows):
    totals = {key: sum(row[key] for row in rows.values()) for key in ("magenta", "white", "black")}
    flags = dict(magenta=[i for i, row in rows.items() if row["magenta"]],
                 allWhite=[i for i, row in rows.items() if row["white"] == PIXELS],
                 allBlack=[i for i, row in rows.items() if row["black"] == PIXELS],
                 jumps=[i for i, row in rows.items() if row["jump"]])
    return totals, flags


def compare(reference, paths, out):
    info = probe(reference, "v:0")
    base = Fraction(info["streams"][0]["time_base"])
    ticks = sorted(int(p["pts"]) for p in info["packets"])
    require(ticks[0] == 0 and len(set(ticks)) == len(ticks), "ambiguous reference clock")
    points = []
    for i in MOMENTS:
        target = Fraction(i, 30)
        j = bisect.bisect_right(ticks, target / base) - 1
        require(0 <= j < len(ticks)-1, f"reference does not bracket frame {i}")
        pts = ticks[j]
        points.append(dict(frame=i, seconds=float(target), pts=pts, nextPts=ticks[j+1],
                           offsetMs=float((pts * base - target) * 1000), file=f"ref-{pts}.png"))
    select = "+".join(f"eq(pts,{p['pts']})" for p in points)
    subprocess.run(FF + ["-copyts", "-i", reference, "-map", "0:v:0", "-vf", f"select='{select}'",
                         "-fps_mode", "passthrough", "-enc_time_base", str(base), "-frame_pts", "1",
                         "-frames:v", str(len(points)), out / "ref-%d.png"], check=True)
    sheet = Image.new("RGB", (2260, 576 * len(points)), "#13161b")
    draw = ImageDraw.Draw(sheet)
    for n, point in enumerate(points):
        top = n * 576
        with Image.open(out / point["file"]) as ref, Image.open(paths[point["frame"]]) as render:
            sheet.paste(ref.resize((967, 544), Image.Resampling.LANCZOS), (0, top+30))
            sheet.paste(render.convert("RGB"), (980, top+30))
        draw.text((8, top+6), f"F02   PTS {point['pts']} x {base}   ({point['offsetMs']:+.3f} ms)",
                  font_size=17)
        draw.text((985, top+6), f"Unity   frame {point['frame']}   {point['seconds']:.3f} s",
                  font_size=17)
    sheet.save(out / "comparison.png")
    return dict(timeBase=str(base), policy="display interval [pts,nextPts)", moments=points)


def mono(path):
    raw = subprocess.check_output(FF + ["-i", path, "-map", "0:a:0", "-ac", "1",
                                        "-ar", str(RATE), "-f", "f32le", "pipe:1"])
    return np.frombuffer(raw, dtype="<f4")


def phase(master, movie, start, end, clock):
    decoded = mono(movie)
    length = (end-start)*SAMPLES
    require(len(decoded) >= length, "short decoded audio")
    checks = []
    # Compare decoded AAC with the delayed master at early, middle and late windows.
    usable = min(end*SAMPLES, clock.mux_end) - start*SAMPLES
    for pos in (RATE, usable//2, usable-2*RATE):
        source = start*SAMPLES + pos - clock.delay
        x = decoded[pos:pos+RATE]
        y = master[source-480:source+RATE+480]
        corr = np.correlate(y, x)
        k = int(corr.argmax())
        norm = float(np.linalg.norm(x) * np.linalg.norm(y[k:k+RATE]))
        score = float(corr[k])/norm if norm else 0
        require(abs(k-480) <= 2 and score >= .90, f"phase mismatch {pos}: {k-480}, {score}")
        checks.append(dict(globalSample=start*SAMPLES+pos, residualSamples=k-480, ncc=score))
    tail = decoded[usable+2048:length]  # allow AAC overlap at the transition
    peak = float(np.abs(tail).max()) if tail.size else None
    require(peak is None or peak < .001, f"unexpected audio tail {peak}")
    return dict(phase=checks, paddedSamples=length-usable, tailPeakAfter2048=peak)


def verify(movie, start, end):
    video = probe(movie, "v:0")
    audio = probe(movie, "a:0")
    v, a = video["streams"][0], audio["streams"][0]
    count = end-start
    base = Fraction(v["time_base"])
    pts = sorted(int(p["pts"]) for p in video["packets"])
    require(v["codec_name"] == "h264" and (v["width"], v["height"]) == SIZE
            and Fraction(v["avg_frame_rate"]) == 30 and len(pts) == count
            and int(v["duration_ts"])*base == Fraction(count, 30)
            and all(t*base == Fraction(i, 30) for i, t in enumerate(pts)), "invalid video clock")
    require(a["codec_name"] == "aac" and int(a["sample_rate"]) == RATE
            and Fraction(a["time_base"]) == Fraction(1, RATE) and int(a["start_pts"]) == 0
            and int(a["duration_ts"]) == count*SAMPLES, f"invalid audio clock {a}")
    packets = audio["packets"]
    cursor = int(packets[0]["pts"])
    for packet in packets:
        require(int(packet["pts"]) == cursor, "audio packet gap")
        cursor += int(packet["duration"])
    require(cursor == count*SAMPLES, f"audio ends at {cursor}")
    subprocess.run(FF + ["-i", movie, "-f", "null", "-"], check=True)
    return dict(video=v, audio=a, verifiedVideoPts=count, lastVideoPts=pts[-1])


def mux(rows, clock, samples, out, start, end):
    movie = out / f"live-{start:04d}-{end:04d}.mp4"
    filt = clock.filter(start, end)
    command = FF + ["-f", "image2pipe", "-framerate", "30", "-c:v", "png", "-i", "pipe:0",
                    "-i", clock.master, "-map", "0:v:0", "-map", "1:a:0", "-af", filt,
                    "-c:v", "libx264", "-threads:v", "4", "-crf", "17", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "256k", "-ar", str(RATE), "-movie_timescale", "48000",
                    "-movflags", "+faststart", movie]
    with subprocess.Popen(command, stdin=subprocess.PIPE) as proc:
        with proc.stdin:
            for i in range(start, end):
                data = Path(rows[i]["path"]).read_bytes()
                require(hashlib.sha256(data).hexdigest() == rows[i]["sha256"], f"changed frame {i}")
                proc.stdin.write(data)
        require(proc.wait() == 0, "encoding failed")
    return dict(file=movie.name, sha256=digest(movie), audioFilter=filt,
                **verify(movie, start, end), **phase(samples, movie, start, end, clock))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frames", type=Path, action="append",
                        help="recursive frame root, repeat for split directories (default M9 frames)")
    parser.add_argument("--out", type=Path, required=True, help="new directory under render-out")
    scope = parser.add_mutually_exclusive_group()
    scope.add_argument("--preview", action="store_true", help="require only M9 [0,300), [360,810)")
    scope.add_argument("--window", nargs=2, type=int, metavar=("START", "END"),
                       help="check one half-open global frame range, with --dry-run")
    parser.add_argument("--dry-run", action="store_true", help="write checks and montage, skip MP4")
    parser.add_argument("--join", type=int, action="append", default=[],
                        help="first frame after a split within one folder (folder changes automatic)")
    parser.add_argument("--jump", type=float, default=32, help="flag absolute YAVG change (default 32)")
    args = parser.parse_args()
    require(0 < args.jump <= 255, "jump must be in (0,255]")
    if args.window:
        start, end = args.window
        require(args.dry_run and 0 <= start < end <= 4660,
                "--window requires --dry-run and 0 <= START < END <= 4660")
    roots = [p.resolve() for p in (args.frames or [OUTPUT / "m9-preview/frames"])]
    out = args.out.resolve()
    require(out.is_relative_to(OUTPUT.resolve()) and not any(out.is_relative_to(p) for p in roots)
            and not out.is_relative_to((OUTPUT / "m9-preview").resolve()), "unsafe output location")
    windows = [tuple(args.window)] if args.window else (PREVIEW if args.preview else [(0, 4660)])
    paths, joins = inventory(roots, windows, args.join)
    if args.window:
        out.mkdir(parents=True, exist_ok=False)
        rows = measure(paths, out, args.jump)
        counts, flags = pixel_summary(rows)
        receipt = dict(scope="window", dryRun=True, windows=windows, frames=len(rows),
                       pixelTotals=counts, flaggedFrames=flags, jumpThreshold=args.jump,
                       framesSha256=digest(out / "frames.jsonl"))
        (out / "receipt.json").write_text(json.dumps(receipt, indent=2), encoding="utf8")
        print(out / "receipt.json", len(rows), "frames")
        return
    calibration = CALIBRATION
    inputs = json.loads(calibration.read_text(encoding="utf-8-sig"))["inputs"]
    clock = load_clock()
    samples = mono(clock.master)
    require(len(samples) == clock.master_length, "decoded master length differs from sample clock")
    out.mkdir(parents=True, exist_ok=False)
    rows = measure(paths, out, args.jump)
    reference = compare(Path(inputs["referenceMp4"]["path"]), paths, out)
    counts, flags = pixel_summary(rows)
    seams = [dict(first=i, neighborhood=[rows.get(j) for j in (i-1,i,i+1)]) for i in joins]
    outputs = [] if args.dry_run else [mux(rows, clock, samples, out, s, e) for s,e in windows]
    receipt = dict(scope="M9 preview" if args.preview else "full", dryRun=args.dry_run,
                   windows=windows, frames=len(rows), roots=list(map(str, roots)),
                   scriptSha256=digest(Path(__file__)), calibrationSha256=digest(calibration),
                   inputs={k: inputs[k] for k in ("masterWav", "referenceMp4")},
                   reference=reference, pixelTotals=counts, flaggedFrames=flags, joins=seams,
                   YAVG="mean of Pillow L (rounded full-range BT.601 RGB luma, 0..255)",
                   jumpThreshold=args.jump, thresholds="magenta R,B>200 G<40; white all>250; black all<8",
                   visualReview="pending", delaySamples=clock.delay, referenceEndSample=clock.reference_end,
                   calibratedMuxEndSample=clock.mux_end,
                   outputs=outputs, hashes={p.name:digest(p) for p in sorted(out.iterdir())})
    (out / "receipt.json").write_text(json.dumps(receipt, indent=2), encoding="utf8")
    print(out / "receipt.json", len(rows), "frames", len(outputs), "movies")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.CalledProcessError, KeyError, IndexError) as exc:
        sys.exit(f"verification failed: {exc}")

