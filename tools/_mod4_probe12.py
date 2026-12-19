# -*- coding: utf-8 -*-
"""Probe 12: comprehensive scan of all 6 strips x 5 sub-tracks; report curve type + bindings."""
import json, sys, struct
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

# strip -> (anim track pid, {subtrack: sub_pid})
STRIPS = {
    'S1': (6861, {'img':8119,'col':8142,'scale':8137,'spd':8121,'offset':8123}),
    'S2': (6859, {'img':8146,'col':8129,'scale':8145,'spd':8143,'offset':8114}),
    'S3': (6852, {'img':8130,'col':8122,'scale':8116,'spd':8118,'offset':8140}),
    'S4': (6863, {'img':8133,'col':8136,'scale':8124,'spd':8127,'offset':8117}),
    'T1': (6860, {'img':8144,'col':8126,'scale':8120,'spd':8139,'offset':8128}),
    'T2': (6862, {'img':8131,'col':8111,'scale':8147,'spd':8115,'offset':8113}),
}

def clip_info(apa_pid):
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
    sc = clip_data.get('m_StreamedClip') or {}
    dc = clip_data.get('m_DenseClip') or {}
    cc = clip_data.get('m_ConstantClip') or {}
    gbc = ct.get('m_ClipBindingConstant') or {}
    gbs = gbc.get('genericBindings') or []
    attrs = [gb.get('attribute') for gb in gbs]
    return {
        'clip': clip_obj.path_id,
        'streamedCurveCount': sc.get('curveCount'),
        'streamedWords': len(sc.get('data') or []),
        'denseFrameCount': dc.get('m_FrameCount'),
        'denseCurveCount': dc.get('m_CurveCount'),
        'constant': cc.get('data'),
        'attrs': attrs,
    }

total_clips = 0
streamed_clips = 0
for sname, (tpid, subs) in STRIPS.items():
    print(f"\n=== {sname} (AnimTrack {tpid}) ===")
    for subname, subpid in subs.items():
        sub = shared.objects.get(subpid)
        st = td(sub)
        clips = st.get('m_Clips') or []
        print(f"  {subname} ({subpid}): {len(clips)} clips")
        for c in clips:
            apa_pid = (c.get('m_Asset') or {}).get('m_PathID')
            ci = clip_info(apa_pid)
            total_clips += 1
            if ci and ci['streamedCurveCount']:
                streamed_clips += 1
                print(f"      STREAMED apa={apa_pid} {ci}")

print(f"\n=== SUMMARY: total clips={total_clips} streamed={streamed_clips} ===")

# Check S4 spd/offset bindings specifically (vertical strip -> y components)
print("\n=== S4 spd (8127) bindings ===")
for apa_pid in (10406, 10567):
    apa = shared.objects.get(apa_pid)
    t = td(apa)
    co = resolve(apa, t.get('m_Clip') or {})
    ct = td(co)
    gbs = (ct.get('m_ClipBindingConstant') or {}).get('genericBindings') or []
    mc = ct.get('m_MuscleClip') or {}
    cc = ((mc.get('m_Clip') or {}).get('data') or {}).get('m_ConstantClip') or {}
    print(f"  apa={apa_pid} attrs={[gb.get('attribute') for gb in gbs]} constant={cc.get('data')}")

print("\n=== S4 offset (8117) bindings ===")
for apa_pid in (10226, 10431):
    apa = shared.objects.get(apa_pid)
    t = td(apa)
    co = resolve(apa, t.get('m_Clip') or {})
    ct = td(co)
    gbs = (ct.get('m_ClipBindingConstant') or {}).get('genericBindings') or []
    mc = ct.get('m_MuscleClip') or {}
    cc = ((mc.get('m_Clip') or {}).get('data') or {}).get('m_ConstantClip') or {}
    print(f"  apa={apa_pid} attrs={[gb.get('attribute') for gb in gbs]} constant={cc.get('data')}")

print("\n=== S4 scale (8124) bindings ===")
for apa_pid in (10219, 10530):
    apa = shared.objects.get(apa_pid)
    t = td(apa)
    co = resolve(apa, t.get('m_Clip') or {})
    ct = td(co)
    gbs = (ct.get('m_ClipBindingConstant') or {}).get('genericBindings') or []
    mc = ct.get('m_MuscleClip') or {}
    cc = ((mc.get('m_Clip') or {}).get('data') or {}).get('m_ConstantClip') or {}
    print(f"  apa={apa_pid} attrs={[gb.get('attribute') for gb in gbs]} constant={cc.get('data')}")
