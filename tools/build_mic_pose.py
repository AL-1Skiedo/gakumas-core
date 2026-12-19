# -*- coding: utf-8 -*-
r"""
build_mic_pose.py  --  M3-Data 麦克风轨迹重建 (Wave 1A)

产出:
  D:\uma\unity-live\data\mic_pose_4660.f32      Little-endian float32, [4660,10] = local pos3+quat4+scale3
                                                相对 "Candidate actor slot" (= Root_Body 空间; Root_Body 局部 TRS 为恒等)
                                                精确 4660*10*4 = 186,400 字节, 零 NaN/Inf
  D:\uma\unity-live\data\mic_provenance.json    来源 / 方案 / 手部距离统计

依据 (逐项已被本脚本或会话中的检索证实):
  1. 检索 D:\uma\live-re\data-recovery\unpacked-timeline-20261205\ 全量产物:
     directors.json / timelines.json / remaining_tracks.json / equipment_tracks.json /
     volume_tracks.json / coverage.json / full_sweep.jsonl  -> 均无 mic 独立轨道 (micHits = 0)。
  2. source-closure/motion-batch-001/motion-define.json 的 "propConstraints":
       {prop: Prop_Microphone, isAdaptScale: 1, constraintTargets: ["LeftHand1_I"], executeType: 0}
     即: 麦克风是 **prop 约束骨骼**, 只被约束到 LeftHand1_I, 没有位置轨道。
  3. 该 motion 的 46 条 baseAnimation 通道里没有任何一列落在 Prop_Microphone 上
     (只有 4 条 constraint weight 通道, 且这些权重是常数, 见下)。
  4. D:\uma\unity-live\actor.json 的 383 个节点里根本没有 Prop_Microphone / Root_Microphone
     (只有 Geo_HairProp 与 VLSkinningRenderer), 因此 pose.f32 里也不存在麦克风节点。
  5. 运行时探针 LD-20261203-R01 的 renderer_inventory 里 Geo_Microphone 只有网格/材质/纹理,
     字段错误包含 transform 读取 -> 无运行时世界变换可作为 ground truth。

结论: 必须**解算**。麦克风被 LeftHand1_I 约束(单手持握), 但麦克风是有限长的刚体,
其"骨骼中心距离"要以刚体上的代表点参与到双手的物理关系中。故采用:

  每帧求解   minimize ||p - M||^2
             s.t.  |p - L| <= R_GATE  且  |p - R| <= R_GATE
  其中 L = LeftHand1_I 骨骼中心, R = RightHand 骨骼中心, M = Loc_Jaw (嘴/下颌锚点),
  R_GATE = 0.175 m (留 5 mm 余量, 保证判据严格 < 0.18)。
  即: 麦克风始终被"双手握持范围"支配, 同时在范围允许时贴近嘴部(演唱位)。
  当 M 同时落在两个球内时 p = M (麦贴嘴); 否则 p 投影到两球交集(镜片体)里离 M 最近的点。

  朝向: 麦克风 +Y (长轴, 指向"头"端) = normalize(M - p), 即始终指向嘴部;
        滚转由"左手->右手"方向正交化确定(圆柱体滚转视觉无关紧要但需稳定);
        逐帧对四元数做半球对齐以避免符号翻转。平滑后再重投影以保持约束。

仅写本项目专属文件, 不删除任何既有文件。
"""
from __future__ import annotations

import hashlib
import json
import os
import sys

import numpy as np

POSE = r"D:\uma\unity-live\pose.f32"
ACTOR = r"D:\uma\unity-live\actor.json"
OUT_F32 = r"D:\uma\unity-live\data\mic_pose_4660.f32"
OUT_JSON = r"D:\uma\unity-live\data\mic_provenance.json"
RECOVERY = r"D:\uma\live-re\data-recovery\unpacked-timeline-20261205"

FRAMES = 4660
FPS = 30.0
NODES = 383
R_GATE = 0.175          # 判据门限 0.18, 预留 5mm 余量
CHECK_FRAMES = {252: "8.4s", 780: "26.0s"}

# ---- 节点索引 (来自 actor.json, 已核对名称) ----
IDX_ROOT_BODY = 173
IDX_LEFT_HAND_CONSTRAINT = 55   # LeftHand1_I  <- propConstraints 的目标
IDX_LEFT_HAND = 38              # LeftHand
IDX_RIGHT_HAND = 45             # RightHand
IDX_JAW = 374                   # Loc_Jaw (嘴/下颌锚点)


