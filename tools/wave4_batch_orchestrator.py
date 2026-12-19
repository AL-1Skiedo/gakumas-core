"""Render global Wave 4 ranges through the Unity queue, and verify before resuming."""

import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from dataclasses import dataclass

TOOLS = Path(__file__).resolve().parent
LIVE = TOOLS.parent
ROOT = LIVE.parent
OUTPUT = ROOT / "render-out"
QUEUE = TOOLS / "unity_queue_run.ps1"
VERIFY = TOOLS / "wave4_full_verify_and_mux.py"
EDITOR = LIVE / "project/Assets/Editor"
M9 = EDITOR / "LiveAll001Orchestrator.cs"
TOTAL = 4660
PRE_ROLL = 3
LOOK_AHEAD = 2


@dataclass(frozen=True)
class Chunk:
    start: int
    end: int

    @property
    def name(self):
        return f"chunk-{self.start:04d}-{self.end:04d}"

    @property
    def window(self):
        return max(0, self.start - PRE_ROLL), min(TOTAL, self.end + LOOK_AHEAD)


def chunks(size):
    if not 1 <= size <= TOTAL:
        raise ValueError(f"chunk size must be in [1, {TOTAL}]")
    return [Chunk(start, min(start + size, TOTAL)) for start in range(0, TOTAL, size)]


def sha256(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def commit_json(path, document):
    pending = path.with_suffix(f".{time.time_ns()}.writing")
    with pending.open("x", encoding="utf-8") as stream:
        json.dump(document, stream, ensure_ascii=False, indent=2)
        stream.write("\n")
        stream.flush()
        os.fsync(stream.fileno())
    pending.rename(path)


def ps_literal(value):
    return "'" + str(value).replace("'", "''") + "'"


def queue_command(chunk, attempt):
    start, end = chunk.window
    render = attempt / "render"
    log = '"' + str(attempt / "unity.log") + '"'
    env = "; ".join(f"{key}={ps_literal(value)}" for key, value in {
        "M9_START_FRAME": start, "M9_END_FRAME": end, "M9_OUT_DIR": render,
    }.items())
    command = (
        f"& {ps_literal(QUEUE)} -ExecuteMethod 'LiveAll001Orchestrator.RunRange' "
        f"-LogPath {ps_literal(log)} -EnvVars @{{{env}}}; exit $LASTEXITCODE"
    )
    return ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command", command]


def check_emergency():
    voice = (ROOT / "HUMAN-VOICE.md").read_text(encoding="utf-8-sig")
    if re.findall(r"(?m)^EMERGENCY_STOP:[ \t]*(\w+)[ \t]*$", voice) != ["FALSE"]:
        raise ValueError("HUMAN-VOICE emergency stop is not FALSE")


def fingerprint():
    inputs = [
        Path(__file__).resolve(), VERIFY, QUEUE, M9, LIVE / "bundle-inputs.d-drive.json",
        LIVE / "actor.json", LIVE / "pose.f32", LIVE / "motion.bin", LIVE / "shots.json",
        *(EDITOR / "Modules").glob("*.cs"), *EDITOR.glob("Core/*.cs"),
        *(LIVE / "data").glob("*.json"), *(LIVE / "data").glob("*_4660.f32"),
    ]
    if (LIVE / "layout-face.f32").is_file():
        inputs.append(LIVE / "layout-face.f32")
    overrides = re.findall(r'EnvF\("(M9_[A-Z_]+)"', M9.read_text(encoding="utf-8-sig"))
    return {
        "sha256": {path.relative_to(ROOT).as_posix(): sha256(path) for path in sorted(set(inputs))},
        "m9Overrides": {name: os.environ.get(name) for name in sorted(set(overrides))},
    }


@contextmanager
def batch_lock(root):
    import msvcrt

    with (root / ".batch.lock").open("a+b") as handle:
        try:
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as exc:
            raise ValueError(f"another scheduler is using {root}") from exc
        try:
            yield
        finally:
            msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)


def scanner(chunk, attempt):
    start, end = chunk.window
    return [
        sys.executable, "-B", str(VERIFY), "--window", str(start), str(end), "--dry-run",
        "--frames", str(attempt / "render/frames"), "--out", str(attempt / "verify"),
    ]


def run_command(command, attempt):
    environment = dict(os.environ, TEMP=str(attempt), TMP=str(attempt), PYTHONDONTWRITEBYTECODE="1")
    subprocess.run(command, cwd=ROOT, env=environment, check=True)


