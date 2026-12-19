"""面板的位置、纹理和片段均由场景及轨道提供，不生成逐帧表。"""
import math,sys,zlib
from pathlib import Path

def recorded(track,objs,tree,sprite,config):
    """AnimationTrack.m_InfiniteClip drives the image clock and holds discrete sprite PPtrs."""
    clip=tree(objs.get(track['m_InfiniteClip']))
    sys.path.insert(0,str(Path(config['streamDecoder']).parent))
    from stream_clip import decode_frames
    data=clip['m_MuscleClip']['m_Clip']['data']
    stream=data['m_StreamedClip']
    frames,used,bad=decode_frames(stream['data'])
    if bad or used!=len(stream['data']) or data['m_DenseClip']['m_CurveCount']:
        raise ValueError(('monitor clock',clip['m_Name']))
    bindings=clip['m_ClipBindingConstant']
    refs=bindings['pptrCurveMapping']
    keys={zlib.crc32(k.encode()):[] for k in ('_time','m_Sprite','_sprite2')}
    for frame in frames:
        if not math.isfinite(frame['time']):continue
        for q in frame['keys']:
            b=bindings['genericBindings'][q['index']]
            if b['attribute'] not in keys:continue
            time=max(0,frame['time'])
            dst=keys[b['attribute']]
            if b['isPPtrCurve']:
                ref=refs[int(q['value'])]
                dst.append(dict(time=time,sprite=sprite(ref) if ref else None))
            else:
                dst.append(dict(time=time,coeff=[q['c0'],q['c1'],q['c2'],q['value']]))
    clock,first,second=keys.values()
    return dict(offset=track['m_InfiniteClipTimeOffset'],clock=clock,first=first,second=second)

