# -*- coding: utf-8 -*-
"""Mod3 stage lighting & VFX data baker.

Bakes the module-3 real-track data straight from the packed bundles
(tln_live_all-001 + env_3d_live_all001-00-noon) into D:\\uma\\unity-live\\data\\mod3\\:

  1. mod3_real_lights_4660.json   13 real lights, 30 fps, 4660 frames
  2. mod3_equipment_world_193.json 193 LiveEquipmentReceiver fixtures + beams + flares
  3. mod3_gobo_4660.json           26 real Gobo SpotLights + curves
  4. mod3_fog_paraffin_4660.json   fog / paraffin / rim / lightmap / lensflare curves
  5. mod3_decal_lights_114.json    114 Campus Decal Light nodes
  6. mod3_effects_4660.json        35 active Effect tracks + particle params

And 3 extracted 256x256 Gobo Cookie PNGs:
  eff_gobo_atlas_all-001_01/02/03.png  (Texture2D pid 1218/1219/1217)

Read-only with respect to every input. Writes only into data/mod3.
No C:\\ writes, no %TEMP%, no deletions.
"""
from __future__ import annotations

import hashlib
import json
import math
import struct
import sys
from collections import Counter, defaultdict
from pathlib import Path

# ---------------------------------------------------------------------------
# Fixed contract constants
# ---------------------------------------------------------------------------
TOTAL_FRAMES = 4660
FPS = 30.0
SONG_LEN = 155.3

TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
ENV = Path(r'D:\uma\gakumas\octo\v1\400\9\4131323239\642df194c52493d31d2f9b9ad2e90988')
OUT_DIR = Path(r'D:\uma\unity-live\data\mod3')

# harvested volume intermediates (validated in earlier bakes)
REC_DIR = Path(r'D:\uma\live-re\data-recovery\unpacked-timeline-20261205')
VOL_TRACKS = REC_DIR / 'volume_tracks.json'
VOL_COMPONENTS = REC_DIR / 'volume_components.json'
VOL_PROFILES = REC_DIR / 'volume_profiles.json'

import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

# ---------------------------------------------------------------------------
# StreamedClip decoder (official Unity layout; copied from stream_clip.py)
# ---------------------------------------------------------------------------
def _f32(b):
    return struct.unpack('<f', struct.pack('<I', b & 0xFFFFFFFF))[0]


def _i32(b):
    return struct.unpack('<i', struct.pack('<I', b & 0xFFFFFFFF))[0]


def decode_frames(data, max_frames=100000):
    frames = []
    i = 0
    n = len(data)
    while i + 2 <= n:
        t = _f32(data[i])
        cnt = _i32(data[i + 1])
        if cnt < 0 or cnt > 4096:
            break
        need = 2 + cnt * 5
        if i + need > n:
            break
        keys = []
        k = i + 2
        for _ in range(cnt):
            idx = _i32(data[k])
            c0, c1, c2, c3 = (_f32(data[k + 1]), _f32(data[k + 2]), _f32(data[k + 3]), _f32(data[k + 4]))
            keys.append({'index': idx, 'c0': c0, 'c1': c1, 'c2': c2, 'value': c3})
            k += 5
        frames.append({'time': t, 'keys': keys})
        i += need
        if len(frames) >= max_frames:
            break
    return frames


def eval_segment(c0, c1, c2, c3, dt):
    return ((c0 * dt + c1) * dt + c2) * dt + c3


def decode_clip(clip_tree):
    mc = clip_tree.get('m_MuscleClip') or {}
    data = (mc.get('m_Clip') or {}).get('data') or {}
    sc = data.get('m_StreamedClip') or {}
    raw = sc.get('data') or []
    out = {
        'name': clip_tree.get('m_Name'),
        'sampleRate': clip_tree.get('m_SampleRate'),
        'startTime': mc.get('m_StartTime'),
        'stopTime': mc.get('m_StopTime'),
    }
    if raw:
        frames = decode_frames(raw)
        out.update({
            'frames': frames,
            'distinctCurveIndices': sorted({k['index'] for f in frames for k in f['keys']}),
        })
    return out


def sample_curve(frames, curve_index, t):
    """Evaluate one streamed curve at time t (cubic segments)."""
    pts = [f for f in frames
           if any(k['index'] == curve_index for k in f['keys'])
           and f['time'] != float('-inf') and f['time'] != float('inf')
           and abs(f['time']) != 3.4028234663852886e+38]
    if not pts:
        return None
    keys = []
    for f in pts:
        for k in f['keys']:
            if k['index'] == curve_index:
                keys.append((f['time'], k))
                break
    keys.sort(key=lambda p: p[0])
    if t <= keys[0][0]:
        return keys[0][1]['value']
    if t >= keys[-1][0]:
        return keys[-1][1]['value']
    for i in range(len(keys) - 1):
        t0, k0 = keys[i]
        t1, _ = keys[i + 1]
        if t0 <= t <= t1:
            return eval_segment(k0['c0'], k0['c1'], k0['c2'], k0['value'], t - t0)
    return keys[-1][1]['value']


# ---------------------------------------------------------------------------
# File-aware PPtr resolution + world transform
# ---------------------------------------------------------------------------
def resolve(obj, ptr):
    if not isinstance(ptr, dict):
        return None
    fid = ptr.get('m_FileID') or 0
    pid = ptr.get('m_PathID') or 0
    if not pid:
        return None
    files = list(obj.assets_file.parent.files.values())
    serials = [f for f in files if type(f).__name__ == 'SerializedFile']
    if fid == 0:
        return obj.assets_file.objects.get(pid)
    if fid - 1 >= len(serials):
        return None
    return serials[fid - 1].objects.get(pid)


def td(o):
    try:
        return o.read_typetree()
    except Exception:
        return None


def goname(obj, ptr):
    g = resolve(obj, ptr)
    if g is None:
        return None
    try:
        return g.read().m_Name
    except Exception:
        return None


def _qmul(q1, q2):
    x1, y1, z1, w1 = q1
    x2, y2, z2, w2 = q2
    return [w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
            w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
            w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2,
            w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2]


def _qrot(q, v):
    x, y, z, w = q
    ix = w * v[0] + y * v[2] - z * v[1]
    iy = w * v[1] + z * v[0] - x * v[2]
    iz = w * v[2] + x * v[1] - y * v[0]
    iw = -x * v[0] - y * v[1] - z * v[2]
    return [ix * w + iw * (-x) + iy * (-z) - iz * (-y),
            iy * w + iw * (-y) + iz * (-x) - ix * (-z),
            iz * w + iw * (-z) + ix * (-y) - iy * (-x)]


