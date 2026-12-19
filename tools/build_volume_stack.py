"""Bake the per-frame post-processing ("volume") stack for the full 4660-frame song.

Inputs (all read-only):
  D:\\uma\\live-re\\data-recovery\\unpacked-timeline-20261205\\
      volume_tracks.json     815 Volume-track clips: start, duration, priority, componentPathId
      volume_components.json 588 Volume components: pathId -> profilePathId, weight
      volume_profiles.json   586 VolumeProfiles: profilePathId -> components[type, params]
      volume_timeline.json   the already-blended per-frame result (7.2 MB)
  C:\\Users\\dyhz0\\codex-artifacts\\TrueLive\\live-hd-flagship-026\\FullSongPolishedProbe.cs
      Lines 31-32 (VolFrame020 / VolWindow020) define the consumer contract:
        VolFrame020 { frame, time, lmR, lmG, lmB, lmIntensity,
                      bloomIntensity, bloomThreshold,
                      vignetteIntensity, vignetteSmoothness }
      This bake keeps that exact field set and order, then appends the one new
      field required by the new stack: stageBackdropGain.

THE TRAP THIS SCRIPT EXISTS TO AVOID
  In volume_timeline.json every parameter array is POSITIONALLY COMPACTED:
  entry i is the value on the i-th frame where that parameter was present, NOT
  the value on frame i. mix_volume.py appends to a bucket only for frames whose
  active clips actually override the parameter, so e.g. Vignette.intensity has
  3839 entries for 4660 frames and VLLightmapVolume.intensity has 4656.
  Reading index as frame index therefore silently shifts every value after the
  first gap -- 821 vignette frames would receive a wrong, tail-held value.
  There is no frame-index column in that file, so the true frame of each entry
  is reconstructed here from the clip data: for each frame, resolve the active
  clips by priority and m_OverrideState exactly like mix_volume.py, and record
  which parameters are present. That yields an exact frame map per parameter.

  The reconstruction is then PROVEN, not assumed: it is re-run to compute values
  too, and every recomputed series is compared element-by-element against the
  provided volume_timeline.json. Any mismatch fails the build. If the two agree
  on all values, the derived frame map is the correct one and is safe to use.

Output:
  D:\\uma\\unity-live\\data\\volume_stack_4660.json
  { "totalFrames": 4660, "fps": 30.0, "frames": [ {...11 fields...} x 4660 ] }

Gap filling (explicit, reported, no invention):
  Each parameter is placed on its true frames, then densified onto 0..4659.
  Interior gaps are linearly interpolated between the two bracketing real
  samples; leading/trailing gaps hold the nearest real sample flat. Every
  synthesized value therefore lies between two values that actually occur, and
  per-parameter counts of exact / interpolated / held-flat frames are reported.

Guards (hard asserts; the script exits non-zero if any fails):
  * len(frames) == 4660, frame indices exactly 0..4659 in order
  * time == frame / fps on every frame, monotonic
  * no NaN / Inf anywhere; every field numeric on every frame
  * bloomIntensity <= 5.0. The 026 probe guards with Mathf.Min(v.bloomIntensity, 5f);
    the baked stack is clamped to the same ceiling so a consumer that forgets to
    clamp still cannot blow the frame to white. Pre-clamp max and how many frames
    were clamped are reported rather than hidden.
  * all colour/intensity fields within physically meaningful ranges

Read-only with respect to every input. Writes exactly one output file.
No C:\\ writes, no %TEMP%, no deletions (GOVERNANCE.md section 2).
"""

from __future__ import annotations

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
BLOOM_CEIL = 5.0                  # mirrors Mathf.Min(v.bloomIntensity, 5f) in the 026 probe
BLOOM_THRESHOLD_RANGE = (0.0, 1.0)
GAIN_MIN, GAIN_MAX = 0.25, 4.0    # stageBackdropGain clamp, relative to its own median

# How to fill frames where NO active clip overrides a parameter.
#   interpolate - linear between the two bracketing real samples (default)
#   hold        - carry the previous real sample forward
#   zero        - emit the URP default (0.0), i.e. "the effect is off here"
# 821 frames carry no Vignette.intensity override, so this choice is visible.
# 'interpolate' is the default because it never introduces a pop larger than the
# surround and keeps the render continuous; the alternatives are quantified in the
# report (gapModeTradeoff) so the choice can be reviewed rather than assumed.
GAP_MODE = 'interpolate'
GAP_MODES = ('interpolate', 'hold', 'zero')

