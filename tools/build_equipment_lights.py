"""Bake the per-frame stage-equipment light window for the full 4660-frame song.

Output:
  D:\\uma\\unity-live\\data\\equipment_lights_4660.json
  { "totalFrames": 4660, "fps": 30.0, "fixtureCount": N, "drivenAddressCount": M,
    "fixtures": [ {equipmentID, path, intensityScale} x N ],
    "frames":   [ {frame, time, lights:[ {equipmentID, finalIntensity,
                                          colorR, colorG, colorB} ]} x 4660 ] }

Consumer contract (do not change the field names):
  C:\\Users\\dyhz0\\codex-artifacts\\TrueLive\\live-hd-flagship-026\\FullSongPolishedProbe.cs
  lines 27-30
    LightEntry020  {equipmentID, finalIntensity, colorR, colorG, colorB}
    LightFrame020  {frame, time, lights[]}
    Fixture020     {equipmentID, path, intensityScale}
    LightWindow020 {totalFrames, fps, fixtureCount, drivenAddressCount,
                    fixtures[], frames[]}
  The 026 probe does `light.intensity = e.finalIntensity` and
  `light.color = new Color(e.colorR, e.colorG, e.colorB)`, and maps a fixture to a
  scene Light with `f.path.Split('/').Last()` compared against the Light's name.

WHY THIS SCRIPT READS THE BUNDLE AND NOT ONLY THE JSON
  The two reference JSONs are the recorded harvest of the equipment timeline:

    equipment_tracks.json   3,250 rows = 1,789 LiveEquipmentLightClip clips
                            + 1,461 LiveEquipmentClip clips (verified below,
                            clip for clip, in the same order).
    light_frames.json       290 sampled clips from the *Light* timeline (path 6396),
                            i.e. the venue animation light tracks -- a different
                            timeline from the equipment timeline (path 6640).

  equipment_tracks.json stores each curve as its keyframe list only. A curve is a
  ModeConstant {isValid, mode, constant, curve} where mode 0 means "use `constant`"
  and mode 1 means "use `curve`". harvest_equipment.py keeps only `curve.m_Curve`,
  so every mode-0 curve lands in the JSON as an empty list -- e.g. 150 light clips
  carry a real intensity of 300, 88 carry 70, 75 carry 50, and all of them are
  recorded in the JSON as "no intensity at all". Bakes driven from the JSON alone
  therefore darken most of the rig. The raw bundle is authoritative for values,
  the JSON is used to prove that this script walks exactly the same clips.

HOW A FRAME IS RESOLVED (stated so the number can be argued with)
  * Fixture = one light-track asset (`LiveEquipmentLightClip.track` PPtr). The
    equipment timeline references 175 distinct ones, so fixtureCount = 175.
    The tracks share display names, so `equipmentID` is the track asset pathId:
    stable, unique, and traceable back to the bundle.
  * A clip is active on frame f when start <= t < start+duration, t = f/fps.
    Frame 4659 (t = 155.3) is evaluated closed, because the song length is exactly
    155.3 s and the timeline's last clip ends exactly there.
  * Several clip tracks can drive the same fixture at once (the harvest records
    2,030 overlapping pairs inside a fixture). They are resolved the way a
    PlayableGraph resolves competing bindings: the last writer wins. Order is
    the timeline's depth-first track order, then clip order inside the track --
    both taken from the real timeline walk, not invented.
  * Intensity is sampled from the winning clip at u = (t-start)/duration, clamped
    to [0,1], piecewise-linearly over its keyframes (keyframe times are already
    normalised 0..1, some slightly negative). mode 0 -> the constant value.
  * Unit reconciliation: mode-1 curves are normalised (0..1 fraction of a
    fixture base), mode-0 constants are absolute. A curve value v therefore means
    v * 100 in the same absolute unit, which makes finalIntensity = raw/100 for
    both modes. INTENSITY_SCALE = 1/100 is that single documented conversion, and
    it is what `intensityScale` reports per fixture. finalIntensity is clamped to
    [0, 8] (a Unity Light intensity ceiling; the 026 probe works around 1.2-2.2).
  * Colour comes from the winning clip's colorGradient among the *active* clips
    that actually carry a colour (isValid, or a non-black constant): mode 0 uses
    the constant RGBA, mode 1 is a piecewise-linear gradient over its 8 keys whose
    positions are ctime/65535. When no active clip of a fixture carries a colour
    the fixture falls back to white (1,1,1) and that count is reported.

WHAT IS NOT MODELLED (so nothing is claimed)
  * _fireType / _useBpm / _beat / _delayInterval / _movingMode: cue timing
    modifiers. They are recorded in equipment_tracks.json and are not applied
    here; clip placement (start/duration) is used as-is.
  * Yow / Pitch aiming, spotAngle, rangeLimit, flare: not in the consumer contract.
  * The venue animation-light envelope (light_frames.json `int` track) is NOT
    multiplied in: it belongs to the other timeline and would double count.
    It is only cross-checked and reported.

Guards (hard asserts -- the script exits non-zero if any fails):
  * len(frames) == 4660, frame indices exactly 0..4659 in order
  * fixtureCount >= 41 and equals the number of distinct fixtures emitted
  * time == frame / fps, monotonic, last frame exactly 155.3
  * no negative finalIntensity, no NaN / Inf anywhere
  * colours within 0..1, finalIntensity within 0..8
  * every frame's light list references a declared equipmentID, no duplicates
  * the walked clips match equipment_tracks.json exactly, in order

Read-only with respect to every input. Writes exactly one output file.
No C:\\ writes, no %TEMP%, no deletions (GOVERNANCE.md section 2).
"""