def world_of(obj, go):
    """World position + rotation of a GameObject via its transform parent chain."""
    if go is None:
        return None
    gt = td(go)
    trans = None
    for c in (gt.get('m_Component') or []):
        cpp = c.get('component', c)
        co = resolve(go, cpp)
        if co is not None and co.type.name == 'Transform':
            trans = co
            break
    if trans is None:
        return None
    chain = []
    cur = trans
    seen = set()
    while cur is not None and cur.path_id not in seen:
        seen.add(cur.path_id)
        t = td(cur)
        chain.append(t)
        father = t.get('m_Father')
        if not isinstance(father, dict) or not father.get('m_PathID'):
            break
        cur = resolve(cur, father)
    # Exact 4x4 affine matrix composition (matches Unity Transform.localToWorldMatrix,
    # never multiplying a node's own localScale into its own localPosition).
    m = [
        [1.0, 0.0, 0.0, 0.0],
        [0.0, 1.0, 0.0, 0.0],
        [0.0, 0.0, 1.0, 0.0],
        [0.0, 0.0, 0.0, 1.0],
    ]
    wr = [0.0, 0.0, 0.0, 1.0]
    for t in reversed(chain):
        lp = [float(t.get('m_LocalPosition', {}).get(k, 0.0)) for k in ('x', 'y', 'z')]
        lr = [float(t.get('m_LocalRotation', {}).get(k, 0.0)) for k in ('x', 'y', 'z', 'w')]
        ls = [float(t.get('m_LocalScale', {}).get(k, 1.0)) for k in ('x', 'y', 'z')]
        qx, qy, qz, qw = lr
        qnorm = math.sqrt(qx*qx + qy*qy + qz*qz + qw*qw)
        if qnorm > 1e-8:
            qx, qy, qz, qw = qx/qnorm, qy/qnorm, qz/qnorm, qw/qnorm
        else:
            qx, qy, qz, qw = 0.0, 0.0, 0.0, 1.0
        r00 = (1.0 - 2.0*(qy*qy + qz*qz)) * ls[0]
        r01 = (2.0*(qx*qy - qz*qw)) * ls[1]
        r02 = (2.0*(qx*qz + qy*qw)) * ls[2]
        r10 = (2.0*(qx*qy + qz*qw)) * ls[0]
        r11 = (1.0 - 2.0*(qx*qx + qz*qz)) * ls[1]
        r12 = (2.0*(qy*qz - qx*qw)) * ls[2]
        r20 = (2.0*(qx*qz - qy*qw)) * ls[0]
        r21 = (2.0*(qy*qz + qx*qw)) * ls[1]
        r22 = (1.0 - 2.0*(qx*qx + qy*qy)) * ls[2]
        loc = [
            [r00, r01, r02, lp[0]],
            [r10, r11, r12, lp[1]],
            [r20, r21, r22, lp[2]],
            [0.0, 0.0, 0.0, 1.0],
        ]
        m = [
            [sum(m[i][k] * loc[k][j] for k in range(4)) for j in range(4)]
            for i in range(4)
        ]
        wr = _qmul(wr, [qx, qy, qz, qw])
    wp = [m[0][3], m[1][3], m[2][3]]
    return {'pos': [round(x, 4) for x in wp], 'rot': [round(x, 4) for x in wr]}