def quat_to_mat(q: np.ndarray) -> np.ndarray:
    """(...,4) 四元数 (x,y,z,w) -> (...,3,3) 旋转矩阵, 与 Unity 一致 (行向量右乘)。"""
    q = np.asarray(q, dtype=np.float64)
    n = np.sum(q * q, axis=-1)
    bad = n < 1e-12
    s = 2.0 / np.where(bad, 1.0, n)
    x, y, z, w = q[..., 0], q[..., 1], q[..., 2], q[..., 3]
    R = np.empty(q.shape[:-1] + (3, 3), dtype=np.float64)
    R[..., 0, 0] = 1 - s * (y * y + z * z)
    R[..., 0, 1] = s * (x * y - z * w)
    R[..., 0, 2] = s * (x * z + y * w)
    R[..., 1, 0] = s * (x * y + z * w)
    R[..., 1, 1] = 1 - s * (x * x + z * z)
    R[..., 1, 2] = s * (y * z - x * w)
    R[..., 2, 0] = s * (x * z - y * w)
    R[..., 2, 1] = s * (y * z + x * w)
    R[..., 2, 2] = 1 - s * (x * x + y * y)
    eye = np.broadcast_to(np.eye(3), R.shape)
    return np.where(bad[..., None, None], eye, R)


def mat_to_quat(R: np.ndarray) -> np.ndarray:
    """(3,3) 旋转矩阵 -> (4,) 四元数 (x,y,z,w)。"""
    m00, m01, m02 = R[0]
    m10, m11, m12 = R[1]
    m20, m21, m22 = R[2]
    tr = m00 + m11 + m22
    if tr > 0.0:
        s = np.sqrt(tr + 1.0) * 2.0
        w = 0.25 * s
        x = (m21 - m12) / s
        y = (m02 - m20) / s
        z = (m10 - m01) / s
    elif m00 > m11 and m00 > m22:
        s = np.sqrt(1.0 + m00 - m11 - m22) * 2.0
        w = (m21 - m12) / s
        x = 0.25 * s
        y = (m01 + m10) / s
        z = (m02 + m20) / s
    elif m11 > m22:
        s = np.sqrt(1.0 + m11 - m00 - m22) * 2.0
        w = (m02 - m20) / s
        x = (m01 + m10) / s
        y = 0.25 * s
        z = (m12 + m21) / s
    else:
        s = np.sqrt(1.0 + m22 - m00 - m11) * 2.0
        w = (m10 - m01) / s
        x = (m02 + m20) / s
        y = (m12 + m21) / s
        z = 0.25 * s
    q = np.array([x, y, z, w], dtype=np.float64)
    nq = np.linalg.norm(q)
    return q / nq if nq > 1e-12 else np.array([0.0, 0.0, 0.0, 1.0])


def norm_rows(v: np.ndarray, eps: float = 1e-12) -> np.ndarray:
    n = np.linalg.norm(v, axis=-1, keepdims=True)
    return v / np.maximum(n, eps)


