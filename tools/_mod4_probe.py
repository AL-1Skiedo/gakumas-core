# -*- coding: utf-8 -*-
"""Probe: inspect tln_live_all-001 Monitor timeline structure."""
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

# Dump object type histogram
hist = defaultdict(int)
for o in env.objects:
    hist[o.type.name] += 1
print("=== TYPE HISTOGRAM ===")
for k in sorted(hist):
    print(f"{k}: {hist[k]}")

# Find objects with interesting names/pids
print("\n=== PlayableDirector ===")
for o in env.objects:
    if o.type.name == 'PlayableDirector':
        t = td(o)
        go = None
        if t:
            gop = t.get('m_GameObject') or {}
            gp = gop.get('m_PathID')
            try:
                go_obj = env.objects.get(gp)
                if go_obj:
                    go = go_obj.read().m_Name
            except Exception:
                go = None
        print(f"pid={o.path_id} go={go}")

print("\n=== GameObject 'Monitor' ===")
for o in env.objects:
    if o.type.name == 'GameObject':
        try:
            n = o.read().m_Name
        except Exception:
            continue
        if n in ('Monitor', 'Canvas', 'Video Player', 'Chare_Monitor', 'S1','S2','S3','S4','T1','T2','Main','Sub_1','Sub_2','Sub_3'):
            t = td(o)
            comps = []
            for c in (t.get('m_Component') or []):
                cpp = c.get('component', c)
                comps.append((cpp.get('m_PathID'), cpp.get('m_FileID')))
            print(f"name={n} pid={o.path_id} comps={comps}")

print("\n=== TimelineAssets (name + pid) ===")
for o in env.objects:
    if o.type.name == 'TimelineAsset':
        t = td(o)
        nm = t.get('m_Name') if t else None
        if nm:
            print(f"pid={o.path_id} name={nm}")
