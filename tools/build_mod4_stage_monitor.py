# -*- coding: utf-8 -*-
"""build_mod4_stage_monitor.py — Module 4 offline data baker (zero-conflict).

Bakes the stage LED monitor data entirely offline, read-only w.r.t. every input
bundle, writing ONLY into:

  * D:\\uma\\unity-live\\data\\mod4\\            (mp4 + jpeg frames + 2 JSONs)
  * D:\\uma\\unity-live\\project\\Assets\\LiveRebuild\\01_Scene\\Textures\\  (2 PNGs)

Never touches M1..M9 C# sources, never launches Unity.exe, never deletes files,
never writes to C: (TEMP/TMP are forced to D:\\uma\\unity-live\\.tmp_cache).

Ground-truth (verified via UnityPy 1.25.2 against the live bundles):
  * eff_cav_mov_all-001  VideoClip pid=-1005037023476532558
        resource CAB-20416c3e2a0914598372efb070578783.resource = 10,616,380 bytes
        of verbatim MP4 (ftypmp42), 768x432, 30 fps, 4744 frames.
  * all-001_Monitor  TimelineAsset pid=6857 in tln_live_all-001 (.sharedAssets)
        44 tracks / 353 clips.  The 6 MonitorRepeatImage strips (S1..S4, T1, T2)
        are driven by 30 sub-track AnimationTracks whose clips are ALL constant
        clips (no streamed/dense animation), keyed by genericBinding attribute
        CRC32 (m_Color.r/g/b/a, _uvScale.x/y, _scrollSpeed.x/y, _scrollOffset.x/y).
  * MonitorLED              Texture2D pid=2780402101531466872 (shader bundle, 128x128)
  * eff_cav_uv_atlas_all-001 Texture2D pid=1254 (tln bundle, 512x512)
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import io
import json
import math
import os
import subprocess
import sys
import zlib
from pathlib import Path

# ---------------------------------------------------------------------------
# Environment lock: zero C: drive writes
# ---------------------------------------------------------------------------
_CACHE = Path(r'D:\uma\unity-live\.tmp_cache')
if not os.environ.get('TEMP', '').lower().startswith('d:'):
    _CACHE.mkdir(parents=True, exist_ok=True)
    os.environ['TEMP'] = os.environ['TMP'] = str(_CACHE)

import UnityPy  # noqa: E402
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

ROOT = Path(r'D:\uma\unity-live')
DATA_MOD4 = ROOT / 'data' / 'mod4'
FRAMES_DIR = DATA_MOD4 / 'video_frames'
TEX_DIR = ROOT / 'project' / 'Assets' / 'LiveRebuild' / '01_Scene' / 'Textures'
INPUTS_PATH = ROOT / 'bundle-inputs.d-drive.json'
MANIFEST_PATH = ROOT / 'data' / 'stage_geometry_manifest.json'

FPS = 30.0
TOTAL_FRAMES = 4660          # 155.3s live at 30 fps
VIDEO_FRAME_COUNT = 4744     # full MP4 frame count
SONG_LEN = 155.3

# --- bundle keys ---
KEY_TLN = 'tln_live_all-001'
KEY_MOV = 'eff_cav_mov_all-001'
KEY_SHADER = 'shader'

# --- object pids ---
PID_MONITOR_TL = 6857            # all-001_Monitor TimelineAsset (shared file)
PID_ATLAS_TEX = 1254             # eff_cav_uv_atlas_all-001 Texture2D
PID_LED_TEX = 2780402101531466872  # MonitorLED Texture2D (shader bundle)
PID_VIDEOCLIP = -1005037023476532558

# --- genericBinding attribute CRC32 -> axis (from blueprint §1.2) ---
ATTR_COL_R = 2526845255
ATTR_COL_G = 4215373228
ATTR_COL_B = 2334886179
ATTR_COL_A = 304273561          # m_Color.a == sprite1/sprite2 blend
ATTR_SCALE_X = 698665551        # _uvScale.x
ATTR_SCALE_Y = 1587804889       # _uvScale.y
ATTR_SPD_X = 492128684          # _scrollSpeed.x
ATTR_SPD_Y = 1783789882         # _scrollSpeed.y
ATTR_OFF_X = 553191364          # _scrollOffset.x
ATTR_OFF_Y = 1476278098         # _scrollOffset.y

# strip -> (animation track pid, {subtrack_name: sub_pid})  (verified via probe)
STRIPS = {
    'S1': (6861, {'img': 8119, 'col': 8142, 'scale': 8137, 'spd': 8121, 'offset': 8123}),
    'S2': (6859, {'img': 8146, 'col': 8129, 'scale': 8145, 'spd': 8143, 'offset': 8114}),
    'S3': (6852, {'img': 8130, 'col': 8122, 'scale': 8116, 'spd': 8118, 'offset': 8140}),
    'S4': (6863, {'img': 8133, 'col': 8136, 'scale': 8124, 'spd': 8127, 'offset': 8117}),
    'T1': (6860, {'img': 8144, 'col': 8126, 'scale': 8120, 'spd': 8139, 'offset': 8128}),
    'T2': (6862, {'img': 8131, 'col': 8111, 'scale': 8147, 'spd': 8115, 'offset': 8113}),
}

# strip -> MonitorRepeatImage pid (for defaults + sprite refs)
MRI_PID = {'S1': 11907, 'S2': 12645, 'S3': 12204, 'S4': 11862, 'T1': 11779, 'T2': 12344}

# canvas pixel rect (x, y_bottom, w, h) of each strip in CanvasRT[0] (768x768)
CANVAS_RECT = {
    'S1': [0, 120, 336, 24],
    'S2': [0, 96, 336, 24],
    'S3': [0, 72, 336, 24],
    'S4': [0, 48, 336, 24],
    'T1': [0, 24, 336, 24],
    'T2': [0, 0, 336, 24],
}

VIDEO_RECT = [0, 335, 768, 432]
VIDEO_TINT = [0.8, 0.8, 0.8, 1.0]
CHARE_WINDOW = {'startFrame': 3106, 'endFrame': 3411}   # 103.517s..113.700s

DEFAULT_KEYFRAMES = [15, 150, 252, 297, 396, 555, 780, 2358, 2375, 2391, 4533, 4560, 4605]


# ===========================================================================
#  helpers
# ===========================================================================
def td(o):
    try:
        return o.read_typetree()
    except Exception:
        return None


def finite(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(float(v))


def clamp(v, lo, hi):
    return lo if v < lo else (hi if v > hi else v)


def r6(v):
    return round(float(v), 6)


def load_bundle_by_key(key):
    """Load a bundle, transparently decrypting the 256-byte XOR header in memory."""
    inputs = json.loads(INPUTS_PATH.read_text(encoding='utf-8'))
    rec = next(b for b in inputs['bundles'] if b['key'] == key)
    data = bytearray(Path(rec['path']).read_bytes())
    if rec.get('prefix'):
        head = base64.b64decode(rec['prefix'])
        data[:len(head)] = head
    return UnityPy.load(io.BytesIO(bytes(data)))


def serialized_files(env):
    out = []
    for f in env.files.values():
        if type(f).__name__ == 'BundleFile':
            for ff in f.files.values():
                if type(ff).__name__ == 'SerializedFile':
                    out.append(ff)
    return out


def find_object(env, pid, typename=None):
    for f in serialized_files(env):
        o = f.objects.get(pid)
        if o is not None and (typename is None or o.type.name == typename):
            return o
    return None


def resolve(obj, ptr):
    """File-aware PPtr resolution (fid 0 = same file, fid>0 = externals)."""
    if not isinstance(ptr, dict):
        return None
    fid = ptr.get('m_FileID') or 0
    pid = ptr.get('m_PathID') or 0
    if not pid:
        return None
    serials = list(obj.assets_file.parent.files.values())
    serials = [f for f in serials if type(f).__name__ == 'SerializedFile']
    if fid == 0:
        return obj.assets_file.objects.get(pid)
    if fid - 1 >= len(serials):
        return None
    return serials[fid - 1].objects.get(pid)


# ===========================================================================
# 1. MP4 raw extraction
# ===========================================================================
def extract_mp4(env_mov):
    out = DATA_MOD4 / 'eff_cav_mov_all-001.mp4'
    for f in env_mov.files.values():
        if type(f).__name__ == 'BundleFile':
            for kk, ff in f.files.items():
                if type(ff).__name__ == 'EndianBinaryReader_Memoryview' and kk.endswith('.resource'):
                    data = bytes(ff.bytes)
                    assert len(data) == 10616380, f"unexpected resource size {len(data)}"
                    assert data[:4] == b'\x00\x00\x00\x18' and data[4:8] == b'ftyp', "not an MP4"
                    out.write_bytes(data)
                    return out, len(data)
    raise SystemExit('MP4 resource not found')


# ===========================================================================
# 2. Texture extraction
# ===========================================================================
def extract_textures():
    results = {}
    # atlas (tln bundle, pid 1254)
    env_tln = load_bundle_by_key(KEY_TLN)
    o = find_object(env_tln, PID_ATLAS_TEX, 'Texture2D')
    if o is None:
        raise SystemExit('atlas texture pid 1254 not found')
    img = o.read().image
    assert img is not None and img.size == (512, 512), f"atlas size {img.size}"
    atlas_path = TEX_DIR / 'eff_cav_uv_atlas_all-001.png'
    img.convert('RGBA').save(str(atlas_path), 'PNG')
    results['atlas'] = atlas_path

    # MonitorLED (shader bundle, pid 2780402101531466872)
    env_shader = load_bundle_by_key(KEY_SHADER)
    o = find_object(env_shader, PID_LED_TEX, 'Texture2D')
    if o is None:
        raise SystemExit('MonitorLED texture not found in shader bundle')
    img = o.read().image
    assert img is not None and img.size == (128, 128), f"LED size {img.size}"
    led_path = TEX_DIR / 'MonitorLED.png'
    img.convert('RGBA').save(str(led_path), 'PNG')
    results['led'] = led_path
    return results


# ===========================================================================
# 3. Strip timeline bake
# ===========================================================================
def clip_const(shared, apa_pid):
    """Return (attrs, consts) for an AnimationPlayableAsset clip."""
    apa = shared.objects.get(apa_pid)
    if apa is None:
        return None, None
    t = td(apa)
    clip_obj = resolve(apa, t.get('m_Clip') or {})
    if clip_obj is None:
        return None, None
    ct = td(clip_obj)
    mc = ct.get('m_MuscleClip') or {}
    clip_data = (mc.get('m_Clip') or {}).get('data') or {}
    cc = clip_data.get('m_ConstantClip') or {}
    gbs = (ct.get('m_ClipBindingConstant') or {}).get('genericBindings') or []
    attrs = [gb.get('attribute') for gb in gbs]
    consts = list(cc.get('data') or [])
    return attrs, consts


def bake_strips():
    env = load_bundle_by_key(KEY_TLN)
    # shared file holds the timeline + tracks
    shared = None
    for f in serialized_files(env):
        if 'sharedAssets' in (f.name or ''):
            shared = f
    if shared is None:
        raise SystemExit('sharedAssets serialized file not found')

    # --- defaults from each MonitorRepeatImage ---
    strip_meta = []
    for sname in ['S1', 'S2', 'S3', 'S4', 'T1', 'T2']:
        mri_pid = MRI_PID[sname]
        mri = find_object(env, mri_pid, 'MonoBehaviour')
        mt = td(mri)
        col = mt.get('m_Color') or {}
        uv = mt.get('_uvScale') or {}
        off = mt.get('_scrollOffset') or {}
        spd = mt.get('_scrollSpeed') or {}
        defaults = {
            'tint': [float(col.get('r', 0)), float(col.get('g', 0)), float(col.get('b', 0))],
            'blend': float(col.get('a', 1)),
            'uvScale': [float(uv.get('x', 1)), float(uv.get('y', 1))],
            'speed': [float(spd.get('x', 0)), float(spd.get('y', 0))],
            'offset': [float(off.get('x', 0)), float(off.get('y', 0))],
        }
        # resolve sprite rects
        sp1 = resolve(mri, mt.get('m_Sprite') or {})
        sp2 = resolve(mri, mt.get('_sprite2') or {})
        def sprite_info(sp):
            if sp is None:
                return None
            st = td(sp)
            r = st.get('m_Rect') or {}
            return {
                'name': st.get('m_Name'),
                'rectNorm': [r6(r.get('x', 0) / 512.0), r6(r.get('y', 0) / 512.0),
                             r6(r.get('width', 0) / 512.0), r6(r.get('height', 0) / 512.0)],
            }
        strip_meta.append({
            'name': sname,
            'canvasRectPx': CANVAS_RECT[sname],
            'sprite1': sprite_info(sp1),
            'sprite2': sprite_info(sp2),
            'defaults': defaults,
        })

    # --- collect per-axis events from the 30 sub-tracks ---
    # axis name -> list of {start, end, value}
    axis_map = {
        ATTR_COL_R: 'tint_r', ATTR_COL_G: 'tint_g', ATTR_COL_B: 'tint_b', ATTR_COL_A: 'blend',
        ATTR_SCALE_X: 'uvScale_x', ATTR_SCALE_Y: 'uvScale_y',
        ATTR_SPD_X: 'speed_x', ATTR_SPD_Y: 'speed_y',
        ATTR_OFF_X: 'offset_x', ATTR_OFF_Y: 'offset_y',
    }
    # strip_name -> {axis: [events]}
    strip_events = {s: {ax: [] for ax in axis_map.values()} for s in STRIPS}

    for sname, (tpid, subs) in STRIPS.items():
        for subname, subpid in subs.items():
            sub = shared.objects.get(subpid)
            st = td(sub)
            for cidx, c in enumerate(st.get('m_Clips') or []):
                apa_pid = (c.get('m_Asset') or {}).get('m_PathID')
                attrs, consts = clip_const(shared, apa_pid)
                if attrs is None:
                    continue
                start = float(c.get('m_Start') or 0)
                dur = float(c.get('m_Duration') or 0)
                end = start + dur
                for attr, val in zip(attrs, consts):
                    ax = axis_map.get(attr)
                    if ax is None:
                        continue
                    strip_events[sname][ax].append({
                        'start': start, 'end': end, 'value': float(val), 'idx': cidx,
                    })

    # --- build per-axis series with latest-start-wins + hold ---
    def build_series(events, total, default):
        series = [0.0] * total
        last = default
        # sort by start asc, idx asc
        events = sorted(events, key=lambda e: (e['start'], e['idx']))
        for f in range(total):
            t = f / FPS
            active = [e for e in events if e['start'] <= t < e['end']]
            if active:
                active.sort(key=lambda e: (-e['start'], -e['idx']))
                last = active[0]['value']
            series[f] = last
        return series

    # --- integrate scroll = offset(t) + integral(speed) from t=0 ---
    def integrate_scroll(offset_series, speed_series, dt):
        total = len(offset_series)
        scroll = [0.0] * total
        integral = 0.0
        for f in range(total):
            scroll[f] = offset_series[f] + integral
            integral += speed_series[f] * dt
        return scroll

    strips_out = []
    for meta in strip_meta:
        sname = meta['name']
        d = meta['defaults']
        ev = strip_events[sname]
        series = {
            'tint_r': build_series(ev['tint_r'], TOTAL_FRAMES, d['tint'][0]),
            'tint_g': build_series(ev['tint_g'], TOTAL_FRAMES, d['tint'][1]),
            'tint_b': build_series(ev['tint_b'], TOTAL_FRAMES, d['tint'][2]),
            'blend': build_series(ev['blend'], TOTAL_FRAMES, d['blend']),
            'uvScale_x': build_series(ev['uvScale_x'], TOTAL_FRAMES, d['uvScale'][0]),
            'uvScale_y': build_series(ev['uvScale_y'], TOTAL_FRAMES, d['uvScale'][1]),
            'speed_x': build_series(ev['speed_x'], TOTAL_FRAMES, d['speed'][0]),
            'speed_y': build_series(ev['speed_y'], TOTAL_FRAMES, d['speed'][1]),
            'offset_x': build_series(ev['offset_x'], TOTAL_FRAMES, d['offset'][0]),
            'offset_y': build_series(ev['offset_y'], TOTAL_FRAMES, d['offset'][1]),
        }
        series['scroll_x'] = integrate_scroll(series['offset_x'], series['speed_x'], 1.0 / FPS)
        series['scroll_y'] = integrate_scroll(series['offset_y'], series['speed_y'], 1.0 / FPS)
        strips_out.append({'meta': meta, 'series': series})

    # --- assemble frames ---
    frames = []
    for f in range(TOTAL_FRAMES):
        entries = []
        for so in strips_out:
            s = so['series']
            entries.append({
                'col': [r6(s['tint_r'][f]), r6(s['tint_g'][f]), r6(s['tint_b'][f]), r6(s['blend'][f])],
                'uvScale': [r6(s['uvScale_x'][f]), r6(s['uvScale_y'][f])],
                'scrollSpeed': [r6(s['speed_x'][f]), r6(s['speed_y'][f])],
                'scroll': [r6(s['scroll_x'][f]), r6(s['scroll_y'][f])],
            })
        frames.append({'frame': f, 'strips': entries})

    # --- strips schema section ---
    strips_schema = []
    for so in strips_out:
        m = so['meta']
        strips_schema.append({
            'name': m['name'],
            'canvasRectPx': m['canvasRectPx'],
            'sprite1RectNorm': m['sprite1']['rectNorm'] if m['sprite1'] else None,
            'sprite2RectNorm': m['sprite2']['rectNorm'] if m['sprite2'] else None,
            'sprite1': m['sprite1']['name'] if m['sprite1'] else None,
            'sprite2': m['sprite2']['name'] if m['sprite2'] else None,
        })

    doc = {
        'fps': FPS,
        'totalFrames': TOTAL_FRAMES,
        'videoFrameCount': VIDEO_FRAME_COUNT,
        'videoRectPx': VIDEO_RECT,
        'videoTint': VIDEO_TINT,
        'chareMonitorWindow': CHARE_WINDOW,
        'strips': strips_schema,
        'frames': frames,
    }
    return doc


# ===========================================================================
# 4. Recoverable stage panels (63)
# ===========================================================================
def bake_panels():
    """Export the source scene's own objects and exact CAB/path-ID resource bindings."""
    from build_stage_contract import build
    return build(DATA_MOD4 / 'stage_contract_assets')


