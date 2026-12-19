# -*- coding: utf-8 -*-
"""Probe 11: dump constant/dense values for multiple col/scale/spd/offset clips across strips."""
import json, sys, struct
from pathlib import Path
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
env = UnityPy.load(str(TLN))

def td(o):
    try:
        return o.read_typetree()
    except Exception as e:
        return None

bf = list(env.files.values())[0]
files = {k: v for k, v in bf.files.items()}
main = files['CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b']
shared = files['CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b.sharedAssets']

def resolve(obj, ptr):
    if not isinstance(ptr, dict):
        return None
    fid = ptr.get('m_FileID') or 0
    pid = ptr.get('m_PathID') or 0
    if not pid:
        return None
    files_list = list(obj.assets_file.parent.files.values())
    serials = [f for f in files_list if type(f).__name__ == 'SerializedFile']
    if fid == 0:
        return obj.assets_file.objects.get(pid)
    if fid - 1 >= len(serials):
        return None
    return serials[fid - 1].objects.get(pid)

def dump_clip(apa_pid, label):
    apa = shared.objects.get(apa_pid)
    if apa is None:
        print(f"{label}: APA {apa_pid} MISSING")
        return
    t = td(apa)
    clip_obj = resolve(apa, t.get('m_Clip') or {})
    if clip_obj is None:
        print(f"{label}: clip missing")
        return
    ct = td(clip_obj)
    mc = ct.get('m_MuscleClip') or {}
    clip_data = (mc.get('m_Clip') or {}).get('data') or {}
    sc = clip_data.get('m_StreamedClip') or {}
    dc = clip_data.get('m_DenseClip') or {}
    cc = clip_data.get('m_ConstantClip') or {}
    gbc = ct.get('m_ClipBindingConstant') or {}
    gbs = gbc.get('genericBindings') or []
    attrs = [gb.get('attribute') for gb in gbs]
    # curveCount tells how many curves
    print(f"{label}: clip={clip_obj.path_id} sampleRate={ct.get('m_SampleRate')} "
          f"streamedCurveCount={sc.get('curveCount')} streamedWords={len(sc.get('data') or [])} "
          f"denseFrameCount={dc.get('m_FrameCount')} denseCurveCount={dc.get('m_CurveCount')} denseWords={len(dc.get('m_SampleArray') or [])} "
          f"constant={cc.get('data')} attrs={attrs}")

# S1 (Animation Track 21) sub-tracks: img=8119 col=8142 scale=8137 spd=8121 offset=8123
# S2 (22): img=8146 col=8129 scale=8145 spd=8143 offset=8114
# S3 (26): img=8130 col=8122 scale=8116 spd=8118 offset=8140
# S4 (23): img=8133 col=8136 scale=8124 spd=8127 offset=8117
# T1 (25): img=8144 col=8126 scale=8120 spd=8139 offset=8128
# T2 (27): img=8131 col=8111 scale=8147 spd=8115 offset=8113

print("=== S1 col (8142) — first 3 clips ===")
for apa in (10543, 10244, 10378):
    dump_clip(apa, f"  col apa={apa}")

print("=== S1 scale (8137) ===")
for apa in (10329, 10248):
    dump_clip(apa, f"  scale apa={apa}")

print("=== S1 spd (8121) ===")
for apa in (10257, 10250):
    dump_clip(apa, f"  spd apa={apa}")

print("=== S1 offset (8123) ===")
for apa in (10559, 10256):
    dump_clip(apa, f"  offset apa={apa}")

print("=== S1 img (8119) ===")
for apa in (10502, 10277):
    dump_clip(apa, f"  img apa={apa}")
