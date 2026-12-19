# -*- coding: utf-8 -*-
"""Probe 17: find MonitorLED texture in shader bundle; read MP4 resource bytes; atlas pid by name."""
import json, sys, struct
from pathlib import Path
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

def td(o):
    try:
        return o.read_typetree()
    except Exception as e:
        return None

# --- shader bundle: find MonitorLED ---
SHADER = Path(r'D:\uma\gakumas\gakumas_Data\Octo\1\4133313531')
print("=== shader bundle: Texture2D names ===")
env2 = UnityPy.load(str(SHADER))
for f in env2.files.values():
    if type(f).__name__ == 'BundleFile':
        for ff in f.files.values():
            if type(ff).__name__ == 'SerializedFile':
                for o in ff.objects.values():
                    if o.type.name == 'Texture2D':
                        t = td(o)
                        print(f"  pid={o.path_id} name={t.get('m_Name')!r} w={t.get('m_Width')} h={t.get('m_Height')}")

# --- MP4 resource ---
MOV = Path(r'D:\uma\gakumas\octo\v1\400\0\4132363030\79612b07954019fab71ad2b958f4843d')
print("\n=== eff_cav_mov: read resource ===")
env1 = UnityPy.load(str(MOV))
for f in env1.files.values():
    if type(f).__name__ == 'BundleFile':
        for kk, ff in f.files.items():
            print(f"  key={kk!r} type={type(ff).__name__}")
            if type(ff).__name__ == 'EndianBinaryReader_Memoryview':
                # read raw bytes
                reader = ff
                try:
                    data = reader.bytes if hasattr(reader, 'bytes') else None
                except Exception as e:
                    data = None
                if data is None:
                    try:
                        # UnityPy reader: get all bytes
                        pos = reader.Position if hasattr(reader, 'Position') else None
                    except Exception:
                        pass
                print(f"    reader fields: {[a for a in dir(ff) if not a.startswith('_')][:40]}")
