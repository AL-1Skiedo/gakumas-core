# -*- coding: utf-8 -*-
"""Probe 15: dump MonitorRepeatImage defaults + sprite rects for all 6 strips."""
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

# strip -> MonitorRepeatImage pid
STRIP_MRI = {'S1':11907,'S2':12645,'S3':12204,'S4':11862,'T1':11779,'T2':12344}

for sname, mri_pid in STRIP_MRI.items():
    o = main.objects.get(mri_pid)
    t = td(o)
    sp1 = t.get('m_Sprite') or {}
    sp2 = t.get('_sprite2') or {}
    print(f"=== {sname} (MRI {mri_pid}) ===")
    print(f"  m_Color={t.get('m_Color')} _uvScale={t.get('_uvScale')} _scrollOffset={t.get('_scrollOffset')} _scrollSpeed={t.get('_scrollSpeed')}")
    print(f"  m_Sprite={sp1} _sprite2={sp2}")
    # resolve sprite names + rects
    for label, sp in (('sprite1', sp1), ('sprite2', sp2)):
        so = resolve(o, sp)
        if so is None:
            print(f"    {label}: UNRESOLVED")
            continue
        st = td(so)
        nm = st.get('m_Name') if st else None
        rect = st.get('m_Rect') if st else None
        tex = st.get('m_Texture') if st else None
        print(f"    {label}: name={nm!r} rect={rect} tex={tex}")

print("\n=== Sprite 6167..6183 (atlas) rects ===")
for pid in range(6167, 6184):
    for label, f in (('main', main), ('shared', shared)):
        o = f.objects.get(pid)
        if o is not None and o.type.name == 'Sprite':
            st = td(o)
            print(f"  sprite pid={pid} name={st.get('m_Name')!r} rect={st.get('m_Rect')}")
            break
