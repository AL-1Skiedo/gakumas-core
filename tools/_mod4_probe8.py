# -*- coding: utf-8 -*-
"""Probe 8: file-aware walk of Monitor timeline."""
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

# file-aware resolve: fid 0 -> own file, fid >=1 -> other serialized files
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

tl = shared.objects.get(6857)
tlt = td(tl)

def walk(ptr, depth):
    obj = resolve(tl, ptr)
    if obj is None:
        print(f"{'  '*depth} UNRESOLVED {ptr}")
        return
    tr = td(obj)
    nm = tr.get('m_Name') if tr else None
    clips = tr.get('m_Clips') or []
    children = tr.get('m_Children') or []
    print(f"{'  '*depth}[{obj.assets_file.name[:24]}] pid={obj.path_id} type={obj.type.name} name={nm!r} clips={len(clips)} children={len(children)}")
    for c in clips:
        ca = c.get('m_Asset') or {}
        ca_obj = resolve(obj, ca)
        caname = ''; catype = ca_obj.type.name if ca_obj else '?'
        if ca_obj:
            cat = td(ca_obj)
            if cat:
                caname = cat.get('m_Name') or ''
        print(f"{'  '*depth}    CLIP asset={ca.get('m_PathID')} type={catype} name={caname!r} start={round(c.get('m_Start') or 0,4)} dur={round(c.get('m_Duration') or 0,4)} clipIn={c.get('m_ClipIn')} loop={c.get('m_Loop')}")
    for ch in children:
        walk(ch, depth+1)

for tr in tlt.get('m_Tracks') or []:
    walk(tr, 0)
