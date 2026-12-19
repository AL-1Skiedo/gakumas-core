# -*- coding: utf-8 -*-
"""
verify_gentle_swing.py — INDEPENDENT verifier (Wave 1A / M4-Data)

Deliberately shares no code with build_gentle_swing.py: it re-implements the
quaternion maths, re-derives the core/secondary split from the rig tree, and
re-asserts every contract condition against the two files on disk.

Checks:
  A. file size / dtype / shape
  B. CORE categories (trunk, limbs, head, hands, IK, face) max|diff| == 0.0
     -- reported per named category, not just as one lumped number
  C. quaternion norm error < 1e-4, no NaN/Inf
  D. secondary swing within hairl 12..40 / skirt 10..75 deg
  E. no per-frame jump (geodesic step), no quaternion hemisphere flip
  F. source pose.f32 untouched

Exit 0 only if every assertion holds.
"""
from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

import numpy as np

ROOT = Path(r"D:\uma\unity-live")
POSE_SRC = ROOT / "pose.f32"
POSE_OUT = ROOT / "data" / "pose_swing_gentle_4660.f32"
METRICS = ROOT / "data" / "pose_swing_metrics.json"
ACTOR = ROOT / "actor.json"

NF, NB, K = 4660, 383, 10
EXPECT = NF * NB * K * 4

SRC_SHA_EXPECT = "7d5806fb59a13f8acdaf8daf3ef05c60f2f62a2e5b2699da66a19002afeb8550"

# ---- independent quaternion maths (x,y,z,w) -------------------------------- #
def qn(q):
    return q / np.maximum(np.sqrt((q * q).sum(-1, keepdims=True)), 1e-30)


def qm(a, b):
    x1, y1, z1, w1 = (a[..., i] for i in range(4))
    x2, y2, z2, w2 = (b[..., i] for i in range(4))
    return np.stack([
        w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
        w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
        w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2,
        w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2], -1)


def qc(q):
    return np.stack([-q[..., 0], -q[..., 1], -q[..., 2], q[..., 3]], -1)


def qang(q):
    """shortest-arc rotation magnitude in degrees"""
    w = np.clip(np.abs(qn(q)[..., 3]), 0.0, 1.0)
    return 2.0 * np.degrees(np.arccos(w))


results = []
def check(name, ok, detail):
    results.append((name, bool(ok), str(detail)))
    print("  [%s] %-52s %s" % ("PASS" if ok else "FAIL", name, detail))


