# -*- coding: utf-8 -*-
"""Probe 13: MonitorRepeatImage MonoBehaviour + VideoPlayer + CanvasRenderTexture fields."""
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

# S1 GO pid 345, comps: [11459, 11445, 11907, 10523]
print("=== S1 components ===")
for pid in (11459, 11445, 11907, 10523):
    for label, f in (('main', main), ('shared', shared)):
        o = f.objects.get(pid)
        if o is not None:
            t = td(o)
            nm = t.get('m_Name') if t else None
            print(f"  pid={pid} [{label}] type={o.type.name} name={nm!r}")
            if o.type.name == 'MonoBehaviour':
                script = (t.get('m_Script') or {}).get('m_PathID') if t else None
                print(f"      script pid={script}")
            break

# dump MonoBehaviour 10523 (MonitorRepeatImage)
print("\n=== MonoBehaviour 10523 (MonitorRepeatImage?) ===")
o = main.objects.get(10523)
t = td(o)
print(json.dumps(t, ensure_ascii=False)[:3000])

# dump MonoBehaviour 11907
print("\n=== MonoBehaviour 11907 ===")
o = main.objects.get(11907)
t = td(o)
print(json.dumps(t, ensure_ascii=False)[:3000])

# Video Player GO pid 22 comps [11454, 11483, 11441, 11552]
print("\n=== Video Player components ===")
for pid in (11454, 11483, 11441, 11552):
    for label, f in (('main', main), ('shared', shared)):
        o = f.objects.get(pid)
        if o is not None:
            t = td(o)
            nm = t.get('m_Name') if t else None
            print(f"  pid={pid} [{label}] type={o.type.name} name={nm!r}")
            break

# VideoPlayer component (11483)
print("\n=== VideoPlayer 11483 ===")
for label, f in (('main', main), ('shared', shared)):
    o = f.objects.get(11483)
    if o is not None:
        t = td(o)
        print(f"[{label}] {json.dumps(t, ensure_ascii=False)[:2500]}")
        break

# CanvasRenderTexture 11904 (on Monitor)
print("\n=== CanvasRenderTexture 11904 ===")
o = main.objects.get(11904)
t = td(o)
print(json.dumps(t, ensure_ascii=False)[:3000])
