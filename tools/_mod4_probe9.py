# -*- coding: utf-8 -*-
"""Probe 9: AnimationPlayableAsset -> AnimationClip -> genericBindings + streamed curves."""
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

def f32(b):
    return struct.unpack('<f', struct.pack('<I', b & 0xFFFFFFFF))[0]

def i32(b):
    return struct.unpack('<i', struct.pack('<I', b & 0xFFFFFFFF))[0]

# S1 col sub-track pid 8142, first clip asset 10543
apa = shared.objects.get(10543)
print("=== AnimationPlayableAsset 10543 ===")
t = td(apa)
print(json.dumps(t, ensure_ascii=False)[:2000])

# get m_Clip
clip_ptr = t.get('m_Clip') or {}
print("\nm_Clip:", clip_ptr)
clip_obj = resolve(apa, clip_ptr)
print("clip type:", clip_obj.type.name if clip_obj else None)
ct = td(clip_obj)
print("clip keys:", list(ct.keys()) if ct else None)

# genericBindings
gbc = ct.get('m_ClipBindingConstant') or {}
print("\nm_ClipBindingConstant keys:", list(gbc.keys()))
gbs = gbc.get('genericBindings') or []
print("num genericBindings:", len(gbs))
for i, gb in enumerate(gbs):
    print(f"  [{i}] attribute={gb.get('attribute')} type={gb.get('type')} path={gb.get('path')}")

# streamed clip
mc = ct.get('m_MuscleClip') or {}
clip_data = (mc.get('m_Clip') or {}).get('data') or {}
sc = clip_data.get('m_StreamedClip') or {}
print("\nm_StreamedClip curveCount:", sc.get('curveCount'))
raw = sc.get('data') or []
print("streamed data words:", len(raw))