def main() -> int:
    print("== A. file contract ==")
    check("output exists", POSE_OUT.is_file(), POSE_OUT)
    if not POSE_OUT.is_file():
        return 1
    size = POSE_OUT.stat().st_size
    check("output size == 71,391,200 bytes", size == EXPECT, "%d bytes" % size)
    if size != EXPECT:
        return 1

    out = np.fromfile(POSE_OUT, dtype="<f4").reshape(NF, NB, K)
    src = np.fromfile(POSE_SRC, dtype="<f4").reshape(NF, NB, K)
    check("shape == [4660, 383, 10]", out.shape == (NF, NB, K), out.shape)

    # ---- rig --------------------------------------------------------- #
    actor = json.loads(ACTOR.read_text(encoding="utf-8"))
    names = [n["name"] for n in actor["nodes"]]
    parents = [(n["parent"] if n["parent"] is not None else -1) for n in actor["nodes"]]
    idx = {n: i for i, n in enumerate(names)}

    # ---- core category sets, spelled out explicitly -------------------- #
    TRUNK = ["Hips", "Pelvis", "Spine", "Spine1", "Spine2", "Neck"]
    LIMBS = [f"{s}{b}" for s in ("Left", "Right")
             for b in ("Shoulder", "Arm", "ForeArm", "UpLeg", "Leg", "Foot", "ToeBase")]
    HANDS = ["LeftHand", "RightHand"] + [
        f"{s}Hand{t}{j}" for s in ("Left", "Right")
        for t in ("Index", "Middle", "Pinky", "Ring", "Thumb") for j in (1, 2, 3)]
    HEAD = ["Head", "Head_Face"]
    FACE = [n for n in names if n.startswith(("Loc_",))] + [
        "LeftEye", "RightEye", "LeftCheek", "RightCheek", "LeftCheekLine",
        "RightCheekLine", "CheekWhole", "CheekLineWhole", "Pale", "Shadow",
        "Tongue1", "Tongue2", "FacialDecal"]
    IK = [n for n in names if n.startswith("IK")]
    SCALE = [n for n in names if n.endswith("_DIS")]
    SKIN = [n for n in names if "LegSkin" in n]

    cats = {"trunk": TRUNK, "limbs": LIMBS, "hands": HANDS, "head": HEAD,
            "face": FACE, "IK": IK, "DIS": SCALE, "legSkin": SKIN}
    cats = {k: [n for n in v if n in idx] for k, v in cats.items()}

    print()
    print("== B. CORE categories must be bit-identical ==")
    core_all = sorted({i for v in cats.values() for i in (idx[n] for n in v)})
    for cat, ns in cats.items():
        ids = [idx[n] for n in ns]
        mx = float(np.abs(out[:, ids, :].astype(np.float64)
                          - src[:, ids, :].astype(np.float64)).max())
        bits = out[:, ids, :].tobytes() == src[:, ids, :].tobytes()
        moved = int(np.any(out[:, ids, :] != src[:, ids, :], axis=(0, 2)).sum())
        check("%-9s (%2d bones) max|diff| == 0.0" % (cat, len(ids)), mx == 0.0 and bits,
              "max=%.17g moved=%d" % (mx, moved))
    mx_all = float(np.abs(out[:, core_all, :].astype(np.float64)
                         - src[:, core_all, :].astype(np.float64)).max())
    check("ALL core categories combined max|diff| == 0.0", mx_all == 0.0,
          "%.17g over %d bones" % (mx_all, len(core_all)))

    # ---- secondary set (re-derived independently) ----------------------- #
    SECOND_TOK = ("Hair", "Skirt", "Ribbon", "Sleeve", "Strap", "Bust", "ArmCloth")
    def is_sec(n):
        if any(t in n for t in ("DIS", "NoBind")):
            return False
        if n.startswith(("Loc_", "Geo_", "mdl_", "VL", "Head", "Reference", "Root")):
            return False
        return any(t in n.split("_")[0] for t in SECOND_TOK)
    sec = [i for i, n in enumerate(names) if is_sec(n)]
    check("secondary set non-empty", len(sec) > 0, "%d bones" % len(sec))
    check("core / secondary disjoint", not set(sec) & set(core_all),
          "%d overlap" % len(set(sec) & set(core_all)))

    print()
    print("== C. quaternion health ==")
    nrm = (out[:, :, 3:7].astype(np.float64) ** 2).sum(-1)
    qerr = float(np.abs(np.sqrt(nrm) - 1.0).max())
    check("quat norm error < 1e-4", qerr < 1e-4, "max=%.3e" % qerr)
    check("no NaN / Inf", bool(np.isfinite(out).all()), "all %d floats finite" % out.size)
    check("scales untouched (col 7..9)",
          bool((out[:, :, 7:10] == src[:, :, 7:10]).all()), "scale columns identical")
    check("translations untouched on secondary (col 0..2)",
          bool((out[:, sec, 0:3] == src[:, sec, 0:3]).all()), "no translation drift")
    # hemisphere continuity: consecutive quats must not flip sign
    qa = qn(out[:, :, 3:7].astype(np.float64))
    dots = (qa[1:] * qa[:-1]).sum(-1)
    negs = int((dots < 0).sum())
    check("no quaternion hemisphere flip", negs == 0, "%d negative consecutive dots" % negs)

    print()
    print("== D. secondary amplitude bands ==")
    def kind_of(n):
        b = n.split("_")[0]
        if "Hair" in b: return "hair"
        if "Skirt" in b: return "skirt"
        return "other"
    qsrc = qn(src[:, :, 3:7].astype(np.float64))
    stats = {}
    for i in sec:
        d = qm(qc(qsrc[:, i, :]), qa[:, i, :])
        stats[names[i]] = (float(qang(d).max()), kind_of(names[i]))
    for kd, lo, hi in (("hair", 12.0, 40.0), ("skirt", 10.0, 75.0)):
        vals = [v for v, kk in stats.values() if kk == kd]
        check("%s peak within [%.0f, %.0f] deg" % (kd, lo, hi),
              bool(vals) and min(vals) >= lo - 1e-6 and max(vals) <= hi + 1e-6,
              "n=%d  [%.2f .. %.2f] deg" % (len(vals), min(vals), max(vals)))
    others = [v for v, kk in stats.values() if kk == "other"]
    check("all secondary under global 75 deg ceiling",
          max(v for v, _ in stats.values()) <= 75.0 + 1e-6,
          "max=%.2f deg" % max(v for v, _ in stats.values()))

    print()
    print("== E. continuity (no snap) ==")
    step = qm(qc(qa[:-1]), qa[1:])
    st = qang(step)
    gmax = float(st[:, sec].max())
    check("max per-frame geodesic step <= 5 deg", gmax <= 5.0, "%.4f deg/frame" % gmax)
    which = names[sec[int(np.unravel_index(np.argmax(st[:, sec]), st[:, sec].shape)[1])]]
    check("worst-step bone reported", True, "%s" % which)
    # every single bone individually
    worst = max(float(st[:, i].max()) for i in sec)
    check("every secondary bone individually <= 5 deg/frame", worst <= 5.0,
          "worst bone %.4f deg/frame" % worst)
    check("frame 0 is the untouched rest pose for secondary",
          bool((out[0, sec, 3:7] == src[0, sec, 3:7]).all()), "frame 0 identical")

    print()
    print("== F. source integrity ==")
    sha = hashlib.sha256(POSE_SRC.read_bytes()).hexdigest()
    check("source pose.f32 sha256 unchanged", sha == SRC_SHA_EXPECT, sha)
    check("source size unchanged", POSE_SRC.stat().st_size == EXPECT,
          "%d bytes" % POSE_SRC.stat().st_size)

    print()
    print("== G. metrics file ==")
    ok_m = METRICS.is_file()
    check("metrics json present", ok_m, METRICS)
    if ok_m:
        m = json.loads(METRICS.read_text(encoding="utf-8"))
        check("metrics says all checks passed",
              bool(m["verification"]["all_checks_passed"]), "recorded verdict")
        check("metrics core_max_abs_diff == 0.0",
              m["verification"]["core_max_abs_diff"] == 0.0,
              m["verification"]["core_max_abs_diff"])
        check("metrics output bytes == 71391200",
              m["output"]["bytes"] == EXPECT, m["output"]["bytes"])
        check("metrics sha256 matches file",
              m["output"]["sha256"] == hashlib.sha256(POSE_OUT.read_bytes()).hexdigest(),
              m["output"]["sha256"][:24] + "...")

    n_fail = sum(1 for _, ok, _ in results if not ok)
    print()
    print("=" * 74)
    print("TOTAL %d checks, %d failed" % (len(results), n_fail))
    print("VERDICT: %s" % ("ALL ASSERTIONS PASSED" if n_fail == 0 else "FAILED"))
    print("=" * 74)
    return 0 if n_fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