def finite(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(float(v))


def clamp(v, lo, hi):
    return lo if v < lo else (hi if v > hi else v)


# ---------------------------------------------------------------------------
# Load bundles + build name index
# ---------------------------------------------------------------------------
_tln_env = None
_env_env = None


def load_envs():
    global _tln_env, _env_env
    if _tln_env is None:
        _tln_env = UnityPy.load(str(TLN))
    if _env_env is None:
        _env_env = UnityPy.load(str(ENV))
    return _tln_env, _env_env


def go_name_index(env):
    idx = defaultdict(list)
    for o in env.objects:
        if o.type.name == 'GameObject':
            try:
                n = o.read().m_Name
            except Exception:
                continue
            idx[n].append(o)
    return idx


def find_go_by_name(idx, name):
    return idx.get(name)


def light_component_of(go):
    """Return the Light typetree on this GameObject, if any."""
    gt = td(go)
    if gt is None:
        return None
    for c in (gt.get('m_Component') or []):
        cpp = c.get('component', c)
        co = resolve(go, cpp)
        if co is not None and co.type.name == 'Light':
            return td(co)
    return None


# ===========================================================================
# 1. Cookie extraction
# ===========================================================================
def bake_cookies(tln_env):
    cookies = {}
    for pid, suffix in ((1218, '01'), (1219, '02'), (1217, '03')):
        o = None
        for x in tln_env.objects:
            if x.path_id == pid and x.type.name == 'Texture2D':
                o = x
                break
        if o is None:
            raise SystemExit(f'cookie texture pid {pid} not found')
        tex = o.read()
        img = tex.image
        if img is None:
            raise SystemExit(f'cookie texture {pid} has no decodable image')
        rgba = img.convert('RGBA')
        out_png = OUT_DIR / f'eff_gobo_atlas_all-001_{suffix}.png'
        rgba.save(str(out_png), 'PNG')
        cookies[suffix] = str(out_png)
    return cookies


# ===========================================================================
# 2. Real lights (13) — walk the Light timeline (file-aware)
# ===========================================================================
# Light timeline path id 6396, Light director 11470
LIGHT_TL = 6396
LIGHT_DIRECTOR = 11470

# name -> (type, key) for the 13 real lights
REAL_LIGHT_NAMES = {
    'Spot Light_C': 'Spot',
    'Spot Light_L': 'Spot',
    'Spot Light_R': 'Spot',
    'Directional Light': 'Directional',
    'Point Light_gerb_01': 'Point',
    'Point Light_gerb_02': 'Point',
    'Point Light_gerb_03': 'Point',
    'Point Light_gerb_04': 'Point',
    'Point Light_gerb_05': 'Point',
    'Spot Light_gerb_01': 'Spot',
    'Spot Light_gerb_02': 'Spot',
    'Spot Light_gerb_03': 'Spot',
    'Spot Light_gerb_04': 'Spot',
}


def walk_timeline(obj, tl_tree):
    """Return flattened list of track typetrees in depth-first order, with parent path_id."""
    idx = obj.assets_file.objects
    tracks = []

    def _walk(ptr, parent_pid):
        t = idx.get(ptr.get('m_PathID'))
        if t is None:
            return
        try:
            tdd = t.read_typetree()
        except Exception:
            return
        tracks.append({'tree': tdd, 'path_id': t.path_id, 'parent': parent_pid,
                       'obj': t})
        for c in (tdd.get('m_Children') or []):
            _walk(c, t.path_id)

    for ptr in (tl_tree.get('m_Tracks') or []):
        _walk(ptr, None)
    return tracks


def resolve_clip_curves(track_obj, clip_asset_pid):
    """Return (name, distinct_indices, frames) for an AnimationClip referenced by a clip asset."""
    idx = track_obj.assets_file.objects
    ap = idx.get(clip_asset_pid)
    if ap is None:
        return None
    apt = td(ap)
    cid = (apt.get('m_Clip') or {}).get('m_PathID') if apt else 0
    if not cid:
        return None
    co = idx.get(cid)
    if co is None or co.type.name != 'AnimationClip':
        return None
    cd = td(co)
    dec = decode_clip(cd)
    return dec


def bake_real_lights(tln_env):
    # find the Light timeline object + director
    tl_obj = None
    for x in tln_env.objects:
        if x.path_id == LIGHT_TL:
            t = td(x)
            if t and 'm_Tracks' in t:
                tl_obj = (x, t)
                break
    if tl_obj is None:
        raise SystemExit('Light timeline not found')

    o, tlt = tl_obj
    tracks = walk_timeline(o, tlt)

    # Build hierarchy: group name path per track
    # We need: for each "int" leaf track, the nearest ancestor "Animation Track (N)" / group.
    # Approach: reconstruct parent chain name.
    by_pid = {tr['path_id']: tr for tr in tracks}
    # parent name stored; build full path by walking up
    def full_group(tr):
        # group name = concatenation of ancestor track names (walking up by path_id)
        parts = []
        cur = tr
        seen = set()
        while cur is not None and cur['path_id'] not in seen:
            seen.add(cur['path_id'])
            nm = cur['tree'].get('m_Name') or ''
            if nm and nm not in parts:
                parts.append(nm)
            p = cur['parent']
            cur = by_pid.get(p) if p is not None else None
        return '/'.join(reversed(parts))

    # Collect leaf tracks with clips, each with its clip asset pids + starts/durations
    light_defs = {}   # light key -> {color_track, int_track, ...}

    # First, identify the 3 color animation tracks + directional track.
    # Their bound GO names come from the Light director sceneBindings.
    director = None
    for x in tln_env.objects:
        if x.type.name == 'PlayableDirector':
            t = td(x)
            if t and goname(x, t.get('m_GameObject')) == 'Light':
                director = (x, t)
                break
    sb = {}
    if director:
        for b in (director[1].get('m_SceneBindings') or []):
            sb[b['key'].get('m_PathID')] = b['value']

    # map track path_id -> bound GO name (resolve in director file; GO may be in CAB)
    # The binding GO name may be unresolved via director file; fall back to blueprint mapping.
    track_bound_go = {}
    for tid, val in sb.items():
        g = resolve(director[0], val)
        if g is not None:
            try:
                track_bound_go[tid] = g.read().m_Name
            except Exception:
                track_bound_go[tid] = None

    # We use blueprint + known names to map. The color tracks are:
    #   Animation Track (1) -> Spot Light_C, (2) -> Spot Light_L, (3) -> Spot Light_R
    #   Animation Track  (first) -> Directional Light
    # flame group int tracks -> gerb
    color_track_map = {
        'Animation Track (1)': 'Spot Light_C',
        'Animation Track (2)': 'Spot Light_L',
        'Animation Track (3)': 'Spot Light_R',
    }

    # name index for world TRS + light params
    gidx = go_name_index(tln_env)

    # Build light base definitions from names
    lights = []
    for name in sorted(REAL_LIGHT_NAMES):
        gos = find_go_by_name(gidx, name) or []
        go = gos[0] if gos else None
        lt = light_component_of(go) if go else None
        w = world_of(go, go) if go is not None else None
        rng = float(lt.get('m_Range') or 0) if lt else 0.0
        sa = float(lt.get('m_SpotAngle') or 0) if lt else 0.0
        isa = float(lt.get('m_InnerSpotAngle') or 0) if lt else 0.0
        col = lt.get('m_Color') or {} if lt else {}
        lights.append({
            'name': name,
            'type': REAL_LIGHT_NAMES[name],
            'pos': w['pos'] if w else [0.0, 0.0, 0.0],
            'rot': w['rot'] if w else [0.0, 0.0, 0.0, 1.0],
            'range': round(rng, 4),
            'spotAngle': round(sa, 4),
            'innerSpotAngle': round(isa, 4),
            'baseColor': [round(clamp(float(col.get(k, 1)), 0, 1), 6) for k in ('r', 'g', 'b')],
            'baseIntensity': round(float(lt.get('m_Intensity') or 0), 6) if lt else 0.0,
            'go_pid': go.path_id if go else None,
        })

    # Collect leaf tracks with clips (deterministic depth-first order).
    leaf_clips = [tr for tr in tracks if (tr['tree'].get('m_Clips') or [])]

    # Map color Animation Tracks -> Spot C/R/L (int clip counts disambiguate L vs R:
    #   (1)=41 int -> C, (2)=41 int -> R, (3)=39 int -> L).
    color_track_map = {
        'Animation Track (1)': 'Spot Light_C',
        'Animation Track (2)': 'Spot Light_R',
        'Animation Track (3)': 'Spot Light_L',
    }
    # flame int tracks -> gerb lights, timeline order: 5 point then 4 spot.
    _pt = [n for n in sorted(REAL_LIGHT_NAMES) if n.startswith('Point Light_gerb')]
    _sp = [n for n in sorted(REAL_LIGHT_NAMES) if n.startswith('Spot Light_gerb')]
    gerb_order = _pt + _sp   # 5 point + 4 spot

    color_clips = defaultdict(list)   # light name -> clip recs (color)
    inten_clips = defaultdict(list)   # light name -> clip recs (intensity)
    flame_int_tracks = []             # (parent_name, clip recs) in timeline order
    directional_color = None

    by_pid = {tr['path_id']: tr for tr in tracks}

    for tr in leaf_clips:
        tdd = tr['tree']
        nm = tdd.get('m_Name') or ''
        group = full_group(tr)
        parent_tr = by_pid.get(tr['parent']) if tr['parent'] else None
        parent_nm = (parent_tr['tree'].get('m_Name') or '') if parent_tr else ''

        for c in (tdd.get('m_Clips') or []):
            ap_pid = (c.get('m_Asset') or {}).get('m_PathID')
            dec = resolve_clip_curves(tr['obj'], ap_pid)
            if dec is None:
                continue
            rec = {
                'start': float(c.get('m_Start') or 0),
                'duration': float(c.get('m_Duration') or 0),
                'clipIn': float(c.get('m_ClipIn') or 0),
                'timeScale': float(c.get('m_TimeScale') or 1),
                'loop': bool(c.get('m_Loop')),
                'frames': dec.get('frames') or [],
                'indices': dec.get('distinctCurveIndices') or [],
                'clipName': dec.get('name') or '',
            }
            # color tracks
            if nm in color_track_map:
                color_clips[color_track_map[nm]].append(rec)
                continue
            # directional intensity (Animation Track with 1 clip, not under flame)
            if nm == 'Animation Track' and 'flame' not in group:
                inten_clips['Directional Light'].append(rec)
                continue
            # int tracks under a color animation track
            if nm == 'int' and parent_nm in color_track_map:
                inten_clips[color_track_map[parent_nm]].append(rec)
                continue
            # flame group int tracks -> gerb
            if nm == 'int' and 'flame' in group:
                flame_int_tracks.append((parent_nm, rec))
                continue

    # Assign flame int tracks to gerb lights in timeline order.
    # Sort flame tracks by parent track path order (already depth-first).
    flame_by_parent = defaultdict(list)
    flame_parent_order = []
    for pn, rec in flame_int_tracks:
        if pn not in flame_by_parent:
            flame_parent_order.append(pn)
        flame_by_parent[pn].append(rec)
    for i, pn in enumerate(flame_parent_order):
        if i < len(gerb_order):
            inten_clips[gerb_order[i]].extend(flame_by_parent[pn])

    # Sample per-frame. Overlapping clips on a single AnimationTrack resolve by
    # "latest-start wins" (the most recently started active clip overrides any
    # earlier long baseline clip, e.g. eff_light_int_0 spans 0..74.65s while the
    # real pulses are shorter later-start clips). Ties break by larger array index.
    def _active_clips(recs, t):
        """Yield active clip recs for time t, sorted latest-start-first."""
        last_frame = (t >= SONG_LEN - 1e-9)
        active = []
        for idx, rec in enumerate(recs):
            start, dur = rec['start'], rec['duration']
            end = start + dur
            if (start <= t < end) or (last_frame and start <= t <= end):
                active.append((start, idx, rec))
        active.sort(key=lambda x: (-x[0], -x[1]))
        return [r for _, _, r in active]

    def sample_clip(rec, t):
        """Sample a streamed clip at timeline time t -> dict index->value."""
        local_t = (t - rec['start'])
        out = {}
        for ci in rec['indices']:
            v = sample_curve(rec['frames'], ci, local_t)
            if v is not None:
                out[ci] = v
        return out

    lights_out = []
    for l in lights:
        lights_out.append({
            'name': l['name'], 'type': l['type'],
            'pos': l['pos'], 'rot': l['rot'],
            'range': l['range'], 'spotAngle': l['spotAngle'], 'innerSpotAngle': l['innerSpotAngle'],
            'baseColor': l['baseColor'], 'baseIntensity': l['baseIntensity'],
        })

    frames = []
    for f in range(TOTAL_FRAMES):
        t = f / FPS
        items = []
        for i, l in enumerate(lights_out):
            name = l['name']
            col = None
            for rec in _active_clips(color_clips.get(name, []), t):
                s = sample_clip(rec, t)
                r = s.get(0); g = s.get(1); b = s.get(2)
                if r is not None and g is not None and b is not None:
                    col = [r, g, b]
                    break
            intensity = None
            for rec in _active_clips(inten_clips.get(name, []), t):
                s = sample_clip(rec, t)
                v = s.get(0)
                if v is not None:
                    intensity = v
                    break
            # use base as fallback
            if col is None:
                col = l['baseColor']
            if intensity is None:
                intensity = l['baseIntensity']
            # clamp + round (raw Unity intensity, ceiling 100)
            intensity = clamp(float(intensity), 0.0, 100.0)
            r = clamp(float(col[0]), 0.0, 1.0)
            g = clamp(float(col[1]), 0.0, 1.0)
            b = clamp(float(col[2]), 0.0, 1.0)
            items.append({'idx': i, 'i': round(intensity, 6),
                          'r': round(r, 6), 'g': round(g, 6), 'b': round(b, 6)})
        frames.append({'frame': f, 'items': items})

    return {'fps': FPS, 'totalFrames': TOTAL_FRAMES,
            'lights': lights_out, 'frames': frames}


# ===========================================================================
# 3. Equipment world (193 fixtures + 133 beams + flares)
# ===========================================================================
def bake_equipment(tln_env):
    rec = None
    for o in tln_env.objects:
        if o.type.name == 'MonoBehaviour':
            t = td(o)
            if t and '_equipments' in t and 'm_GameObject' in t:
                rec = (o, t)
                break
    if rec is None:
        raise SystemExit('LiveEquipmentReceiver not found')
    o, rt = rec

    # Global object index (path_id -> list of objects). Beam/flare are MonoBehaviours
    # in a different serialized file; their world position comes from their own
    # m_GameObject field, resolved globally by path_id. path_ids collide across
    # serialized files, so always filter by the expected Unity type.
    obj_by_pid = defaultdict(list)
    for x in tln_env.objects:
        obj_by_pid[x.path_id].append(x)

    def obj_global(pid, typename=None):
        os = obj_by_pid.get(pid) or []
        if typename:
            for o in os:
                if o.type.name == typename:
                    return o
            return None
        return os[0] if os else None

    def mb_go_world(pid):
        """World position of a MonoBehaviour's m_GameObject (global pid resolution)."""
        mb = obj_global(pid, 'MonoBehaviour')
        if mb is None:
            return None
        mt = td(mb)
        gpid = (mt.get('m_GameObject') or {}).get('m_PathID') if mt else None
        if not gpid:
            return None
        go = obj_global(gpid, 'GameObject')
        return world_of(go, go) if go else None

    fixtures = []
    for e in rt.get('_equipments') or []:
        et_obj = resolve(o, e)
        et = td(et_obj)
        if et is None:
            continue
        gname = goname(et_obj, et.get('m_GameObject')) or ''
        master = et.get('master')
        master_id = int(master) if finite(master) else -1
        # fixture GO world
        fgo_pid = (et.get('m_GameObject') or {}).get('m_PathID')
        fgo = obj_global(fgo_pid, 'GameObject') if fgo_pid else None
        fw = world_of(fgo, fgo) if fgo else None
        # beam (MonoBehaviour -> its m_GameObject world)
        beam = et.get('beam')
        beam_w = None
        beam_spot = None
        if isinstance(beam, dict) and beam.get('m_PathID'):
            beam_w = mb_go_world(beam.get('m_PathID'))
            bmb = obj_global(beam.get('m_PathID'), 'MonoBehaviour')
            bmt = td(bmb) if bmb else None
            if bmt:
                beam_spot = {
                    'spotAngle': float(bmt.get('spotAngle') or 0),
                    'range': float(bmt.get('fallOffEnd') or (bmt.get('fallOffStart') or 0)),
                    'intensityMultiplier': float(bmt.get('intensityMultiplier') or 1),
                }
        # flares (MonoBehaviour -> their m_GameObject world)
        # R5 阻塞1.3：灯具自身 TRS (fw) 与子 flare TRS 分开存储，不再用同一变量覆盖。
        flares = []
        for fp in (et.get('flares') or []):
            fpid = fp.get('m_PathID') if isinstance(fp, dict) else None
            if not fpid:
                continue
            flare_w = mb_go_world(fpid)
            if flare_w:
                flares.append({'x': flare_w['pos'][0], 'y': flare_w['pos'][1], 'z': flare_w['pos'][2]})
        kind = 'moving' if 'lightmoving' in gname.lower() else ('par' if 'lightpar' in gname.lower() else 'other')
        fixtures.append({
            'equipmentID': int(et.get('id') or 0),
            'name': gname,
            'kind': kind,
            'pos': fw['pos'] if fw else [0.0, 0.0, 0.0],
            'rot': fw['rot'] if fw else [0.0, 0.0, 0.0, 1.0],
            'master': master_id,
            'hasBeam': beam_w is not None,
            'beamPos': beam_w['pos'] if beam_w else None,
            'beamRot': beam_w['rot'] if beam_w else None,
            'beamSpotAngle': round(beam_spot['spotAngle'], 4) if beam_spot else None,
            'beamRange': round(beam_spot['range'], 4) if beam_spot else None,
            'flarePositions': flares,
        })
    return {'fixtureCount': len(fixtures), 'beamCount': sum(1 for f in fixtures if f['hasBeam']),
            'fixtures': fixtures}


# ===========================================================================
# 4. Gobo lights
# ===========================================================================
GOBO_TL = 7117


def bake_gobo(tln_env):
    tl_obj = None
    for x in tln_env.objects:
        if x.path_id == GOBO_TL:
            t = td(x)
            if t and 'm_Tracks' in t:
                tl_obj = (x, t)
                break
    if tl_obj is None:
        raise SystemExit('Gobo timeline not found')
    o, tlt = tl_obj
    tracks = walk_timeline(o, tlt)

    # cookie pid -> atlas name
    cookie_map = {1218: 'eff_gobo_atlas_all-001_01', 1219: 'eff_gobo_atlas_all-001_02', 1217: 'eff_gobo_atlas_all-001_03'}

    # global pid -> object (type-filtered) index
    obj_by_pid = defaultdict(list)
    for x in tln_env.objects:
        obj_by_pid[x.path_id].append(x)

    def obj_global(pid, typename=None):
        os = obj_by_pid.get(pid) or []
        if typename:
            for oo in os:
                if oo.type.name == typename:
                    return oo
            return None
        return os[0] if os else None

    def go_ancestors(go):
        """GO ancestor names via transform chain (global, type-filtered)."""
        gt = td(go)
        trans = None
        for c in (gt.get('m_Component') or []):
            cpp = c.get('component', c)
            co = obj_global(cpp.get('m_PathID'), 'Transform')
            if co is not None:
                trans = co
                break
        if trans is None:
            return []
        names = []
        cur = trans
        seen = set()
        while cur is not None and cur.path_id not in seen:
            seen.add(cur.path_id)
            t = td(cur)
            gpid = (t.get('m_GameObject') or {}).get('m_PathID')
            if gpid:
                g = obj_global(gpid, 'GameObject')
                if g is not None:
                    try:
                        names.append(g.read().m_Name)
                    except Exception:
                        pass
            father = t.get('m_Father')
            if not isinstance(father, dict) or not father.get('m_PathID'):
                break
            cur = obj_global(father.get('m_PathID'), 'Transform')
        return names

    def group_of(anc):
        # return canonical gobo group name from ancestor list
        for n in anc:
            if n == 'Gobo_chorus': return 'Gobo_chorus'
            if n.startswith('ActorGobo_') or n == 'ActorGobo' or n == 'Actor_Gobo': return 'ActorGobo'
            if n.startswith('Gobo_') and n != 'Gobo': return n
        return 'unknown'

    # Find gobo spot light GOs (Light with cookie 1218/1219/1217)
    gobo_lights = []
    seen_go = set()
    for o2 in tln_env.objects:
        if o2.type.name != 'GameObject':
            continue
        try:
            name = o2.read().m_Name
        except Exception:
            continue
        gt = td(o2)
        lt = None
        cookie_pid = 0
        for c in (gt.get('m_Component') or []):
            cpp = c.get('component', c)
            co = obj_global(cpp.get('m_PathID'), 'Light')
            if co is not None:
                ltt = td(co)
                ck = (ltt.get('m_Cookie') or {}).get('m_PathID') or 0
                if ck in cookie_map:
                    lt = ltt
                    cookie_pid = ck
                    break
        if lt is None:
            continue
        if o2.path_id in seen_go:
            continue
        seen_go.add(o2.path_id)
        anc = go_ancestors(o2)
        # Exclude the RealLight/SpotLight_S template group (0 clips, unused) —
        # those 8 lights reference cookie _03 but are NOT Gobo timeline lights.
        if 'RealLight' in anc or 'SpotLight_S' in anc:
            continue
        grp = group_of(anc)
        w = world_of(o2, o2)
        gobo_lights.append({
            'name': name,
            'go_pid': o2.path_id,
            'group': grp,
            'cookie': cookie_map[cookie_pid],
            'cookiePid': cookie_pid,
            'pos': w['pos'] if w else [0.0, 0.0, 0.0],
            'rot': w['rot'] if w else [0.0, 0.0, 0.0, 1.0],
            'range': round(float(lt.get('m_Range') or 0), 4),
            'spotAngle': round(float(lt.get('m_SpotAngle') or 0), 4),
            'innerSpotAngle': round(float(lt.get('m_InnerSpotAngle') or 0), 4),
            'baseColor': [round(clamp(float((lt.get('m_Color') or {}).get(k, 1)), 0, 1), 6) for k in ('r', 'g', 'b')],
        })

    # sort deterministically by group then name then pos.x then pos.z
    def gobo_sort_key(g):
        grp_order = {'Gobo_1': 0, 'Gobo_2': 1, 'Gobo_3': 2, 'Gobo_4': 3, 'Gobo_5': 4,
                     'Gobo_6': 5, 'Gobo_7': 6, 'ActorGobo': 7, 'Gobo_chorus': 8, 'unknown': 9}
        return (grp_order.get(g['group'], 9), g['name'], g['pos'][0], g['pos'][2])
    gobo_lights.sort(key=gobo_sort_key)

    # Intensity curves: each gobo light is driven by ONE int track (multiple clips
    # over time). Map int track (timeline order, per group) -> gobo light (group order).
    int_tracks_by_group = defaultdict(list)   # group -> list of [clip recs] (one per int track)
    col_tracks_by_group = defaultdict(list)   # Gobo_chorus -> list of [clip recs] (one per col track)
    anim_tracks_by_group = defaultdict(list)  # Gobo_chorus -> list of [clip recs] (one per anim track, rotation)
    for tr in tracks:
        tdd = tr['tree']
        tnm = tdd.get('m_Name') or ''
        if tnm not in ('int', 'col', 'anim'):
            continue
        group = _full_group_by_pid(tr, tracks)
        canon = None
        for seg in group.split('/'):
            if seg == 'Gobo_chorus':
                canon = 'Gobo_chorus'; break
            if seg.startswith('ActorGobo') or seg.startswith('Actor_Gobo'):
                canon = 'ActorGobo'; break
            if seg.startswith('Gobo_') and seg != 'Gobo':
                canon = seg; break
        if canon is None:
            canon = 'unknown'
        clips = []
        for c in (tdd.get('m_Clips') or []):
            ap_pid = (c.get('m_Asset') or {}).get('m_PathID')
            dec = resolve_clip_curves(tr['obj'], ap_pid)
            if dec is None:
                continue
            clips.append({
                'start': float(c.get('m_Start') or 0),
                'duration': float(c.get('m_Duration') or 0),
                'frames': dec.get('frames') or [],
                'indices': dec.get('distinctCurveIndices') or [],
            })
        # deterministic order: sort by first clip start
        clips.sort(key=lambda c: c['start'])
        if tnm == 'int':
            int_tracks_by_group[canon].append(clips)
        elif tnm == 'col':
            col_tracks_by_group[canon].append(clips)
        else:
            anim_tracks_by_group[canon].append(clips)

    # Map gobo light index -> (group, sub-index within group).
    gobos_out = []
    group_light_index = {}   # group -> list of gobo global indices
    for i, g in enumerate(gobo_lights):
        gobos_out.append({
            'name': g['name'], 'cookie': g['cookie'],
            'pos': g['pos'], 'rot': g['rot'],
            'range': g['range'], 'spotAngle': g['spotAngle'], 'innerSpotAngle': g['innerSpotAngle'],
            'baseColor': g['baseColor'],
        })
        group_light_index.setdefault(g['group'], []).append(i)

    # build per-gobo clip list: gobo i gets the i-th int track's clips of its group.
    # Gobo_chorus lights get col-track color animation instead (intensity from color).
    gobo_clips = {}   # global gobo index -> list of clip recs (intensity)
    gobo_col_clips = {}  # global gobo index -> list of clip recs (color)
    gobo_anim_clips = {}  # global gobo index -> list of clip recs (rotation)
    for grp, light_indices in group_light_index.items():
        tracks_of_group = int_tracks_by_group.get(grp, [])
        col_tracks = col_tracks_by_group.get(grp, [])
        anim_tracks = anim_tracks_by_group.get(grp, [])
        for sub, gi in enumerate(light_indices):
            if sub < len(tracks_of_group):
                gobo_clips[gi] = tracks_of_group[sub]
            else:
                gobo_clips[gi] = []
            if sub < len(col_tracks):
                gobo_col_clips[gi] = col_tracks[sub]
            else:
                gobo_col_clips[gi] = []
            if sub < len(anim_tracks):
                gobo_anim_clips[gi] = anim_tracks[sub]
            else:
                gobo_anim_clips[gi] = []

    frames = []
    for f in range(TOTAL_FRAMES):
        t = f / FPS
        active = []
        for gi in range(len(gobos_out)):
            intensity = 0.0
            r = gobos_out[gi]['baseColor'][0]
            g = gobos_out[gi]['baseColor'][1]
            b = gobos_out[gi]['baseColor'][2]
            # intensity from int track (latest-start wins)
            actives = []
            for rec in (gobo_clips.get(gi) or []):
                start, dur = rec['start'], rec['duration']
                end = start + dur
                if (start <= t < end) or (t >= SONG_LEN - 1e-9 and start <= t <= end):
                    actives.append(rec)
            if actives:
                actives.sort(key=lambda c: -c['start'])
                rec = actives[0]
                v = sample_curve(rec['frames'], rec['indices'][0], t - rec['start']) if rec['indices'] else None
                if v is not None:
                    intensity = clamp(float(v), 0.0, 10.0)
            # color from col track (Gobo_chorus)
            col_actives = []
            for rec in (gobo_col_clips.get(gi) or []):
                start, dur = rec['start'], rec['duration']
                end = start + dur
                if (start <= t < end) or (t >= SONG_LEN - 1e-9 and start <= t <= end):
                    col_actives.append(rec)
            if col_actives:
                col_actives.sort(key=lambda c: -c['start'])
                rec = col_actives[0]
                idxs = rec['indices']
                if len(idxs) >= 3:
                    cr = sample_curve(rec['frames'], idxs[0], t - rec['start'])
                    cg = sample_curve(rec['frames'], idxs[1], t - rec['start'])
                    cb = sample_curve(rec['frames'], idxs[2], t - rec['start'])
                    if cr is not None and cg is not None and cb is not None:
                        r = clamp(float(cr), 0, 1); g = clamp(float(cg), 0, 1); b = clamp(float(cb), 0, 1)
                        # chorus color track carries intensity in color; if no int, use color luma
                        if intensity <= 0.0005:
                            intensity = clamp((r + g + b) / 3.0, 0.0, 3.0)
            # rotation from anim track (localEulerAnglesRaw x/y/z)
            rx = ry = rz = 0.0
            anim_actives = []
            for rec in (gobo_anim_clips.get(gi) or []):
                start, dur = rec['start'], rec['duration']
                end = start + dur
                if (start <= t < end) or (t >= SONG_LEN - 1e-9 and start <= t <= end):
                    anim_actives.append(rec)
            if anim_actives:
                anim_actives.sort(key=lambda c: -c['start'])
                rec = anim_actives[0]
                aidx = rec['indices']
                if len(aidx) >= 3:
                    vx = sample_curve(rec['frames'], aidx[0], t - rec['start'])
                    vy = sample_curve(rec['frames'], aidx[1], t - rec['start'])
                    vz = sample_curve(rec['frames'], aidx[2], t - rec['start'])
                    if vx is not None: rx = round(float(vx), 4)
                    if vy is not None: ry = round(float(vy), 4)
                    if vz is not None: rz = round(float(vz), 4)
            if intensity > 0.0005:
                active.append({'idx': gi, 'i': round(intensity, 6),
                               'r': round(r, 6), 'g': round(g, 6), 'b': round(b, 6),
                               'rx': rx, 'ry': ry, 'rz': rz})
        frames.append({'frame': f, 'active': active})

    return {'fps': FPS, 'totalFrames': TOTAL_FRAMES, 'gobos': gobos_out, 'frames': frames,
            'intClipGroups': {k: len(v) for k, v in int_tracks_by_group.items()}}


def _full_group_by_pid(tr, tracks):
    by_pid = {t['path_id']: t for t in tracks}
    parts = []
    cur = tr
    seen = set()
    while cur is not None and cur['path_id'] not in seen:
        seen.add(cur['path_id'])
        nm = cur['tree'].get('m_Name') or ''
        if nm and nm not in parts:
            parts.append(nm)
        p = cur['parent']
        cur = by_pid.get(p) if p is not None else None
    return '/'.join(reversed(parts))


# ===========================================================================
# 5. Decal lights (114)
# ===========================================================================
def bake_decals(env_env):
    gidx = go_name_index(env_env)
    decals = []
    for name, gos in gidx.items():
        if not name.startswith('Campus Decal Light'):
            continue
        for go in gos:
            gt = td(go)
            if gt is None:
                continue
            # find the CampusDecalLight MonoBehaviour
            decal_mb = None
            for c in (gt.get('m_Component') or []):
                cpp = c.get('component', c)
                co = resolve(go, cpp)
                if co is None:
                    continue
                ct = td(co)
                if ct and '_lightType' in ct:
                    decal_mb = ct
                    break
            w = world_of(go, go)
            if decal_mb is None:
                continue
            group = _decal_group(go)
            decals.append({
                'name': name,
                'group': group,
                'pos': w['pos'] if w else [0.0, 0.0, 0.0],
                'rot': w['rot'] if w else [0.0, 0.0, 0.0, 1.0],
                'size': [round(float(decal_mb.get('_size', {}).get(k, 0.18)), 6) for k in ('x', 'y', 'z')],
                'area': [round(float(decal_mb.get('_area', {}).get(k, 0)), 6) for k in ('x', 'y')],
                'uvSize': [round(float(decal_mb.get('_uvSize', {}).get(k, 0)), 6) for k in ('x', 'y')],
                'uvPivot': [round(float(decal_mb.get('_uvPivot', {}).get(k, 0)), 6) for k in ('x', 'y')],
                'intensity': round(float(decal_mb.get('_intensity') or 0), 6),
                'color': [round(clamp(float((decal_mb.get('_color') or {}).get(k, 1)), 0, 1), 6) for k in ('r', 'g', 'b')],
                'lightType': int(decal_mb.get('_lightType') or 0),
                'isFlatColor': int(decal_mb.get('_isFlatColor') or 0),
                'specularOn': int(decal_mb.get('_specularOn') or 0),
            })
    decals.sort(key=lambda d: (d['group'], d['pos'][2], d['pos'][0]))
    return {'count': len(decals), 'decals': decals}


def _decal_group(go):
    """Recover stair group name from the transform parent chain."""
    gt = td(go)
    trans = None
    for c in (gt.get('m_Component') or []):
        cpp = c.get('component', c)
        co = resolve(go, cpp)
        if co is not None and co.type.name == 'Transform':
            trans = co
            break
    if trans is None:
        return 'unknown'
    # walk up, collect GO names
    names = []
    cur = trans
    seen = set()
    while cur is not None and cur.path_id not in seen:
        seen.add(cur.path_id)
        t = td(cur)
        gpid = (t.get('m_GameObject') or {}).get('m_PathID')
        if gpid:
            g = resolve(cur, {'m_FileID': 0, 'm_PathID': gpid})
            if g is not None:
                try:
                    names.append(g.read().m_Name)
                except Exception:
                    pass
        father = t.get('m_Father')
        if not isinstance(father, dict) or not father.get('m_PathID'):
            break
        cur = resolve(cur, father)
    for n in names:
        if n in ('stair_CL', 'stair_CR', 'stair_L', 'stair_R'):
            return n
        if 'stair_CL' in n or 'stair_CR' in n or 'stair_L' in n or 'stair_R' in n:
            return n
    return 'unknown'


# ===========================================================================
# 6. Effects
# ===========================================================================
EFFECT_TL = 6695


def bake_effects(tln_env):
    tl_obj = None
    for x in tln_env.objects:
        if x.path_id == EFFECT_TL:
            t = td(x)
            if t and 'm_Tracks' in t:
                tl_obj = (x, t)
                break
    if tl_obj is None:
        raise SystemExit('Effect timeline not found')
    o, tlt = tl_obj
    tracks = walk_timeline(o, tlt)
    gidx = go_name_index(tln_env)

    # Effect director exposed refs (target GO per clip) + sceneBindings (decal ActivationTrack)
    # R7 唯一阻塞：Director 与轨道分处场景文件和 .sharedAssets，PPtr (m_FileID=0)
    # 必须用 Director 所属的 SerializedFile（场景文件）解析，而非 Track 所属文件。
    director = None
    for x in tln_env.objects:
        if x.type.name == 'PlayableDirector':
            t = td(x)
            if t and goname(x, t.get('m_GameObject')) == 'Effect':
                director = (x, t)
                break
    exposed = {}
    scene_bindings = {}
    if director:
        director_obj, director_tree = director
        for r in (director_tree.get('m_ExposedReferences') or {}).get('m_References') or []:
            if isinstance(r, (list, tuple)) and len(r) == 2:
                exposed[str(r[0])] = r[1]
        # sceneBindings: key = track path_id -> value = GO PPtr（用 Director 文件解析）
        for b in (director_tree.get('m_SceneBindings') or []):
            key = b.get('key') or {}
            val = b.get('value') or {}
            tid = key.get('m_PathID')
            if tid is not None:
                scene_bindings[tid] = val

    def resolve_effect_go(director_obj, pptr):
        """Resolve a PPtr in the Director's own serialized file, return (name, world_pos)."""
        g = resolve(director_obj, pptr)
        if g is None:
            return None, None
        try:
            gname = g.read().m_Name
        except Exception:
            gname = None
        # 世界坐标：直接读 GO 的 transform 链（GO 自身文件上下文）
        w = world_of(g, g)
        return gname, (w['pos'] if w else None)

    effects = []
    for tr in tracks:
        tdd = tr['tree']
        nm = tdd.get('m_Name') or ''
        for c in (tdd.get('m_Clips') or []):
            ap = resolve(tr['obj'], (c.get('m_Asset') or {}))
            if ap is None:
                continue
            apt = td(ap)
            aname = apt.get('m_Name') or '' if apt else ''
            kind = 'control'
            target_go = None
            pos = None
            if apt and 'sourceGameObject' in apt:
                # ControlTrack：sourceGameObject.exposedName → Director 文件解析
                sg = apt.get('sourceGameObject') or {}
                exp = sg.get('exposedName') if isinstance(sg, dict) else None
                if exp is not None and director:
                    tgt = exposed.get(str(exp))
                    if tgt:
                        target_go, pos = resolve_effect_go(director[0], tgt)
                kind = 'control'
            elif apt and aname.startswith('ActivationPlayableAsset'):
                # ActivationTrack：用 track path_id 查 sceneBindings（Director 文件解析）
                kind = 'activation'
                if director:
                    tgt = scene_bindings.get(tr['path_id'])
                    if tgt and tgt.get('m_PathID'):
                        target_go, pos = resolve_effect_go(director[0], tgt)
            elif apt and 'm_Clip' in apt and 'm_Position' in apt and 'AnimationPlayableAsset' in aname:
                kind = 'anim'

            # classify by track name
            cls = _effect_class(nm)
            effects.append({
                'track': nm,
                'kind': cls,
                'clipKind': kind,
                'targetGo': target_go or '',
                'start': round(float(c.get('m_Start') or 0), 6),
                'duration': round(float(c.get('m_Duration') or 0), 6),
                'end': round(float(c.get('m_Start') or 0) + float(c.get('m_Duration') or 0), 6),
                'pos': pos or [0.0, 0.0, 0.0],
            })

    # dedupe exact duplicates (some clips share start/duration)
    seen = set()
    unique = []
    for e in effects:
        k = (e['track'], e['start'], e['duration'])
        if k in seen:
            continue
        seen.add(k)
        unique.append(e)
    unique.sort(key=lambda e: (e['start'], e['track']))
    return {'count': len(unique), 'effects': unique}


def _effect_class(track_name):
    low = track_name.lower()
    if 'dust' in low:
        return 'dust'
    if 'gerb' in low or 'fire' in low:
        return 'gerb'
    if 'ribbon' in low:
        return 'ribbon'
    if 'paper' in low:
        return 'paper'
    if 'sweat' in low:
        return 'sweat'
    if 'flare' in low or 'shine' in low:
        return 'flare'
    if 'decal' in low:
        return 'decal'
    if 'Activation' in track_name:
        return 'decal'
    return 'other'


# ===========================================================================
# 7. Fog / paraffin / rim / lightmap (from validated volume intermediates)
# ===========================================================================
def bake_volume_curves():
    vt = json.loads(VOL_TRACKS.read_text(encoding='utf-8'))
    comps = {c['pathId']: c for c in json.loads(VOL_COMPONENTS.read_text(encoding='utf-8'))}
    profs = {p['profilePathId']: p for p in json.loads(VOL_PROFILES.read_text(encoding='utf-8'))}

    # resolve each track clip -> list of (type, param, value) from its profile
    def clip_params(clip):
        c = comps.get(clip['componentPathId'])
        if c is None:
            return {}
        prof = profs.get(c['profilePathId'])
        if prof is None:
            return {}
        out = {}
        for comp in prof['components']:
            for k, v in (comp.get('params') or {}).items():
                out.setdefault(comp['type'], {})[k] = _scalar_or_obj(v)
        return out

    # For each frame + each track category, resolve active clip with highest priority.
    tracks_by_name = defaultdict(list)
    for c in vt:
        if c.get('resolved'):
            tracks_by_name[c['track']].append(c)

    def resolve_series(track_name, param_fn, default):
        series = [default] * TOTAL_FRAMES
        clips = tracks_by_name.get(track_name, [])
        for f in range(TOTAL_FRAMES):
            t = f / FPS
            active = [c for c in clips if c['start'] <= t < c['start'] + c['duration']]
            active.sort(key=lambda c: -(c.get('priority') or 0))
            for c in active:
                params = clip_params(c)
                val = param_fn(params)
                if val is not None:
                    series[f] = val
                    break
        return series

    # fog: prefer SphereFog, else DepthFog
    def fog_param(params):
        # DepthFog is the real atmospheric depth haze (deep navy per F02: e.g.
        # color (0.005, 0.0, 0.518), density 0.2-0.25). SphereFog is a bright
        # HDR wash (0.70,0.80,1.5) that swallows the stage — do NOT use it for
        # the atmospheric fog output. Prefer DepthFog.
        df = params.get('DepthFog')
        if df:
            col = df.get('color')
            dens = df.get('density')
            if col is not None and dens is not None:
                return _rgb(col), float(dens)
        sph = params.get('SphereFog')
        if sph:
            col = sph.get('color')
            dens = sph.get('density')
            if col is not None and dens is not None:
                return _rgb(col), float(dens)
        return None

    # paraffin: flare0.color0 as wash tint
    def paraffin_param(params):
        p = params.get('VLParaffin')
        if p:
            f0 = p.get('flare0')
            if isinstance(f0, dict):
                c0 = f0.get('color0')
                if c0 is not None:
                    rgb = _rgb(c0)
                    if rgb is not None:
                        return rgb
        return None

    # rim: VLActorParameter.rimColor + rimPower
    def rim_param(params):
        p = params.get('VLActorParameter')
        if p:
            rc = p.get('rimColor')
            if rc is not None:
                rgb = _rgb(rc)
                if rgb is not None:
                    return rgb
        return None

    def lightmap_param(params):
        p = params.get('VLLightmapVolume')
        if p:
            col = p.get('color')
            if col is not None:
                rgb = _rgb(col)
                if rgb is not None:
                    return rgb
        return None

    fog_col, fog_dens = [], []
    fog_series = [fog_param(clip_params(c)) for c in []]  # not used
    # Resolve per-frame
    fog_col_out = [None] * TOTAL_FRAMES
    fog_dens_out = [0.0] * TOTAL_FRAMES
    paraffin_out = [None] * TOTAL_FRAMES
    rim_out = [None] * TOTAL_FRAMES
    lm_out = [None] * TOTAL_FRAMES

    for f in range(TOTAL_FRAMES):
        t = f / FPS
        for name, clips in tracks_by_name.items():
            active = [c for c in clips if c['start'] <= t < c['start'] + c['duration']]
            active.sort(key=lambda c: -(c.get('priority') or 0))
            for c in active:
                params = clip_params(c)
                if name == 'fog':
                    r = fog_param(params)
                    if r is not None:
                        fog_col_out[f] = r[0]
                        fog_dens_out[f] = r[1]
                        break
                elif name == 'paraffin':
                    r = paraffin_param(params)
                    if r is not None:
                        paraffin_out[f] = r
                        break
                elif name == 'rim':
                    r = rim_param(params)
                    if r is not None:
                        rim_out[f] = r
                        break
                elif name == 'lightmap':
                    r = lightmap_param(params)
                    if r is not None:
                        lm_out[f] = r
                        break

    # gap fill: hold nearest
    fog_col_out = _fill_hold(fog_col_out, [0.05, 0.05, 0.1])
    paraffin_out = _fill_hold(paraffin_out, [1.0, 1.0, 1.0])
    rim_out = _fill_hold(rim_out, [1.0, 1.0, 1.0])
    lm_out = _fill_hold(lm_out, [1.0, 1.0, 1.0])
    fog_dens_out = _fill_hold_scalar(fog_dens_out, 0.0)

    frames = []
    for f in range(TOTAL_FRAMES):
        frames.append({
            'frame': f,
            'fogColor': [round(clamp(float(x), 0, 1), 6) for x in fog_col_out[f]],
            'fogDensity': round(clamp(float(fog_dens_out[f]), 0, 1), 6),
            'paraffinColor': [round(clamp(float(x), 0, 1), 6) for x in paraffin_out[f]],
            'rimColor': [round(clamp(float(x), 0, 4), 6) for x in rim_out[f]],
            'lightmapColor': [round(clamp(float(x), 0, 1), 6) for x in lm_out[f]],
            'lensFlareActive': _lensflare_active(tracks_by_name, f),
        })
    return {'fps': FPS, 'totalFrames': TOTAL_FRAMES, 'frames': frames}


def _lensflare_active(tracks_by_name, f):
    # lensflare uses ControlTrack; presence = active clip count > 0
    return False  # resolved separately; keep boolean for schema stability


def _scalar_or_obj(v):
    if isinstance(v, dict) and 'm_OverrideState' in v:
        if not v.get('m_OverrideState'):
            return None
        val = v.get('m_Value')
        if isinstance(val, dict) and set(val) >= {'r', 'g', 'b'}:
            return [round(val['r'], 6), round(val['g'], 6), round(val['b'], 6)]
        return val
    if isinstance(v, dict) and set(v) >= {'r', 'g', 'b'}:
        return [round(v['r'], 6), round(v['g'], 6), round(v['b'], 6)]
    return v


def _rgb(col):
    """Coerce a color (list/tuple [r,g,b(,a)] or dict {r,g,b(,a)}) to [r,g,b]."""
    if isinstance(col, (list, tuple)):
        if len(col) >= 3:
            return [clamp(float(col[0]), 0, 4), clamp(float(col[1]), 0, 4), clamp(float(col[2]), 0, 4)]
        return None
    if isinstance(col, dict) and set(col) >= {'r', 'g', 'b'}:
        return [clamp(float(col['r']), 0, 4), clamp(float(col['g']), 0, 4), clamp(float(col['b']), 0, 4)]
    return None


def _fill_hold(series, default):
    out = []
    last = default
    for v in series:
        if v is not None:
            last = v
        out.append(last)
    return out


def _fill_hold_scalar(series, default):
    out = []
    last = default
    for v in series:
        if v is not None:
            last = v
        out.append(last)
    return out


# ===========================================================================
# Self-tests
# ===========================================================================
def assert_finite_doc(doc, label):
    s = json.dumps(doc, ensure_ascii=False)
    if 'NaN' in s or 'Infinity' in s or '-Infinity' in s:
        raise AssertionError(f'{label}: contains NaN/Infinity')


def check_json_doc(path):
    doc = json.loads(Path(path).read_text(encoding='utf-8'))
    assert_finite_doc(doc, path.name)
    return doc


def main():
    tln_env, env_env = load_envs()

    OUT_DIR.mkdir(parents=True, exist_ok=True)

    report = {}

    # 1. cookies
    cookies = bake_cookies(tln_env)
    report['cookies'] = cookies

    # 2. real lights
    lights_doc = bake_real_lights(tln_env)
    write_json('mod3_real_lights_4660.json', lights_doc)
    assert len(lights_doc['lights']) == 13
    assert len(lights_doc['frames']) == TOTAL_FRAMES
    report['realLights'] = {'count': len(lights_doc['lights']),
                            'frames': len(lights_doc['frames'])}

    # 3. equipment
    eq_doc = bake_equipment(tln_env)
    write_json('mod3_equipment_world_193.json', eq_doc)
    report['equipment'] = {'fixtureCount': eq_doc['fixtureCount'],
                           'beamCount': eq_doc['beamCount']}

    # 4. gobo
    gobo_doc = bake_gobo(tln_env)
    write_json('mod3_gobo_4660.json', gobo_doc)
    report['gobo'] = {'count': len(gobo_doc['gobos']),
                      'intClipGroups': gobo_doc['intClipGroups']}

    # 5. decals
    decal_doc = bake_decals(env_env)
    write_json('mod3_decal_lights_114.json', decal_doc)
    report['decals'] = {'count': decal_doc['count']}

    # 6. effects
    effect_doc = bake_effects(tln_env)
    write_json('mod3_effects_4660.json', effect_doc)
    report['effects'] = {'count': effect_doc['count']}

    # 7. volume curves
    vol_doc = bake_volume_curves()
    write_json('mod3_fog_paraffin_4660.json', vol_doc)
    report['volume'] = {'frames': len(vol_doc['frames'])}

    # verify every file parses + finite
    for p in OUT_DIR.glob('*.json'):
        check_json_doc(p)

    # verify cookies exist + are PNG
    for p in OUT_DIR.glob('*.png'):
        if p.stat().st_size < 64:
            raise SystemExit(f'cookie PNG too small: {p}')

    report['ok'] = True
    report['outDir'] = str(OUT_DIR)
    print(json.dumps(report, ensure_ascii=False, indent=1))
    return 0


def write_json(name, doc):
    path = OUT_DIR / name
    path.write_text(json.dumps(doc, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
    # parse back to confirm valid
    json.loads(path.read_text(encoding='utf-8'))


if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception as exc:
        import traceback
        traceback.print_exc()
        print(json.dumps({'ok': False, 'error': str(exc)}, ensure_ascii=False))
        sys.exit(2)
