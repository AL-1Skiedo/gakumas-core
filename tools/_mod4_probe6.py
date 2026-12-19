# -*- coding: utf-8 -*-
"""Probe 6: dump all-001_Monitor timeline structure (tracks + clips)."""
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

def resolve_file(f, ptr):
    fid = ptr.get('m_FileID') or 0
    pid = ptr.get('m_PathID') or 0
    if fid == 0:
        return main.objects.get(pid), 'main'
    elif fid == 1:
        return shared.objects.get(pid), 'shared'
    return None, '?'

# Dump timeline 6857 structure
tl = shared.objects.get(6857)
tlt = td(tl)
print("=== all-001_Monitor timeline (pid 6857) ===")
print("keys:", [k for k in tlt.keys()])
print("m_Name:", tlt.get('m_Name'))

tracks = tlt.get('m_Tracks') or []
print("num tracks:", len(tracks))

# recursively walk tracks
def walk(track_ptr, depth):
    tr_obj, tr_file = resolve_file(shared, track_ptr)
    tr = td(tr_obj)
    if tr is None:
        return
    nm = tr.get('m_Name')
    typ = tr_obj.type.name
    clips = tr.get('m_Clips') or []
    children = tr.get('m_Children') or []
    print(f"{'  '*depth}[{tr_file}] pid={tr_obj.path_id} type={typ} name={nm!r} clips={len(clips)} children={len(children)}")
    for c in clips:
        ca = c.get('m_Asset') or {}
        ca_obj, ca_file = resolve_file(shared, ca)
        caname = ''
        catype = ca_obj.type.name if ca_obj else '?'
        if ca_obj:
            cat = td(ca_obj)
            if cat:
                caname = cat.get('m_Name') or ''
        print(f"{'  '*depth}    CLIP asset={ca_file}:{ca.get('m_PathID')} type={catype} name={caname!r} start={c.get('m_Start')} dur={c.get('m_Duration')} clipIn={c.get('m_ClipIn')} loop={c.get('m_Loop')}")
    for ch in children:
        walk(ch, depth+1)

for tr in tracks:
    walk(tr, 0)
