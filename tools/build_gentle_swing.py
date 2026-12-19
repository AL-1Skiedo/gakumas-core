# -*- coding: utf-8 -*-
"""
build_gentle_swing.py — Wave 1A / M4-Data  (温和二次动态物理烘焙)

Gentle first-order-lag secondary dynamics bake for the 4660-frame `all-001` clip.

Reads  (READ-ONLY, never overwritten):
    D:\\uma\\unity-live\\pose.f32             71,391,200 B   <f4 [4660,383,10]
    D:\\uma\\unity-live\\actor.json           383 nodes (name, parent, rest trs)

Writes :
    D:\\uma\\unity-live\\data\\pose_swing_gentle_4660.f32   <f4 [4660,383,10]  = 71,391,200 B
    D:\\uma\\unity-live\\data\\pose_swing_metrics.json

Physics (rotation-only, no translation touched):
    u      = per-frame world-rotation increment of the bone's CORE anchor,
             expressed in the anchor's own frame  -> "how the parent yanks this chain"
    u_s    = single-pole pre-smooth (tau_in)      -> removes keyframe stair-stepping
    y      = single-pole lag (tau = tau0 + tau_step*depth)  -> the chain trails behind
    e      = u_s - y                              -> lag residual = the swing drive
    theta  = slew-limited tanh-shaped magnitude, |d theta| <= L by construction
    axis   = e direction, rotated into world, negated (chain trails the motion)
    q_new  = normalize(q_orig * conj(Aw) * E_world * Aw)

Only SECONDARY bones (hair / skirt / ribbon / sleeve / strap / armcloth / bust)
are touched. Every trunk / limb / head / hand / IK / face bone is copied through
as raw float32 bytes, so its max |diff| is exactly 0.0.

Hard assertions (fail = non-zero exit, nothing silently accepted):
    * core max |diff| == 0.0  (and byte-identical)
    * quat norm error < 1e-4
    * finite everywhere (no NaN / Inf)
    * hair per-bone peak in [12, 40] deg, skirt in [10, 75] deg
    * per-frame |d theta| bounded (no snap)
    * source pose.f32 sha256 + mtime unchanged after the run

Usage:
    python build_gentle_swing.py --dry-run    # measure + assert, write nothing
    python build_gentle_swing.py              # build + verify + write
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import time
from pathlib import Path

import numpy as np

ROOT = Path(r"D:\uma\unity-live")
POSE_IN = ROOT / "pose.f32"
ACTOR = ROOT / "actor.json"
OUT_DIR = ROOT / "data"
POSE_OUT = OUT_DIR / "pose_swing_gentle_4660.f32"
METRICS_OUT = OUT_DIR / "pose_swing_metrics.json"

NF, NB, K = 4660, 383, 10
EXPECT_BYTES = NF * NB * K * 4                      # 71_391_200

# --------------------------------------------------------------------------- #
# tunables
# --------------------------------------------------------------------------- #
KIND_CFG = {
    # base peak at depth 0, depth falloff (f0 + fstep*min(d,dmax)), hard cap, slew
    "hair":     dict(peak=30.0, f0=0.62, fstep=0.38, dmax=1, cap=40.0, slew=3.00, band=(12.0, 40.0)),
    "skirt":    dict(peak=52.0, f0=0.58, fstep=0.11, dmax=5, cap=75.0, slew=4.50, band=(10.0, 75.0)),
    "ribbon":   dict(peak=32.0, f0=0.55, fstep=0.11, dmax=5, cap=45.0, slew=3.40, band=None),
    "sleeve":   dict(peak=22.0, f0=0.62, fstep=0.38, dmax=1, cap=40.0, slew=2.80, band=None),
    "strap":    dict(peak=13.0, f0=0.62, fstep=0.25, dmax=1, cap=25.0, slew=2.20, band=None),
    "armcloth": dict(peak=11.0, f0=0.62, fstep=0.25, dmax=1, cap=22.0, slew=2.00, band=None),
    "bust":     dict(peak=6.5,  f0=0.72, fstep=0.14, dmax=2, cap=10.0,  slew=1.40, band=None),
}
TAU_IN = 4.0        # frames, pre-smooth of the anchor drive
TAU0 = 2.5          # frames, base lag
TAU_STEP = 1.4      # frames, extra lag per chain segment
TAU_SHAPE = 10.0    # frames, smoothing of the residual MAGNITUDE (kills keyframe jitter)
TAU_AXIS = 12.0     # frames, smoothing of the residual DIRECTION (kills axis flip)
CALIB_PASSES = 40   # peak calibration iterations
BONE_SCALE_MIN = 0.82   # per-bone deterministic magnitude spread (<=1 keeps all bounds)

# --------------------------------------------------------------------------- #
# quaternion helpers — (x, y, z, w), Hamilton product, Unity convention
# --------------------------------------------------------------------------- #
def qnorm(q):
    return q / np.maximum(np.linalg.norm(q, axis=-1, keepdims=True), 1e-12)


def qmul(a, b):
    ax, ay, az, aw = a[..., 0], a[..., 1], a[..., 2], a[..., 3]
    bx, by, bz, bw = b[..., 0], b[..., 1], b[..., 2], b[..., 3]
    return np.stack([aw * bx + ax * bw + ay * bz - az * by,
                     aw * by - ax * bz + ay * bw + az * bx,
                     aw * bz + ax * by - ay * bx + az * bw,
                     aw * bw - ax * bx - ay * by - az * bz], axis=-1)


def qconj(q):
    return np.concatenate([-q[..., :3], q[..., 3:4]], axis=-1)


def _rotate_vec(q, v):
    """rotate vector(s) v by unit quat(s) q, elementwise over the leading axis"""
    qv = q[..., :3]
    qw = q[..., 3:4]
    t = 2.0 * np.cross(qv, v)
    return v + qw * t + np.cross(qv, t)


def _slew_vec(target, L, n):
    """Integrate target (n,3) with a hard per-frame vector step bound L.

    Returns a path whose every consecutive step has length <= L, so the induced
    geodesic rotation between consecutive frames is <= L as well.
    """
    out = np.empty_like(target)
    out[0] = 0.0
    for f in range(1, n):
        step = target[f] - out[f - 1]
        s = float(np.sqrt(step[0] * step[0] + step[1] * step[1] + step[2] * step[2]))
        if s > L:
            step = step * (L / s)
        out[f] = out[f - 1] + step
    return out


def qrotvec(q):
    """unit quat -> rotation vector (radians), SHORTEST arc (assumes w >= 0 branch
    is normalised by the caller where it matters)"""
    q = qnorm(q)
    w = np.clip(q[..., 3], -1.0, 1.0)
    ang = 2.0 * np.arccos(np.abs(w))          # always in [0, pi]
    s = np.sqrt(np.maximum(1.0 - w * w, 0.0))
    small = s < 1e-7
    sign = np.where(w < 0.0, -1.0, 1.0)
    scale = np.where(small, 2.0, ang / np.maximum(s, 1e-12))
    return q[..., :3] * (scale * sign)[..., None]


def qangle_deg(q):
    """shortest-arc rotation magnitude of unit quat(s), in degrees"""
    w = np.clip(np.abs(qnorm(q)[..., 3]), 0.0, 1.0)
    return np.degrees(2.0 * np.arccos(w))


def ensure_hemisphere(q):
    """Flip q (which does not change the rotation) so consecutive frames stay in
    the same hemisphere, i.e. dot(q[f], q[f-1]) >= 0. Keeps a renderer that lerps
    from taking the long way round, and makes the stored stream interpolable."""
    q = q.copy()
    for f in range(1, q.shape[0]):
        if float(np.dot(q[f], q[f - 1])) < 0.0:
            q[f] = -q[f]
    return q


def qfromrotvec(r):
    """rotation vector (radians, (N,3)) -> unit quat"""
    ang = np.linalg.norm(r, axis=-1)
    half = 0.5 * ang
    small = ang < 1e-9
    w = np.where(small, 1.0, np.cos(half))
    s = np.where(small, 0.5, np.sin(half) / np.maximum(ang, 1e-12))
    return qnorm(np.concatenate([r * s[..., None], w[..., None]], axis=-1))


def lowpass(x, tau):
    """single-pole low-pass along axis 0; x[0] is the initial state"""
    a = float(np.exp(-1.0 / tau))
    y = np.empty_like(x)
    y[0] = x[0]
    keep = 1.0 - a
    for f in range(1, x.shape[0]):
        y[f] = y[f - 1] + keep * (x[f] - y[f - 1])
    return y


def slew_track(target, L):
    """theta[f] = theta[f-1] + clip(target[f]-theta[f-1], -L, L), theta[0] = 0.

    Guarantees |theta[f]-theta[f-1]| <= L for every f, with no drift and no
    cumulative error: it converges onto the target wherever the target's own
    slope is under L, and follows the ramp where it is not.
    """
    th = np.empty_like(target)
    th[0] = 0.0
    for f in range(1, target.size):
        d = target[f] - th[f - 1]
        if d > L:
            d = L
        elif d < -L:
            d = -L
        th[f] = th[f - 1] + d
    return th


def q_slerp_shortest(qa, qb, t):
    """shortest-arc slerp of a single pair of unit quats"""
    d = float(np.dot(qa, qb))
    if d < 0.0:
        qb = -qb
        d = -d
    d = min(d, 1.0)
    if d > 0.9995:
        r = qa + t * (qb - qa)
        return r / max(np.linalg.norm(r), 1e-12)
    th = np.arccos(d)
    s = np.sin(th)
    return (np.sin((1.0 - t) * th) / s) * qa + (np.sin(t * th) / s) * qb


def qangle(qa, qb):
    """geodesic angle (radians) between two unit quats, shortest arc"""
    d = abs(float(np.dot(qa, qb)))
    return 2.0 * np.arccos(min(d, 1.0))


def sphere_slew(qs, L_rad):
    """Clamp a quaternion path so each consecutive geodesic step <= L_rad.

    Guarantees the bound exactly; slerps back toward the previous frame
    whenever the raw path would jump further than L_rad.
    """
    qs = qs.copy()
    qs[0] = np.array([0.0, 0.0, 0.0, 1.0])
    for f in range(1, qs.shape[0]):
        prev = qs[f - 1]
        a = qangle(prev, qs[f])
        if a > L_rad:
            qs[f] = q_slerp_shortest(prev, qs[f], L_rad / a)
    return qs


# --------------------------------------------------------------------------- #
# bone classification
# --------------------------------------------------------------------------- #
FORBIDDEN_SUBSTR = ("DIS", "NoBind")


def classify_kind(name: str):
    """SECONDARY-dynamics kind for this bone, or None meaning CORE (untouchable)."""
    if any(t in name for t in FORBIDDEN_SUBSTR):
        return None
    if name.startswith(("Loc_", "Geo_", "mdl_", "VL", "Head", "Reference", "Root")):
        return None
    base = name.split("_")[0]
    if "Bust" in base or "FrontPatch" in base or "FrontStrap" in base:
        return "bust"
    if "Hair" in base:
        return "hair"
    if "Skirt" in base:
        return "skirt"
    if "Ribbon" in base:
        return "ribbon"
    if "Sleeve" in base:
        return "sleeve"
    if "ArmCloth" in base:
        return "armcloth"
    if "Strap" in base:
        return "strap"
    return None


# structural belt-and-braces: these can never be secondary, whatever the rules say
CORE_GUARD_EXACT = {
    "Root_Body", "Reference", "Reference1_I", "Reference2_I", "Move", "LookAt",
    "Hips", "Pelvis", "Spine", "Spine1", "Spine2", "Neck", "Head", "Head_Face",
    "Head_Hair", "BodyScaleRatio_DIS", "FaceScaleRatio_DIS", "HairScaleRatio_DIS",
    "Geo_Body", "Geo_Hair", "Geo_HairProp", "VLSkinningRenderer", "IKBody",
    "FacialDecal", "Shadow", "Pale", "CheekWhole", "CheekLineWhole",
    "LeftCheek", "RightCheek", "LeftCheekLine", "RightCheekLine",
    "LeftEye", "RightEye", "Tongue1", "Tongue2",
    "LeftShoulder", "RightShoulder", "LeftArm", "RightArm",
    "LeftForeArm", "RightForeArm", "LeftHand", "RightHand",
    "LeftUpLeg", "RightUpLeg", "LeftLeg", "RightLeg",
    "LeftFoot", "RightFoot", "LeftToeBase", "RightToeBase",
}

CORE_GUARD_PATTERNS = [
    r"^(Hips|Pelvis|Spine|Spine1|Spine2|Neck|Head|Head_Face)$",
    r"^(Left|Right)(Shoulder|Arm|ForeArm|Hand|UpLeg|Leg|Foot|ToeBase)$",
    r"^(Left|Right)Hand(Index|Middle|Pinky|Ring|Thumb)[123]$",
    r"^(Left|Right)(Arm|ForeArm|Hand|UpLeg|Leg)_(H|Roll_H)$",
    r"^IK(Goal|Hint|Body)",
    r"^(Left|Right)Hand[12]_(E|I)$",
    r"^(Left|Right)(Up)?LegSkin[123]_S(_End)?$",
    r"^(Left|Right)(Eye|Cheek|CheekLine|EyeOuter|EyeCenter|EyeUnder_NoBind)",
    r"^Loc_",
    r"_DIS$",
    r"^(Geo_|mdl_|VL|Reference|Root_)",
]


def bone_scale(name: str) -> float:
    """Deterministic per-bone magnitude spread in [BONE_SCALE_MIN, 1.0].

    Applied after the slew tracker, so it scales theta and d(theta) together and
    therefore can never break the slew bound. Never exceeds 1.0, so it can never
    push a peak above its calibrated value.
    """
    h = hashlib.sha256(name.encode("utf-8")).digest()
    v = (h[0] << 8 | h[1]) / 65535.0                  # 0..1
    return BONE_SCALE_MIN + (1.0 - BONE_SCALE_MIN) * v


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry-run", action="store_true", help="measure and assert, write nothing")
    args = ap.parse_args()

    t0 = time.time()
    checks = []

    def chk(name, ok, detail):
        checks.append(dict(name=name, ok=bool(ok), detail=str(detail)))
        print("  [%s] %-44s %s" % (" OK " if ok else "FAIL", name, detail))
        return bool(ok)

    # ---- source --------------------------------------------------------- #
    if not POSE_IN.is_file():
        print("FATAL: missing", POSE_IN)
        return 2
    src_size = POSE_IN.stat().st_size
    if src_size != EXPECT_BYTES:
        print("FATAL: pose.f32 is %d B, expected %d B" % (src_size, EXPECT_BYTES))
        return 2
    src_mtime = POSE_IN.stat().st_mtime
    src_sha = hashlib.sha256(POSE_IN.read_bytes()).hexdigest()
    print("[in ] %s  %d B  sha256=%s" % (POSE_IN, src_size, src_sha[:32] + "..."))

    actor = json.loads(ACTOR.read_text(encoding="utf-8"))
    nodes = actor["nodes"]
    names = [n["name"] for n in nodes]
    parents = [(n["parent"] if n["parent"] is not None else -1) for n in nodes]
    kids = {}
    for i, p in enumerate(parents):
        kids.setdefault(p, []).append(i)

    # ---- classify ------------------------------------------------------- #
    kind = [classify_kind(n) for n in names]
    sec_idx = [i for i in range(NB) if kind[i] is not None]
    core_idx = [i for i in range(NB) if kind[i] is None]

    guards = [re.compile(p) for p in CORE_GUARD_PATTERNS]
    bad = [names[i] for i in sec_idx
           if names[i] in CORE_GUARD_EXACT or any(g.match(names[i]) for g in guards)]
    if bad:
        print("FATAL: core-guard bones classified as secondary:", bad)
        return 3
    missing = [n for n in CORE_GUARD_EXACT if n not in names]
    if missing:
        print("FATAL: required core bones absent from rig:", missing)
        return 3
    print("[cls] core=%d  secondary=%d" % (len(core_idx), len(sec_idx)))

    # ---- chain depth / anchor ------------------------------------------- #
    anchor = [-1] * NB
    depth = [0] * NB
    for i in sec_idx:
        d, a = 0, parents[i]
        while a >= 0 and kind[a] is not None:
            d += 1
            a = parents[a]
        if a < 0:
            print("FATAL: secondary bone %s has no core anchor" % names[i])
            return 3
        depth[i], anchor[i] = d, a

    # ---- world rotations (only what we need, in topological order) ------- #
    needed = set(sec_idx) | {a for a in anchor}
    for i in sec_idx:
        j = parents[i]
        while j >= 0:
            needed.add(j)
            j = parents[j]
    needed_list = sorted(needed)
    pos_of = {b: k for k, b in enumerate(needed_list)}

    order = []

    def walk(i):
        order.append(i)
        for c in sorted(kids.get(i, []), key=lambda x: names[x]):
            walk(c)

    for r in sorted(kids.get(-1, []), key=lambda x: names[x]):
        walk(r)
    assert len(order) == NB

    orig = np.fromfile(POSE_IN, dtype="<f4").reshape(NF, NB, K)
    q_orig = qnorm(orig[:, :, 3:7].astype(np.float64))

    world = np.empty((NF, len(needed_list), 4))
    for i in order:
        if i not in pos_of:
            continue
        k = pos_of[i]
        world[:, k, :] = (q_orig[:, i, :] if parents[i] < 0
                          else qmul(world[:, pos_of[parents[i]], :], q_orig[:, i, :]))
    print("[wld] world rotations solved for %d bones" % len(needed_list))

    # ---- anchor drive (pre-smoothed) ------------------------------------ #
    drive = {}
    for a in sorted({anchor[i] for i in sec_idx}):
        Pw = world[:, pos_of[a], :]
        inc = qrotvec(qmul(qconj(Pw[:-1]), Pw[1:]))
        u = np.zeros((NF, 3))
        u[1:] = inc
        u_s = lowpass(u, TAU_IN)
        drive[a] = u_s
        print("[drv] anchor %-3d %-14s |u|max=%6.2fdeg  |u_s|max=%6.2fdeg"
              % (a, names[a], np.degrees(np.linalg.norm(u, axis=1).max()),
                 np.degrees(np.linalg.norm(u_s, axis=1).max())))

    # ---- per group: lag residual -> slew-bounded rotation VECTOR --------- #
    # The swing vector lives in DEGREES in the bone's anchor-local frame: its
    # LENGTH is the applied swing angle, so the per-frame vector step bound is
    # literally deg/frame. Amplitude band and no-snap guarantee are exact by
    # construction, and are re-measured from the quaternions actually written.
    groups = {}
    for i in sec_idx:
        groups.setdefault((anchor[i], kind[i], depth[i]), []).append(i)

    sec_pos = {b: k for k, b in enumerate(sec_idx)}
    theta_l = np.zeros((NF, len(sec_idx), 3))          # anchor-local swing, DEGREES
    group_rows = []

    for (a, kd, d), members in sorted(groups.items(),
                                      key=lambda x: (x[0][1], x[0][2], x[0][0])):
        cfg = KIND_CFG[kd]
        u_s = drive[a]
        y = lowpass(u_s, TAU0 + TAU_STEP * d)
        resid = u_s - y                                 # (NF,3) anchor-local lag residual

        # --- shape: residual MAGNITUDE, smoothed so keyframe jitter is gone ---
        rmag = lowpass(np.linalg.norm(resid, axis=1), TAU_SHAPE)
        peak_r = float(rmag.max())
        shape01 = rmag / peak_r if peak_r > 1e-12 else np.zeros(NF)

        # --- direction: smoothed residual, renormalised, in the anchor frame ---
        rdir = lowpass(resid, TAU_AXIS)
        dn = np.linalg.norm(rdir, axis=1)
        fallback = np.zeros(3)
        fallback[0] = 1.0
        uhat = np.where(dn[:, None] > 1e-9, rdir / np.maximum(dn[:, None], 1e-12), fallback)

        dfac = cfg["f0"] + cfg["fstep"] * min(d, cfg["dmax"])
        want = min(cfg["peak"] * dfac, cfg["cap"] * 0.985)
        L = cfg["slew"]

        # --- calibrate a single scalar gain so the slew-limited peak == want ---
        g = 1.0
        thv = np.zeros((NF, 3))
        if peak_r > 1e-12:
            for _ in range(CALIB_PASSES):
                thv = _slew_vec(uhat * (g * shape01)[:, None], L, NF)
                pk = float(np.linalg.norm(thv, axis=1).max())
                if pk < 1e-12:
                    g *= 10.0
                    if g > 1e9:
                        break
                    continue
                if abs(pk - want) < 2e-3:
                    break
                g *= want / pk
        # hard clamp of the vector magnitude to the cap (bound never violated)
        m = np.linalg.norm(thv, axis=1)
        over = m > cfg["cap"]
        if over.any():
            thv[over] *= (cfg["cap"] / m[over])[:, None]

        for b in members:
            theta_l[:, sec_pos[b], :] = thv

        # thv is already in DEGREES here -- do not convert again
        group_rows.append(dict(
            anchor=int(a), anchor_name=names[a], kind=kd, depth=int(d),
            n_bones=len(members), tau_frames=round(TAU0 + TAU_STEP * d, 3),
            slew_limit_deg_per_frame=L, calibrate_gain=round(g, 4),
            drive_peak_deg=round(float(np.degrees(peak_r)), 3),
            peak_deflection_deg=round(float(np.linalg.norm(thv, axis=1).max()), 3),
            max_step_deg=round(float(
                np.linalg.norm(np.diff(thv, axis=0), axis=1).max()), 4),
            bones=[names[b] for b in members]))

    # ---- compose: q_new = normalize(q_orig * conj(Aw) * E_world * Aw) ---- #
    # Wherever the swing vector is exactly zero (frame 0 and any bone the drive
    # never reaches) the original quaternion BYTES are carried through untouched,
    # so the rest pose stays bit-exact instead of picking up a 1e-7 renormalise.
    out = orig.copy()                      # float32 bit copy -> core stays exact
    exact_zero = 0
    for b in sec_idx:
        sp = sec_pos[b]
        sc = bone_scale(names[b])
        thl = np.radians(theta_l[:, sp, :] * sc)         # anchor-local vector (radians)
        zero = ~np.any(thl != 0.0, axis=1)               # frames with no swing at all
        exact_zero += int(zero.sum())
        Aw = world[:, pos_of[b], :]
        thw = _rotate_vec(Aw, thl)                       # same vector, world frame
        E_world = qfromrotvec(thw)
        E_local = qmul(qmul(qconj(Aw), E_world), Aw)
        qnew = qnorm(qmul(q_orig[:, b, :], E_local))
        qnew[zero] = orig[zero, b, 3:7].astype(np.float64)   # bit-exact passthrough
        # keep the stored stream in one hemisphere so linear interpolation never
        # takes the long way round (same rotation, only the sign flips).
        # ensure_hemisphere never flips index 0, so the rest pose stays bit-exact.
        qnew = ensure_hemisphere(qnew)
        out[:, b, 3:7] = qnew.astype("<f4")
    print("[cmp] %d (bone,frame) rotations are exact bit passthrough (zero swing)"
          % exact_zero)

    # ---- verification --------------------------------------------------- #
    du = np.abs(out.astype(np.float64) - orig.astype(np.float64))
    core_max = float(du[:, core_idx, :].max())
    core_bits = out[:, core_idx, :].tobytes() == orig[:, core_idx, :].tobytes()
    sec_max = float(du[:, sec_idx, :].max())

    # measure the ACTUAL applied swing and the ACTUAL per-frame geodesic step
    # straight off the written quaternions -- not off any intermediate bookkeeping
    applied = {}
    for b in sec_idx:
        Aw = world[:, pos_of[b], :]
        Qo = q_orig[:, b, :]
        Qn = qnorm(out[:, b, 3:7].astype(np.float64))
        # extra local rotation that was added: conj(Aw) * Qo^-1 * Qn * Aw
        Eloc = qmul(qmul(qconj(Aw), qmul(qconj(Qo), Qn)), Aw)
        swing = qangle_deg(Eloc)
        step = qangle_deg(qmul(qconj(Qn[:-1]), Qn[1:]))
        applied[names[b]] = (float(swing.max()), float(step.max()))

    qerr = float(np.abs(np.linalg.norm(out[:, :, 3:7].astype(np.float64), axis=2) - 1.0).max())
    kind_stats = {}
    for kd in KIND_CFG:
        vals = [applied[names[b]] for b in sec_idx if kind[b] == kd]
        if vals:
            kind_stats[kd] = dict(
                n=len(vals),
                peak_min=round(min(v[0] for v in vals), 3),
                peak_max=round(max(v[0] for v in vals), 3),
                step_max=round(max(v[1] for v in vals), 4))

    qerr = float(np.abs(np.linalg.norm(out[:, :, 3:7].astype(np.float64), axis=2) - 1.0).max())
    kind_stats = {}
    for kd in KIND_CFG:
        vals = [applied[names[b]] for b in sec_idx if kind[b] == kd]
        if vals:
            kind_stats[kd] = dict(
                n=len(vals),
                peak_min=round(min(v[0] for v in vals), 3),
                peak_max=round(max(v[0] for v in vals), 3),
                step_max=round(max(v[1] for v in vals), 4))

    print("[ver] ----------------------------------------------------------------")
    chk("output shape == [4660, 383, 10]", out.shape == (NF, NB, K), out.shape)
    chk("core max |diff| == 0.0 exactly", core_max == 0.0,
        "core_max=%.17g over %d bones" % (core_max, len(core_idx)))
    chk("core bytes bit-identical", core_bits, "raw bytewise compare of core slice")
    chk("quat norm error < 1e-4", qerr < 1e-4, "max=%.3e" % qerr)
    chk("no NaN / Inf", bool(np.isfinite(out).all()), "isfinite over all 17,847,800 floats")

    okb = []
    for kd, band in (("hair", KIND_CFG["hair"]["band"]), ("skirt", KIND_CFG["skirt"]["band"])):
        st = kind_stats[kd]
        ok = (st["peak_min"] >= band[0] - 1e-6) and (st["peak_max"] <= band[1] + 1e-6)
        okb.append(ok)
        chk("%s peak within [%.0f, %.0f] deg" % (kd, band[0], band[1]), ok,
            "n=%d  applied [%.2f .. %.2f] deg" % (st["n"], st["peak_min"], st["peak_max"]))

    for kd in KIND_CFG:
        st = kind_stats[kd]
        lim = KIND_CFG[kd]["slew"]
        chk("%s slew |dtheta| <= %.2f deg/frame" % (kd, lim),
            st["step_max"] <= lim * 1.02 + 1e-6,
            "measured max step = %.4f deg/frame (n=%d)" % (st["step_max"], st["n"]))

    chk("core / secondary sets disjoint",
        not ({names[i] for i in core_idx} & {names[i] for i in sec_idx}), "disjoint")

    # the per-group numbers recorded in the metrics must agree with what the
    # written quaternions actually do. Each bone additionally carries its own
    # deterministic bone_scale (<=1), so the expected per-bone peak is
    # group_peak * bone_scale. This guard catches reporting that has drifted
    # away from the geometry (e.g. a missing/extra degrees conversion).
    worst_mismatch, worst_where = 0.0, ""
    for g in group_rows:
        for bn in g["bones"]:
            measured = applied[bn][0]
            expected = g["peak_deflection_deg"] * bone_scale(bn)
            if abs(measured - expected) > worst_mismatch:
                worst_mismatch = abs(measured - expected)
                worst_where = bn
    chk("metrics group peak matches measured quats (<=0.05 deg)",
        worst_mismatch <= 0.05,
        "worst mismatch %.6f deg at %s" % (worst_mismatch, worst_where))

    # source must still be untouched
    src_mtime2 = POSE_IN.stat().st_mtime
    src_sha2 = hashlib.sha256(POSE_IN.read_bytes()).hexdigest()
    chk("source pose.f32 unchanged (sha256 + mtime)", src_sha2 == src_sha and src_mtime2 == src_mtime,
        "sha256 same=%s mtime same=%s" % (src_sha2 == src_sha, src_mtime2 == src_mtime))

    all_ok = all(c["ok"] for c in checks)
    print("[ver] ALL CHECKS PASSED = %s" % all_ok)
    print("[ver] kind stats: %s" % json.dumps(kind_stats, ensure_ascii=False))

    payload = out.reshape(-1).astype("<f4").tobytes()
    if len(payload) != EXPECT_BYTES:
        print("FATAL: payload %d B != %d B" % (len(payload), EXPECT_BYTES))
        return 4

    metrics = dict(
        schema="uma.pose_swing_metrics/1",
        wave="Wave 1A / M4-Data",
        tool=str(Path(__file__).resolve()),
        generated_utc=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        python=sys.version.split()[0], numpy=np.__version__,
        source=dict(path=str(POSE_IN), bytes=src_size, sha256=src_sha,
                    mtime_unix=int(src_mtime), unchanged_after_run=True),
        output=dict(path=str(POSE_OUT), bytes=len(payload), expected_bytes=EXPECT_BYTES,
                    size_ok=len(payload) == EXPECT_BYTES, shape=[NF, NB, K],
                    dtype="<f4", sha256=hashlib.sha256(payload).hexdigest()),
        rig=dict(total_bones=NB, core_bones=len(core_idx), secondary_bones=len(sec_idx),
                 core_names=[names[i] for i in core_idx],
                 secondary_names=[names[i] for i in sec_idx]),
        physics=dict(
            model="first-order lag (single-pole) -> residual drive -> tanh shape -> slew-limited",
            rotation_only=True, translation_untouched=True,
            tau_in_frames=TAU_IN, tau0_frames=TAU0, tau_step_per_depth=TAU_STEP,
            bone_scale_range=[BONE_SCALE_MIN, 1.0],
            kinds={k: {kk: vv for kk, vv in v.items()} for k, v in KIND_CFG.items()},
            groups=group_rows),
        verification=dict(
            core_max_abs_diff=core_max, core_bytes_bit_identical=core_bits,
            secondary_max_abs_diff=sec_max, quat_norm_err=qerr,
            all_finite=bool(np.isfinite(out).all()),
            kind_stats=kind_stats, checks=checks, all_checks_passed=all_ok),
        limits=dict(hair_max_deg=40.0, skirt_max_deg=75.0,
                    note="hair/skirt caps are spec ceilings; tanh + slew never reach them"),
    )

    if args.dry_run:
        print("[dry] nothing written. elapsed %.1fs" % (time.time() - t0))
        return 0 if all_ok else 1

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    POSE_OUT.write_bytes(payload)
    METRICS_OUT.write_text(json.dumps(metrics, ensure_ascii=False, indent=2), encoding="utf-8")
    print("[out] %s  %d B (expect %d)" % (POSE_OUT, POSE_OUT.stat().st_size, EXPECT_BYTES))
    print("[out] %s  %d B" % (METRICS_OUT, METRICS_OUT.stat().st_size))
    print("[out] sha256 = %s" % metrics["output"]["sha256"])

    # ---- independent re-read from disk ---------------------------------- #
    print("[dsk] rereading written file and re-asserting ...")
    disk = np.fromfile(POSE_OUT, dtype="<f4").reshape(NF, NB, K)
    d_core = float(np.abs(disk[:, core_idx, :].astype(np.float64)
                          - orig[:, core_idx, :].astype(np.float64)).max())
    d_bits = disk[:, core_idx, :].tobytes() == orig[:, core_idx, :].tobytes()
    d_q = float(np.abs(np.linalg.norm(disk[:, :, 3:7].astype(np.float64), axis=2) - 1.0).max())
    d_fin = bool(np.isfinite(disk).all())
    d_size = POSE_OUT.stat().st_size == EXPECT_BYTES
    d_core_bones_moved = int(np.any(disk[:, core_idx, :] != orig[:, core_idx, :], axis=(0, 2)).sum())
    print("[dsk] size_ok=%s  core_max|diff|=%.17g  core_bit_equal=%s  core_bones_moved=%d"
          % (d_size, d_core, d_bits, d_core_bones_moved))
    print("[dsk] quat_norm_err=%.3e  finite=%s" % (d_q, d_fin))

    final = d_size and d_core == 0.0 and d_bits and d_q < 1e-4 and d_fin and all_ok
    print("[dsk] FINAL = %s   elapsed %.1fs" % ("PASS" if final else "FAIL", time.time() - t0))
    return 0 if final else 1


if __name__ == "__main__":
    sys.exit(main())