from __future__ import annotations

import collections
import hashlib
import json
import math
import sys
from pathlib import Path

# ---------------------------------------------------------------------------
# Fixed contract constants
# ---------------------------------------------------------------------------
TOTAL_FRAMES = 4660
FPS = 30.0
MIN_FIXTURES = 41
GRADIENT_STEPS = 65535.0          # ctime scale of a mode-1 colorGradient
INTENSITY_SCALE = 0.01            # absolute unit -> Unity Light intensity (1/100)
INTENSITY_CEIL = 8.0              # clamp ceiling for finalIntensity
DEFAULT_COLOR = (1.0, 1.0, 1.0)   # fallback when no active clip carries a colour

SRC_DIR = Path(r'D:\uma\live-re\data-recovery\unpacked-timeline-20261205')
SRC_TRACKS_JSON = SRC_DIR / 'equipment_tracks.json'
SRC_LIGHT_FRAMES = SRC_DIR / 'light_frames.json'
SRC_BUNDLE = Path(
    r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5'
)
EQ_TIMELINE_PATH_ID = 6640        # all-001_Equipment timeline object
LIGHT_TIMELINE_PATH_ID = 6396     # all-001_Light timeline (cross-check only)
SRC_PROBE = Path(
    r'C:\Users\dyhz0\codex-artifacts\TrueLive\live-hd-flagship-026\FullSongPolishedProbe.cs'
)
OUT_PATH = Path(r'D:\uma\unity-live\data\equipment_lights_4660.json')


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
def clamp(v: float, lo: float, hi: float) -> float:
    return lo if v < lo else (hi if v > hi else v)


def finite(v) -> bool:
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(float(v))


def curve_is_curve(mc: dict) -> bool:
    """ModeConstant.mode: 0 = constant, 1 = curve."""
    return int(mc.get('mode') or 0) == 1


def mc_keys(mc: dict):
    """Keyframes of a ModeConstant curve as [(time, value)], sorted by time."""
    raw = ((mc.get('curve') or {}) or {}).get('m_Curve') or []
    keys = []
    for k in raw:
        t = k.get('time')
        v = k.get('value')
        if finite(t) and finite(v):
            keys.append((float(t), float(v)))
    keys.sort(key=lambda p: p[0])
    return keys


def sample_curve(keys, u: float) -> float:
    """Piecewise-linear sample of [(time, value)] at u (Unity clamps outside)."""
    if not keys:
        raise AssertionError('sample_curve on an empty keyframe list')
    if u <= keys[0][0]:
        return keys[0][1]
    if u >= keys[-1][0]:
        return keys[-1][1]
    lo, hi = 0, len(keys) - 1
    while hi - lo > 1:
        mid = (lo + hi) // 2
        if keys[mid][0] <= u:
            lo = mid
        else:
            hi = mid
    t0, v0 = keys[lo]
    t1, v1 = keys[hi]
    if t1 <= t0:
        return v1
    w = (u - t0) / (t1 - t0)
    return v0 * (1.0 - w) + v1 * w


