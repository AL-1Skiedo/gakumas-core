# -*- coding: utf-8 -*-
"""Module 5 offline data baker: crowd seats, penlight palette, crowd motion FK.

Reads (in memory, never mutates source bundles on disk):
  - tln_live_all-001                     -> timeline tracks / palette / occlusion volumes
  - crw_layout_env_3d_live_all001-00-noon -> 7,142 seats + 560 octree cells
  - crw_mdl_mix_00-02_00                 -> Avatar skeleton / default pose
  - 6 x crw_mot_live_audience_general-*  -> 24 AnimationClips (dense + constant)

Writes only to D:\\uma\\unity-live\\data\\mod5\\  (no C: writes).

Usage:
  py -3.12 -B -X utf8 tools/build_mod5_crowd_penlight.py --mode source --output-dir D:/uma/unity-live/data/mod5
  py -3.12 -B -X utf8 tools/build_mod5_crowd_penlight.py --mode preview --output-dir D:/uma/unity-live/data/mod5
  py -3.12 -B -X utf8 tools/build_mod5_crowd_penlight.py --mode inventory --dry-run
"""
import argparse
import base64
import hashlib
import io
import json
import math
import os
import struct
import sys
import time
from pathlib import Path

# Zero C: drive writes from this script (UnityPy fallback + python cache).
os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
os.environ["TEMP"] = "D:\\uma\\unity-live\\.tmp_cache"
os.environ["TMP"] = os.environ["TEMP"]

import UnityPy  # noqa: E402

UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.21f1"

ROOT = Path("D:/uma/unity-live")
TOOL_VERSION = "mod5-crowd-penlight/1"
DURATION_FRAMES = 4660
FPS = 30.0

# ---------------------------------------------------------------------------
# 1. bundle access
# ---------------------------------------------------------------------------

INPUTS = json.loads((ROOT / "bundle-inputs.d-drive.json").read_text(encoding="utf-8-sig"))
BY_KEY = {b["key"]: b for b in INPUTS["bundles"]}


