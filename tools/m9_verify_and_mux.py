# -*- coding: utf-8 -*-
"""
M9 独立像素量化核验 + 拼图 + MP4 音轨合流。

只读渲染产物，写结果到 D:\\uma\\render-out\\m9-preview\\（D 盘，不写 C 盘）。
像素量化阈值与既有 SmokeEntry C# 侧完全一致（magenta / pureWhite / black）。
"""
import json, os, subprocess, sys
from PIL import Image
import numpy as np
from task003_audio_clock import RATE, load_clock

ROOT = r"D:\uma\render-out\m9-preview"
FRAMES_DIR = os.path.join(ROOT, "frames")
REF_DIR = r"D:\uma\render-out\f02-ref"
FFPROBE = "ffprobe"
FFMPEG = "ffmpeg"

# 7 个权威时刻： (m9帧, 时刻秒, f02 参考名)
MOMENTS = [
    ("f015.png", 0.5,  "f02-0.5.png"),
    ("f150.png", 5.0,  "f02-5.0.png"),
    ("f252.png", 8.4,  "f02-8.4.png"),
    ("f297.png", 9.9,  "f02-9.9.png"),
    ("f396.png", 13.2, "f02-13.2.png"),
    ("f555.png", 18.5, "f02-18.5.png"),
    ("f780.png", 26.0, "f02-26.0.png"),
]

# 两个渲染窗： [tag, start, end) 帧号 -> 该窗时刻范围
# 输出 MP4 命名按交付规格：m9_winA_0_10s.mp4 / m9_winB_12_27s.mp4
WINDOWS = [
    ("m9_winA_0_10s", 0, 300),
    ("m9_winB_12_27s", 360, 810),
]
EXPECT_TOTAL = sum(e - s for _, s, e in WINDOWS)   # 750

# 背景受控时刻（8.4/18.5/26.0 无纯黑死背景）
BG_CHECK_TIMES = {8.4, 18.5, 26.0}

# 像素阈值（与 SmokeEntry 一致）
def _magenta(r, g, b): return r > 200 and b > 200 and g < 40
def _white(r, g, b): return r > 250 and g > 250 and b > 250
def _black(r, g, b): return r < 8 and g < 8 and b < 8


def pixel_stats(path):
    im = Image.open(path).convert("RGB")
    arr = np.asarray(im, dtype=np.uint8)
    h, w, _ = arr.shape
    total = w * h
    r = arr[:, :, 0].astype(np.int32)
    g = arr[:, :, 1].astype(np.int32)
    b = arr[:, :, 2].astype(np.int32)
    magenta = int(np.sum((r > 200) & (b > 200) & (g < 40)))
    white = int(np.sum((r > 250) & (g > 250) & (b > 250)))
    black = int(np.sum((r < 8) & (g < 8) & (b < 8)))
    nonzero = int(np.sum((r + g + b) > 0))
    mean = (arr.astype(np.float64).mean(axis=(0, 1)) / 255.0)
    mx = (arr.max(axis=(0, 1)).astype(np.float64) / 255.0)
    return {
        "size": "%dx%d" % (w, h), "totalPx": total,
        "magentaPx": magenta, "pureWhitePx": white, "blackPx": black,
        "nonzeroPx": nonzero,
        "meanRGB": [round(float(x), 4) for x in mean],
        "maxRGB": [round(float(x), 4) for x in mx],
    }


def downscale_for_collage(ref_path, target_h):
    """把 1920x1080 参考图缩到与渲染帧等高，置于左侧列。"""
    im = Image.open(ref_path).convert("RGB")
    w, h = im.size
    nw = int(round(w * target_h / h))
    return im.resize((nw, target_h), Image.LANCZOS)