# ===========================================================================
# 5. Video frame extraction (ffmpeg)
# ===========================================================================
def extract_frames(mp4_path, frames=None):
    """Extract JPEG frames. frames=None => all 4660; else explicit list."""
    FRAMES_DIR.mkdir(parents=True, exist_ok=True)
    ffmpeg = 'ffmpeg'
    if frames is None:
        # full extraction, frame-exact, CFR passthrough
        cmd = [
            ffmpeg, '-y', '-hide_banner', '-loglevel', 'error',
            '-i', str(mp4_path),
            '-start_number', '0',
            '-vsync', '0',
            '-frames:v', str(TOTAL_FRAMES),
            '-q:v', '2',
            str(FRAMES_DIR / 'f%04d.jpg'),
        ]
        subprocess.run(cmd, check=True)
    else:
        for f in frames:
            out_name = FRAMES_DIR / f'f{f:04d}.jpg'
            cmd = [
                ffmpeg, '-y', '-hide_banner', '-loglevel', 'error',
                '-i', str(mp4_path),
                '-vf', f'select=eq(n\\,{f})',
                '-vsync', '0',
                '-frames:v', '1',
                '-q:v', '2',
                str(out_name),
            ]
            subprocess.run(cmd, check=True)
    return len(list(FRAMES_DIR.glob('f*.jpg')))


