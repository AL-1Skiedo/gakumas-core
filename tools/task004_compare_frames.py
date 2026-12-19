"""Issue 4 四帧对照。py -3.12 -B tools/task004_compare_frames.py。"""
from __future__ import annotations

from datetime import datetime, timezone
from hashlib import file_digest
import json
from pathlib import Path
import sys

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont


LIVE = Path(__file__).resolve().parents[1]
ROOT = LIVE.parent
OUTPUT = ROOT / "render-out/task004_actor_r1"
SYNC = ROOT / "render-out/_codex_sync"
RECEIPT = SYNC / "TASK004-ACTOR-SHADER-RECEIPT.json"
CHECK = SYNC / "TASK004-IMAGE-CHECK.json"
VIDEO = ROOT / "live-re/receiver-validation/previews/F02-observed-playing.mp4"
VIDEO_HASH = "b5198a9781f4c91267de1b7e7686978184dad2ddb4bfe6b60c94a6f908c3f987"

METHOD = "LiveAll001Orchestrator.RunMod2V2R4"
FRAMES = (15, 555, 2100, 2375)
WINDOWS = (2375, 15, 555, 2100)
SIZE = (1280, 544)
ACTIVE = (0, 132, 1920, 948)
INPUTS = (
    "project/Assets/Editor/LiveAll001Orchestrator.cs",
    "project/Assets/Editor/Modules/M2_ActorMaterialModule.cs",
    "project/Assets/Editor/Modules/M6_StageBackdropVolumeModule.cs",
    "project/Assets/GakumasParaffinRendererFeature.cs",
    "project/Assets/Shaders/GakumasActorDefaultSpec.shader",
    "project/Assets/Shaders/GakumasEyeIris.shader",
    "project/Assets/Shaders/GakumasParaffin.shader",
    "data/mod2_actor_post_4660.json",
    "data/cubemaps/reflection-decoded.bin",
    "data/cubemaps/eye-decoded.bin",
)
# 帧号、显示索引、显示 PTS、解码 PNG 哈希。f2375 的第 3013 帧作为邻帧证据。
REFERENCES = (
    (15, 20, 7680, "238040711b7050a48b05fcb7335b19a3dfb141e8542c133b5c253f1a61b44889"),
    (555, 690, 284160, "d9741c0416f8ed40859295efa3baa5d59b2fa62d48241e2e9727a3df2cb9e88a"),
    (2100, 2660, 1075200, "4c9a520d8f35eff9c44c28c84855db7e0c0caa9fe96162d748e128d589557073"),
    (2375, 3012, 1215744, "2459b82947667b44e876f8e3c61bbd3f5b8a5a1c0134860afdf1f024d418d153"),
    (2375, 3013, 1216256, "7b4fd9dad5e258a66f10ac111c10936cf1a1e726ca922190853f2e6c6d31d45d"),
)
# 原始 1920x1080 展示帧中的矩形。贴边的发丝与眼部整块保留供形状复核。
DETAILS = {
    2100: {
        "Actor / head": (900, 141, 1500, 736),
        "Face": (977, 300, 1271, 553),
        "Eyes": (997, 366, 1247, 455),
        "Hair": (943, 146, 1468, 380),
        "Microphone": (1078, 515, 1357, 842),
    },
    2375: {
        "Actor / head": (303, 154, 1215, 867),
        "Face": (791, 336, 1113, 671),
        "Eyes": (827, 408, 1074, 531),
        "Hair": (376, 164, 822, 738),
        "Microphone": (1134, 614, 1479, 928),
    },
}
# 位于前额或头发内部的独立色块，避开眉眼、轮廓、反光边和背景。
INTERIOR = {
    2100: {"Forehead": (1105, 356, 1132, 379), "Hair interior": (1058, 247, 1095, 274)},
    2375: {"Forehead": (947, 356, 979, 377), "Hair interior": (674, 348, 704, 373)},
}


def sha256(path):
    with path.open("rb") as handle:
        return file_digest(handle, "sha256").hexdigest()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def verified_hash(path, expected):
    observed = sha256(path)
    require(isinstance(expected, str) and observed == expected.lower(), f"SHA-256 mismatch: {path}")
    return observed


