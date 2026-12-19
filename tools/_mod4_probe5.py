# -*- coding: utf-8 -*-
"""Probe 5: find TimelineAsset-like objects (m_Tracks), and Monitor director in MAIN file."""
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

bf = list(env.files.values())[0]
files = {k: v for k, v in bf.files.items()}
main = files['CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b']
shared = files['CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b.sharedAssets']

# search both files for objects whose typetree has m_Tracks
print("=== objects with m_Tracks (TimelineAsset-like) ===")
for label, f in (('main', main), ('shared', shared)):
    for o in f.objects.values():
        t = td(o)
        if t and 'm_Tracks' in t and 'm_Name' in t and 'm_Clips' not in t:
            print(f"[{label}] pid={o.path_id} type={o.type.name} name={t.get('m_Name')!r}")

# Monitor director in main
print("\n=== MAIN 11471 ===")
o = main.objects.get(11471)
print("type", o.type.name if o else None)
if o:
    t = td(o)
    print(json.dumps(t, ensure_ascii=False)[:5000])

# GameObject Monitor = pid 342 in main
print("\n=== MAIN GameObject Monitor (pid 342) ===")
o = main.objects.get(342)
if o:
    t = td(o)
    print("name", t.get('m_Name'))
    for c in (t.get('m_Component') or []):
        cpp = c.get('component', c)
        pid = cpp.get('m_PathID'); fid = cpp.get('m_FileID')
        # resolve
        target_f = main if fid == 0 else None
        co = main.objects.get(pid) if fid==0 else None
        print(f"  comp pid={pid} fid={fid} type={co.type.name if co else '?'}")
        if co and co.type.name == 'PlayableDirector':
            ct = td(co)
            print("    director:", json.dumps(ct, ensure_ascii=False)[:3000])