def build_collage(moment_frames):
    """
    左列 = f02 参考（缩放等高），右列 = M9 渲染帧，逐行拼接 7 时刻。
    输出 m9-7moment-vs-f02.png。
    """
    rows = []
    for m9name, t, refname in MOMENTS:
        ref = downscale_for_collage(os.path.join(REF_DIR, refname), 544)
        m9 = Image.open(os.path.join(ROOT, m9name)).convert("RGB")
        gap = 8
        cell_h = 544
        row = Image.new("RGB", (ref.width + gap + m9.width, cell_h), (10, 12, 18))
        row.paste(ref, (0, 0))
        row.paste(m9, (ref.width + gap, 0))
        rows.append(row)
    width = max(r.width for r in rows)
    height = sum(r.height for r in rows) + 4 * (len(rows) - 1)
    canvas = Image.new("RGB", (width, height), (10, 12, 18))
    y = 0
    for r in rows:
        canvas.paste(r, (0, y))
        y += r.height + 4
    out = os.path.join(ROOT, "m9-7moment-vs-f02.png")
    canvas.save(out)
    return out


def check_frames_complete():
    """全 750 帧零缺帧。"""
    missing = []
    for tag, s, e in WINDOWS:
        for i in range(s, e):
            p = os.path.join(FRAMES_DIR, "frame-%04d.png" % i)
            if not os.path.exists(p):
                missing.append("frame-%04d.png" % i)
    return missing


def ffprobe_json(path):
    cmd = [FFPROBE, "-v", "error", "-print_format", "json",
           "-show_format", "-show_streams", path]
    out = subprocess.run(cmd, capture_output=True, text=True, timeout=120)
    if out.returncode != 0:
        raise RuntimeError("ffprobe failed: %s" % out.stderr.strip())
    return json.loads(out.stdout)


def mux_mp4(tag, start_frame, end_frame, *, clock=None, frames_dir=FRAMES_DIR, out_dir=ROOT):
    """用共同校准在母带前补静音，按全局样本区间裁取当前视频窗口。"""
    clock = clock or load_clock()
    inpat = os.path.join(frames_dir, "frame-%04d.png")
    outmp4 = os.path.join(out_dir, tag + ".mp4")
    dur_sec = (end_frame - start_frame) / 30.0
    audio_filter = clock.filter(start_frame, end_frame)

    cmd = [FFMPEG, "-y", "-hide_banner",
           "-framerate", "30",
           "-start_number", str(start_frame),
           "-i", inpat,
           "-i", clock.master,
           "-map", "0:v:0", "-map", "1:a:0",
           "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "18",
           "-c:a", "aac", "-b:a", "256k", "-ar", str(RATE), "-ac", "2",
           "-af", audio_filter,
           "-t", "%.6f" % dur_sec,
           "-movie_timescale", str(RATE), "-movflags", "+faststart",
           outmp4]
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=600)
    if r.returncode != 0:
        raise RuntimeError("ffmpeg mux failed for %s: %s" % (tag, r.stderr.strip()[-1500:]))
    return outmp4


