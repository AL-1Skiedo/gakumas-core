import UnityPy, json, sys
sys.path.insert(0, r'D:\uma\live-re\data-recovery\unpacked-timeline-20261205')
import stream_clip
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
TLN = r'D:\uma\gakumas\octo\v1\400\6\413231353636\814ec9324d8bb22cd8853882f379cad5'
env = UnityPy.load(TLN)

def td(o):
    try: return o.read_typetree()
    except Exception: return None

def resolve(obj, ptr):
    if not isinstance(ptr, dict): return None
    fid = ptr.get('m_FileID') or 0
    pid = ptr.get('m_PathID') or 0
    if not pid: return None
    files = list(obj.assets_file.parent.files.values())
    serials = [f for f in files if type(f).__name__ == 'SerializedFile']
    if fid == 0: return obj.assets_file.objects.get(pid)
    if fid - 1 >= len(serials): return None
    return serials[fid - 1].objects.get(pid)

tl = next((x for x in env.objects if x.path_id == 7117), None)
tlt = td(tl)
idx = tl.assets_file.objects
tracks = []
def walk(ptr, parent):
    t = idx.get(ptr.get('m_PathID'))
    if t is None: return
    try: tdd = t.read_typetree()
    except Exception: return
    tracks.append({'tree': tdd, 'path_id': t.path_id, 'parent': parent, 'obj': t})
    for c in (tdd.get('m_Children') or []):
        walk(c, t.path_id)
for ptr in (tlt.get('m_Tracks') or []):
    walk(ptr, None)

by_pid = {tr['path_id']: tr for tr in tracks}
def full_group(tr):
    parts=[]; cur=tr; seen=set()
    while cur is not None and cur['path_id'] not in seen:
        seen.add(cur['path_id'])
        parts.append(cur['tree'].get('m_Name') or '')
        cur = by_pid.get(cur['parent']) if cur['parent'] else None
    return '/'.join(reversed(parts))

# anim tracks: clip -> AnimationClip -> decode curve indices + names + first values
print('=== anim tracks (Gobo_chorus rotation) ===')
for tr in tracks:
    nm = tr['tree'].get('m_Name') or ''
    if nm != 'anim': continue
    grp = full_group(tr)
    for c in (tr['tree'].get('m_Clips') or []):
        ap = resolve(tr['obj'], c.get('m_Asset'))
        apt = td(ap)
        cid = (apt.get('m_Clip') or {}).get('m_PathID')
        co = resolve(tr['obj'], apt.get('m_Clip'))
        if co and co.type.name == 'AnimationClip':
            cd = td(co)
            dec = stream_clip.decode_clip(cd)
            # print curve indices and sample a few values
            idxs = dec.get('distinctCurveIndices') or []
            print('  group=%s clip=%s start=%.2f dur=%.2f curves=%s' % (grp, cd.get('m_Name'), c.get('m_Start'), c.get('m_Duration'), idxs))
            # sample each curve at t=local 0.5
            if dec.get('frames'):
                for ci in idxs[:6]:
                    from eval_camera import sample
                    v = sample(dec['frames'], ci, 0.5)
                    print('      curve%d @local0.5 = %.4f' % (ci, v))
    break  # only inspect first anim track