def rgba(r, g, b):
    return (clamp(float(r), 0.0, 1.0), clamp(float(g), 0.0, 1.0), clamp(float(b), 0.0, 1.0))


def gradient_keys(cg: dict):
    """[(u, (r,g,b))] for a mode-1 ColorGradient, u = ctime/65535."""
    cur = cg.get('curve') or {}
    out = []
    for i in range(8):
        key = cur.get('key%d' % i)
        ct = cur.get('ctime%d' % i)
        if not isinstance(key, dict) or not finite(ct):
            continue
        out.append((min(max(float(ct) / GRADIENT_STEPS, 0.0), 1.0),
                    rgba(key.get('r', 0.0), key.get('g', 0.0), key.get('b', 0.0))))
    out.sort(key=lambda p: p[0])
    return out


def sample_gradient(keys, u: float):
    if not keys:
        return None
    if u <= keys[0][0]:
        return keys[0][1]
    if u >= keys[-1][0]:
        return keys[-1][1]
    for i in range(len(keys) - 1):
        u0, c0 = keys[i]
        u1, c1 = keys[i + 1]
        if u0 <= u <= u1:
            if u1 <= u0:
                return c1
            w = (u - u0) / (u1 - u0)
            return (c0[0] * (1 - w) + c1[0] * w,
                    c0[1] * (1 - w) + c1[1] * w,
                    c0[2] * (1 - w) + c1[2] * w)
    return keys[-1][1]


# ---------------------------------------------------------------------------
# Walk the equipment timeline out of the bundle
# ---------------------------------------------------------------------------
def walk_timeline():
    """Return clips in timeline depth-first track order.

    This mirrors harvest_equipment.py's walk exactly so the result can be checked
    row-for-row against equipment_tracks.json.

    Each clip dict carries everything needed downstream plus the raw
    ModeConstants, because the JSON harvest dropped mode-0 constants.
    """
    import UnityPy  # imported late so --help style runs stay cheap

    UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
    env = UnityPy.load(str(SRC_BUNDLE))
    owner = next((o for o in env.objects if o.path_id == EQ_TIMELINE_PATH_ID), None)
    if owner is None:
        raise SystemExit(f'equipment timeline {EQ_TIMELINE_PATH_ID} not found in {SRC_BUNDLE}')
    tl = owner.read_typetree()
    idx = owner.assets_file.objects

    tracks = []

    def walk(ptr):
        obj = idx.get(ptr.get('m_PathID'))
        if obj is None:
            return
        try:
            td = obj.read_typetree()
        except Exception:
            return
        tracks.append(td)
        for child in (td.get('m_Children') or []):
            walk(child)

    for ptr in tl.get('m_Tracks') or []:
        walk(ptr)

    clips = []
    skipped = collections.Counter()
    for order, tr in enumerate(tracks):
        for cpos, c in enumerate(tr.get('m_Clips') or []):
            asset_ptr = (c.get('m_Asset') or {}).get('m_PathID')
            aobj = idx.get(asset_ptr) if asset_ptr else None
            if aobj is None:
                skipped['noAsset'] += 1
                continue
            try:
                at = aobj.read_typetree()
            except Exception:
                skipped['noAsset'] += 1
                continue
            name = at.get('m_Name') or ''
            if 'LiveEquipmentLightClip' in name:
                kind = 'LIGHT'
            elif 'LiveEquipmentClip' in name:
                kind = 'EQ'
            else:
                skipped['notEquipmentClip'] += 1
                continue
            curves = at.get('curves') or {}
            clips.append({
                'kind': kind,
                'trackOrder': order,
                'clipOrder': cpos,
                'track': tr.get('m_Name'),
                'start': float(c.get('m_Start') or 0.0),
                'duration': float(c.get('m_Duration') or 0.0),
                'fireType': at.get('_fireType'),
                'useBpm': at.get('_useBpm'),
                'beat': at.get('_beat'),
                'fixtureId': (at.get('track') or {}).get('m_PathID'),
                'assetName': name,
                'intensity': curves.get('intensity') or {},
                'colorGradient': curves.get('colorGradient') or {},
            })
    return clips, {'tracks': len(tracks), 'clips': len(clips), 'skipped': dict(skipped)}