def read_rgb(path, size):
    with Image.open(path) as image:
        require(image.format == "PNG" and image.size == size, f"Unexpected PNG or size: {path}")
        return image.convert("RGB")


def f02_references():
    video_hash = verified_hash(VIDEO, VIDEO_HASH)
    primary, entries = {}, []
    for frame, index, pts, expected in REFERENCES:
        path = OUTPUT / "f02-reference" / f"f{frame:04d}-pts{pts}.png"
        digest = verified_hash(path, expected)
        image = read_rgb(path, (1920, 1080))
        sizable = (np.asarray(image).max(axis=2) > 8).mean(axis=1) >= 0.05
        active_rows = np.flatnonzero(sizable)
        require(active_rows.size and abs(int(active_rows[0]) - ACTIVE[1]) <= 3
                and abs(int(active_rows[-1]) + 1 - ACTIVE[3]) <= 3, f"Unexpected letterbox: {path}")
        target = frame * 512
        is_primary = frame not in primary
        entries.append({
            "frame": frame, "directorSeconds": frame / 30, "showIndex": index,
            "targetPts": target, "pts": pts, "offsetMs": (pts - target) * 1000 / 15360,
            "primary": is_primary, "path": str(path), "sha256": digest,
            "detectedActiveRows": [int(active_rows[0]), int(active_rows[-1]) + 1],
        })
        if is_primary:
            primary[frame] = image.crop(ACTIVE).resize(SIZE, Image.Resampling.LANCZOS)
    return primary, {
        "video": str(VIDEO), "videoSha256": video_hash, "timeBase": "1/15360",
        "selection": "At target, choose the frame whose display interval already began; keep the equidistant later f2375 as an alternate.",
        "decode": "FFmpeg source integer PTS; BT.601 limited to RGB24 full. Matrix is an explicit convention since source has no matrix tag.",
        "crop": list(ACTIVE), "outputSize": list(SIZE),
        "rowCheck": "RGB channel max over 8 on at least 5% of a row; crop is fixed and tolerates compression bleed ±3 pixels.",
        "mapping": "Unity edges: x=xF02*2/3, y=(yF02-132)*2/3. Boxes round outward. Reference resized with Lanczos.",
        "frames": entries,
    }


def verify_run(output, receipt, render_paths):
    payload = json.loads(receipt.read_text(encoding="utf-8-sig"))
    run = payload.get("renderRun")
    require(isinstance(run, dict), "Formal receipt has no completed renderRun.")
    require(run.get("queueExecuteMethod") == METHOD and type(run.get("queueExitCode")) is int
            and run["queueExitCode"] == 0, "The formal receipt does not attest the normal M9 queue exit.")
    started = datetime.fromisoformat(run["startedUtc"].replace("Z", "+00:00"))
    require(started.tzinfo is not None and started.utcoffset() is not None
            and started < datetime.now(timezone.utc), "The formal queue start must be a past UTC timestamp.")
    manifest_path = output / "render-manifest.json"
    log_path = output / "unity.log"
    accepted = [manifest_path, log_path, *render_paths.values()]
    require(all(path.stat().st_mtime >= started.timestamp() for path in accepted),
            "At least one claimed render artifact predates the formal queue start.")
    manifest_sha = verified_hash(manifest_path, run.get("manifestSha256"))
    log_sha = verified_hash(log_path, run.get("unityLogSha256"))
    frame_hashes = {
        str(frame): verified_hash(path, run["frameSha256"].get(str(frame)))
        for frame, path in render_paths.items()
    }
    input_hashes = {
        rel: verified_hash(LIVE / rel, run["inputSha256"].get(rel))
        for rel in INPUTS
    }

    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    require(manifest.get("module") == "M9_LiveAll001Orchestrator"
            and Path(manifest["outDir"]).resolve() == output.resolve()
            and (manifest.get("renderWidth"), manifest.get("renderHeight")) == SIZE
            and manifest.get("fps") == 30 and manifest.get("totalFramesRendered") == len(FRAMES)
            and manifest.get("missingFrames") == [] and manifest.get("logs") == []
            and manifest.get("allModulesInitialized") is True and manifest.get("allModulesCleanedUp") is True,
            "Unexpected M9 manifest or incomplete module results.")
    expected_windows = [(f, f + 1, f"mod2v2r4_{f}") for f in WINDOWS]
    actual_windows = [(w["startFrame"], w["endFrameExclusive"], w["tag"]) for w in manifest["windows"]]
    require(actual_windows == expected_windows, "M9 manifest does not contain the four Task004 windows.")
    log = log_path.read_text(encoding="utf-8-sig", errors="replace")
    require("[M9] DONE totalFrames=4 missing=0" in log and "[M9] FAILED" not in log
            and all(f"[M9] render window {tag} [{lo},{hi})" in log for lo, hi, tag in expected_windows),
            "Unity log lacks successful Task004 window and completion markers.")
    return {
        "executeMethod": METHOD, "startedUtc": started.isoformat(), "manifestSha256": manifest_sha,
        "unityLogSha256": log_sha, "formalReceiptSha256": sha256(receipt), "frameSha256": frame_hashes,
        "inputSha256": input_hashes, "camera": run.get("camera"), "renderStage": run.get("renderStage"),
        "sceneSha256": run.get("sceneSha256"),
    }