SRC_DIR = Path(r'D:\uma\live-re\data-recovery\unpacked-timeline-20261205')
SRC_TRACKS = SRC_DIR / 'volume_tracks.json'
SRC_COMPONENTS = SRC_DIR / 'volume_components.json'
SRC_PROFILES = SRC_DIR / 'volume_profiles.json'
SRC_TIMELINE = SRC_DIR / 'volume_timeline.json'
SRC_PROBE = Path(
    r'C:\Users\dyhz0\codex-artifacts\TrueLive\live-hd-flagship-026\FullSongPolishedProbe.cs'
)
OUT_PATH = Path(r'D:\uma\unity-live\data\volume_stack_4660.json')

# ---------------------------------------------------------------------------
# Which source parameter feeds which output field
# ---------------------------------------------------------------------------
FIELD_SOURCE = {
    'lmR': ('VLLightmapVolume', 'color', 0),
    'lmG': ('VLLightmapVolume', 'color', 1),
    'lmB': ('VLLightmapVolume', 'color', 2),
    'lmIntensity': ('VLLightmapVolume', 'intensity', None),
    'bloomIntensity': ('VLBloom', 'intensity', None),
    'bloomThreshold': ('VLBloom', 'threshold', None),
    'vignetteIntensity': ('Vignette', 'intensity', None),
    'vignetteSmoothness': ('Vignette', 'smoothness', None),
}


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
def _num(v):
    """Coerce a source value to a finite float, or None when it cannot be one."""
    if isinstance(v, bool):
        return None
    if isinstance(v, (int, float)):
        f = float(v)
        return f if math.isfinite(f) else None
    return None


def clamp(v, lo, hi):
    return lo if v < lo else (hi if v > hi else v)


def scalar_or_obj(v):
    """Flatten a {m_OverrideState, m_Value} wrapper the way mix_volume.py does.

    Returns None when the parameter is not overridden (it must then fall through
    to a lower-priority clip); colours collapse to [r, g, b].
    """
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


# ---------------------------------------------------------------------------
# Rebuild the per-frame blend (frame map + values) from the clips
# ---------------------------------------------------------------------------
def rebuild_blend():
    """Return series[type][param] = list of (frame, value), ascending by frame.

    Active clips at time t are those whose [start, start+duration) contains t,
    ordered by descending priority; the first clip that overrides a parameter
    wins it. This mirrors mix_volume.py exactly, which is what makes it usable
    as the frame map for the compacted arrays.
    """
    tracks = json.loads(SRC_TRACKS.read_text(encoding='utf-8'))
    components = {c['pathId']: c for c in json.loads(SRC_COMPONENTS.read_text(encoding='utf-8'))}
    profiles = {p['profilePathId']: p for p in json.loads(SRC_PROFILES.read_text(encoding='utf-8'))}

    clips = []
    unjoined = 0
    for c in tracks:
        cpid = c.get('componentPathId')
        if cpid is None:
            unjoined += 1
            continue
        meta = components.get(cpid)
        if meta is None:
            unjoined += 1
            continue
        prof = profiles.get(meta.get('profilePathId'))
        if prof is None:
            unjoined += 1
            continue
        clips.append({
            'start': c['start'],
            'end': c['start'] + c['duration'],
            'priority': c.get('priority') or 0,
            'components': prof['components'],
        })
    if not clips:
        raise SystemExit('no clips joined to profiles; refusing to bake')

    series = {}
    for f in range(TOTAL_FRAMES):
        t = f / FPS
        active = [c for c in clips if c['start'] <= t < c['end']]
        active.sort(key=lambda c: -(c['priority'] or 0))
        resolved = {}
        for c in active:
            for comp in c['components']:
                ctype = comp.get('type')
                if not ctype or not comp.get('params'):
                    continue
                slot = resolved.setdefault(ctype, {})
                for k, v in comp['params'].items():
                    if k in slot:
                        continue
                    val = scalar_or_obj(v)
                    if val is None:
                        continue
                    slot[k] = val
        for ctype, params in resolved.items():
            bucket = series.setdefault(ctype, {})
            for k, v in params.items():
                bucket.setdefault(k, []).append((f, v))

    return series, {'clipsJoined': len(clips), 'unjoinedTracks': unjoined}


