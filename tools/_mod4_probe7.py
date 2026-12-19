# -*- coding: utf-8 -*-
"""Probe 7: raw m_Tracks pointers of Monitor timeline."""
import json, sys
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

tl = shared.objects.get(6857)
tlt = td(tl)
print("m_Tracks raw:")
print(json.dumps(tlt.get('m_Tracks'), ensure_ascii=False))

# What is shared.objects.get(6856)?
print("\n=== shared 6856 ===")
o = shared.objects.get(6856)
print("type", o.type.name if o else None)
if o:
    t = td(o)
    print("name", t.get('m_Name') if t else None)
    print("keys", list(t.keys()) if t else None)

# check what types are at those pids in both files for a few
for pid in (6856, 6858, 6861, 6859, 6852, 6863, 6860, 6862, 6851, 6853, 6855):
    m = main.objects.get(pid)
    s = shared.objects.get(pid)
    print(f"pid={pid} main={m.type.name if m else None} shared={s.type.name if s else None}")