def mapped_box(raw):
    x0, y0, x1, y1 = raw
    return x0 * 2 // 3, (y0 - 132) * 2 // 3, (x1 * 2 + 2) // 3, ((y1 - 132) * 2 + 2) // 3


def edge_strength(picture):
    mono = cv2.cvtColor(np.asarray(picture), cv2.COLOR_RGB2GRAY)
    mono = cv2.GaussianBlur(mono, (5, 5), 0)
    return cv2.magnitude(cv2.Sobel(mono, cv2.CV_32F, 1, 0), cv2.Sobel(mono, cv2.CV_32F, 0, 1))


def estimate_offset(reference, observed, box):
    x0, y0, x1, y1 = box
    pad = 64
    left, top = max(0, x0 - pad), max(0, y0 - pad)
    right, bottom = min(observed.shape[1], x1 + pad), min(observed.shape[0], y1 + pad)
    template = reference[y0:y1, x0:x1]
    scores = cv2.matchTemplate(observed[top:bottom, left:right], template, cv2.TM_CCOEFF_NORMED)
    _, best_score, _, (px, py) = cv2.minMaxLoc(scores)
    scores[max(0, py - 4):py + 5, max(0, px - 4):px + 5] = -1
    second = float(scores.max())
    shift = [px + left - x0, py + top - y0]
    on_limit = px in (0, scores.shape[1] - 1) or py in (0, scores.shape[0] - 1)
    accepted = float(template.std()) > 1 and best_score >= 0.50 and best_score - second >= 0.05 and not on_limit
    return {
        "candidateShiftXY": shift, "score": best_score, "secondScore": second,
        "atSearchBoundary": on_limit, "translationEstimateXY": shift if accepted else None,
    }


def box_after_shift(box, shift):
    x0, y0, x1, y1 = box
    dx, dy = shift
    shifted = x0 + dx, y0 + dy, x1 + dx, y1 + dy
    if 0 <= shifted[0] < shifted[2] <= SIZE[0] and 0 <= shifted[1] < shifted[3] <= SIZE[1]:
        return shifted
    return None


def image_metrics(frame, reference, observed):
    edges = edge_strength(reference), edge_strength(observed)
    geometry = {}
    for label, raw in DETAILS[frame].items():
        box = mapped_box(raw)
        geometry[label] = {
            "f02Box": raw, "alignedViewportBox": box,
            **estimate_offset(*edges, box),
        }
    color = {}
    for label, raw in INTERIOR[frame].items():
        box = mapped_box(raw)
        group = "Face" if label == "Forehead" else "Hair"
        shift = geometry[group]["translationEstimateXY"]
        matched = box_after_shift(box, shift) if shift is not None else None
        row = {"f02Box": raw, "alignedViewportBox": box, "renderBox": matched,
               "meanRGBCodeValues": None, "deltaRGBCodeValues": None}
        if matched:
            expected = np.asarray(reference.crop(box)).mean(axis=(0, 1))
            actual = np.asarray(observed.crop(matched)).mean(axis=(0, 1))
            row["meanRGBCodeValues"] = {"f02": expected.tolist(), "render": actual.tolist()}
            row["deltaRGBCodeValues"] = (actual - expected).tolist()
        color[label] = row
    return {"translationOnly": geometry, "interiorCodeValues": color}