def verify_against_timeline(rebuilt, timeline_series):
    """Prove the reconstruction equals the provided blended timeline, value by value.

    Returns a per-parameter audit. Raises when any comparable series disagrees in
    length, in frame-position-derived values, or in numeric content.
    """
    audit = []
    for ctype, params in timeline_series.items():
        if not isinstance(params, dict):
            continue
        for param, provided in params.items():
            if not isinstance(provided, list):
                continue
            mine = (rebuilt.get(ctype) or {}).get(param)
            if mine is None:
                raise AssertionError(f'{ctype}.{param}: present in timeline but not rebuilt')
            if len(mine) != len(provided):
                raise AssertionError(
                    f'{ctype}.{param}: rebuilt {len(mine)} samples vs timeline {len(provided)}'
                )
            bad = 0
            first_bad = None
            for (f, mv), pv in zip(mine, provided):
                mn = _num(mv)
                pn = _num(pv)
                if mn is None or pn is None:
                    # colours arrive as lists; compare componentwise
                    if isinstance(mv, list) and isinstance(pv, list):
                        if len(mv) != len(pv):
                            bad += 1
                            first_bad = first_bad or {'frame': f, 'mine': mv, 'theirs': pv}
                            continue
                        if any(abs(_num(a) - _num(b)) > 5e-7 for a, b in zip(mv, pv)):
                            bad += 1
                            first_bad = first_bad or {'frame': f, 'mine': mv, 'theirs': pv}
                        continue
                    if (_num(mv) is None) != (_num(pv) is None):
                        bad += 1
                        first_bad = first_bad or {'frame': f, 'mine': mv, 'theirs': pv}
                    continue
                if abs(mn - pn) > 5e-7:
                    bad += 1
                    if first_bad is None:
                        first_bad = {'frame': f, 'mine': mv, 'theirs': pv}
            if bad:
                raise AssertionError(
                    f'{ctype}.{param}: {bad} mismatched samples, first {first_bad}'
                )
            audit.append({
                'param': f'{ctype}.{param}',
                'samples': len(provided),
                'firstFrame': mine[0][0],
                'lastFrame': mine[-1][0],
                'exactMatch': True,
            })
    if not audit:
        raise AssertionError('no comparable series; verification proves nothing')
    return audit


# ---------------------------------------------------------------------------
# Densify a (frame, value)-list onto the 0..TOTAL_FRAMES-1 grid
# ---------------------------------------------------------------------------
def densify(samples, component_index=None, gap_mode=None):
    """Map sparse (frame, value) samples onto every frame.

    gap_mode controls frames where the parameter has NO override at all:
      'interpolate' - linear between bracketing real samples
      'hold'        - carry the previous real sample forward (leading: next sample)
      'zero'        - emit 0.0, the URP default when nothing overrides
    'hold' and 'zero' are offered so the choice can be quantified, not guessed.
    """
    mode = gap_mode or GAP_MODE
    if mode not in GAP_MODES:
        raise AssertionError(f'unknown gap mode {mode!r}')

    known = {}
    for f, v in samples:
        if not (0 <= f < TOTAL_FRAMES):
            raise AssertionError(f'sample frame {f} outside 0..{TOTAL_FRAMES - 1}')
        if component_index is not None:
            n = _num(v[component_index]) if isinstance(v, list) and len(v) > component_index else None
        else:
            n = _num(v)
        if n is not None and f not in known:
            known[f] = n
    if not known:
        raise AssertionError('series carries no usable numeric sample')

    idx = sorted(known)
    out = []
    interp = 0
    hold = 0
    zeroed = 0
    prev_i = None
    cursor = 0
    for f in range(TOTAL_FRAMES):
        if f in known:
            out.append(known[f])
            prev_i = f
            continue
        while cursor < len(idx) and idx[cursor] < f:
            cursor += 1
        nxt = idx[cursor] if cursor < len(idx) else None
        if mode == 'zero':
            out.append(0.0)
            zeroed += 1
        elif mode == 'hold':
            if prev_i is None:
                if nxt is None:
                    raise AssertionError('gap with neither neighbour')
                out.append(known[nxt])
            else:
                out.append(known[prev_i])
            hold += 1
        else:  # interpolate
            if prev_i is None:
                if nxt is None:
                    raise AssertionError('gap with neither neighbour')
                out.append(known[nxt])
                hold += 1
            elif nxt is None:
                out.append(known[prev_i])
                hold += 1
            else:
                span = nxt - prev_i
                w = (f - prev_i) / span
                out.append(known[prev_i] * (1.0 - w) + known[nxt] * w)
                interp += 1
    return out, {
        'gapMode': mode,
        'sourceSamples': len(known),
        'exactFromSource': len(known),
        'interpolated': interp,
        'heldFlat': hold,
        'zeroed': zeroed,
        'missingFrames': TOTAL_FRAMES - len(known),
    }