def sha256(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def restore_bytes(rec) -> bytes:
    """Read raw file, apply base64 prefix in memory, return decoded bundle bytes."""
    raw = bytearray(Path(rec["path"]).read_bytes())
    assert sha256(raw) == rec["sha256"], f"raw sha mismatch {rec['key']}"
    header = base64.b64decode(rec.get("prefix") or "")
    raw[: len(header)] = header
    assert sha256(raw) == rec["decodedSha256"], f"decoded sha mismatch {rec['key']}"
    return bytes(raw)


def opened(key):
    return UnityPy.load(io.BytesIO(restore_bytes(BY_KEY[key])))


# ---------------------------------------------------------------------------
# 2. seat layout
# ---------------------------------------------------------------------------

def read_seats():
    env = opened("crw_layout_env_3d_live_all001-00-noon")
    for o in env.objects:
        if o.type.name != "MonoBehaviour":
            continue
        tt = o.read_typetree()
        if isinstance(tt, dict) and "personInfos" in tt:
            return tt
    raise SystemExit("CrowdData not found")


def write_seats(tt, outdir: Path):
    n = int(tt["length"])
    assert n == 7142, n
    infos = tt["personInfos"][:n]
    assert len(infos) == n
    aabb = tt["aabb"]
    octree = tt["octreeInfos"]
    assert len(octree) == 560, len(octree)

    buf = bytearray()
    for p in infos:
        buf += struct.pack(
            "<I7f",
            int(p["flags"]) & 0xFFFFFFFF,
            float(p["position"]["x"]), float(p["position"]["y"]), float(p["position"]["z"]),
            float(p["rotation"]["x"]), float(p["rotation"]["y"]),
            float(p["scale"]), float(p["intensity"]),
        )
    assert len(buf) == 7142 * 32, len(buf)
    (outdir / "seats.f32u32").write_bytes(bytes(buf))

    octree_doc = {
        "version": int(tt["version"]),
        "subMeshCount": int(tt["subMeshCount"]),
        "aabb": {
            "center": [aabb["m_Center"]["x"], aabb["m_Center"]["y"], aabb["m_Center"]["z"]],
            "extent": [aabb["m_Extent"]["x"], aabb["m_Extent"]["y"], aabb["m_Extent"]["z"]],
        },
        "cells": [
            {"index": int(c["personInfoIndex"]), "length": int(c["personInfoLength"]),
             "address": int(c["address"])}
            for c in octree
        ],
    }
    (outdir / "octree.json").write_text(json.dumps(octree_doc, separators=(",", ":")), encoding="utf-8")
    return n, octree_doc, buf


# ---------------------------------------------------------------------------
# 3. timeline / palette / occlusion
# ---------------------------------------------------------------------------

PALETTE_SEGMENTS = [
    # (frame_start, frame_end_exclusive, pathID, slot_letter)
    (0, 543, 7169, "A"), (543, 585, 7156, "B"), (585, 1489, 7166, "A"),
    (1489, 1518, 7152, "C"), (1518, 2308, 7164, "A"), (2308, 2364, 7170, "D"),
    (2364, 3088, 7162, "A"), (3088, 3158, 7160, "D"), (3158, 3251, 7155, "A"),
    (3251, 3316, 7163, "E"), (3316, 3503, 7157, "A"), (3503, 3549, 7165, "F"),
    (3549, 3883, 7158, "A"), (3883, 3915, 7154, "G"), (3915, 4267, 7167, "A"),
    (4267, 4348, 7159, "H"), (4348, 4429, 7153, "A"), (4429, 4659, 7168, "I"),
]

# Crowd timeline clip orchestration (from blueprint section 1).
# (frame_start, frame_end_exclusive, clip_asset_pathID, external_index, timeScale,
#  skipDuration, signed_maxDelay, blend_in_frames, blend_out_frames)
MOTION_SEGMENTS = [
    (0, 113, 8084, 1, 1.0, 6.2, -0.5, None, None),
    (113, 296, 8105, 11, 0.9444, 0.09, 0.05, None, None),
    (296, 461, 8086, 12, 0.9, 0.2, -0.05, None, None),
    (461, 543, 8090, 1, 1.0, 6.05, -0.05, None, None),
    (543, 651, 8075, 2, 0.7083, 0.53, 0.05, None, None),
    (651, 841, 8106, 2, 0.7083, 0.47, 0.05, None, None),
    (841, 956, 8107, 2, 0.7083, 0.47, 0.05, None, None),
    (956, 1056, 8074, 2, 0.7083, 0.51, 0.05, None, None),
    (1056, 1132, 8072, 2, 0.7083, 0.37, 0.05, None, None),
    (1132, 1267, 8081, 2, 0.7083, 0.65, 0.05, None, None),
    (1267, 1488, 8095, 2, 0.7083, 0.4, 0.05, None, None),
    (1488, 1518, 8073, 11, 0.9444, 0.15, 0.05, None, None),
    (1518, 1861, 8085, 2, 0.7083, 0.27, 0.05, None, None),
    (1861, 1969, 8077, 2, 0.7083, 0.39, 0.05, None, None),
    (1969, 2197, 8091, 2, 0.7083, 0.44, 0.05, None, None),
    (2197, 2220, 8099, 16, 0.9444, 0.45, 0.05, None, None),
    (2220, 2408, 8098, 2, 0.7083, 0.4, 0.05, None, None),
    (2408, 2690, 8097, 2, 0.7083, 0.32, 0.05, None, None),
    (2690, 2931, 8103, 2, 0.7083, 0.44, 0.05, None, None),
    (2931, 3070, 8089, 12, 0.75, 0.05, -0.05, None, None),
    (3070, 3251, 8092, 1, 1.0, 8.0, -0.5, None, None),
    (3251, 3372, 8082, 1, 1.0, 6.5, -0.5, None, None),
    (3372, 3423.5, 8101, 1, 1.0, 8.0, -0.5, None, 12.5),
    (3411, 3549, 8094, 9, 0.9444, 0.35, 0.05, 12.5, None),
    (3549, 3661, 8083, 9, 0.9444, 0.68, 0.05, None, None),
    (3661, 3738, 8093, 9, 0.9444, 0.1, 0.05, None, None),
    (3738, 3784, 8109, 9, 0.9444, 1.2, 0.05, None, None),
    (3784, 3850, 8096, 1, 1.0, 7.3, -0.5, None, None),
    (3850, 3893, 8079, 1, 1.0, 8.0, -0.5, None, 10.0),
    (3883, 3997, 8076, 2, 0.7083, 0.65, 0.05, 10.0, None),
    (3997, 4134, 8100, 2, 0.7083, 0.34, 0.05, None, None),
    (4134, 4267, 8102, 2, 0.7083, 0.58, 0.05, None, None),
    (4267, 4349, 8078, 2, 0.7083, 0.2, 0.05, None, None),
    (4349, 4444.5, 8104, 2, 0.7083, 0.14, 0.05, None, 17.5),
    (4427, 4535, 8080, 12, 0.9, 0.25, -0.05, 17.5, 35.0),
    (4500, 4659, 8108, 1, 1.0, 8.0, -0.5, 35.0, None),
]

OCCLUSION_VOLUMES = [
    # (frame_start, frame_end_exclusive, asset_pathID, scene_instance_pathID,
    #  center(x,y,z), radius)
    (510, 543, 10093, 13540, (7.65, 0, 10.05), 1.85),
    (651, 701, 10162, 13820, (8.41, 0, 13.53), 2.50),
    (1299, 1352, 10113, 13819, (-9.182, 0, 29.658), 2.70),
    (1518, 1562, 10091, 13671, (-3.669, 0, 14.873), 1.50),
    (1969, 2046, 10150, 13239, (3.988, 0, 14.257), 3.00),
    (2197, 2220, 10092, 13040, (2.21, 0, 41.821), 2.00),
    (3372, 3411, 10168, 14083, (-10.899, 0, 25.504), 1.70),
    (3738, 3784, 10116, 13549, (-25.34, 12, 52.37), 5.00),
    (3784, 3850, 10157, 14146, (-8.772, 0, 28.267), 3.00),
    (4096, 4134, 10090, 14128, (-32.443, 4.822, 43.218), 1.00),
]


def read_palette_colors(shared):
    """Return {asset_pathID: [3 colors]}. Each color is (r,g,b) f32."""
    out = {}
    seen = set()
    for (_s, _e, pid, _letter) in PALETTE_SEGMENTS:
        if pid in seen:
            continue
        seen.add(pid)
        o = shared.get(pid)
        assert o is not None, f"palette {pid} missing"
        tt = o.read_typetree()
        ct = tt["behaviour"]["ColorTable"]
        cols = []
        for c in ct:
            cols.append([float(c["r"]), float(c["g"]), float(c["b"])])
        assert len(cols) == 3
        out[pid] = cols
    return out


# ---------------------------------------------------------------------------
# 4. motion clips (dense + constant) and FK
# ---------------------------------------------------------------------------

# Binding order is uniform across all 24 clips (verified).
# widths per binding: T=3, Q=4, Euler=3, S=3
# dense curves = bindings 0..15  (55)
# constant curves = bindings 16..48 (100)
# Binding path-hash -> (attr, node_index). node_index from Avatar skeleton m_ID.
def read_avatar(env):
    av = next(o for o in env.objects if o.type.name == "Avatar").read_typetree()
    sk = av["m_Avatar"]["m_AvatarSkeleton"]["data"]
    nodes = sk["m_Node"]
    ids = sk["m_ID"]
    parent = [n["m_ParentId"] for n in nodes]
    default = av["m_Avatar"]["m_DefaultPose"]["data"]["m_X"]
    return {
        "ids": ids,
        "parent": parent,
        "default": default,
    }


def euler_zyx_to_quat(rx, ry, rz):
    """Unity local Euler order Z->X->Y (radians). Returns (x,y,z,w)."""
    cz = math.cos(rz * 0.5); sz = math.sin(rz * 0.5)
    cx = math.cos(rx * 0.5); sx = math.sin(rx * 0.5)
    cy = math.cos(ry * 0.5); sy = math.sin(ry * 0.5)
    # q = qz * qx * qy
    qz = (0, 0, sz, cz)
    qx = (sx, 0, 0, cx)
    qy = (0, sy, 0, cy)
    def mul(a, b):
        ax, ay, az, aw = a; bx, by, bz, bw = b
        return (
            aw * bx + ax * bw + ay * bz - az * by,
            aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw,
            aw * bw - ax * bx - ay * by - az * bz,
        )
    return mul(mul(qz, qx), qy)


def quat_to_matrix(q):
    x, y, z, w = q
    return [
        [1 - 2 * (y * y + z * z), 2 * (x * y + z * w), 2 * (x * z - y * w)],
        [2 * (x * y - z * w), 1 - 2 * (x * x + z * z), 2 * (y * z + x * w)],
        [2 * (x * z + y * w), 2 * (y * z - x * w), 1 - 2 * (x * x + y * y)],
    ]


def normalize_quat(q):
    x, y, z, w = q
    n = math.sqrt(x * x + y * y + z * z + w * w)
    if n < 1e-12:
        return (0.0, 0.0, 0.0, 1.0)
    return (x / n, y / n, z / n, w / n)


class ClipData:
    def __init__(self, pack_key, variant, path_id, clip_tt):
        self.pack_key = pack_key
        self.variant = variant
        self.path_id = path_id
        self.name = clip_tt["m_Name"]
        self.sample_rate = float(clip_tt["m_SampleRate"])
        self.wrap_mode = int(clip_tt["m_WrapMode"])
        self.cbc = clip_tt["m_ClipBindingConstant"]
        mc = clip_tt["m_MuscleClip"]
        self.start_time = float(mc["m_StartTime"])
        self.stop_time = float(mc["m_StopTime"])
        self.loop_time = bool(mc.get("m_LoopTime", False))
        data = mc["m_Clip"]["data"]
        dense = data["m_DenseClip"]
        self.dense_curve_count = int(dense["m_CurveCount"])
        self.frame_count = int(dense["m_FrameCount"])
        self.sample_rate = float(dense["m_SampleRate"])
        self.begin_time = float(dense["m_BeginTime"])
        self.sample_array = dense["m_SampleArray"]
        self.constant = data["m_ConstantClip"]["data"]
        assert self.dense_curve_count == 55, self.dense_curve_count
        assert len(self.constant) == 100, len(self.constant)
        assert len(self.sample_array) == self.frame_count * 55

    def dense_row(self, f):
        base = f * 55
        return self.sample_array[base: base + 55]


# skeleton binding map: path_hash -> node index
def build_node_map(ids):
    return {h: i for i, h in enumerate(ids)}


# layout of the 49 bindings (path hash, attr, width)
def binding_layout(cbc):
    out = []
    for g in cbc["genericBindings"]:
        attr = int(g["attribute"])
        path = int(g["path"])
        if attr == 1:
            w = 3
        elif attr == 2:
            w = 4
        elif attr == 3:
            w = 3
        elif attr == 4:
            w = 3
        else:
            w = 3
        out.append((path, attr, w))
    return out


def decode_local_pose(clip, frame, node_map, default, want_nodes):
    """Return per-node local (t, q, s) for nodes in want_nodes at dense frame.

    Dense covers bindings 0..15; constant covers 16..48.
    """
    row = clip.dense_row(frame)
    layout = binding_layout(clip.cbc)
    # split into dense/constant by cumulative width
    # default pose fallback
    local = {}
    for ni in want_nodes:
        d = default[ni]
        local[ni] = {
            "t": [d["t"]["x"], d["t"]["y"], d["t"]["z"]],
            "q": [d["q"]["x"], d["q"]["y"], d["q"]["z"], d["q"]["w"]],
            "s": [d["s"]["x"], d["s"]["y"], d["s"]["z"]],
        }
    # constant bindings (16..48)
    cpos = 0
    for (path, attr, w) in layout[16:]:
        vals = clip.constant[cpos: cpos + w]
        cpos += w
        ni = node_map.get(path)
        if ni is None or ni not in want_nodes:
            continue
        if attr == 1:
            local[ni]["t"] = list(vals)
        elif attr == 2:
            local[ni]["q"] = list(vals)
        elif attr == 3:
            local[ni]["s"] = list(vals)
        elif attr == 4:
            rx, ry, rz = (math.radians(v) for v in vals)
            local[ni]["q"] = list(euler_zyx_to_quat(rx, ry, rz))
    # dense bindings (0..15)
    dpos = 0
    for (path, attr, w) in layout[:16]:
        vals = row[dpos: dpos + w]
        dpos += w
        ni = node_map.get(path)
        if ni is None or ni not in want_nodes:
            continue
        if attr == 1:
            local[ni]["t"] = list(vals)
        elif attr == 2:
            local[ni]["q"] = normalize_quat(tuple(vals))
        elif attr == 4:
            rx, ry, rz = (math.radians(v) for v in vals)
            local[ni]["q"] = list(euler_zyx_to_quat(rx, ry, rz))
    return local


def world_matrices(local, parent, order):
    """Compute world (rot 3x3 row-major, trans vec) for nodes in order (topo)."""
    Wm = {}
    Wp = {}
    for ni in order:
        t = local[ni]["t"]; q = local[ni]["q"]; s = local[ni]["s"]
        R = quat_to_matrix(normalize_quat(tuple(q)))
        sx, sy, sz = s
        m = [
            [R[0][0] * sx, R[0][1] * sy, R[0][2] * sz],
            [R[1][0] * sx, R[1][1] * sy, R[1][2] * sz],
            [R[2][0] * sx, R[2][1] * sy, R[2][2] * sz],
        ]
        if parent[ni] < 0:
            Wm[ni], Wp[ni] = m, list(t)
        else:
            A, Ap = Wm[parent[ni]], Wp[parent[ni]]
            C = [[sum(A[i][k] * m[k][j] for k in range(3)) for j in range(3)] for i in range(3)]
            Cp = [Ap[i] + sum(A[i][k] * t[k] for k in range(3)) for i in range(3)]
            Wm[ni], Wp[ni] = C, Cp
    return Wm, Wp


def row_major_3x4(Wm, Wp, ni):
    R = Wm[ni]; T = Wp[ni]
    return [R[0][0], R[0][1], R[0][2], T[0],
            R[1][0], R[1][1], R[1][2], T[1],
            R[2][0], R[2][1], R[2][2], T[2]]


# ---------------------------------------------------------------------------
# 5. deterministic penlight hash (per seat)
# ---------------------------------------------------------------------------

def hash64(x: int) -> int:
    M = 0xFFFFFFFFFFFFFFFF
    x = (x + 0x9E3779B97F4A7C15) & M
    x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9 & M
    x = (x ^ (x >> 27)) * 0x94D049BB133111EB & M
    return x ^ (x >> 31)


def weighted_pick(r16: int, weights):
    total = sum(weights)
    v = r16 % total
    acc = 0
    for i, w in enumerate(weights):
        acc += w
        if v < acc:
            return i
    return len(weights) - 1


def penlight_for_seat(seat_index: int):
    """Deterministic per-seat penlight assignment (preview fallback).

    Mirrors source weights: penlightTypeWeights=[1,2], penlightAmountWeights=[1,1,1].
    Returns dict with hand0Type/hand1Type/countCode/phaseLane/colorOffset + packed u32.
    """
    h0 = hash64(seat_index)
    h1 = hash64(seat_index ^ 0x9E3779B97F4A7C15)
    hand0 = weighted_pick((h0 >> 0) & 0xFFFF, [1, 2])
    hand1 = weighted_pick((h0 >> 16) & 0xFFFF, [1, 2])
    count = weighted_pick((h0 >> 32) & 0xFFFF, [1, 1, 1])
    phase = (h1 >> 0) & 0x7
    color_offset = (h1 >> 3) & 0x7
    packed = (hand0 & 0x3) | ((hand1 & 0x3) << 2) | ((count & 0xF) << 4)
    return {
        "seatIndex": seat_index,
        "hand0Type": hand0,
        "hand1Type": hand1,
        "countCode": count,
        "phaseLane": phase,
        "colorOffset": color_offset,
        "penlightInfo": packed,
    }


# ---------------------------------------------------------------------------
# 6. modes
# ---------------------------------------------------------------------------

def load_timeline_env():
    return opened("tln_live_all-001")


def load_motion_clips():
    """Return (clips, motion_def_map).

    clips: 24 ClipData in pack/variant order.
    motion_def_map: {MotionDefine pathID: [4 AnimationClip pathIDs in s1,s2,d1,d2 order]}.
    """
    clips = []
    motion_def_map = {}
    pack_keys = sorted(k for k in BY_KEY if k.startswith("crw_mot_live_audience_general-"))
    assert len(pack_keys) == 6, len(pack_keys)
    for key in pack_keys:
        env = opened(key)
        objs = list(env.objects)
        mono = next(o for o in objs if o.type.name == "MonoBehaviour")
        mono_tt = mono.read_typetree()
        order = [r["clip"]["m_PathID"] for r in mono_tt["_animationDataArray"]]
        assert len(order) == 4
        motion_def_map[mono.path_id] = order
        bypid = {o.path_id: o for o in objs if o.type.name == "AnimationClip"}
        assert len(bypid) == 4
        for variant, pid in enumerate(order):
            clips.append(ClipData(key, variant, pid, bypid[pid].read_typetree()))
    assert len(clips) == 24, len(clips)
    return clips, motion_def_map


def mode_inventory(args):
    seats_tt = read_seats()
    clips, _ = load_motion_clips()
    print(f"seats: {seats_tt['length']} persons, {len(seats_tt['octreeInfos'])} octree cells, subMesh {seats_tt['subMeshCount']}")
    print(f"motion clips: {len(clips)}")
    print(f"palette segments: {len(PALETTE_SEGMENTS)}")
    print(f"motion segments: {len(MOTION_SEGMENTS)}")
    print(f"occlusion volumes: {len(OCCLUSION_VOLUMES)}")


def mode_source(args):
    """Write source-layer outputs. Returns (outdir, shared, pal)."""
    outdir = Path(args.output_dir)
    outdir.mkdir(parents=True, exist_ok=True)
    env = load_timeline_env()
    shared = {o.path_id: o for o in env.objects if o.assets_file.name.endswith(".sharedAssets")}

    # seats
    n, octree_doc, seat_buf = write_seats(read_seats(), outdir)

    # palette colors
    pal = read_palette_colors(shared)

    # tracks: raw references
    tracks = []
    for tid in (6332, 6330, 6701, 8087, 8088, 6703):
        o = shared.get(tid)
        if o is None:
            continue
        tt = o.read_typetree()
        clips = []
        for c in tt.get("m_Clips", []):
            asset = c["m_Asset"]
            clips.append({
                "start": c["m_Start"],
                "duration": c["m_Duration"],
                "clipIn": c.get("m_ClipIn", 0.0),
                "timeScale": c.get("m_TimeScale", 1.0),
                "assetPathID": asset["m_PathID"],
                "assetFileID": asset["m_FileID"],
                "displayName": c.get("m_DisplayName", ""),
                "blendInDuration": c.get("m_BlendInDuration", 0.0),
                "blendOutDuration": c.get("m_BlendOutDuration", 0.0),
            })
        inf = tt.get("m_InfiniteClip")
        tracks.append({
            "pathID": tid,
            "name": tt.get("m_Name", ""),
            "clipCount": len(clips),
            "clips": clips,
            "infiniteClip": {"pathID": inf["m_PathID"], "fileID": inf["m_FileID"]} if inf else None,
        })
    (outdir / "tracks.json").write_text(json.dumps({"tracks": tracks}, separators=(",", ":")), encoding="utf-8")

    # occlusion volumes
    occ = []
    for (s, e, apid, spid, center, radius) in OCCLUSION_VOLUMES:
        occ.append({
            "frameStart": s, "frameEndExclusive": e,
            "assetPathID": apid, "sceneInstancePathID": spid,
            "center": list(center), "radius": radius, "weight": 1.0, "priority": 0.0,
        })
    (outdir / "occlusions.json").write_text(json.dumps({"volumes": occ}, separators=(",", ":")), encoding="utf-8")

    # palette
    pal_doc = {
        "segments": [
            {"frameStart": s, "frameEndExclusive": e, "assetPathID": pid, "slot": L, "colors": pal[pid]}
            for (s, e, pid, L) in PALETTE_SEGMENTS
        ],
        "mobOverride": {"assetPathID": 7161, "mobIndexColorTable": [[i, v] for i, v in enumerate([0, 1, 2, 2, 0])]},
        "slotExpansion": "previewApprox: slot8[i] = authorColor[i % 3]",
    }
    (outdir / "palette.json").write_text(json.dumps(pal_doc, separators=(",", ":")), encoding="utf-8")

    # motions
    mo = []
    for (s, e, cpid, ext, ts, skip, mx, bi, bo) in MOTION_SEGMENTS:
        mo.append({
            "frameStart": s, "frameEndExclusive": e,
            "clipAssetPathID": cpid, "externalIndex": ext,
            "timeScale": ts, "skipDuration": skip, "signedMaxDelay": mx,
            "blendInFrames": bi, "blendOutFrames": bo,
        })
    (outdir / "motions.json").write_text(json.dumps({"segments": mo}, separators=(",", ":")), encoding="utf-8")

    # animation clips: dump dense + constants + index
    clips, _ = load_motion_clips()
    dense_rows = []
    constants = []
    index = []
    for c in clips:
        for f in range(c.frame_count):
            dense_rows.extend(c.dense_row(f))
        constants.extend(c.constant)
        index.append({
            "packKey": c.pack_key, "variant": c.variant, "pathID": c.path_id, "name": c.name,
            "frameCount": c.frame_count, "curveCount": c.dense_curve_count,
            "constantCount": len(c.constant), "sampleRate": c.sample_rate,
            "beginTime": c.begin_time, "startTime": c.start_time, "stopTime": c.stop_time,
            "wrapMode": c.wrap_mode, "loopTime": c.loop_time,
        })
    dense_f32 = struct.pack("<%df" % len(dense_rows), *dense_rows)
    const_f32 = struct.pack("<%df" % len(constants), *constants)
    (outdir / "dense.f32").write_bytes(dense_f32)
    (outdir / "constants.f32").write_bytes(const_f32)
    (outdir / "animation-index.json").write_text(json.dumps({"clips": index}, separators=(",", ":")), encoding="utf-8")

    return {"n_seats": n, "n_clips": len(clips), "n_dense": len(dense_rows), "n_const": len(constants),
            "_shared": shared, "_pal": pal, "_outdir": outdir}


def mode_preview(args):
    outdir = Path(args.output_dir)
    outdir.mkdir(parents=True, exist_ok=True)
    # first write all source-layer outputs (superset)
    source_stats = mode_source(args)
    shared = source_stats["_shared"]
    pal = source_stats["_pal"]

    n = source_stats["n_seats"]
    assert n == 7142
    # palette 8-slot expansion + 4660 frame evaluation
    seg8 = []
    for (s, e, pid, L) in PALETTE_SEGMENTS:
        cols = pal[pid]
        slots8 = [cols[i % 3] for i in range(8)]
        seg8.append((s, e, pid, L, slots8))

    def palette_at(f):
        for (s, e, pid, L, slots8) in seg8:
            if s <= f < e:
                return pid, L, slots8
        return None, None, None

    # motions: build clip asset pathID -> crowd motion define pathID
    # (clip asset behaviour.crowdMotionDefine -> external bundle key + pathID)
    clipdef = {}

    # map motion pathID -> clip data (pathID = MotionDefine MonoBehaviour)
    clips, motion_def_map = load_motion_clips()
    # clip pathID -> ClipData
    clip_by_pid = {}
    for c in clips:
        clip_by_pid[c.path_id] = c

    # avatar + skeleton for FK
    av_env = opened("crw_mdl_mix_00-02_00")
    av = read_avatar(av_env)
    ids = av["ids"]; parent = av["parent"]; default = av["default"]
    node_map = build_node_map(ids)
    right_hand_i = ids.index(2663667883)   # node 8
    left_hand_i = ids.index(2519572712)    # node 12
    # topological order (parents before children)
    topo = sorted(range(len(ids)), key=lambda i: (parent[i] if parent[i] >= 0 else -1, i))
    # build ancestor chain for the two hand bones
    def ancestors(ni):
        chain = []
        while ni >= 0:
            chain.append(ni)
            ni = parent[ni]
        return list(reversed(chain))
    want = set(ancestors(right_hand_i)) | set(ancestors(left_hand_i))
    topo_want = [i for i in topo if i in want]

    # precompute default-pose world matrices (for no-motion frames)
    def default_world():
        local = {}
        for ni in want:
            d = default[ni]
            local[ni] = {"t": [d["t"]["x"], d["t"]["y"], d["t"]["z"]],
                         "q": [d["q"]["x"], d["q"]["y"], d["q"]["z"], d["q"]["w"]],
                         "s": [d["s"]["x"], d["s"]["y"], d["s"]["z"]]}
        return world_matrices(local, parent, topo_want)
    DWm, DWp = default_world()
    dgrip_right = row_major_3x4(DWm, DWp, right_hand_i)
    dgrip_left = row_major_3x4(DWm, DWp, left_hand_i)

    # precompute per-clip dense decoded local poses -> world grips per hand
    # cache: clip.path_id -> list of (right 12-float, left 12-float) per dense frame
    def clip_grips(clip):
        nf = clip.frame_count
        rows = [None] * nf
        for f in range(nf):
            local = decode_local_pose(clip, f, node_map, default, want)
            Wm, Wp = world_matrices(local, parent, topo_want)
            rows[f] = (row_major_3x4(Wm, Wp, right_hand_i), row_major_3x4(Wm, Wp, left_hand_i))
        return rows
    grip_cache = {}
    for c in clips:
        grip_cache[c.path_id] = clip_grips(c)

    # precompute per segment the resolved ClipData (via motion define pathID)
    # segment -> (clip, skip, maxDelay, timeScale)
    seg_resolved = []
    for (s, e, cpid, ext, ts, skip, mx, bi, bo) in MOTION_SEGMENTS:
        o = shared.get(cpid)
        clip = None
        if o is not None:
            tt = o.read_typetree()
            beh = tt.get("behaviour", {})
            skip = beh.get("skipDuration", skip)
            mx = beh.get("maxDelay", mx)
            cmd = beh.get("crowdMotionDefine")
            mpid = cmd["m_PathID"] if cmd else None
            variant_clips = motion_def_map.get(mpid) if mpid is not None else None
        else:
            variant_clips = None
        seg_resolved.append((s, e, ts, skip, mx, variant_clips, cpid))

    # grips.f32 layout: per frame [8 lanes][2 hands][12 floats]
    grips = []
    for f in range(DURATION_FRAMES):
        t = f / FPS
        active = [seg for seg in seg_resolved if seg[0] <= f < seg[1]]
        for lane in range(8):
            variant = lane % 4
            if not active:
                grips.append(dgrip_right)
                grips.append(dgrip_left)
                continue
            # preview: use last active segment's clip
            s, e, ts, skip, mx, variant_clips, cpid = active[-1]
            clip = None
            if variant_clips and len(variant_clips) == 4:
                clip = clip_by_pid.get(variant_clips[variant])
            if clip is None:
                grips.append(dgrip_right)
                grips.append(dgrip_left)
                continue
            # local time
            u = (t - s / FPS) * ts
            lt = u + skip + mx * (lane / 7.0)
            is_lp = clip.pack_key.endswith("_lp")
            span = clip.stop_time - clip.start_time
            if is_lp and span > 0:
                lt = clip.start_time + (lt - clip.start_time) % span
            else:
                lt = min(max(lt, clip.start_time), clip.stop_time)
            local_t = lt - clip.begin_time
            frame = int(math.floor(local_t * clip.sample_rate))
            frame = min(max(frame, 0), clip.frame_count - 1)
            gr, gl = grip_cache[clip.path_id][frame]
            grips.append(gr)
            grips.append(gl)

    assert len(grips) == DURATION_FRAMES * 8 * 2, len(grips)
    flat = []
    for row in grips:
        flat.extend(row)
    assert len(flat) == DURATION_FRAMES * 8 * 2 * 12, len(flat)
    grips_f32 = struct.pack("<%df" % len(flat), *flat)
    (outdir / "grips.f32").write_bytes(grips_f32)

    # palette frames jsonl (4660 lines)
    with (outdir / "palette.frames.jsonl").open("w", encoding="utf-8") as fh:
        for f in range(DURATION_FRAMES):
            pid, L, slots8 = palette_at(f)
            if pid is None:
                # f4659: terminal holdPreviousAuthoredSample
                pid, L, slots8 = palette_at(f - 1)
            fh.write(json.dumps({
                "frame": f, "time": f / FPS,
                "paletteAsset": pid, "slot": L,
                "colors8": slots8,
                "terminal": f == DURATION_FRAMES - 1,
            }, separators=(",", ":")) + "\n")

    # penlight seats (deterministic hash)
    penlight = [penlight_for_seat(i) for i in range(n)]
    (outdir / "penlight-seats.json").write_text(json.dumps({"seats": penlight}, separators=(",", ":")), encoding="utf-8")

    # timeline frames jsonl
    with (outdir / "timeline.frames.jsonl").open("w", encoding="utf-8") as fh:
        for f in range(DURATION_FRAMES):
            t = f / FPS
            act_m = [cpid for (s, e, cpid, _e2, _t, _s, _m, _bi, _bo) in MOTION_SEGMENTS if s <= f < e]
            act_o = [apid for (s, e, apid, _sp, _c, _r) in OCCLUSION_VOLUMES if s <= f < e]
            pid, L, _ = palette_at(f)
            fh.write(json.dumps({
                "frame": f, "time": t,
                "paletteAsset": pid, "slot": L,
                "activeMotionAssets": act_m,
                "activeOcclusions": act_o,
                "terminal": f == DURATION_FRAMES - 1,
            }, separators=(",", ":")) + "\n")

    return {"n_seats": n, "grips_floats": len(flat), "penlight_seats": n}


# ---------------------------------------------------------------------------
# 7. manifest + verification
# ---------------------------------------------------------------------------

def write_manifest(outdir: Path, mode: str, stats: dict):
    files = {}
    for p in sorted(outdir.iterdir()):
        if p.is_file():
            files[p.name] = {"size": p.stat().st_size, "sha256": sha256(p.read_bytes())}
    # keep only JSON-safe scalar stats
    safe_stats = {k: v for k, v in stats.items() if isinstance(v, (int, float, str, bool, list, type(None)))}
    doc = {
        "schema": "all001.crowd-penlight/1",
        "durationFrameCount": DURATION_FRAMES,
        "fps": FPS,
        "orderedSeatCount": 7142,
        "tool": TOOL_VERSION,
        "mode": mode,
        "statusSource": "sourceSerialized" if mode == "source" else "previewApprox",
        "terminalPolicy": "holdPreviousAuthoredSample",
        "producedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "inputs": {
            "timelineDecodedSha256": BY_KEY["tln_live_all-001"]["decodedSha256"],
            "layoutDecodedSha256": BY_KEY["crw_layout_env_3d_live_all001-00-noon"]["decodedSha256"],
            "modelDecodedSha256": BY_KEY["crw_mdl_mix_00-02_00"]["decodedSha256"],
        },
        "files": files,
        "stats": safe_stats,
    }
    (outdir / "manifest.json").write_text(json.dumps(doc, indent=2), encoding="utf-8")