def pair_rows(rows, cell_width):
    pad, heading = 12, 36
    width = cell_width * 2 + pad * 3
    heights = [max(left.height, right.height) for _, left, right in rows]
    canvas = Image.new("RGB", (width, sum(heights) + len(rows) * (heading + pad) + pad), (14, 16, 22))
    draw = ImageDraw.Draw(canvas)
    font = ImageFont.load_default(size=16)
    y = pad
    for (title, left, right), height in zip(rows, heights):
        for side, x, picture in (("F02", pad, left), ("Task004", cell_width + 2 * pad, right)):
            draw.text((x, y + 6), f"{side}  |  {title}", font=font, fill=(236, 240, 247))
            canvas.paste(picture, (x + (cell_width - picture.width) // 2, y + heading))
        y += heading + height + pad
    return canvas


def detail_picture(frame, reference, observed):
    rows = [(f"f{frame:04d} / active viewport", reference, observed)]
    for label, raw in DETAILS[frame].items():
        box = mapped_box(raw)
        left, right = reference.crop(box), observed.crop(box)
        factor = min(1.6, 405 / left.height)
        size = tuple(max(1, round(n * factor)) for n in left.size)
        rows.append((f"{label} / shared viewport coordinates", left.resize(size, Image.Resampling.LANCZOS),
                     right.resize(size, Image.Resampling.LANCZOS)))
    return pair_rows(rows, SIZE[0])


def main():
    report = {
        "status": "ERROR", "command": "py -3.12 -B D:/uma/unity-live/tools/task004_compare_frames.py",
        "scriptSha256": sha256(Path(__file__)),
        "geometryMethod": "Viewport-aligned Sobel edge template translation, ±64 render pixels. Accept score ≥0.50, margin ≥0.05 and no boundary maximum. Review silhouette, occlusion and eye shape independently.",
        "colorMethod": "Means over unwarped interior RGB code-value patches after sufficiently confident local translation; a missing correspondence yields null.",
        "visualSignoff": None,
        "outputs": {},
    }
    candidates = {f: OUTPUT / "frames" / f"frame-{f:04d}.png" for f in FRAMES}
    required_artifacts = [OUTPUT / "render-manifest.json", OUTPUT / "unity.log", *candidates.values()]
    try:
        reference, report["f02"] = f02_references()
        report["missingRenderArtifacts"] = [str(path) for path in required_artifacts if not path.is_file()]
        if report["missingRenderArtifacts"]:
            report["status"] = "BLOCKED_MISSING_RENDER"
        elif not RECEIPT.is_file():
            report["status"] = "BLOCKED_MISSING_FORMAL_RECEIPT"
        else:
            report["verifiedRun"] = verify_run(OUTPUT, RECEIPT, candidates)
            observed = {f: read_rgb(path, SIZE) for f, path in candidates.items()}
            report["metrics"] = {f: image_metrics(f, reference[f], observed[f]) for f in DETAILS}
            pictures = {
                f"compare_f{f}_task004.png": detail_picture(f, reference[f], observed[f])
                for f in DETAILS
            }
            grid_size = SIZE[0] // 2, SIZE[1] // 2
            pictures["grid_4frames.png"] = pair_rows([
                (f"f{f:04d} / {f / 30:.3f}s", reference[f].resize(grid_size, Image.Resampling.LANCZOS),
                 observed[f].resize(grid_size, Image.Resampling.LANCZOS)) for f in FRAMES
            ], grid_size[0])
            for name, picture in pictures.items():
                path = OUTPUT / name
                picture.save(path, format="PNG")
                report["outputs"][name] = {"path": str(path), "sha256": sha256(path), "size": picture.size}
            report["status"] = "COMPARISONS_WRITTEN"
    except (OSError, ValueError, KeyError, TypeError) as error:
        report["error"] = str(error)
        if "missingRenderArtifacts" in report:
            report["status"] = "BLOCKED_INVALID_RENDER_EVIDENCE"
    CHECK.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{report['status']} — {CHECK}")
    return 0 if report["status"] == "COMPARISONS_WRITTEN" else 2


if __name__ == "__main__":
    sys.exit(main())