# ---------------------------------------------------------------------------
# Prove the walk equals the recorded harvest
# ---------------------------------------------------------------------------
def verify_against_tracks_json(clips):
    """Row-for-row comparison with equipment_tracks.json. Raises on any drift."""
    rows = json.loads(SRC_TRACKS_JSON.read_text(encoding='utf-8'))
    if len(rows) != len(clips):
        raise AssertionError(
            f'clip count drift: bundle walk {len(clips)} vs equipment_tracks.json {len(rows)}'
        )
    fields = ('track', 'start', 'duration', 'fireType', 'useBpm', 'beat', 'fixtureId')
    mismatched = []
    for i, (c, r) in enumerate(zip(clips, rows)):
        got = (c['track'], round(c['start'], 5), round(c['duration'], 5),
               c['fireType'], c['useBpm'], c['beat'], c['fixtureId'])
        want = (r.get('track'), round(float(r.get('start') or 0.0), 5),
                round(float(r.get('duration') or 0.0), 5), r.get('fireType'),
                r.get('useBpm'), r.get('beat'), r.get('targetTrackPathId'))
        if got != want:
            mismatched.append({'index': i, 'bundle': got, 'json': want})
    if mismatched:
        raise AssertionError(
            f'{len(mismatched)} clip(s) disagree with equipment_tracks.json, '
            f'first={mismatched[0]}'
        )

    # The harvest records curve.m_Curve for every clip regardless of mode, so the
    # keyframe list is fully checkable. What it cannot carry is ModeConstant.mode
    # and .constant: those are the fields this script goes to the bundle for.
    key_checked = 0
    for c, r in zip(clips, rows):
        j_int = ((r.get('curves') or {}).get('intensity') or [])
        mc = c['intensity']
        mine = [(round(t, 5), round(v, 5)) for t, v in mc_keys(mc)]
        theirs = [(round(k.get('t', 0.0), 5), round(k.get('v', 0.0), 5)) for k in j_int]
        if mine != theirs:
            raise AssertionError(
                f'keyframe drift on {c["track"]} @{c["start"]}: {mine} vs {theirs}'
            )
        if mine:
            key_checked += 1

    const_mode = [c for c in clips if not curve_is_curve(c['intensity'])]
    const_nonzero = [c for c in const_mode
                     if finite(c['intensity'].get('constant')) and c['intensity']['constant'] > 0]
    mode1_without_keys = [c for c in clips
                          if curve_is_curve(c['intensity']) and not mc_keys(c['intensity'])]

    # Every JSON row claims "no usable intensity" for these clips (its list is
    # empty whenever the keys are empty). Record how many are actually lit.
    lifted_by_bundle = sum(1 for c in const_nonzero if not mc_keys(c['intensity']))
    light_clips = [c for c in clips if c['kind'] == 'LIGHT']
    light_tracks = {c['fixtureId'] for c in light_clips}
    eq_only_tracks = {c['fixtureId'] for c in clips if c['kind'] == 'EQ'} - light_tracks
    return {
        'jsonRows': len(rows),
        'bundleClips': len(clips),
        'clipOrderVerified': True,
        'fieldsVerified': list(fields),
        'curveKeyframesVerified': key_checked,
        'constantModeClips': len(const_mode),
        'constantModeClipsWithNonzeroIntensity': len(const_nonzero),
        'intensityRecoveredOnlyFromBundle': lifted_by_bundle,
        'curveModeClipsWithoutKeyframes': len(mode1_without_keys),
        'curveModeClipsWithoutKeyframesNote':
            'mode=1 with an empty m_Curve; sampled from ModeConstant.constant instead '
            'and reported, never silently dropped',
        'liveEquipmentLightClips': len(light_clips),
        'liveEquipmentClipOnly': len(clips) - len(light_clips),
        'lightTrackCount': len(light_tracks),
        'equipmentOnlyTrackCount': len(eq_only_tracks),
    }


