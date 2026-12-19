# -*- coding: utf-8 -*-
"""Probe 2: find serialized files, timeline assets, and Monitor director binding."""
import json, sys
from pathlib import Path
from collections import defaultdict
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
env = UnityPy.load(str(TLN))

def td(o):
    try:
        return o.read_typetree()
    except Exception as e:
        return None

print("=== serialized files ===")
for f in env.files.values():
    print(type(f).__name__, getattr(f, 'name', '?'))

# Look for TimelineAsset in every serialized file
print("\n=== TimelineAsset across files ===")
seen = set()
for f in env.files.values():
    if type(f).__name__ != 'SerializedFile':
        continue
    for o in f.objects.values():
        if o.type.name == 'TimelineAsset' and o.path_id not in seen:
            seen.add(o.path_id)
            t = td(o)
            nm = t.get('m_Name') if t else None
            if nm and ('Monitor' in nm or 'Light' in nm or 'Effect' in nm or 'Camera' in nm or 'Act' in nm or 'all-001' in nm):
                print(f"file={f.name} pid={o.path_id} name={nm}")

# Look at the Monitor director (pid 11471)
print("\n=== Monitor director 11471 ===")
for f in env.files.values():
    if type(f).__name__ != 'SerializedFile':
        continue
    o = f.objects.get(11471)
    if o is not None and o.type.name == 'PlayableDirector':
        t = td(o)
        print("found in file", f.name)
        print(json.dumps(t, ensure_ascii=False)[:3000])
        break