def main():
    missing = check_frames_complete()
    print("frame completeness: missing=%d" % len(missing))

    # ---- 7 时刻像素量化 ----
    moment_stats = {}
    for m9name, t, refname in MOMENTS:
        p = os.path.join(ROOT, m9name)
        if os.path.exists(p):
            moment_stats[m9name] = pixel_stats(p)
            s = moment_stats[m9name]
            print("%s t=%.1fs magenta=%d white=%d black=%d meanRGB=%s maxRGB=%s"
                  % (m9name, t, s["magentaPx"], s["pureWhitePx"], s["blackPx"],
                     s["meanRGB"], s["maxRGB"]))
        else:
            moment_stats[m9name] = None
            print("%s MISSING" % m9name)

    # ---- 拼图 ----
    collage = build_collage(moment_stats)
    print("collage -> %s" % collage)

    # ---- MP4 合流 ----
    mp4s = {}
    clock = load_clock()
    for tag, s, e in WINDOWS:
        out = mux_mp4(tag, s, e, clock=clock)
        mp4s[tag] = out
        print("mux -> %s" % out)

    # ---- ffprobe 音画流校验 ----
    mp4_probe = {}
    for tag, s, e in WINDOWS:
        info = ffprobe_json(mp4s[tag])
        v = next((st for st in info["streams"] if st.get("codec_type") == "video"), None)
        a = next((st for st in info["streams"] if st.get("codec_type") == "audio"), None)
        mp4_probe[tag] = {
            "video_codec": v.get("codec_name") if v else None,
            "audio_codec": a.get("codec_name") if a else None,
            "has_video": v is not None,
            "has_audio": a is not None,
            "duration": info.get("format", {}).get("duration"),
        }
        print("%s probe: v=%s a=%s dur=%s" % (
            tag, mp4_probe[tag]["video_codec"], mp4_probe[tag]["audio_codec"],
            mp4_probe[tag]["duration"]))

    # ---- 汇总判定 ----
    magenta_zero = all(
        moment_stats[k] is not None and moment_stats[k]["magentaPx"] == 0
        for k, _, _ in MOMENTS)

    # pureWhite 受控：无死白爆表（阈值 = 单帧总像素 0.4%，即 2785）
    white_limit = int(0.004 * 1280 * 544)
    white_controlled = all(
        moment_stats[k] is not None and moment_stats[k]["pureWhitePx"] < white_limit
        for k, _, _ in MOMENTS)

    # 背景受控：8.4/18.5/26.0 无纯黑死背景（blackPx < 总像素 55%）
    black_limit = int(0.55 * 1280 * 544)
    bg_controlled = all(
        moment_stats[k] is not None and moment_stats[k]["blackPx"] < black_limit
        for k, t, _ in MOMENTS if t in BG_CHECK_TIMES)

    # Neon R2 精确红线：7 时刻 meanRGB（亮度 = RGB 均值）必须落入各自区间
    LUM_TARGETS = {
        "f015.png": (0.05, 0.18), "f150.png": (0.05, 0.18),
        "f252.png": (0.15, 0.35), "f297.png": (0.15, 0.35),
        "f396.png": (0.12, 0.28), "f555.png": (0.28, 0.52),
        "f780.png": (0.28, 0.52),
    }
    luminance_ok = {}
    for k, _, _ in MOMENTS:
        s = moment_stats[k]
        if s is None:
            luminance_ok[k] = False
            continue
        lum = sum(s["meanRGB"]) / 3.0
        lo, hi = LUM_TARGETS[k]
        luminance_ok[k] = lo <= lum <= hi
    luminance_all_ok = all(luminance_ok.values())

    # Neon R3 新门禁：maxRGB >= 0.88（破除 HDR 锁顶）
    maxrgb_ok = all(
        moment_stats[k] is not None and
        max(moment_stats[k]["maxRGB"]) >= 0.88
        for k, _, _ in MOMENTS)
    maxrgb_min = min(max(moment_stats[k]["maxRGB"]) if moment_stats[k] else -1 for k, _, _ in MOMENTS)

    # Neon R3 新门禁：18.5s 暖金色温（meanR >= meanB * 0.95）
    s555 = moment_stats.get("f555.png")
    warm_gold_ok = s555 is not None and s555["meanRGB"][0] >= s555["meanRGB"][2] * 0.95

    # NaN 核验：渲染帧均无 NaN（PNG 8bit 有限，显式断言）
    no_nan = all(
        moment_stats[k] is not None and
        all(np.isfinite(x) for x in moment_stats[k]["meanRGB"]) and
        all(np.isfinite(x) for x in moment_stats[k]["maxRGB"])
        for k, _, _ in MOMENTS)

    frames_complete = len(missing) == 0
    mp4_ok = all(
        mp4_probe[t]["has_video"] and mp4_probe[t]["has_audio"]
        for t, _, _ in WINDOWS)

    overall = bool(
        magenta_zero and white_controlled and bg_controlled and
        luminance_all_ok and maxrgb_ok and warm_gold_ok and
        no_nan and frames_complete and mp4_ok)

    report = {
        "module": "M9_LiveAll001Orchestrator",
        "outDir": ROOT,
        "delaySamples": clock.delay,
        "calibratedMuxEndSample": clock.mux_end,
        "referencePresentationEndSample": clock.reference_end,
        "totalFramesExpected": EXPECT_TOTAL,
        "missingFrames": missing,
        "framesComplete": frames_complete,
        "moments": {},
        "acceptance": {
            "magentaZero": magenta_zero,
            "pureWhiteControlled": white_controlled,
            "pureWhiteLimit": white_limit,
            "backgroundBlackControlled": bg_controlled,
            "backgroundBlackLimit": black_limit,
            "bgCheckedTimes": sorted(BG_CHECK_TIMES),
            "luminanceTargets": LUM_TARGETS,
            "luminancePerMoment": {k: (sum(moment_stats[k]["meanRGB"])/3.0 if moment_stats[k] else None) for k, _, _ in MOMENTS},
            "luminanceAllOk": luminance_all_ok,
            "maxRGBge088": maxrgb_ok,
            "maxRGBmin": round(maxrgb_min, 4),
            "warmGold18_5s": warm_gold_ok,
            "noNaN": no_nan,
            "mp4AudioVideoOk": mp4_ok,
        },
        "mp4": {t: {"path": mp4s[t], "probe": mp4_probe[t]} for t, _, _ in WINDOWS},
        "collage": collage,
        "overallVerdict": "PASS" if overall else "FAIL",
    }
    for m9name, t, refname in MOMENTS:
        report["moments"][m9name] = {
            "time": t, "ref": refname, "stats": moment_stats[m9name],
        }

    with open(os.path.join(ROOT, "m9-report.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, ensure_ascii=False, indent=2)

    # ---- M9-report.txt ----
    lines = []
    lines.append("M9 Unity LiveAll001Orchestrator — 独立像素量化核验报告")
    lines.append("=" * 72)
    lines.append("outDir = " + ROOT)
    lines.append("totalFramesExpected = %d" % EXPECT_TOTAL)
    lines.append("missingFrames = %d" % len(missing))
    if missing:
        lines.append("  " + ", ".join(missing[:20]))
    lines.append("")
    lines.append("--- 7 时刻像素量化 ---")
    for m9name, t, refname in MOMENTS:
        s = moment_stats[m9name]
        if s is None:
            lines.append("  %s t=%.1fs MISSING" % (m9name, t))
            continue
        lines.append("  %s t=%.1fs (ref %s): magenta=%d white=%d black=%d "
                     "meanRGB=%s maxRGB=%s" % (
                         m9name, t, refname, s["magentaPx"], s["pureWhitePx"],
                         s["blackPx"], s["meanRGB"], s["maxRGB"]))
    lines.append("")
    lines.append("--- MP4 音画流 ---")
    for tag, s, e in WINDOWS:
        p = mp4_probe[tag]
        lines.append("  %s: video=%s audio=%s duration=%s" % (
            tag, p["video_codec"], p["audio_codec"], p["duration"]))
    lines.append("")
    lines.append("--- 验收判定 ---")
    lines.append("  magentaZero            = %s" % magenta_zero)
    lines.append("  pureWhiteControlled    = %s (limit %d)" % (white_controlled, white_limit))
    lines.append("  backgroundBlackControlled = %s (limit %d, times %s)"
                 % (bg_controlled, black_limit, sorted(BG_CHECK_TIMES)))
    lines.append("  luminanceAllOk         = %s" % luminance_all_ok)
    for k, _, _ in MOMENTS:
        s = moment_stats[k]
        lum = sum(s["meanRGB"])/3.0 if s else -1
        lo, hi = LUM_TARGETS[k]
        lines.append("    %s lum=%.3f [%.2f,%.2f] %s" % (k, lum, lo, hi, "OK" if (s and lo<=lum<=hi) else "MISS"))
    lines.append("  noNaN                  = %s" % no_nan)
    lines.append("  maxRGB>=0.88           = %s (min %.3f)" % (maxrgb_ok, maxrgb_min))
    lines.append("  warmGold18.5s (R>=0.95B) = %s" % warm_gold_ok)
    lines.append("  framesComplete         = %s" % frames_complete)
    lines.append("  mp4AudioVideoOk        = %s" % mp4_ok)
    lines.append("  OVERALL                = %s" % ("PASS" if overall else "FAIL"))
    with open(os.path.join(ROOT, "M9-report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")

    print("\nOVERALL = %s" % ("PASS" if overall else "FAIL"))
    print("report -> %s" % os.path.join(ROOT, "m9-report.json"))
    return 0 if overall else 1


if __name__ == "__main__":
    sys.exit(main())
