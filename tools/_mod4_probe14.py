# -*- coding: utf-8 -*-
"""Probe 14: FULL dump — all 6 strips x 5 sub-tracks clips with constants, plus VideoImage tint."""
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

def clip_const(apa_pid):
    apa = shared.objects.get(apa_pid)
    if apa is None:
        return None
    t = td(apa)
    clip_obj = resolve(apa, t.get('m_Clip') or {})
    if clip_obj is None:
        return None
    ct = td(clip_obj)
    mc = ct.get('m_MuscleClip') or {}
    clip_data = (mc.get('m_Clip') or {}).get('data') or {}
    cc = clip_data.get('m_ConstantClip') or {}
    gbc = ct.get('m_ClipBindingConstant') or {}
    gbs = gbc.get('genericBindings') or []
    attrs = [gb.get('attribute') for gb in gbs]
    return {'const': cc.get('data'), 'attrs': attrs}

STRIPS = {
    'S1': (6861, {'img':8119,'col':8142,'scale':8137,'spd':8121,'offset':8123}),
    'S2': (6859, {'img':8146,'col':8129,'scale':8145,'spd':8143,'offset':8114}),
    'S3': (6852, {'img':8130,'col':8122,'scale':8116,'spd':8118,'offset':8140}),
    'S4': (6863, {'img':8133,'col':8136,'scale':8124,'spd':8127,'offset':8117}),
    'T1': (6860, {'img':8144,'col':8126,'scale':8120,'spd':8139,'offset':8128}),
    'T2': (6862, {'img':8131,'col':8111,'scale':8147,'spd':8115,'offset':8113}),
}

out = {}
for sname, (tpid, subs) in STRIPS.items():
    out[sname] = {}
    for subname, subpid in subs.items():
        sub = shared.objects.get(subpid)
        st = td(sub)
        clips = []
        for c in (st.get('m_Clips') or []):
            apa_pid = (c.get('m_Asset') or {}).get('m_PathID')
            ci = clip_const(apa_pid)
            clips.append({
                'start': round(float(c.get('m_Start') or 0), 6),
                'dur': round(float(c.get('m_Duration') or 0), 6),
                'end': round(float(c.get('m_Start') or 0) + float(c.get('m_Duration') or 0), 6),
                'clipIn': round(float(c.get('m_ClipIn') or 0), 6),
                'const': ci['const'] if ci else None,
                'attrs': ci['attrs'] if ci else None,
            })
        clips.sort(key=lambda x: x['start'])
        out[sname][subname] = clips

print(json.dumps(out, ensure_ascii=False, indent=0))

# VideoImage on Video Player GO (pid 11552)
print("\n=== VideoImage 11552 (video tint) ===")
for label, f in (('main', main), ('shared', shared)):
    o = f.objects.get(11552)
    if o is not None:
        t = td(o)
        print(f"[{label}]", json.dumps(t, ensure_ascii=False)[:1500])
        break