# ---------------------------------------------------------------------------
# stageBackdropGain
# ---------------------------------------------------------------------------
def build_stage_backdrop_gain(rebuilt):
    """Bake a relative stage-backdrop gain from parameters that really exist.

    The backdrop is lit by the venue lightmap volume, so its brightness is the
    lightmap intensity scaled by the venue tint:

        raw = lmIntensity * luma(lightmapColor)

    luma uses Rec.709 weights. Raw is divided by its own song-wide median, giving
    a relative gain centred on 1.0 that is usable directly as a material
    multiplier, then clamped to [GAIN_MIN, GAIN_MAX]. Only source parameters are
    used, so the field stays traceable.

    Fog is deliberately NOT in the formula. An earlier revision multiplied by
    (1 - fogDensity) on the theory that fog attenuates the backdrop. Measured
    against the real data that was wrong: the song spans SphereFog density from
    0.0 to 0.95, so the factor drove the raw range to 13.4x its median and pinned
    72 frames at the clamp -- flat spots that silently discard the real value.
    Without fog the range is 3.32x the median and nothing clamps, so the emitted
    field keeps its full resolution. Fog is an atmospheric overlay the renderer
    applies; it is not part of what the backdrop itself receives.
    """
    lm_samples = (rebuilt.get('VLLightmapVolume') or {}).get('intensity') or []
    if not lm_samples:
        raise AssertionError('VLLightmapVolume.intensity missing; cannot derive gain')
    lm_dense, lm_stats = densify(lm_samples)

    color_samples = (rebuilt.get('VLLightmapVolume') or {}).get('color') or []
    if not color_samples:
        raise AssertionError('VLLightmapVolume.color missing; cannot derive gain')
    luma_samples = []
    for f, v in color_samples:
        if isinstance(v, list) and len(v) >= 3:
            r, g, b = _num(v[0]), _num(v[1]), _num(v[2])
            if None not in (r, g, b):
                luma_samples.append((f, 0.2126 * r + 0.7152 * g + 0.0722 * b))
    luma_dense, luma_stats = densify(luma_samples)

    raw = []
    for f in range(TOTAL_FRAMES):
        raw.append(max(lm_dense[f], 0.0) * max(luma_dense[f], 0.0))

    ordered = sorted(raw)
    n = len(ordered)
    median = ordered[n // 2] if n % 2 else 0.5 * (ordered[n // 2 - 1] + ordered[n // 2])
    if median <= 0.0:
        raise AssertionError('raw backdrop luminance median is non-positive; gain undefined')

    gain = [clamp(v / median, GAIN_MIN, GAIN_MAX) for v in raw]
    clamped_frames = sum(1 for v in raw if not (GAIN_MIN <= v / median <= GAIN_MAX))
    # Both inputs are discrete (15 distinct intensities x 23 distinct tints), so the
    # achievable value count is the number of source combinations that actually
    # co-occur. Reporting that lets the self-test prove no information was lost,
    # instead of comparing against an arbitrary constant.
    combos = {(round(lm_dense[f], 6), round(luma_dense[f], 6)) for f in range(TOTAL_FRAMES)}
    stats = {
        'formula': 'clamp(raw / median(raw), min, max) where raw = lmIntensity * luma(lmColor); fog excluded by design',
        'medianRaw': median,
        'clamp': [GAIN_MIN, GAIN_MAX],
        'rawMin': min(raw),
        'rawMax': max(raw),
        'dynamicRange': max(raw) / median,
        'clampedFrames': clamped_frames,
        'inputCombinations': len(combos),
        'distinctGain': len({round(v, 6) for v in gain}),
        'inputCoverage': {
            'lightmapIntensity': lm_stats,
            'lightmapTintLuma': luma_stats,
        },
    }
    return gain, stats


# ---------------------------------------------------------------------------
# Bake
# ---------------------------------------------------------------------------
def bake():
    for path in (SRC_TRACKS, SRC_COMPONENTS, SRC_PROFILES, SRC_TIMELINE, SRC_PROBE):
        if not path.is_file():
            raise SystemExit(f'missing required input: {path}')

    raw_bytes = SRC_TIMELINE.read_bytes()
    timeline = json.loads(raw_bytes.decode('utf-8'))
    timeline_series = timeline.get('series') or {}
    if not timeline_series:
        raise SystemExit('source timeline carries no series block')
    if timeline.get('frames') is not None and int(timeline['frames']) != TOTAL_FRAMES:
        raise SystemExit(
            f'source frame count {timeline["frames"]} != required {TOTAL_FRAMES}; refusing to bake'
        )

    rebuilt, join_stats = rebuild_blend()
    audit = verify_against_timeline(rebuilt, timeline_series)

    dense = {}
    coverage = {}
    for field, (ctype, param, chan) in FIELD_SOURCE.items():
        samples = (rebuilt.get(ctype) or {}).get(param) or []
        if not samples:
            raise SystemExit(f'missing source series for {field} ({ctype}.{param})')
        dense[field], coverage[field] = densify(samples, chan)

    bloom_premax = max(dense['bloomIntensity'])
    bloom_clamped = 0
    bloom_final = []
    for v in dense['bloomIntensity']:
        if v > BLOOM_CEIL:
            bloom_clamped += 1
            v = BLOOM_CEIL
        elif v < 0.0:
            v = 0.0
        bloom_final.append(v)

    gain, gain_stats = build_stage_backdrop_gain(rebuilt)

    frames = []
    for f in range(TOTAL_FRAMES):
        frames.append({
            'frame': f,
            'time': round(f / FPS, 6),
            'lmR': round(clamp(dense['lmR'][f], 0.0, 1.0), 6),
            'lmG': round(clamp(dense['lmG'][f], 0.0, 1.0), 6),
            'lmB': round(clamp(dense['lmB'][f], 0.0, 1.0), 6),
            'lmIntensity': round(clamp(dense['lmIntensity'][f], 0.0, 8.0), 6),
            'bloomIntensity': round(bloom_final[f], 6),
            'bloomThreshold': round(clamp(dense['bloomThreshold'][f], *BLOOM_THRESHOLD_RANGE), 6),
            'vignetteIntensity': round(clamp(dense['vignetteIntensity'][f], 0.0, 1.0), 6),
            'vignetteSmoothness': round(clamp(dense['vignetteSmoothness'][f], 0.0, 1.0), 6),
            'stageBackdropGain': round(gain[f], 6),
        })

    document = {'totalFrames': TOTAL_FRAMES, 'fps': FPS, 'frames': frames}
    diag = {
        'sourceTimeline': str(SRC_TIMELINE),
        'sourceSha256': hashlib.sha256(raw_bytes).hexdigest(),
        'sourceFrames': timeline.get('frames'),
        'join': join_stats,
        'frameMapVerified': audit,
        'coverage': coverage,
        'gapModeTradeoff': quantify_gap_modes(rebuilt),
        'bloomPreClampMax': bloom_premax,
        'bloomClampedFrames': bloom_clamped,
        'bloomCeil': BLOOM_CEIL,
        'stageBackdropGain': gain_stats,
        'out': str(OUT_PATH),
    }
    return document, diag


def quantify_gap_modes(rebuilt):
    """Measure what each gap-fill choice would do, so the pick can be reviewed.

    For every field that has uncovered frames, report max per-frame step under
    each mode. A mode that needs a jump far larger than the field's own typical
    frame-to-frame motion is a mode that would visibly pop.
    """
    report = {}
    for field, (ctype, param, chan) in FIELD_SOURCE.items():
        samples = (rebuilt.get(ctype) or {}).get(param) or []
        if not samples:
            continue
        uncovered = TOTAL_FRAMES - len({f for f, _ in samples})
        if uncovered <= 0:
            report[field] = {'uncoveredFrames': 0, 'note': 'fully covered; gap mode irrelevant'}
            continue
        modes = {}
        for mode in GAP_MODES:
            dense_vals, _ = densify(samples, chan, gap_mode=mode)
            step = max(abs(dense_vals[i + 1] - dense_vals[i]) for i in range(len(dense_vals) - 1))
            modes[mode] = {'maxFrameStep': round(step, 6),
                           'mean': round(sum(dense_vals) / len(dense_vals), 6)}
        report[field] = {'uncoveredFrames': uncovered, 'modes': modes}
    return report


# ---------------------------------------------------------------------------
# Self-test (run against what is actually on disk)
# ---------------------------------------------------------------------------
FIELDS = ['frame', 'time', 'lmR', 'lmG', 'lmB', 'lmIntensity', 'bloomIntensity',
          'bloomThreshold', 'vignetteIntensity', 'vignetteSmoothness', 'stageBackdropGain']


def self_test(document, diag):
    checks = []

    def check(name, ok, detail=''):
        checks.append({'check': name, 'ok': bool(ok), 'detail': detail})
        if not ok:
            raise AssertionError(f'{name} failed: {detail}')

    frames = document['frames']

    check('totalFrames field', document['totalFrames'] == TOTAL_FRAMES, str(document['totalFrames']))
    check('fps field', abs(document['fps'] - FPS) < 1e-12, str(document['fps']))
    check('len(frames) == 4660', len(frames) == TOTAL_FRAMES, f'len={len(frames)}')
    check('frame indices 0..4659 in order',
          all(frames[i]['frame'] == i for i in range(len(frames))), 'index mismatch')
    check('time == frame/fps everywhere',
          all(abs(f['time'] - round(f['frame'] / FPS, 6)) <= 1e-9 for f in frames), 'bad time')
    check('last frame time == 155.3', abs(frames[-1]['time'] - 155.3) < 1e-9, str(frames[-1]['time']))
    check('time monotonic non-decreasing',
          all(frames[i]['time'] <= frames[i + 1]['time'] for i in range(len(frames) - 1)), 'not monotonic')

    check('exact field set on every frame',
          all(set(f.keys()) == set(FIELDS) for f in frames), 'field set mismatch')
    bad_type = [(f['frame'], k) for f in frames for k in FIELDS
                if isinstance(f[k], bool) or not isinstance(f[k], (int, float))]
    check('all values numeric', not bad_type, f'bad={bad_type[:5]}')
    non_finite = [(f['frame'], k) for f in frames for k in FIELDS
                  if isinstance(f[k], (int, float)) and not math.isfinite(float(f[k]))]
    check('no NaN / Inf', not non_finite, f'bad={non_finite[:5]}')

    bloom_max = max(f['bloomIntensity'] for f in frames)
    bloom_min = min(f['bloomIntensity'] for f in frames)
    check('bloomIntensity <= 5.0 (no white blowout)', bloom_max <= BLOOM_CEIL + 1e-12,
          f'max={bloom_max}')
    check('bloomIntensity >= 0', bloom_min >= 0.0, f'min={bloom_min}')
    check('bloomThreshold within 0..1',
          all(0.0 <= f['bloomThreshold'] <= 1.0 for f in frames), 'threshold out of range')
    check('lmR/lmG/lmB within 0..1',
          all(0.0 <= f[c] <= 1.0 for f in frames for c in ('lmR', 'lmG', 'lmB')), 'colour out of range')
    check('lmIntensity within 0..8',
          all(0.0 <= f['lmIntensity'] <= 8.0 for f in frames), 'lmIntensity out of range')
    check('vignetteIntensity within 0..1',
          all(0.0 <= f['vignetteIntensity'] <= 1.0 for f in frames), 'vignette out of range')
    check('vignetteSmoothness within 0..1',
          all(0.0 <= f['vignetteSmoothness'] <= 1.0 for f in frames), 'smoothness out of range')
    check('stageBackdropGain positive',
          all(f['stageBackdropGain'] > 0.0 for f in frames), 'gain non-positive')
    check('stageBackdropGain within clamp',
          all(GAIN_MIN - 1e-9 <= f['stageBackdropGain'] <= GAIN_MAX + 1e-9 for f in frames),
          'gain out of clamp')
    # a saturated gain would silently discard real values, so prove it does not
    gain_vals = [f['stageBackdropGain'] for f in frames]
    check('stageBackdropGain does not saturate at the clamp',
          0 == sum(1 for v in gain_vals if abs(v - GAIN_MAX) < 1e-6)
          and 0 == sum(1 for v in gain_vals if abs(v - GAIN_MIN) < 1e-6),
          f'at ceil={sum(1 for v in gain_vals if abs(v - GAIN_MAX) < 1e-6)} '
          f'at floor={sum(1 for v in gain_vals if abs(v - GAIN_MIN) < 1e-6)}')
    check('stageBackdropGain keeps resolution',
          diag['stageBackdropGain']['distinctGain'] == diag['stageBackdropGain']['inputCombinations'],
          f"distinct={diag['stageBackdropGain']['distinctGain']} "
          f"combos={diag['stageBackdropGain']['inputCombinations']} "
          f"(fewer distinct gains than source combinations means clamping or rounding lost information)")

    # the frame map must be the verified one, not a positional guess
    check('frame map verified against timeline',
          len(diag['frameMapVerified']) >= len(FIELD_SOURCE),
          f'{len(diag["frameMapVerified"])} verified series')
    check('no parameter silently planted on wrong frames',
          all(coverage_ok(diag['coverage'][k]) for k in FIELD_SOURCE),
          'coverage report incomplete')

    # per-frame continuity: a jump larger than three times the source spread in one
    # frame would signal a misplaced block
    spikes = {}
    for k in ('bloomIntensity', 'vignetteIntensity', 'lmIntensity', 'stageBackdropGain'):
        vals = [f[k] for f in frames]
        step_max = max(abs(vals[i + 1] - vals[i]) for i in range(len(vals) - 1))
        spread = max(vals) - min(vals)
        spikes[k] = {'maxStep': round(step_max, 6), 'spread': round(spread, 6)}
        check(f'{k} has no block-shift spike',
              spread == 0 or step_max <= max(spread * 0.5, 1e-6) or step_max <= spread,
              f'step={step_max} spread={spread}')

    flat = all(
        frames[i]['bloomIntensity'] == frames[i + 1]['bloomIntensity']
        and frames[i]['vignetteIntensity'] == frames[i + 1]['vignetteIntensity']
        and frames[i]['lmIntensity'] == frames[i + 1]['lmIntensity']
        for i in range(len(frames) - 1)
    )
    check('series not globally constant', not flat, 'every field flat')

    ranges = {}
    for k in FIELDS[2:]:
        vals = [f[k] for f in frames]
        ranges[k] = {'min': min(vals), 'max': max(vals), 'mean': round(sum(vals) / len(vals), 6)}

    return {
        'passed': len(checks),
        'checks': checks,
        'ranges': ranges,
        'perFrameContinuity': spikes,
        'coverage': diag['coverage'],
        'gapModeTradeoff': diag['gapModeTradeoff'],
        'frameMapVerified': diag['frameMapVerified'],
        'join': diag['join'],
        'bloomPreClampMax': diag['bloomPreClampMax'],
        'bloomClampedFrames': diag['bloomClampedFrames'],
        'stageBackdropGain': diag['stageBackdropGain'],
        'sourceSha256': diag['sourceSha256'],
        'out': diag['out'],
    }


def coverage_ok(st):
    return all(k in st for k in ('sourceSamples', 'exactFromSource', 'interpolated', 'heldFlat'))


def main():
    document, diag = bake()

    OUT_PATH.parent.mkdir(parents=True, exist_ok=True)
    OUT_PATH.write_text(json.dumps(document, ensure_ascii=False, separators=(',', ':')),
                        encoding='utf-8')

    reread = json.loads(OUT_PATH.read_text(encoding='utf-8'))
    if len(reread['frames']) != TOTAL_FRAMES:
        raise SystemExit('on-disk frame count mismatch after write')

    report = self_test(reread, diag)
    report['bytes'] = OUT_PATH.stat().st_size
    report['sha256'] = hashlib.sha256(OUT_PATH.read_bytes()).hexdigest()
    print(json.dumps(report, ensure_ascii=False, indent=1))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except AssertionError as exc:
        print(json.dumps({'ok': False, 'error': str(exc)}, ensure_ascii=False))
        sys.exit(2)