def verify_outputs(outdir: Path, mode: str):
    """Validate every output: finite, no NaN/Inf, 7142 seats."""
    problems = []
    seat_buf = (outdir / "seats.f32u32").read_bytes()
    if len(seat_buf) != 7142 * 32:
        problems.append(f"seats size {len(seat_buf)} != {7142*32}")
    for i in range(7142):
        vals = struct.unpack("<I7f", seat_buf[i * 32: (i + 1) * 32])
        for v in vals[1:]:
            if not math.isfinite(v):
                problems.append(f"seat {i} non-finite {v}")
                break

    # grips finite
    if (outdir / "grips.f32").exists():
        g = struct.unpack("<%df" % (DURATION_FRAMES * 8 * 2 * 12), (outdir / "grips.f32").read_bytes())
        bad = sum(1 for v in g if not math.isfinite(v))
        if bad:
            problems.append(f"grips non-finite count {bad}")

    # dense/constants finite
    if (outdir / "dense.f32").exists():
        d = struct.unpack("<%df" % (6192 * 55), (outdir / "dense.f32").read_bytes())
        bad = sum(1 for v in d if not math.isfinite(v))
        if bad:
            problems.append(f"dense non-finite {bad}")
    if (outdir / "constants.f32").exists():
        c = struct.unpack("<%df" % (24 * 100), (outdir / "constants.f32").read_bytes())
        bad = sum(1 for v in c if not math.isfinite(v))
        if bad:
            problems.append(f"constants non-finite {bad}")

    # jsonl line counts
    for name, expect in (("palette.frames.jsonl", DURATION_FRAMES), ("timeline.frames.jsonl", DURATION_FRAMES)):
        p = outdir / name
        if p.exists():
            cnt = sum(1 for _ in p.open("r", encoding="utf-8"))
            if cnt != expect:
                problems.append(f"{name} lines {cnt} != {expect}")

    verification = {
        "mode": mode,
        "seatCount": 7142,
        "seatBytes": len(seat_buf),
        "problems": problems,
        "ok": not problems,
    }
    (outdir / "verification.json").write_text(json.dumps(verification, indent=2), encoding="utf-8")
    return verification


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", choices=["inventory", "source", "preview"], default="inventory")
    ap.add_argument("--output-dir", default="D:/uma/unity-live/data/mod5")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--overwrite", action="store_true", help="clear existing output dir before writing")
    args = ap.parse_args()

    if args.mode == "inventory":
        mode_inventory(args)
        return

    outdir = Path(args.output_dir)
    if outdir.exists() and any(outdir.iterdir()):
        if not args.overwrite:
            print(f"refusing to write into non-empty dir: {outdir} (use --overwrite)")
            return
        import shutil
        shutil.rmtree(outdir)
    outdir.mkdir(parents=True, exist_ok=True)

    if args.mode == "source":
        stats = mode_source(args)
    else:
        stats = mode_preview(args)

    write_manifest(outdir, args.mode, stats)
    ver = verify_outputs(outdir, args.mode)
    print(json.dumps({"mode": args.mode, "output": str(outdir), "stats": stats, "verification": ver},
                     default=str, indent=2))


if __name__ == "__main__":
    main()
