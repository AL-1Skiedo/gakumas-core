# -*- coding: utf-8 -*-
"""Probe 18: shader bundle full structure + resource reader raw bytes."""
import json, sys, struct
from pathlib import Path
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

def td(o):
    try:
        return o.read_typetree()
    except Exception as e:
        return None

SHADER = Path(r'D:\uma\gakumas\gakumas_Data\Octo\1\4133313531')
print("=== shader bundle structure ===")
env2 = UnityPy.load(str(SHADER))
for k, f in env2.files.items():
    print(f"  key={k!r} type={type(f).__name__}")
    if type(f).__name__ == 'BundleFile':
        for kk, ff in f.files.items():
            print(f"    inner {kk!r} type={type(ff).__name__}")
            if type(ff).__name__ == 'SerializedFile':
                # object histogram
                from collections import Counter
                c = Counter(o.type.name for o in ff.objects.values())
                print("      hist:", dict(c))
                for o in ff.objects.values():
                    if o.type.name == 'Texture2D':
                        t = td(o)
                        print(f"      TEX pid={o.path_id} name={t.get('m_Name')!r} w={t.get('m_Width')} h={t.get('m_Height')}")

# MP4 resource raw bytes
MOV = Path(r'D:\uma\gakumas\octo\v1\400\0\4132363030\79612b07954019fab71ad2b958f4843d')
env1 = UnityPy.load(str(MOV))
print("\n=== MP4 resource raw read ===")
for f in env1.files.values():
    if type(f).__name__ == 'BundleFile':
        for kk, ff in f.files.items():
            if type(ff).__name__ == 'EndianBinaryReader_Memoryview':
                reader = ff
                # read the whole resource
                data = reader.read_the_rest() if hasattr(reader, 'read_the_rest') else None
                if data is None:
                    data = reader.bytes
                print(f"  key={kk} len={len(data)} head={data[:16].hex()}")
                # write to a test file (D: only)
                out = Path(r'D:\uma\unity-live\.tmp_cache\test_mp4.mp4')
                out.write_bytes(data)
                print(f"  wrote {out} size={out.stat().st_size}")
