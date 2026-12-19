# -*- coding: utf-8 -*-
"""Probe 16: verify extraction sources — VideoClip resource, textures, atlas."""
import json, sys, struct
from pathlib import Path
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

def td(o):
    try:
        return o.read_typetree()
    except Exception as e:
        return None

# 1. eff_cav_mov bundle
MOV = Path(r'D:\uma\gakumas\octo\v1\400\0\4132363030\79612b07954019fab71ad2b958f4843d')
print("=== eff_cav_mov bundle ===")
env = UnityPy.load(str(MOV))
for k, f in env.files.items():
    print(f"  {k!r} type={type(f).__name__}")
    if type(f).__name__ == 'BundleFile':
        for kk, ff in f.files.items():
            print(f"    {kk!r} type={type(ff).__name__}")

# find VideoClip object
for f in env.files.values():
    if type(f).__name__ == 'BundleFile':
        for ff in f.files.values():
            if type(ff).__name__ == 'SerializedFile':
                for o in ff.objects.values():
                    if o.type.name == 'VideoClip':
                        t = td(o)
                        print("VideoClip:", o.path_id)
                        print(json.dumps(t, ensure_ascii=False)[:1500])

# 2. shader bundle MonitorLED
SHADER = Path(r'D:\uma\gakumas\gakumas_Data\Octo\1\4133313531')
print("\n=== shader bundle MonitorLED (pid 2780402101531466872) ===")
env2 = UnityPy.load(str(SHADER))
target = 2780402101531466872
found = False
for f in env2.files.values():
    if type(f).__name__ == 'BundleFile':
        for ff in f.files.values():
            if type(ff).__name__ == 'SerializedFile':
                o = ff.objects.get(target)
                if o is not None:
                    t = td(o)
                    print("type:", o.type.name)
                    if o.type.name == 'Texture2D':
                        print("  name:", t.get('m_Name'), "w:", t.get('m_Width'), "h:", t.get('m_Height'))
                        tex = o.read()
                        print("  image:", tex.image)
                        img = tex.image
                        print("  img size:", img.size if img else None, "mode:", img.mode if img else None)
                    found = True

# 3. tln atlas pid 1254
TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
print("\n=== tln atlas (pid 1254) ===")
env3 = UnityPy.load(str(TLN))
for f in env3.files.values():
    if type(f).__name__ == 'BundleFile':
        for ff in f.files.values():
            if type(ff).__name__ == 'SerializedFile':
                o = ff.objects.get(1254)
                if o is not None:
                    t = td(o)
                    print("type:", o.type.name, "name:", t.get('m_Name'), "w:", t.get('m_Width'), "h:", t.get('m_Height'))
                    tex = o.read()
                    print("  image:", tex.image, "size:", tex.image.size if tex.image else None, "mode:", tex.image.mode if tex.image else None)
