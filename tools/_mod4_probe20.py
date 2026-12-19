# -*- coding: utf-8 -*-
"""Probe 20: VideoImage tint + auditorium prefab names + MonitorLED decodability."""
import base64, io, json, sys
from pathlib import Path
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

# VideoImage on Video Player (pid 11552)
TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
env = UnityPy.load(str(TLN))
print("=== VideoImage 11552 ===")
for f in env.files.values():
    if type(f).__name__ == 'BundleFile':
        for ff in f.files.values():
            if type(ff).__name__ == 'SerializedFile':
                o = ff.objects.get(11552)
                if o is not None:
                    print(json.dumps(td(o), ensure_ascii=False)[:1200])

# MonitorLED decode test
print("\n=== MonitorLED decode ===")
env2 = load_bundle('shader')
for o in env2.objects:
    if o.type.name == 'Texture2D' and o.path_id == 2780402101531466872:
        tex = o.read()
        img = tex.image
        print("image:", img, "size:", img.size if img else None, "mode:", img.mode if img else None)

# auditorium prefab names
print("\n=== auditorium bundle prefab names ===")
env3 = load_bundle('fbx_mdl_env_stg-parts_auditorium-00-00')
names = set()
for o in env3.objects:
    if o.type.name == 'GameObject':
        try:
            n = o.read().m_Name
        except Exception:
            continue
        if n and n.startswith('mdl_'):
            names.add(n)
for n in sorted(names):
    print(f"  {n!r}")