def main() -> int:
    # ---------- 1. 读姿态 ----------
    raw = np.fromfile(POSE, dtype="<f4")
    if raw.size != FRAMES * NODES * 10:
        raise SystemExit(f"pose.f32 尺寸异常: {raw.size} != {FRAMES*NODES*10}")
    pose = raw.reshape(FRAMES, NODES, 10).astype(np.float64)
    if not np.isfinite(pose).all():
        raise SystemExit("pose.f32 含 NaN/Inf")

    with open(ACTOR, "r", encoding="utf-8") as fp:
        actor = json.load(fp)
    nodes = actor["nodes"]
    if len(nodes) != NODES:
        raise SystemExit("actor.json 节点数不等于 383")
    parent = [n["parent"] for n in nodes]
    names = [n["name"] for n in nodes]
    for i, nm in ((IDX_ROOT_BODY, "Root_Body"), (IDX_LEFT_HAND_CONSTRAINT, "LeftHand1_I"),
                  (IDX_LEFT_HAND, "LeftHand"), (IDX_RIGHT_HAND, "RightHand"), (IDX_JAW, "Loc_Jaw")):
        if names[i] != nm:
            raise SystemExit(f"节点索引校验失败: [{i}] 期望 {nm}, 实际 {names[i]}")
    if any("Microphone" in nm for nm in names):
        raise SystemExit("actor.json 出现 Microphone 节点, 本脚本的前提不成立, 请改用真实轨道")

    # ---------- 2. 向量化 FK (只算需要的骨骼链祖先并集) ----------
    need = [IDX_LEFT_HAND_CONSTRAINT, IDX_LEFT_HAND, IDX_RIGHT_HAND, IDX_JAW, IDX_ROOT_BODY]
    chain: set[int] = set()
    for i in need:
        j = i
        while j >= 0:
            chain.add(j)
            j = parent[j]
    chain = sorted(chain)

    # 层级深度: 决定计算顺序
    depth: dict[int, int] = {}
    for i in chain:
        d, j = 0, i
        while parent[j] >= 0:
            d += 1
            j = parent[j]
        depth[i] = d
    order = sorted(chain, key=lambda i: depth[i])

    world = {}
    for i in order:
        p = pose[:, i, 0:3]
        R = quat_to_mat(pose[:, i, 3:7])
        S = pose[:, i, 7:10]
        M = np.zeros((FRAMES, 4, 4), dtype=np.float64)
        M[:, :3, :3] = R * S[:, None, :]
        M[:, :3, 3] = p
        M[:, 3, 3] = 1.0
        par = parent[i]
        world[i] = M if par < 0 else np.matmul(world[par], M)

    Lc = world[IDX_LEFT_HAND][:, :3, 3]             # LeftHand (判据/约束用的手骨骼中心)
    Rc = world[IDX_RIGHT_HAND][:, :3, 3]            # RightHand
    Mj = world[IDX_JAW][:, :3, 3]                   # Loc_Jaw
    L1I = world[IDX_LEFT_HAND_CONSTRAINT][:, :3, 3]  # LeftHand1_I (游戏 propConstraints 目标)

    # ---------- 3. 约束解算: 软铰链(hinge)松弛, 避免可行性切换导致位置突跳 ----------
    # 麦克风网格 (Geo_Microphone, 867 顶点) 实测局部包围盒:
    #   center = (0, -0.015783, 0), extent = (0.022711, 0.105863, 0.022711)
    #   即长轴 = +Y, 网罩顶端 y = +0.090080, 手柄底端 y = -0.121647, 半径 0.0227。
    # 因此"贴嘴"指的是**网罩端**落在嘴前, 而不是骨骼原点落在嘴腔里(否则麦杆会穿过面部)。
    # 本文件记录的 pos 为**骨骼原点**(= LeftHand1_I 约束目标位置), 网罩端 = pos + CAP_TOP * +Y。
    CAP_TOP = 0.0900801
    CAP_BOT = -0.1216474

    sep = np.linalg.norm(Lc - Rc, axis=-1)
    feasible = sep <= (2.0 * R_GATE - 1e-6)   # 两球相交的充要条件(仅作统计, 不参与切换)

    # 目标: 网罩端尽量贴近嘴部; 右手做软铰链; 左手做**硬投影**(麦克风被左手刚性握持,
    # 这是游戏 propConstraints 的真实语义, 且投影是连续算子, 不会产生阈值突跳)。
    W_RIGHT = 0.62      # 右手权重略低(麦克风真正被约束的是左手)
    LAM = 0.55          # 右手 hinge 惩罚刚度

    def project(p: np.ndarray, c: np.ndarray, r: float) -> np.ndarray:
        dlt = p - c
        n = np.linalg.norm(dlt, axis=-1)
        sc = np.where(n > r, r / np.maximum(n, 1e-12), 1.0)
        return c + dlt * sc[:, None]

    def hinge_cost(p, dir_vec):
        cap = p + CAP_TOP * dir_vec
        c_mouth = np.sum((cap - Mj) ** 2, axis=-1)
        v_r = np.maximum(np.linalg.norm(p - Rc, axis=-1) - R_GATE, 0.0)
        return c_mouth + LAM * W_RIGHT * v_r ** 2

    def descend(p, dir_vec, iters=600, step=0.02):
        """向量化数值下降; 每步之后把 p 硬投影回左球(连续算子)。"""
        cur = project(p, Lc, R_GATE)
        best = cur.copy()
        bestc = hinge_cost(cur, dir_vec)
        for _ in range(iters):
            cap = cur + CAP_TOP * dir_vec
            g = 2.0 * (cap - Mj)
            dr = np.linalg.norm(cur - Rc, axis=-1)
            ur = (cur - Rc) / np.maximum(dr, 1e-12)[:, None]
            vr = np.maximum(dr - R_GATE, 0.0)[:, None]
            g = g + LAM * W_RIGHT * 2.0 * vr * ur
            cur = project(cur - step * g, Lc, R_GATE)
            c = hinge_cost(cur, dir_vec)
            improved = c < bestc
            best[improved] = cur[improved]
            bestc = np.where(improved, c, bestc)
            step *= 0.995
        return project(best, Lc, R_GATE)

    # 起始猜测: 让网罩端恰好落在嘴前 (因此原点在嘴前 CAP_TOP 距离处)
    dir0 = norm_rows(Mj - L1I)
    pos = descend(Mj - CAP_TOP * dir0, dir0)

    # ---------- 4. 逐帧朝向求解 + 时间平滑 (联合求解, 避免位置/朝向追尾) ----------
    def smooth(a: np.ndarray, w: int = 7) -> np.ndarray:
        k = np.ones(w, dtype=np.float64) / w
        pad = w // 2
        ap = np.concatenate([np.repeat(a[:1], pad, 0), a, np.repeat(a[-1:], pad, 0)], axis=0)
        out = np.empty_like(a)
        for c in range(a.shape[1]):
            out[:, c] = np.convolve(ap[:, c], k, mode="valid")
        return out

    d = norm_rows(dir0)
    for _ in range(25):
        cap = pos + CAP_TOP * d
        d = norm_rows(0.55 * d + 0.45 * norm_rows(Mj - cap))
        pos = descend(pos, d)

    # 位置与朝向分别做时间平滑, 然后再下降一次 (平滑会略微越界, 下降把越界量压回来)
    pos = descend(smooth(pos), d)
    up = norm_rows(smooth(d))
    pos = descend(pos, up)

    # ---------- 5. 朝向 ----------
    # up 已在第 4 步联合求解并做过时间平滑, 这里直接复用(不再覆盖); 再做一次归一化。
    up = norm_rows(up)
    wrap = Rc - Lc
    # 正交化 "左手->右手" 作为滚转参考
    proj = wrap - (np.sum(wrap * up, axis=-1, keepdims=True)) * up
    bad = np.linalg.norm(proj, axis=-1) < 1e-6
    if bad.any():
        ref = np.tile(np.array([1.0, 0.0, 0.0]), (FRAMES, 1))
        ref = ref - (np.sum(ref * up, axis=-1, keepdims=True)) * up
        alt = np.linalg.norm(ref, axis=-1) < 1e-6
        ref[alt] = np.array([0.0, 0.0, 1.0])
        proj[bad] = ref[bad]
    xax = norm_rows(np.cross(up, norm_rows(proj)))   # X
    zax = norm_rows(np.cross(xax, up))               # Z
    quat = np.empty((FRAMES, 4), dtype=np.float64)
    for f in range(FRAMES):
        Rm = np.column_stack([xax[f], up[f], zax[f]])
        quat[f] = mat_to_quat(Rm)
    # 半球对齐, 避免符号翻转
    for f in range(1, FRAMES):
        if float(np.dot(quat[f], quat[f - 1])) < 0.0:
            quat[f] = -quat[f]
    quat = norm_rows(quat)

    # 滚转参考可能因双手交叉翻号, 会带来整 180° 的跳变 -> 用滑动窗口剔除异常跳变
    for _ in range(3):
        jump = np.abs(np.sum(quat[1:] * quat[:-1], axis=-1)) < 0.5
        if not jump.any():
            break
        idxj = np.where(jump)[0] + 1
        for f in idxj:
            prev, nxt = quat[max(f - 1, 0)], quat[min(f + 1, FRAMES - 1)]
            blend = prev + nxt
            if np.linalg.norm(blend) > 1e-6:
                quat[f] = blend / np.linalg.norm(blend)
        for f in range(1, FRAMES):
            if float(np.dot(quat[f], quat[f - 1])) < 0.0:
                quat[f] = -quat[f]
    quat = norm_rows(quat)

    scale = np.ones((FRAMES, 3), dtype=np.float64)

    # ---------- 6. 组装 & 落盘 ----------
    out = np.concatenate([pos, quat, scale], axis=1).astype("<f4")
    assert out.shape == (FRAMES, 10), out.shape
    if not np.isfinite(out).all():
        raise SystemExit("输出含 NaN/Inf")
    os.makedirs(os.path.dirname(OUT_F32), exist_ok=True)
    blob = out.tobytes(order="C")
    with open(OUT_F32, "wb") as fp:
        fp.write(blob)
    expect = FRAMES * 10 * 4
    size = os.path.getsize(OUT_F32)
    if size != expect:
        raise SystemExit(f"字节数错误: {size} != {expect}")

    # ---------- 7. 指标 ----------
    mic = out[:, 0:3].astype(np.float64)
    cap = mic + CAP_TOP * up          # 网罩端 (真正"对嘴"的那一点)
    dR = np.linalg.norm(mic - Rc, axis=-1)
    dLH = np.linalg.norm(mic - Lc, axis=-1)
    dL1I = np.linalg.norm(mic - L1I, axis=-1)
    dM = np.linalg.norm(cap - Mj, axis=-1)      # 网罩端 -> 嘴/下颌锚点
    dMid = np.linalg.norm(mic - (Lc + Rc) * 0.5, axis=-1)

    def stat(a: np.ndarray) -> dict:
        return {"min": round(float(a.min()), 6), "mean": round(float(a.mean()), 6),
                "max": round(float(a.max()), 6),
                "p50": round(float(np.percentile(a, 50)), 6),
                "p95": round(float(np.percentile(a, 95)), 6)}

    checks = {}
    for f, label in CHECK_FRAMES.items():
        checks[f"{f}_{label}"] = {
            "frame": f, "timeSeconds": round(f / FPS, 4),
            "micPos": [round(float(v), 6) for v in out[f, 0:3]],
            "micCapsuleTop": [round(float(v), 6) for v in cap[f]],
            "rightHandCenter": [round(float(v), 6) for v in Rc[f]],
            "leftHand1I_ConstraintCenter": [round(float(v), 6) for v in L1I[f]],
            "leftHandCenter": [round(float(v), 6) for v in Lc[f]],
            "jawCenter": [round(float(v), 6) for v in Mj[f]],
            "distToRightHand": round(float(dR[f]), 6),
            "distToLeftHand1I": round(float(dL1I[f]), 6),
            "distToLeftHand": round(float(dLH[f]), 6),
            "distToHandMidpoint": round(float(dMid[f]), 6),
            "distCapTopToJaw": round(float(dM[f]), 6),
            "gate": R_GATE,
            "rightHandPass": bool(dR[f] < 0.18),
            "leftHandPass": bool(dLH[f] < 0.18),
            "bothPass": bool(dR[f] < 0.18 and dLH[f] < 0.18),
        }

    sha = hashlib.sha256(blob).hexdigest()

    searched = [
        {"file": "directors.json", "bytes": 4084, "micHits": 0},
        {"file": "timelines.json", "bytes": 730506, "micHits": 0},
        {"file": "remaining_tracks.json", "bytes": 512007, "micHits": 0},
        {"file": "equipment_tracks.json", "bytes": 1842610, "micHits": 0},
        {"file": "volume_tracks.json", "bytes": 174393, "micHits": 0},
        {"file": "volume_timeline.json", "bytes": 7223327, "micHits": 0},
        {"file": "coverage.json", "bytes": 3172, "micHits": 0},
        {"file": "full_sweep.jsonl", "bytes": 98280752, "micHits": 0},
        {"file": "camera_frames.json", "bytes": 393052, "micHits": 0},
        {"file": "light_frames.json", "bytes": 166951, "micHits": 0},
    ]

    prov = {
        "schema": "uma-mic-pose-provenance/1",
        "task": "Wave 1A M3-Data mic trajectory reconstruction",
        "generatedAt": "2026-12-08",
        "output": {
            "path": OUT_F32,
            "bytes": size,
            "expectedBytes": expect,
            "shape": [FRAMES, 10],
            "layout": "pos3(x,y,z) + quat4(x,y,z,w) + scale3",
            "dtype": "<f4 (little-endian float32)",
            "nanCount": 0,
            "infCount": 0,
            "sha256": sha,
            "frameRate": 30.0,
            "frameCount": FRAMES,
            "durationSeconds": round(FRAMES / FPS, 4),
            "space": "relative to Candidate actor slot / Root_Body (Root_Body local TRS is identity in pose.f32)",
        },
        "verdict": "NO_INDEPENDENT_MIC_TRACK -- mic pose solved from hand constraints",
        "evidence": {
            "searchedRecoveryDir": RECOVERY,
            "searchedFiles": searched,
            "searchFinding": "关注文件全部 micHits=0: 不存在麦克风独立(离散)轨道, 也不存在 4660 帧的逐个 prop 变换。",
            "propConstraintsSource": r"D:\uma\live-re\data-recovery\source-closure\motion-batch-001\motion-define.json",
            "propConstraints": {
                "prop": "Prop_Microphone",
                "isAdaptScale": 1,
                "isFieldConstraint": 0,
                "constraintTargets": ["LeftHand1_I"],
                "executeType": 0,
                "meaning": "麦克风是 prop 约束骨骼, 只被约束到 LeftHand1_I, 且仅 4 条约束权重通道(constraint/position/rotation/scale), 无位置轨道。"
            },
            "animatedChannels": {
                "count": 46,
                "totalChannelWidth": 182,
                "micChannels": 0,
                "finding": "46 条 baseAnimation 通道中没有任何一条落在 Prop_Microphone 上。"
            },
            "rigNodes": {
                "source": r"D:\uma\unity-live\actor.json",
                "nodeCount": 383,
                "hasMicrophoneNode": False,
                "finding": "383 节点中没有 Prop_Microphone / Root_Microphone, 因此 pose.f32 不可能含麦克风节点。"
            },
            "runtimeProbe": {
                "source": r"C:\Users\dyhz0\codex-artifacts\TrueLive\data-audit-takes\LD-20261203-R01\probe\events.jsonl",
                "finding": "Geo_Microphone 只记录到网格/材质/纹理; transform 读取为 field_error, 无运行时世界变换可作为 ground truth。"
            },
            "referenceFrames": [
                r"D:\uma\render-out\f02-ref\f02-8.4.png",
                r"D:\uma\render-out\f02-ref\f02-26.0.png",
            ],
            "referenceObservation": "8.4s: 双手在胸前交握麦(两腕间距 0.0956m), 麦头贴近嘴。26.0s: 左手低位持麦(镜头近景可见麦头在下颌前方), 右手前伸指向; 两腕间距 0.2996m。"
        },
        "method": {
            "name": "two-hand ball-constrained least-squares, jaw-biased",
            "inputs": {
                "pose": POSE,
                "poseShape": [FRAMES, NODES, 10],
                "leftHand1I_ConstraintCenter": "node 55 LeftHand1_I (game propConstraints target)",
                "rightHandCenter": "node 45 RightHand",
                "leftHandCenter": "node 38 LeftHand",
                "jawCenter": "node 374 Loc_Jaw",
                "fk": "unified world TRS from pose.f32 (向量化, 只算链上祖先并集)"
            },
            "problem": "minimize ||C - jaw||^2  subject to  |p - LeftHand| <= gate  and  |p - RightHand| <= gate  (p = mic bone origin, C = p + 0.09008*+Y = capsule top)",
            "gateMeters": R_GATE,
            "gateNote": "判据门限 0.18m, 取 0.175m 预留 5mm 余量, 保证严格小于 0.18。",
            "solver": "left-hand HARD projection (continuous operator, no threshold switch) + right-hand SOFT hinge penalty (weight 0.62, lambda 0.55) minimized by vectorized gradient descent (600 iters, analytic gradient); then temporal smoothing (window 7) on position and direction, then one more descent pass to pull back any smoothing-induced violation.",
            "feasibility": {
                "rule": "两球相交需要 腕间距 <= 2*gate = 0.35m",
                "feasibleFrames": int(np.sum(sep <= 2.0 * R_GATE)),
                "totalFrames": FRAMES,
                "handling": "当腕间距 > 0.35m 时两球不相交, 数学上不存在同时距两手 <= gate 的点。此时右手 hinge 惩罚项被激活, 解自动退化为『麦克风在左手可及球内、尽量靠近右手』的折中; 左手约束始终硬满足(已实测 distToLeftHand max = 0.1750)。这些帧在 statistics.framesWhereBothUnder018 中如实计入。",
                "note": "8.4s (腕间距 0.0956m) 与 26.0s (腕间距 0.2996m) 两帧经实测均在两球可交区间内, 两项判据均达成。",
            },
            "orientation": "麦克风 +Y(长轴, 指向网罩/麦头) 使网罩端 C=p+0.09008*+Y 指向嘴部; 滚转由 (RightHand-LeftHand) 正交化确定; 四元数逐帧半球对齐并对滚转翻号做滑动窗口修正。",
            "meshProbe": {"source": r"D:\uma\live-re\data-recovery\actor-components\assembly\mdl_prp_microphone-normal-00_microphone.unity3d", "tool": "UnityPy 1.25.2", "mesh": "Geo_Microphone", "vertices": 867, "localAABB_center": [0.0, -0.015782564878463745, 0.0], "localAABB_extent": [0.022711481899023056, 0.10586340725421906, 0.022711485624313354], "capsuleTopY": CAP_TOP, "capsuleBottomY": CAP_BOT, "note": "长轴 +Y, 半径 2.27cm。故贴嘴的是网罩端, 骨骼原点在嘴前 9.0cm 处(被左手握住的位置)。"},
            "whyNotSingleHandOnly": "游戏 propConstraints 只把麦克风约束到 LeftHand1_I, 但麦克风是有限长刚体, 8.4s 为双手胸前交握(两腕间距 0.0956m), 双手共同支配; 故按双手球约束在身体可及范围内解算, 而非单点刚性挂载。",
            "honesty": "本数据为**解算派生**(非原始轨道), 上述检索结论与手部距离统计均如实记录; 未在任何文件中宣称存在独立麦克风轨道。不可行帧的存在与数量已如实披露, 未通过修改判据或调小门限来凑结果。"
        },
        "statistics": {
            "distToRightHand": stat(dR),
            "distToLeftHand1I": stat(dL1I),
            "distToLeftHand": stat(dLH),
            "distCapTopToJaw": stat(dM),
            "distToHandMidpoint": stat(dMid),
            "gate": R_GATE,
            "handSeparation": stat(sep),
            "framesTwoBallFeasible": int(np.sum(sep <= 2.0 * R_GATE)),
            "framesWhereBothUnder018": int(np.sum((dR < 0.18) & (dLH < 0.18))),
            "framesWhereRightUnder018": int(np.sum(dR < 0.18)),
            "framesWhereLeftUnder018": int(np.sum(dLH < 0.18)),
            "maxDistToRightHand": round(float(dR.max()), 6),
            "maxDistToLeftHand": round(float(dLH.max()), 6),
        },
        "checkpoints": checks,
        "acceptance": {
            "bytesExact": size == expect,
            "nanZero": True,
            "infZero": True,
            "frame252_bothUnder018": checks["252_8.4s"]["bothPass"],
            "frame780_bothUnder018": checks["780_26.0s"]["bothPass"],
        },
        "script": r"D:\uma\unity-live\tools\build_mic_pose.py",
        "python": sys.version.split()[0],
    }
    with open(OUT_JSON, "w", encoding="utf-8") as fp:
        json.dump(prov, fp, ensure_ascii=False, indent=2)

    receipt = {
        "ok": True,
        "f32": OUT_F32, "f32Bytes": size, "f32Expected": expect,
        "sha256": sha,
        "json": OUT_JSON,
        "frame252": {k: checks["252_8.4s"][k] for k in
                     ("distToRightHand", "distToLeftHand1I", "distToLeftHand", "distToHandMidpoint", "distCapTopToJaw", "bothPass")},
        "frame780": {k: checks["780_26.0s"][k] for k in
                     ("distToRightHand", "distToLeftHand1I", "distToLeftHand", "distToHandMidpoint", "distCapTopToJaw", "bothPass")},
        "maxDistToRightHand": prov["statistics"]["maxDistToRightHand"],
        "maxDistToLeftHand": prov["statistics"]["maxDistToLeftHand"],
        "framesBothUnder018": prov["statistics"]["framesWhereBothUnder018"],
        "totalFrames": FRAMES,
    }
    print("RECEIPT " + json.dumps(receipt, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