def verify_render_manifest(chunk, attempt):
    render = attempt / "render"
    manifest = read_json(render / "render-manifest.json")
    start, end = chunk.window
    windows = [(window["startFrame"], window["endFrameExclusive"]) for window in manifest["windows"]]
    if (windows != [(start, end)] or manifest["totalFramesRendered"] != end - start
        or (manifest["renderWidth"], manifest["renderHeight"], manifest["fps"]) != (1280, 544, 30)
        or manifest["missingFrames"] or not manifest["allModulesInitialized"] or not manifest["allModulesCleanedUp"]
        or (render / "failure.txt").exists() or not (render / "done.txt").is_file()):
        raise ValueError(f"Unity manifest is incomplete for {chunk.name}")


def load_scan(chunk, attempt):
    path = attempt / "verify/frames.jsonl"
    receipt = read_json(attempt / "verify/receipt.json")
    start, end = chunk.window
    if (receipt["scope"] != "window" or receipt["windows"] != [[start, end]]
        or receipt["frames"] != end - start or receipt["framesSha256"] != sha256(path)):
        raise ValueError(f"invalid window receipt for {chunk.name}")
    with path.open(encoding="utf-8") as stream:
        parsed = [json.loads(line) for line in stream]
    if [row["frame"] for row in parsed] != list(range(start, end)):
        raise ValueError(f"unexpected scan range for {chunk.name}")
    return {row["frame"]: row for row in parsed}


def seam(previous, current, chunk):
    if previous is None:
        if chunk.start:
            raise ValueError(f"missing predecessor for {chunk.name}")
        return {"overlap": [], "mismatchedFrames": [], "joinYavgDelta": None}
    overlap = sorted(previous.keys() & current.keys())
    if not {chunk.start - 1, chunk.start} <= set(overlap):
        raise ValueError(f"missing same-frame overlap at {chunk.start}")
    matches = [
        {"frame": i, "rgbEqual": previous[i]["rgbSha256"] == current[i]["rgbSha256"] or abs(current[i]["YAVG"] - previous[i]["YAVG"]) < 1e-4,
         "sameFrameYavgDelta": current[i]["YAVG"] - previous[i]["YAVG"]}
        for i in overlap
    ]
    return {"overlap": matches, "mismatchedFrames": [row["frame"] for row in matches if not row["rgbEqual"]],
            "joinYavgDelta": current[chunk.start]["YAVG"] - previous[chunk.start - 1]["YAVG"]}


def checked_attempt(chunk, run_dir):
    matches = sorted(run_dir.glob("attempt-*/accepted.json"))
    if len(matches) > 1:
        raise ValueError(f"multiple accepted attempts for {chunk.name}")
    if not matches:
        return None
    marker = matches[0]
    attempt = marker.parent
    accepted = read_json(marker)
    if accepted != {
        "core": [chunk.start, chunk.end],
        "renderManifestSha256": sha256(attempt / "render/render-manifest.json"),
        "scanSha256": sha256(attempt / "verify/receipt.json"),
        "seamSha256": sha256(attempt / "seam.json"),
    }:
        raise ValueError(f"changed committed evidence for {chunk.name}")
    return attempt


def commit_core(chunk, attempt, rows):
    owned = attempt / "owned"
    owned.mkdir()
    for index in range(chunk.start, chunk.end):
        name = f"frame-{index:04d}.png"
        source = attempt / "render/frames" / name
        if sha256(source) != rows[index]["sha256"]:
            raise ValueError(f"rendered file changed after scan: {source}")
        os.link(source, owned / name)
    commit_json(attempt / "accepted.json", {
        "core": [chunk.start, chunk.end],
        "renderManifestSha256": sha256(attempt / "render/render-manifest.json"),
        "scanSha256": sha256(attempt / "verify/receipt.json"),
        "seamSha256": sha256(attempt / "seam.json"),
    })


def revalidate_core(chunk, attempt, rows):
    owned = attempt / "owned"
    expected = {f"frame-{i:04d}.png": rows[i]["sha256"] for i in range(chunk.start, chunk.end)}
    found = {path.name: sha256(path) for path in owned.glob("*.png")}
    if found != expected:
        raise ValueError(f"committed frames changed for {chunk.name}")
    for i in rows.keys() - range(chunk.start, chunk.end):
        if sha256(attempt / "render/frames" / f"frame-{i:04d}.png") != rows[i]["sha256"]:
            raise ValueError(f"committed overlap file changed for {chunk.name}, frame {i}")


