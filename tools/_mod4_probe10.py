# -*- coding: utf-8 -*-
"""Probe 10: full AnimationClip dump for col/scale/spd/offset/img tracks."""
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

def clip_from_apa(apa_pid):
    apa = shared.objects.get(apa_pid)
    t = td(apa)
    clip_ptr = t.get('m_Clip') or {}
    clip_obj = resolve(apa, clip_ptr)
    return clip_obj

# col clip 10543 -> clip 390
co = clip_from_apa(10543)
ct = td(co)
print("=== col clip 390 (S1 col sub-track) ===")
print("m_SampleRate:", ct.get('m_SampleRate'))
print("m_MuscleClipSize:", ct.get('m_MuscleClipSize'))
mc = ct.get('m_MuscleClip') or {}
print("m_MuscleClip keys:", list(mc.keys()))
clip_data = (mc.get('m_Clip') or {}).get('data') or {}
print("data keys:", list(clip_data.keys()))
sc = clip_data.get('m_StreamedClip') or {}
dc = clip_data.get('m_DenseClip') or {}
cc = clip_data.get('m_ConstantClip') or {}
print("streamed curveCount:", sc.get('curveCount'), "words:", len(sc.get('data') or []))
print("dense frameCount:", dc.get('m_FrameCount'), "curveCount:", dc.get('m_CurveCount'), "data words:", len(dc.get('m_SampleArray') or []))
print("constant data:", (cc.get('data') or [])[:20])

# m_FloatCurves
fc = ct.get('m_FloatCurves') or []
print("m_FloatCurves count:", len(fc))
for f in fc:
    print("  floatCurve path:", f.get('path'), "attr:", f.get('attribute'), "keys:", len(f.get('m_Curve') or []))

# generic bindings
gbc = ct.get('m_ClipBindingConstant') or {}
gbs = gbc.get('genericBindings') or []
print("genericBindings:")
for i, gb in enumerate(gbs):
    print(f"  [{i}] attribute={gb.get('attribute')} type={gb.get('type')}")

# pptr curves
pp = ct.get('m_PPtrCurves') or []
print("m_PPtrCurves count:", len(pp))
for p in pp:
    print("  pptr path:", p.get('path'), "attr:", p.get('attribute'))