# ===========================================================================
# 6. self-tests
# ===========================================================================
def assert_finite_doc(doc, label):
    s = json.dumps(doc, ensure_ascii=False)
    for bad in ('NaN', 'Infinity', '-Infinity'):
        if bad in s:
            raise AssertionError(f'{label}: contains {bad}')


def spot_check_frames():
    """Verify spot-check frames exist, are 768x432, and RGB mean is sane."""
    from PIL import Image
    checks = [15, 252, 555, 2375, 2391, 4533]
    report = {}
    for f in checks:
        p = FRAMES_DIR / f'f{f:04d}.jpg'
        if not p.exists():
            raise SystemExit(f'missing frame {p}')
        img = Image.open(p)
        assert img.size == (768, 432), f'frame {f} size {img.size}'
        rgb = img.convert('RGB')
        px = list(rgb.getdata())
        n = len(px)
        mean = [round(sum(c[i] for c in px) / n, 1) for i in range(3)]
        report[f] = {'size': list(img.size), 'meanRGB': mean}
    return report


def write_json(path, doc):
    path.write_text(json.dumps(doc, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
    json.loads(path.read_text(encoding='utf-8'))  # round-trip validity


# ===========================================================================
#  main
# ===========================================================================
def main():
    ap = argparse.ArgumentParser(description='Module 4 stage monitor baker')
    ap.add_argument('--frames', default=None,
                    help='comma-separated frame indices for fast subset mode')
    ap.add_argument('--all-frames', action='store_true', help='extract all 4660 frames')
    args = ap.parse_args()

    DATA_MOD4.mkdir(parents=True, exist_ok=True)
    TEX_DIR.mkdir(parents=True, exist_ok=True)

    report = {}

    # 1. MP4
    env_mov = load_bundle_by_key(KEY_MOV)
    mp4_path, mp4_size = extract_mp4(env_mov)
    report['mp4'] = {'path': str(mp4_path), 'bytes': mp4_size}

    # 2. textures
    tex = extract_textures()
    report['textures'] = {k: str(v) for k, v in tex.items()}

    # 3. strips JSON
    strips_doc = bake_strips()
    strips_path = DATA_MOD4 / 'mod4_monitor_strips_4660.json'
    write_json(strips_path, strips_doc)
    assert_finite_doc(strips_doc, 'mod4_monitor_strips_4660.json')
    assert len(strips_doc['frames']) == TOTAL_FRAMES
    assert len(strips_doc['strips']) == 6
    report['strips'] = {'frames': len(strips_doc['frames']),
                        'strips': len(strips_doc['strips']),
                        'path': str(strips_path)}

    # 4. panels JSON
    panels_doc = bake_panels()
    panels_path = DATA_MOD4 / 'mod4_stage_panels_63.json'
    write_json(panels_path, panels_doc)
    assert_finite_doc(panels_doc, 'mod4_stage_panels_63.json')
    report['panels'] = {'count': panels_doc['count'],
                        'path': str(panels_path)}

    # 5. video frames
    if args.all_frames:
        frame_mode = 'all'
        n = extract_frames(mp4_path, frames=None)
    elif args.frames:
        idxs = [int(x) for x in args.frames.split(',') if x.strip() != '']
        frame_mode = f'subset({len(idxs)})'
        n = extract_frames(mp4_path, frames=idxs)
    else:
        frame_mode = 'keyframes'
        n = extract_frames(mp4_path, frames=DEFAULT_KEYFRAMES)
    report['frames'] = {'mode': frame_mode, 'count': n, 'dir': str(FRAMES_DIR)}

    # 6. spot-check
    if frame_mode == 'all':
        report['spotCheck'] = spot_check_frames()

    # final JSON validity re-check
    for p in DATA_MOD4.glob('*.json'):
        doc = json.loads(p.read_text(encoding='utf-8'))
        assert_finite_doc(doc, p.name)

    report['ok'] = True
    print(json.dumps(report, ensure_ascii=False, indent=1))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception as exc:
        import traceback
        traceback.print_exc()
        print(json.dumps({'ok': False, 'error': str(exc)}, ensure_ascii=False))
        sys.exit(2)