def complete_final(root, frame_roots):
    final = root / "final"
    markers = sorted(final.glob("attempt-*/complete.json"))
    if len(markers) > 1:
        raise ValueError("multiple completed final outputs")
    if markers:
        marker = markers[0]
        receipt = marker.parent / "verify/receipt.json"
        accepted = read_json(marker)
        if (accepted["receiptSha256"] != sha256(receipt)
            or accepted["movieSha256"] != sha256(receipt.parent / "live-0000-4660.mp4")):
            raise ValueError("completed final output changed")
        return receipt
    attempt = final / f"attempt-{time.time_ns()}"
    attempt.mkdir(parents=True)
    verify = attempt / "verify"
    command = [sys.executable, "-B", str(VERIFY), "--out", str(verify)]
    for frames in frame_roots:
        command.extend(["--frames", str(frames)])
    run_command(command, attempt)
    receipt = verify / "receipt.json"
    report = read_json(receipt)
    movie, = report["outputs"]
    if (report["scope"] != "full" or report["frames"] != TOTAL or movie["verifiedVideoPts"] != TOTAL
        or movie["file"] != "live-0000-4660.mp4" or movie["sha256"] != sha256(verify / movie["file"])):
        raise ValueError("final verifier did not certify the required output")
    commit_json(attempt / "complete.json", {"receiptSha256": sha256(receipt), "movieSha256": movie["sha256"]})
    return receipt


def execute(root, plan, resume):
    check_emergency()
    if resume:
        if not root.is_dir():
            raise ValueError("--resume requires an existing batch directory")
    else:
        root.mkdir(parents=True, exist_ok=False)
    with batch_lock(root):
        inputs = fingerprint()
        config = {"timelineFrames": TOTAL, "cores": [[c.start, c.end] for c in plan], "inputs": inputs}
        plan_path = root / "plan.json"
        if not plan_path.is_file():
            commit_json(plan_path, config)
        elif read_json(plan_path) != config:
            raise ValueError("saved plan, sources or M9 overrides differ; use a new output directory")
        previous = None
        frame_roots = []
        for chunk in plan:
            run_dir = root / "chunks" / chunk.name
            attempt = checked_attempt(chunk, run_dir)
            if attempt is None:
                check_emergency()
                if fingerprint() != inputs:
                    raise ValueError("tracked inputs changed during the batch")
                attempt = run_dir / f"attempt-{time.time_ns()}"
                attempt.mkdir(parents=True)
                run_command(queue_command(chunk, attempt), attempt)
                verify_render_manifest(chunk, attempt)
                run_command(scanner(chunk, attempt), attempt)
                current = load_scan(chunk, attempt)
                if fingerprint() != inputs:
                    raise ValueError(f"tracked inputs changed while rendering {chunk.name}")
                evidence = seam(previous, current, chunk)
                commit_json(attempt / "seam.json", evidence)
                if evidence["mismatchedFrames"]:
                    raise ValueError(f"cross-run RGB mismatch at {chunk.start}; see {attempt / 'seam.json'}")
                commit_core(chunk, attempt, current)
                print(f"Accepted {chunk.name}: {attempt}", flush=True)
            else:
                current = load_scan(chunk, attempt)
                if seam(previous, current, chunk) != read_json(attempt / "seam.json"):
                    raise ValueError(f"committed overlap changed for {chunk.name}")
                revalidate_core(chunk, attempt, current)
                print(f"Reused {chunk.name}: {attempt}", flush=True)
            frame_roots.append(attempt / "owned")
            previous = current
        check_emergency()
        if fingerprint() != inputs:
            raise ValueError("tracked inputs changed before final verification")
        print(f"Wave 4 receipt: {complete_final(root, frame_roots)}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry-run", action="store_true", help="print the plan without files or subprocesses")
    parser.add_argument("--resume", action="store_true", help="reuse digest-verified accepted chunks")
    parser.add_argument("--chunk-size", type=int, default=500, help="number of owned frames per chunk")
    parser.add_argument("--out", type=Path, default=OUTPUT / "wave4-batch", help="batch directory under render-out")
    args = parser.parse_args()
    root = args.out.resolve()
    output = OUTPUT.resolve()
    if root == output or not root.is_relative_to(output) or root.is_relative_to((OUTPUT / "m9-preview").resolve()):
        parser.error("--out must be a dedicated directory under render-out")
    try:
        plan = chunks(args.chunk_size)
        if args.dry_run:
            preview = []
            for chunk in plan:
                attempt = root / "chunks" / chunk.name / "attempt-N"
                preview.append({"core": [chunk.start, chunk.end], "render": list(chunk.window),
                                "queue": queue_command(chunk, attempt), "verify": scanner(chunk, attempt)})
            print(json.dumps({"dryRun": True, "resumeRequested": args.resume, "ownedFrames": TOTAL,
                              "fps": 30, "resolution": [1280, 544], "chunks": preview}, indent=2))
        else:
            execute(root, plan, args.resume)
    except (ValueError, OSError, KeyError, subprocess.CalledProcessError) as exc:
        print(f"Wave 4 stopped: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