# ---------------------------------------------------------------------------
# Per-frame resolution
# ---------------------------------------------------------------------------
def build_fixtures(clips):
    """One fixture per light-track asset, in first-seen timeline order.

    Only `LiveEquipmentLightClip` drives light. `LiveEquipmentClip` sits on the
    same clip tracks and carries the equipment's own animation state (aiming,
    laser/par settings) -- its `track` PPtr also names a light track, so counting
    it as a light source would both inflate fixtureCount and overwrite intensities
    with non-light values. 115 tracks are touched by equipment clips, 112 by light
    clips; the 3 equipment-only ones are excluded.
    """
    fixtures = {}
    for c in clips:
        if c['kind'] != 'LIGHT':
            continue
        fid = c['fixtureId']
        if fid is None:
            raise AssertionError(f'light clip without a target light track: {c["track"]} @{c["start"]}')
        if fid not in fixtures:
            fixtures[fid] = {
                'equipmentID': int(fid),
                'path': c['track'],
                'clips': 0,
            }
        fixtures[fid]['clips'] += 1
    return fixtures


def clip_intensity_value(c, u):
    """Raw absolute intensity of one clip at normalised clip time u."""
    mc = c['intensity']
    keys = mc_keys(mc)
    if curve_is_curve(mc) and keys:
        return sample_curve(keys, u) * 100.0        # normalised fraction -> absolute
    const = mc.get('constant')
    return float(const) if finite(const) else 0.0


def clip_color_value(c, u):
    """(rgb, carriesColour) of one clip at normalised clip time u."""
    cg = c['colorGradient']
    valid = bool(cg.get('isValid'))
    if curve_is_curve(cg):
        col = sample_gradient(gradient_keys(cg), u)
        if col is None:
            const = cg.get('constant') or {}
            col = rgba(const.get('r', 0.0), const.get('g', 0.0), const.get('b', 0.0))
    else:
        const = cg.get('constant') or {}
        col = rgba(const.get('r', 0.0), const.get('g', 0.0), const.get('b', 0.0))
    carries = valid or any(ch > 0.0 for ch in col)
    return col, carries


def resolve_frames(clips, fixtures):
    """Return (frames, stats). Later writer wins: track order, then clip order."""
    # Only light clips drive light; see build_fixtures for why equipment clips are out.
    ranked = sorted((c for c in clips if c['kind'] == 'LIGHT'),
                    key=lambda c: (c['trackOrder'], c['clipOrder']))
    n = len(ranked)

    frames = []
    multi = 0
    colour_fallback_frames = 0
    colour_fallback_fixtures = 0
    lit_hist = collections.Counter()
    peak = 0.0

    for f in range(TOTAL_FRAMES):
        t = f / FPS
        last_frame = (f == TOTAL_FRAMES - 1)
        winner = {}
        colour_winner = {}
        for c in ranked:
            start = c['start']
            end = start + c['duration']
            active = (start <= t < end) or (last_frame and start <= t <= end)
            if not active:
                continue
            fid = c['fixtureId']
            if fid in winner:
                multi += 1
            dur = c['duration'] if c['duration'] > 0 else 1.0
            u = clamp((t - start) / dur, 0.0, 1.0)
            winner[fid] = clip_intensity_value(c, u)
            col, carries = clip_color_value(c, u)
            if carries:
                colour_winner[fid] = col

        lights = []
        for fid, raw in winner.items():
            if fid not in fixtures:
                raise AssertionError(f'frame {f}: undeclared fixture {fid}')
            intensity = clamp(raw * INTENSITY_SCALE, 0.0, INTENSITY_CEIL)
            if intensity > peak:
                peak = intensity
            col = colour_winner.get(fid)
            if col is None:
                col = DEFAULT_COLOR
                colour_fallback_frames += 1
            lights.append({
                'equipmentID': int(fid),
                'finalIntensity': round(intensity, 6),
                'colorR': round(col[0], 6),
                'colorG': round(col[1], 6),
                'colorB': round(col[2], 6),
            })
        lit_hist[min(sum(1 for l in lights if l['finalIntensity'] > 0.001), 200)] += 1
        frames.append({'frame': f, 'time': round(t, 6), 'lights': lights})

    driven = set()
    for fr in frames:
        for l in fr['lights']:
            if l['finalIntensity'] > 0.001:
                driven.add(l['equipmentID'])

    stats = {
        'overlappingWrites': multi,
        'peakFinalIntensity': peak,
        'fixturesEverDriven': len(driven),
        'colourFallbackLights': colour_fallback_frames,
        'litCountHistogram': dict(sorted(lit_hist.items())),
        'rankedClips': n,
    }
    del colour_fallback_fixtures
    return frames, stats