def program(atlas,nodes,objs,tree,texture,config,require_canvas=False):
    sprite_only=not config.get('canvasSize')
    if sprite_only and not require_canvas:return None
    sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'tools/studio_pipeline'))
    from motion_scalar import ScalarClip
    rows=atlas['trackRows']
    components=atlas['detail']['sceneComponents']
    transforms={c['m_GameObject']:c for c in components.values() if c['type']=='RectTransform' and c['bundle']==config['timeline']}
    if sprite_only:
        # A blank VideoPlayer template still owns a live Monitor canvas.
        track,=[t for t in rows if t['script'].endswith('.CampusVideoPlayerTrack')
                and not t['muted'] and t.get('targetGo') in transforms]
        source=tree(objs.get(track['sceneBinding']))
        display,=[x for x in (tree(objs.get(k)) for k in nodes[track['targetGo']]['components'] if k)
                  if 'm_UVRect' in x]
        if (config.get('videoSourcePath') or source['m_VideoClip'] or source['m_Url']
            or display['m_Enabled'] or display['m_Texture'] or source['m_TargetTexture']
            or source['m_TargetCamera'] or source['m_TargetMaterialRenderer']):
            raise ValueError('missing movie on an active monitor')
        parent=nodes[track['targetGo']]['parent']
        canvas,=[tree(objs.get(k)) for k in nodes[parent]['components'] if k and objs.get(k).type.name=='Canvas']
        camera=tree(objs.get(canvas['m_Camera']))
        texture_ref=tree(objs.get(camera['m_TargetTexture']))
        w,h=texture_ref['m_Width'],texture_ref['m_Height']
        if not canvas['m_Enabled'] or min(w,h)<=0:raise ValueError('invalid monitor canvas')
    else:
        w,h=config['canvasSize']
    def rect(go):
        tr=transforms[go]
        def xy(field):return list(tr[field].values())
        size=xy('m_SizeDelta')
        lo=xy('m_AnchorMin')
        if lo!=xy('m_AnchorMax'):raise ValueError(('stretch',go))
        return [x+y*z-p*s for x,y,z,p,s in zip(xy('m_AnchoredPosition'),lo,(w,h),xy('m_Pivot'),size)]+size
    player=next(r for r in rows if 'VideoPlayerTrack' in r['script'] and r.get('targetGo') in transforms and not r['muted'])
    movie=player['clips'][0]
    go=player['targetGo']
    image=next(x for x in (tree(objs.get(k)) for k in nodes[go]['components']) if 'm_UVRect' in x)
    fields=['m_Color.'+x for x in 'rgba']+[s+'.'+x for s in ('_uvScale','_scrollSpeed','_scrollOffset') for x in 'xy']
    channels={zlib.crc32(s.encode()):i for i,s in enumerate(fields)}
    strips=[]
    for v in components.values():
        if v['type']!='MonitorRepeatImage' or not v['m_Enabled'] or v['bundle']!=config['timeline']:continue
        go=v['m_GameObject']
        def sprite(ref):
            # A null serialized sprite PPtr stays empty until its next recorded key.
            # GenericMonitor.Band uses a zero UV rect for that texture slot.
            if ref is None:return None
            sp=tree(objs.get(ref))
            tid=texture(sp['m_RD']['texture'])
            tex=objs.get(tid).read()
            return dict(id=tid,uv=[n/s for n,s in zip(sp['m_Rect'].values(),[tex.m_Width,tex.m_Height]*2)])
        emission=dict(tree(objs.get(v['m_Material']))['m_SavedProperties']['m_Colors'])['_EmissionColor']
        parents={x['id'] for x in rows if x.get('targetGo')==go and not x['muted']}
        values=[v[s.split('.')[0]][s.split('.')[1]] for s in fields]
        clips=[]; program=None
        for r in rows:
            if (r['parent'] not in parents and r['id'] not in parents) or r['muted']:continue
            track=tree(objs.get(r['id']))
            if track.get('m_InfiniteClip'):
                program=recorded(track,objs,tree,sprite,config)
            raw=track['m_Clips']
            for c in r['clips']:
                src=raw[c['index']]
                ref=c['refs']['m_Clip']
                if ref is None:
                    # A serialized empty AnimationPlayableAsset has no curve to
                    # apply. Keep the band's authored values and all other clips.
                    # An unresolved or stale non-null reference is still an error.
                    if (r['script']!='UnityEngine.Timeline.AnimationTrack' or
                            not c['asset'] or src['m_Asset']!=c['asset'] or
                            objs.get(c['asset']).read_typetree()['m_Clip']['m_PathID']!=0):
                        raise ValueError(('unresolved monitor clip',r['id'],c['index']))
                    continue
                data=ScalarClip(objs.get(ref).read_typetree())
                def blend(direction):
                    span=max(c['m_Blend'+direction+'Duration'],c['m_Ease'+direction+'Duration'],0)
                    curve=src['m_Mix'+direction+'Curve']['m_Curve'] if span else []
                    return dict(duration=span,keys=curve)
                for i,b in enumerate(data.bindings):
                    y=data.sample(data.start)[i];keys=[dict(time=max(0,t),coeff=co) for t,co in data.tracks[i] if math.isfinite(t)] if i<len(data.tracks) else []
                    clips.append(dict(index=channels[b['attribute']],value=y,keys=keys,speed=c['m_TimeScale'],clipIn=c['m_ClipIn'],start=c['m_Start'],end=c['m_Start']+c['m_Duration'],fadeIn=blend('In'),fadeOut=blend('Out')))
        strips.append(dict(rect=rect(go),a=sprite(v['m_Sprite']),b=sprite(v['_sprite2']),values=values,animation=program,time=v['_time'],
                           clips=sorted(clips,key=lambda c:c['start']),emission=list(emission.values())))
    # CampusTargetImageTrackBehaviour samples VLSRPCameraController.targetTexture.
    import numpy as np
    root=nodes[player['targetGo']]['parent']
    def layout(go):
        if go==root:return np.eye(3),np.array([w,h]),[],bool(nodes[go]['active'])
        n=nodes[go];tr=transforms[go]
        m,extent,order,active=layout(n['parent'])
        xy=lambda k:np.array(list(tr[k].values()))
        lo,hi,pivot=map(xy,['m_AnchorMin','m_AnchorMax','m_Pivot'])
        size=xy('m_SizeDelta')+(hi-lo)*extent
        anchor=(lo+(hi-lo)*pivot)*extent+xy('m_AnchoredPosition')
        z,r=n['local'][1][2:];c=1-2*z*z;sn=2*z*r
        local=np.eye(3);local[:2,:2]=np.array([[c,-sn],[sn,c]])*n['local'][2][:2]
        local[:2,2]=anchor-local[:2,:2]@(size*pivot)
        index=tree(objs.get(nodes[n['parent']]['tr']))['m_Children'].index(n['tr'])
        return m@local,size,order+[index],active and bool(n['active'])
    targets=[]
    for r in rows:
        if not r['script'].endswith('CampusTargetImageTrack') or r['muted']:continue
        go=r['targetGo']
        if go not in transforms:continue
        m,size,order,active=layout(go)
        raw=tree(objs.get(r['sceneBinding']))
        corners=[float(k)for x,y in [(0,0),(1,0),(1,1),(0,1)] for k in (m@[x*size[0],y*size[1],1])[:2]]
        for c in r['clips']:
            b=tree(objs.get(c['asset']))['behaviour']
            targets.append(dict(active=active,order=order,go=go,corners=corners,aspect=float(size[0]/size[1]),
                tint=list(raw['m_Color'].values()),originalUV=list(raw['m_UVRect'].values()),center=list(b['center'].values()),
                alpha=b['alpha'],scale=b['scale'],start=c['m_Start'],end=c['m_Start']+c['m_Duration']))
    if sprite_only:
        if targets or not strips:raise ValueError('incomplete independent monitor layers')
        return dict(width=w,height=h,targets=[],spriteBands=strips,bandsOnly=True)
    return dict(width=w,height=h,targets=sorted(targets,key=lambda x:x['order']),movieRect=rect(player['targetGo']),tint=list(image['m_Color'].values()),spriteBands=strips,
                start=movie['m_Start'],duration=movie['m_Duration'],scale=movie['m_TimeScale'],clipIn=movie['m_ClipIn'])

