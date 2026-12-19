# -*- coding: utf-8 -*-
"""Probe 19: decrypt shader bundle (memory), find MonitorLED + CanvasMonitor/CanvasEmission shaders;
read MP4 resource bytes; confirm equipment bundle prefab names."""
import base64, hashlib, io, json, sys
from pathlib import Path
from collections import Counter
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

def td(o):
    try:
        return o.read_typetree()
    except Exception:
        return None

ROOT = Path(r'D:\uma\unity-live')
INPUTS = json.loads((ROOT/'bundle-inputs.d-drive.json').read_text(encoding='utf-8'))
BY_KEY = {b['key']: b for b in INPUTS['bundles']}

def load_bundle(key):
    rec = BY_KEY[key]
    data = bytearray(Path(rec['path']).read_bytes())
    if rec.get('prefix'):
        head = base64.b64decode(rec['prefix'])
        data[:len(head)] = head
    return UnityPy.load(io.BytesIO(bytes(data)))

# --- shader bundle ---
print("=== shader bundle (decrypted) ===")
env = load_bundle('shader')
for o in env.objects:
    if o.type.name == 'Texture2D':
        t = td(o)
        nm = t.get('m_Name') if t else None
        if nm and ('Monitor' in nm or 'LED' in nm or 'monitor' in nm.lower() or 'led' in nm.lower()):
            print(f"  TEX pid={o.path_id} name={nm!r} w={t.get('m_Width')} h={t.get('m_Height')}")
    if o.type.name == 'Shader':
        t = td(o)
        nm = t.get('m_Name') if t else None
        if nm and ('Canvas' in nm or 'Monitor' in nm or 'Emission' in nm):
            print(f"  SHADER pid={o.path_id} name={nm!r}")

# --- MP4 resource ---
print("\n=== MP4 resource ===")
MOV = Path(r'D:\uma\gakumas\octo\v1\400\0\4132363030\79612b07954019fab71ad2b958f4843d')
env1 = UnityPy.load(str(MOV))
for f in env1.files.values():
    if type(f).__name__ == 'BundleFile':
        for kk, ff in f.files.items():
            if type(ff).__name__ == 'EndianBinaryReader_Memoryview':
                data = bytes(ff.bytes)
                print(f"  key={kk} len={len(data)} head={data[:12].hex()}")
                out = Path(r'D:\uma\unity-live\.tmp_cache\test_mp4.mp4')
                out.write_bytes(data)
                print(f"  wrote size={out.stat().st_size}")

# --- equipment bundle prefab names ---
print("\n=== equipment bundle prefab GameObject names ===")
env2 = load_bundle('fbx_mdl_env_cmn-parts_live-equipment-00')
names = set()
for o in env2.objects:
    if o.type.name == 'GameObject':
        try:
            n = o.read().m_Name
        except Exception:
            continue
        if n:
            names.add(n)
for n in sorted(names):
    print(f"  {n!r}")
