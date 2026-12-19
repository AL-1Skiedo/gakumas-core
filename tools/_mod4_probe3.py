# -*- coding: utf-8 -*-
"""Probe 3: bundle structure — containers, serialized files, dependencies."""
import json, sys
from pathlib import Path
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

TLN = Path(r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5')
env = UnityPy.load(str(TLN))

print("=== env.files ===")
for k, f in env.files.items():
    print(f"key={k!r} type={type(f).__name__}")
    if hasattr(f, 'files'):
        for kk, ff in f.files.items():
            print(f"    inner key={kk!r} type={type(ff).__name__}")
            if type(ff).__name__ == 'SerializedFile':
                print(f"        name={ff.name!r} path={getattr(ff,'path',None)!r}")

print("\n=== containers ===")
for k, v in (getattr(env, 'container', {}) or {}).items():
    print(f"{k!r} -> {v}")

print("\n=== external dependencies ===")
for f in env.files.values():
    if type(f).__name__ == 'BundleFile':
        try:
            exts = getattr(f, 'm_Externals', None) or getattr(f, 'external', None)
            print("externals:", exts)
        except Exception as e:
            print("externals err", e)

# find serialized files recursively
def walk_files(f, depth=0):
    if type(f).__name__ == 'SerializedFile':
        yield f
    if hasattr(f, 'files'):
        for ff in f.files.values():
            yield from walk_files(ff, depth+1)

print("\n=== all serialized files ===")
for f in walk_files(env):
    print(f"SerializedFile name={f.name!r} path={getattr(f,'path',None)!r}")
    # count TimelineAsset
    ta = [o for o in f.objects.values() if o.type.name == 'TimelineAsset']
    print(f"    objects={len(f.objects)} TimelineAsset={len(ta)}")
    for o in ta:
        t = None
        try:
            t = o.read_typetree()
        except Exception as e:
            t = None
        nm = t.get('m_Name') if t else '?'
        print(f"        pid={o.path_id} name={nm!r}")