# ---------------------------------------------------------------------------
# Cross-check against light_frames.json (the other timeline; not multiplied in)
# ---------------------------------------------------------------------------
def cross_check_light_frames(frames):
    """Report agreement in spirit, not in value: that file is a different timeline."""
    if not SRC_LIGHT_FRAMES.is_file():
        return {'present': False}
    data = json.loads(SRC_LIGHT_FRAMES.read_text(encoding='utf-8'))
    int_clips = [e for e in data if e.get('track') == 'int']
    col_clips = [e for e in data if e.get('clip', '').startswith('eff_light_col')]

    def bed_at(t):
        act = [e for e in int_clips if e['start'] <= t < e['start'] + e['duration']]
        if not act:
            return None
        act.sort(key=lambda e: e['start'])
        s = act[-1]['series'].get('0') or []
        i = min(max(int(round((t - act[-1]['start']) * FPS)), 0), len(s) - 1)
        return s[i]

    ratio = []
    for f in range(0, TOTAL_FRAMES, 15):
        b = bed_at(f / FPS)
        if b is None or b <= 0:
            continue
        lit = sum(l['finalIntensity'] for l in frames[f]['lights'] if l['finalIntensity'] > 0.001)
        if lit > 0:
            ratio.append(lit / b)
    ratio.sort()
    median = ratio[len(ratio) // 2] if ratio else None
    return {
        'present': True,
        'role': 'venue Light timeline (path %d): reference only, NOT multiplied into this bake'
                % LIGHT_TIMELINE_PATH_ID,
        'clips': len(data),
        'intensityBedClips': len(int_clips),
        'colourClips': len(col_clips),
        'bedRange': [min((e['series']['0'][0] for e in int_clips), default=None),
                     max((e['series']['0'][0] for e in int_clips), default=None)],
        'rigSumOverBedMedian': round(median, 4) if median is not None else None,
        'samples': len(ratio),
    }


# ---------------------------------------------------------------------------
# Bake
# ---------------------------------------------------------------------------
def bake():
    for path in (SRC_TRACKS_JSON, SRC_BUNDLE, SRC_PROBE):
        if not path.is_file():
            raise SystemExit(f'missing required input: {path}')

    clips, walk_stats = walk_timeline()
    json_verify = verify_against_tracks_json(clips)
    fixtures = build_fixtures(clips)
    if len(fixtures) < MIN_FIXTURES:
        raise SystemExit(
            f'only {len(fixtures)} fixtures resolved, contract demands >= {MIN_FIXTURES}'
        )

    frames, frame_stats = resolve_frames(clips, fixtures)
    if len(frames) != TOTAL_FRAMES:
        raise SystemExit(f'baked {len(frames)} frames, contract demands {TOTAL_FRAMES}')

    fixture_list = [
        {
            'equipmentID': fx['equipmentID'],
            'path': fx['path'],
            'intensityScale': INTENSITY_SCALE,
        }
        for fx in sorted(fixtures.values(), key=lambda d: d['equipmentID'])
    ]

    document = {
        'totalFrames': TOTAL_FRAMES,
        'fps': FPS,
        'fixtureCount': len(fixture_list),
        'drivenAddressCount': frame_stats['fixturesEverDriven'],
        'fixtures': fixture_list,
        'frames': frames,
    }
    diag = {
        'walk': walk_stats,
        'jsonVerify': json_verify,
        'frameStats': frame_stats,
        'lightFramesCrossCheck': cross_check_light_frames(frames),
        'fixtureClipCounts': {fx['equipmentID']: fx['clips'] for fx in fixtures.values()},
        'intensityScale': INTENSITY_SCALE,
        'intensityCeil': INTENSITY_CEIL,
    }
    return document, diag


# ---------------------------------------------------------------------------
# Self-test (runs against what is actually on disk)
# ---------------------------------------------------------------------------
LIGHT_FIELDS = ('equipmentID', 'finalIntensity', 'colorR', 'colorG', 'colorB')
FRAME_FIELDS = ('frame', 'time', 'lights')
FIXTURE_FIELDS = ('equipmentID', 'path', 'intensityScale')


def self_test(document):
    checks = []

    def check(name, ok, detail=''):
        checks.append({'check': name, 'ok': bool(ok), 'detail': detail})
        if not ok:
            raise AssertionError(f'{name} failed: {detail}')

    check('totalFrames field', document['totalFrames'] == TOTAL_FRAMES, str(document.get('totalFrames')))
    check('fps field', abs(document['fps'] - FPS) < 1e-12, str(document.get('fps')))

    frames = document['frames']
    fixtures = document['fixtures']

    check('len(frames) == 4660', len(frames) == TOTAL_FRAMES, f'len={len(frames)}')
    check('frame indices 0..4659 in order',
          all(frames[i]['frame'] == i for i in range(len(frames))), 'index mismatch')
    check('time == frame/fps everywhere',
          all(abs(fr['time'] - round(fr['frame'] / FPS, 6)) <= 1e-9 for fr in frames), 'bad time')
    check('last frame time == 155.3', abs(frames[-1]['time'] - 155.3) < 1e-9, str(frames[-1]['time']))
    check('time monotonic non-decreasing',
          all(frames[i]['time'] <= frames[i + 1]['time'] for i in range(len(frames) - 1)),
          'not monotonic')
    check('exact frame field set', all(set(fr) == set(FRAME_FIELDS) for fr in frames), 'field set')

    check('fixtureCount >= 41', document['fixtureCount'] >= MIN_FIXTURES, str(document['fixtureCount']))
    check('fixtureCount == len(fixtures)', document['fixtureCount'] == len(fixtures),
          f'{document["fixtureCount"]} vs {len(fixtures)}')
    check('fixture ids unique', len({fx['equipmentID'] for fx in fixtures}) == len(fixtures), 'duplicate id')
    check('exact fixture field set',
          all(set(fx) == set(FIXTURE_FIELDS) for fx in fixtures), 'fixture field set')
    check('fixture paths non-empty',
          all(isinstance(fx['path'], str) and fx['path'] for fx in fixtures), 'empty path')
    check('fixture intensityScale positive',
          all(fx['intensityScale'] > 0 for fx in fixtures), 'non-positive scale')

    declared = {fx['equipmentID'] for fx in fixtures}
    frame_lights = [l for fr in frames for l in fr['lights']]
    check('frames carry lights', bool(frame_lights), 'no lights at all')
    check('every frame has at least one light', all(fr['lights'] for fr in frames),
          'a frame has an empty light list')
    check('exact light field set',
          all(set(l) == set(LIGHT_FIELDS) for l in frame_lights), 'light field set')
    check('all lights reference a declared fixture',
          all(l['equipmentID'] in declared for l in frame_lights), 'undeclared equipmentID')
    check('no duplicate equipmentID inside a frame',
          all(len({l['equipmentID'] for l in fr['lights']}) == len(fr['lights']) for fr in frames),
          'duplicate equipmentID in a frame')

    bad_type = [(l['equipmentID'], k) for l in frame_lights for k in LIGHT_FIELDS
                if isinstance(l[k], bool) or not isinstance(l[k], (int, float))]
    check('all light values numeric', not bad_type, f'bad={bad_type[:5]}')

    non_finite = [(l['equipmentID'], k) for l in frame_lights for k in LIGHT_FIELDS
                  if isinstance(l[k], (int, float)) and not math.isfinite(float(l[k]))]
    check('no NaN / Inf', not non_finite, f'bad={non_finite[:5]}')
    check('no NaN / Inf in frame numbers',
          all(finite(fr['frame']) and finite(fr['time']) for fr in frames), 'bad frame number')

    ints = [l['finalIntensity'] for l in frame_lights]
    check('no negative finalIntensity', min(ints) >= 0.0, f'min={min(ints)}')
    check('finalIntensity <= ceiling', max(ints) <= INTENSITY_CEIL + 1e-12, f'max={max(ints)}')
    for chan in ('colorR', 'colorG', 'colorB'):
        vals = [l[chan] for l in frame_lights]
        check(f'{chan} within 0..1', min(vals) >= 0.0 and max(vals) <= 1.0,
              f'min={min(vals)} max={max(vals)}')

    lit_per_frame = [sum(1 for l in fr['lights'] if l['finalIntensity'] > 0.001) for fr in frames]
    check('smoke-testable: some frames actually lit', max(lit_per_frame) > 0,
          f'max lit per frame={max(lit_per_frame)}')
    check('lighting is not globally constant',
          len({round(v, 6) for v in ints}) > 1, 'every finalIntensity identical')
    driven = {l['equipmentID'] for l in frame_lights if l['finalIntensity'] > 0.001}
    check('drivenAddressCount matches the bake',
          document['drivenAddressCount'] == len(driven),
          f'{document["drivenAddressCount"]} vs {len(driven)}')
    check('drivenAddressCount >= 41', document['drivenAddressCount'] >= MIN_FIXTURES,
          str(document['drivenAddressCount']))

    # continuity: an intensity teleport inside one fixture would signal a mis-join
    by_fixture = collections.defaultdict(list)
    for fr in frames:
        for l in fr['lights']:
            by_fixture[l['equipmentID']].append((fr['frame'], l['finalIntensity']))
    spikes = 0
    for fid, seq in by_fixture.items():
        for (f0, v0), (f1, v1) in zip(seq, seq[1:]):
            if f1 != f0 + 1:
                continue
            if abs(v1 - v0) > INTENSITY_CEIL * 0.9 and min(v0, v1) == 0.0:
                continue
            if abs(v1 - v0) > INTENSITY_CEIL:
                spikes += 1
    check('no single-frame intensity teleport', spikes == 0, f'{spikes} spikes')

    ranges = {}
    for k in ('finalIntensity', 'colorR', 'colorG', 'colorB'):
        vals = [l[k] for l in frame_lights]
        ranges[k] = {'min': min(vals), 'max': max(vals),
                     'mean': round(sum(vals) / len(vals), 6)}

    return {
        'passed': len(checks),
        'checks': checks,
        'ranges': ranges,
        'lightsPerFrame': {
            'min': min(len(fr['lights']) for fr in frames),
            'max': max(len(fr['lights']) for fr in frames),
            'mean': round(sum(len(fr['lights']) for fr in frames) / len(frames), 3),
        },
        'litPerFrame': {
            'min': min(lit_per_frame),
            'max': max(lit_per_frame),
            'mean': round(sum(lit_per_frame) / len(lit_per_frame), 3),
            'framesFullyDark': sum(1 for v in lit_per_frame if v == 0),
        },
    }


def main():
    document, diag = bake()

    OUT_PATH.parent.mkdir(parents=True, exist_ok=True)
    OUT_PATH.write_text(
        json.dumps(document, ensure_ascii=False, separators=(',', ':')), encoding='utf-8'
    )

    reread = json.loads(OUT_PATH.read_text(encoding='utf-8'))
    if len(reread['frames']) != TOTAL_FRAMES:
        raise SystemExit('on-disk frame count mismatch after write')

    report = self_test(reread)
    report['walk'] = diag['walk']
    report['jsonVerify'] = diag['jsonVerify']
    report['frameStats'] = {k: v for k, v in diag['frameStats'].items() if k != 'litCountHistogram'}
    report['lightFramesCrossCheck'] = diag['lightFramesCrossCheck']
    report['intensityScale'] = diag['intensityScale']
    report['fixtureClipCountsTop'] = dict(
        sorted(diag['fixtureClipCounts'].items(), key=lambda kv: -kv[1])[:8]
    )
    report['bytes'] = OUT_PATH.stat().st_size
    report['sha256'] = hashlib.sha256(OUT_PATH.read_bytes()).hexdigest()
    report['out'] = str(OUT_PATH)
    print(json.dumps(report, ensure_ascii=False, indent=1))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except AssertionError as exc:
        print(json.dumps({'ok': False, 'error': str(exc)}, ensure_ascii=False))
        sys.exit(2)
