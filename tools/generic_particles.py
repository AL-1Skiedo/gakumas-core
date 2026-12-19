"""Compose native billboard emitters from the bound ControlPlayableAsset clips."""
import json

def program(atlas,nodes,objs,tree,material,add):
    tracks={r['id']:r for r in atlas['trackRows'] if not r['muted']}
    systems={}
    for effect in atlas.get('effects',[]):
        track=tracks.get(effect['track'])
        target=effect.get('target')
        if not track or target not in nodes:continue
        clip=track['clips'][effect['index']]
        control=tree(objs.get(effect['asset']))
        if not control.get('updateParticle'):continue
        renderers={q['go']:q['component'] for q in effect['descendants'] if q['type']=='ParticleSystemRenderer'}
        for q in effect['descendants']:
            if q['type']!='ParticleSystem' or q['go'] not in renderers:continue
            go=q['go']
            pr=tree(objs.get(renderers[go]))
            if not pr['m_Enabled'] or pr['m_RenderMode']!=0 or not any(pr['m_Materials']):continue
            mat=pr['m_Materials'][0]
            # Only the billboard variants with proven module and blend inputs.
            kws=set(objs.get(mat).read_typetree()['m_ValidKeywords'])
            if kws not in ({'_MULTIPLY_ALPHA'},{'_ADDITIONAL_LIGHTS','_REFLECT_LIGHT'}):continue
            ps=tree(objs.get(q['component']))
            if not ps['EmissionModule']['enabled'] or material(mat)['shader']!='Campus/Effect/Particle':continue
            add(go)
            if go not in systems:
                settings={k:v for k,v in ps.items() if k in (
                    'lengthInSec','simulationSpeed','looping','prewarm','moveWithTransform','scalingMode','startDelay',
                    'InitialModule','ShapeModule','EmissionModule','SizeModule','RotationModule','ColorModule',
                    'UVModule','VelocityModule','ClampVelocityModule','NoiseModule','ColorBySpeedModule','RotationBySpeedModule')}
                systems[go]=dict(go=go,material=mat,root=target,order=pr['m_SortingOrder'],alignment=pr['m_RenderAlignment'],
                    sort=pr['m_SortMode'],minSize=pr['m_MinParticleSize'],maxSize=pr['m_MaxParticleSize'],
                    linear=pr['m_ApplyActiveColorSpace'],roll=pr['m_AllowRoll'],normal=pr['m_NormalDirection'],
                    settings=json.dumps(settings,allow_nan=False,separators=(',',':')),clips=[])
            seed=control['particleRandomSeed'] if ps['autoRandomSeed'] else ps['randomSeed']
            systems[go]['clips'].append(dict(start=clip['m_Start'],end=clip['m_Start']+clip['m_Duration'],
                scale=clip['m_TimeScale'],clipIn=clip['m_ClipIn'],activate=bool(control['active']),seed=seed&0xffffffff))
    return list(systems.values())

def leaf_billboards(nodes,objs,tree,material,add,source_surface,fx,cfg):
    """Retain existing cues. In a stage-only window recover active play-on-awake systems from the scene."""
    from generic_vfx import emitter_settings
    leaves=[]
    known={p['go']:p for p in fx['particles']} if fx else {}
    full=bool(fx)
    accepted={'InitialModule','ShapeModule','EmissionModule','RotationModule','NoiseModule','RotationBySpeedModule'}
    fields=accepted|{'lengthInSec','simulationSpeed','looping','prewarm','moveWithTransform','scalingMode','startDelay'}
    for go,n in nodes.items():
        if n['bundle']!=cfg['venue']:continue
        components={objs.get(c).type.name:c for c in n['components']}
        if 'ParticleSystemRenderer' not in components:continue
        rd=components['ParticleSystemRenderer']
        r=tree(objs.get(rd))
        if not r['m_Enabled'] or r['m_RenderMode']!=0 or not any(r['m_Materials']):continue
        key=r['m_Materials'][0]
        if not key:continue
        src=objs.get(key).read_typetree()
        if '_ALPHATEST_ON' not in src['m_ValidKeywords']:continue
        ref=tree(objs.get(key))['m_Shader']
        if objs.get(ref).read_typetree()['m_ParsedForm']['m_Name']!='Environment/Vegetation':continue
        pid=components['ParticleSystem']
        ps=tree(objs.get(pid))
        m=material(key)
        if (m['keywords']!=['_ALPHATEST_ON'] or m['queue']!=2450 or len(r['m_Materials'])!=1 or
                r['m_UseCustomVertexStreams'] or not any(t['name']=='_BaseMap' for t in m['textures']) or
                not ps['EmissionModule']['enabled']):
            raise ValueError(('unknown cutout particle variant',rd,key))
        if full:
            p=known.get(go)
            if not p or p['id']!=pid or p['materials']!=[key] or p['mode']!=0 or not p['drawable'] or not p['cues']:
                raise ValueError(('unbound leaf billboard',rd))
        else:
            active={k for k,v in ps.items()if isinstance(v,dict)and v.get('enabled')}
            if not ps['playOnAwake'] or not ps['looping'] or active-accepted or not n['active']:
                raise ValueError(('requires explicit particle cues',pid))
            if not fx:
                fx=dict(venue=cfg['venue'],timeline=cfg['timeline'],particles=[],clips=[],gates=[],animations=[],
                        decals=[],sticks=[],npcNodes=[],npcDraws=[])
            fx['particles'].append(dict(id=pid,go=go,root=go,drawable=True,materials=[key],mode=r['m_RenderMode'],
                order=r['m_SortingOrder'],alignment=r['m_RenderAlignment'],length=r['m_LengthScale'],velocity=r['m_VelocityScale'],
                sort=r['m_SortMode'],minSize=r['m_MinParticleSize'],maxSize=r['m_MaxParticleSize'],roll=r['m_AllowRoll'],
                normal=r['m_NormalDirection'],settings=emitter_settings(ps,fields),
                cues=[dict(start=0,end=cfg['totalFrames']/cfg['fps'],clipIn=0,speed=1,seed=ps['randomSeed']&0xffffffff)]))
            add(go)
        source_surface(m)
        m['disabledPasses']=src.get('disabledShaderPasses',[])
        leaves.append(dict(go=go,id=pid,renderer=rd,material=key,cast=r['m_CastShadows'],receive=bool(r['m_ReceiveShadows']),
                           layers=r['m_RenderingLayerMask'],layer=objs.get(go).read_typetree()['m_Layer'],probe=r['m_LightProbeUsage']))
    return leaves,fx
