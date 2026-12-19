"""Join serialized Unity emitters and the verified program cut/pose ledger by CAB and PPtr."""
from pathlib import Path
import collections, gzip, hashlib, json, sys
import numpy as np
sys.path.insert(0,str(Path(__file__).resolve().parent))
from generic_stage import Objects, tree, read

def dump(data):
    return json.dumps(data,ensure_ascii=False,allow_nan=False,separators=(',',':'))
def emitter_settings(ps,required):
    settings={k:v for k,v in ps.items() if k in required and (not k.endswith('Module') or v['enabled'] or k=='InitialModule')}
    initial=settings['InitialModule']
    life=initial['startLifetime']
    if life['scalar']==float('inf') and life['minMaxState']==0:
        # Preserve Unity's infinite constant lifetime through standards-compliant JSON.
        life=dict(life,positiveInfinity=True)
        del life['scalar']
        settings['InitialModule']=dict(initial,startLifetime=life)
    return dump(settings)
def windows(pairs):
    return [dict(start=t,end=e) for t,e in pairs]
def custom_streams(obj,ps,renderer):
    if not ps.get('CustomDataModule',{}).get('enabled'):return []
    if 'm_UseCustomVertexStreams' not in renderer:
        renderer=next((x for item in obj.assets_file.objects.values()
            if item.type.name=='ParticleSystemRenderer'
            and (x:=item.read_typetree())['m_GameObject']==ps['m_GameObject']),{})
    return list(renderer['m_VertexStreams']) if renderer.get('m_UseCustomVertexStreams') else []

def stick_cues(colors, overrides, slot):
    """Resolve discrete mob colors at both tracks' half-open interval boundaries."""
    edges = {v[k] for v in overrides for k in ('start', 'end')}
    cues = []
    for row in colors:
        start, end = row['start'], row['end']
        times = [start, *sorted(t for t in edges if start < t < end), end]
        first = len(cues)
        for left, right in zip(times, times[1:]):
            match = next((v for v in reversed(overrides) if v['start'] <= left < v['end']), {})
            index = match.get('colors', {}).get(str(slot['slot']), slot['color'])
            color = row['table'][index] if index < len(row['table']) else [1, 1, 1]
            if len(cues) > first and cues[-1]['color'] == color:
                cues[-1]['end'] = right
            else:
                cues.append(dict(start=left, end=right, color=color))
    return cues

def effect_curve(row,i):
    if i<len(row['tracks']):
        track=row['tracks'][i]
        if not track:raise ValueError(('missing effect samples',row['clip'],i))
        return dict(keys=[x for t,co in track for x in [t,*co]])
    i-=len(row['tracks'])
    dense=row['dense'];n=dense['m_CurveCount']
    if i<n:
        values=dense['m_SampleArray'][i::n]
        return dict(samples=values,rate=dense['m_SampleRate'],begin=dense['m_BeginTime'])
    return dict(constant=row['constants'][i-n],isConstant=True)

def descriptor(cfg, base, inventory, staff, output):
    directory=base/cfg['programDir']
    src=next(x for x in read(directory/'catalog.json')['programs'] if x['id']==cfg['programId'])
    stage=read(directory/src['stage'])
    atlas=read(base/cfg['atlasPath'])
    if cfg.get('venueIndex'):
        extra=read(base/cfg['venueIndex'])
        for k in ('bundleFiles','inputLocks'):atlas[k].update(extra[k])
        atlas['nodes'].extend(extra['nodes'])
    objs=Objects(atlas)
    objs.locators.update({k:v for k,v in atlas['inputLocks'].items() if v.get('prefix')})
    song,venue=cfg['timeline'],cfg['venue']
    if stage['venuePreset']!=venue or src['source']['timeline']!=atlas['inputLocks'][song]['sha256']:
        raise ValueError('program and scene source mismatch')
    nodes={n['go']:n for n in atlas['nodes'] if n['bundle'] in (song,venue)}
    paths={v['path']:k for k,v in nodes.items() if v['bundle']==song}
    bytr={n['tr']:k for k,n in nodes.items()}
    inv=read(inventory)
    for key in (song,venue):
        if inv['bundles'][key]['sha256']!=atlas['inputLocks'][key]['sha256']:
            raise ValueError('inventory source mismatch '+key)
    particles=[]; decals=[]; gates=[]; animations=[]; clips=[]; sticks=[]
    vfx=stage.get('vfx') or {}
    count=collections.Counter()
    def intervals(item):
        return windows((inv['clips'][i]['start'],inv['clips'][i]['end']) for i in item['clips'])
    required={'lengthInSec','simulationSpeed','looping','prewarm','moveWithTransform','scalingMode','startDelay',
        'InitialModule','ShapeModule','EmissionModule','SizeModule','RotationModule','ColorModule',
        'UVModule','VelocityModule','ClampVelocityModule','NoiseModule','ColorBySpeedModule','RotationBySpeedModule','TrailModule','CustomDataModule'}
    for source in inv['systems']:
        pid=source['id']
        cab=pid.split(':')[0]+':'
        go=cab+str(source['gameObject'])
        if nodes[go]['path']!=source['path']:raise ValueError(go)
        rd=source['renderer']
        ps=objs.get(pid).read_typetree()
        count[source['state']]+=1
        cues=[]
        for i in source['clips']:
            cue=inv['clips'][i]
            if cue['muted']:continue
            seed=cue['control'].get('particleRandomSeed',0) if ps['autoRandomSeed'] else ps['randomSeed']
            cues.append(dict(start=cue['start'],end=cue['end'],clipIn=cue['clipIn'],speed=cue['timeScale'],seed=seed&0xffffffff))
        if not cues and source['render'] and ps['playOnAwake']:
            cues.append(dict(start=0,end=cfg['totalFrames']/cfg['fps'],clipIn=0,speed=1,seed=ps['randomSeed']&0xffffffff))
        m=source['materials']
        anchor=source.get('anchor') or {}
        record=dict(id=pid,go=go,root=cab+str(source['target']) if source['target'] else go,
            drawable=source['render'],mesh=source['mesh'],materials=m,mode=rd['m_RenderMode'],
            alignment=rd['m_RenderAlignment'],length=rd['m_LengthScale'],velocity=rd['m_VelocityScale'],
            order=rd['m_SortingOrder'],sort=rd['m_SortMode'],minSize=rd['m_MinParticleSize'],maxSize=rd['m_MaxParticleSize'],
            normal=rd['m_NormalDirection'],roll=rd['m_AllowRoll'],bone=anchor.get('bone'),axes=anchor.get('axes'),
            rotate=anchor.get('rotation',False),local=anchor.get('local'),cues=cues,
            customStreams=custom_streams(objs.get(pid),ps,rd),
            settings=emitter_settings(ps,required))
        particles.append(record)
    for row in inv['infinite']:
        if row['muted']:continue
        for b in row['bindings']:
            props=dict(timeOffset=row['timeOffset'],curves=[effect_curve(row,b['scalar_offset']+i) for i in range(b['scalar_width'])])
            if b.get('field'):
                if b['dest'] not in nodes or b['scalar_width']!=1:raise ValueError(('invalid property',b))
                animations.append(dict(go=b['dest'],field=b['field'],channel=b['channel'],**props))
            elif b['typeID']==4 and b['attribute'] in (1,2,3,4):
                # Unity GenericBinding maps 1/2/3/4 to TRS and raw ZXY Euler angles.
                if b['scalar_width']!=(4 if b['attribute']==2 else 3):
                    raise ValueError(('effect transform scalar count',row['path'],b))
                if b['attribute']!=1:props['transformAttribute']=b['attribute']
                # Infinite clip TR offsets operate on the bound root. Child channels
                # already encode their local transform and inherit root motion once.
                if b['path']:
                    dest=b['dest']
                    if dest not in nodes or not nodes[dest]['path'].startswith(row['path']+'/'):
                        raise ValueError(('effect child outside animation root',row['path'],dest))
                    offset=rotation=[0,0,0]
                else:
                    dest=paths[row['path']];offset=row['offset'];rotation=row['rotation']
                animations.append(dict(go=dest,offset=offset,rotation=rotation,**props))
            else:raise ValueError(('unsupported effect transform',row['path'],b))
    for item in inv['activations']:
        go=paths[item['path']]
        gates.append(dict(go=go,cues=intervals(item),effect=True))
    for row in vfx.get('projectors',[]):
        data=row['projector'];mt=vfx['materials'][row['material']]
        tex=mt['textures'];c=mt['colors'];f=mt['floats']
        if not data['m_Enabled'] or '_BaseMap' not in tex:continue
        uv=tex['_BaseMap']
        tint=[v*((data['m_Color']['rgba']>>(i*8))&255)/255 for i,v in enumerate(c['_BaseColor'])]
        st=[data['m_UVScale'][a]*uv['scale'][i] for i,a in enumerate('xy')]+[data['m_UVBias'][a]*uv['scale'][i]+uv['offset'][i] for i,a in enumerate('xy')]
        decals.append(dict(id=row['id'],world=row['world'],scaleMode=data['m_ScaleMode'],mask=data['m_DecalLayerMask'],
            size=list(data['m_Size'].values()),offset=list(data['m_Offset'].values()),fade=data['m_FadeFactor'],
            drawDistance=data['m_DrawDistance'],fadeScale=data['m_FadeScale'],st=st,tint=tint,emission=c['_EmissionColor'],
            definition=c['_DefScale'],blend=[f['_NormalBlend'],f['_MAOSBlend'],f['_BumpScale'],0],
            maps=[tex.get(k,{}).get('texture') for k in ('_BaseMap','_BumpMap','_DefMap')],
            order=[data['m_DecalPriority'],f.get('_DrawOrder',0),int(bool(row['clips']))],
            cues=windows((vfx['clips'][i]['start'],vfx['clips'][i]['end']) for i in row['clips'])))
    decals.sort(key=lambda q:q['order'])
    mob=stage.get('mob') or {}
    if staff:
        audit=read(staff)
        if audit['timeline']!=song or audit['venue']!=venue or [v['data'] for v in audit['clips']]!=[v['data'] for v in mob['clips']]:
            raise ValueError('NPC clip inventory mismatch')
    goids=[]
    for n in mob.get('nodes',[]):
        if n['parent']<0:
            choices=[q for p,q in paths.items() if p.split('/')[-1]==n['name']]
            if len(choices)!=1:raise ValueError(n['name'])
            goids.append(choices[0])
        else:goids.append(paths[nodes[goids[n['parent']]]['path']+'/'+n['name']])
    rotations=[]
    for item in mob.get('clips',[]):
        if not item.get('data'):continue
        data=directory/item['data']
        raw=data.read_bytes()
        if hashlib.sha256(raw).hexdigest()!=data.name.split('.')[0]:raise ValueError(data)
        values=np.frombuffer(gzip.decompress(raw),'<f4').reshape((item['frames'],item['stride']))
        if not np.isfinite(values).all():raise ValueError(data)
        channels=[dict(go=goids[i],attr=a,offset=off) for i,a,off in item['channels']]
        rotations.append(sum(np.ptp(values[:,x['offset']:x['offset']+4],axis=0).max()>0 for x in channels if x['attr']=='rotation'))
        clips.append(dict(data=str(data),frames=item['frames'],fps=item['fps'],stride=item['stride'],start=item['start'],
                          end=item['end'],cuts=item.get('cuts',[]),channels=channels))
    for item in mob.get('activation',[]):
        gates.append(dict(go=goids[item['node']],cues=windows(item['windows']),effect=False))
    renderers={x['renderer']:goids[x['node']] for x in mob.get('draws',[])}
    for slot in mob.get('slots',[]):
        cues=stick_cues(mob['colors'], mob['overrides'], slot)
        sticks.extend(dict(go=renderers[x],cues=cues) for x in slot['renderers'])
    result=dict(venue=venue,timeline=song,particles=particles,decals=decals,gates=gates,animations=animations,
                clips=clips,sticks=sticks,npcNodes=goids,npcDraws=list(renderers.values()))
    output.parent.mkdir(parents=True,exist_ok=True)
    output.write_text(dump(result),'utf8')
    def on(row,t):return any(c['start']<=t<c['end'] for c in row['cues'])
    frames=[[sum(p['drawable'] and on(p,i/cfg['fps']) for p in particles),sum(not x['cues'] or on(x,i/cfg['fps']) for x in decals),sum(g['effect'] and on(g,i/cfg['fps']) for g in gates)] for i in range(cfg['totalFrames'])]
    stats=dict(sourceSha=hashlib.sha256(Path(inventory).read_bytes()).hexdigest(),programStage=src['stage'],states=count,
        particles=len(particles),eligible=sum(x['drawable'] for x in particles),projectionCount=len(decals),
        triggered=sum(bool(x['cues']) for x in decals),ribbons=sum(g['effect'] for g in gates),staff=len(mob.get('members',[])),
        clips=len(clips),animatedRotationChannels=list(map(int,rotations)),shapes=len(renderers),infiniteAnimation=len(animations),
        frameColumns=['eligibleEmitter','projector','landedRibbon'],expectedByFrame=frames,
        evidence='Source data and schedule, not runtime draw or visibility')
    output.with_suffix('.schedule.json').write_text(dump(stats),'utf8')
    print({k:v for k,v in stats.items() if k!='expectedByFrame'})

def bind_position_switches(fx,nodes,objs):
    """Keep the authored PositionConstraint owner even if Timeline controls a child."""
    switches={a['go'] for a in fx['animations'] if a.get('field')=='positionEnabled'}
    if not switches:return
    slots={}
    for n in nodes.values():
        if n['parent'] or not n['path'].startswith('VirtualActor_'):continue
        for ref in n['components']:
            if not ref or objs.get(ref).type.name!='MonoBehaviour':continue
            controller=tree(objs.get(ref))
            for bind in controller.get('_binds',[]):
                if bind['transform']:
                    slots.setdefault(bind['transform'],set()).add((controller['index'],bind['name']))
    for go in sorted(switches):
        constraints=[tree(objs.get(k)) for k in nodes[go]['components'] if k and objs.get(k).type.name=='PositionConstraint']
        if len(constraints)!=1:raise ValueError(('ambiguous animated PositionConstraint',go))
        c=constraints[0]
        if not c['m_Active'] or c['m_Weight']!=1 or len(c['m_Sources'])!=1 or c['m_Sources'][0]['weight']!=1:
            raise ValueError(('unsupported animated PositionConstraint',go))
        binds=slots.get(c['m_Sources'][0]['sourceTransform'],set())
        if len(binds)!=1:raise ValueError(('ambiguous animated particle source',go,binds))
        (slot,bone),=binds
        count=0
        for p in fx['particles']:
            if not p['drawable']:continue
            parent=p['go']
            while parent and parent!=go:parent=nodes[parent]['parent']
            if parent!=go:continue
            if p.get('rotate') or p.get('positionTarget',go)!=go or (p.get('actorSlot'),p.get('bone'))!=(slot,bone):
                raise ValueError(('particle source mismatch',go,p['go'],slot,bone))
            p.update(positionTarget=go,offset=[c['m_TranslationOffset'][k] for k in 'xyz'],
                     axes=[c['m_AffectTranslation'+k] for k in 'XYZ'])
            count+=1
        if not count:raise ValueError(('missing constrained emitters',go))
        print('[ParticleConstraint]',go,'actor',slot,bone,'emitters',count,file=sys.stderr)

def npc_projection_bounds(nodes, atlas, objs):
    """Return Unity world minX, minZ, sizeX, sizeZ from the bound CrowdData.aabb."""
    import math
    from generic_stage import tree
    targets = {r['targetGo'] for r in atlas['trackRows']
               if r['script'] == 'Campus.Crowd.CrowdTimelineTrack'
               and not r['muted'] and r.get('targetGo')}
    if len(targets) != 1:
        raise ValueError(('NPC projection needs one Crowd target', targets))
    go, = targets
    parent = go
    while parent:
        if not nodes[parent]['active']:
            raise ValueError(('Inactive Crowd hierarchy', parent))
        parent = nodes[parent]['parent']
    volumes = []
    for k in nodes[go]['components']:
        if not k or objs.get(k).type.name != 'MonoBehaviour':
            continue
        v = tree(objs.get(k))
        if v['m_Enabled'] and tree(objs.get(v['m_Script']))['m_ClassName'] == 'CrowdVolume':
            volumes.append(v)
    if len(volumes) != 1:
        raise ValueError(('NPC projection needs one CrowdVolume on target', go))
    v, = volumes
    if v['m_GameObject'] != go or not v['m_IsGlobal'] or v['weight'] != 1 or not v['crowdData']:
        raise ValueError(('Invalid CrowdVolume', go))
    data = tree(objs.get(v['crowdData']))
    if tree(objs.get(data['m_Script']))['m_ClassName'] != 'CrowdData':
        raise ValueError(('Invalid CrowdData', v['crowdData']))
    b = data['aabb']
    lo = [b['m_Center'][k] - b['m_Extent'][k] for k in 'xz']
    size = [2 * b['m_Extent'][k] for k in 'xz']
    if not all(map(math.isfinite, lo + size)) or min(size) <= 0:
        raise ValueError(('Invalid NPC projection AABB', b))
    return lo + size

def bind_npc_palette(fx,nodes,atlas,objs):
    # Only renderers belonging to the export's Mob layout participate here.
    targets=set(fx['npcDraws'])
    if not targets:
        if fx['sticks']: raise ValueError('NPC penlights without a rig')
        return
    def get(key):return tree(objs.get(key))
    def demand(ok,reason):
        if not ok: raise ValueError(('Mob penlight',reason))
    def parents(go):
        while go:
            yield go
            go=nodes[go]['parent']
    roots={go for x in targets for go in parents(x)}
    settings=[]
    for go in roots:
        for k in nodes[go]['components']:
            if not k or objs.get(k).type.name!='MonoBehaviour':continue
            obj=get(k)
            if obj.get('m_Enabled') and obj.get('penlightSettings'):
                demand(get(obj['m_Script'])['m_ClassName']=='MobAudiencePenlightController',k)
                settings.append((k,obj['penlightSettings']))
    if not settings:
        demand(not fx['sticks'],'missing controller')
        return
    demand(len(settings)==1,'ambiguous controller')
    bus,slots=settings[0]
    def tracks(suffix):
        return [tr for tr in atlas['trackRows'] if not tr['muted'] and tr['script'].split('.')[-1]==suffix]
    colors,=tracks('AudiencePenlightTimelineTrack')
    over=tracks('MobAudiencePenlightOverrideTrack')
    demand(len(over)<=1 and (not over or not over[0]['sceneBinding'] or over[0]['sceneBinding']==bus),'override source')
    def clips(t):
        obj=get(t['id'])
        demand(obj['m_Enabled'] and not obj['m_Muted'],t['id'])
        end=-1
        for row in sorted(obj['m_Clips'],key=lambda q:q['m_Start']):
            item=get(row['m_Asset'])
            demand(item['m_Enabled'] and row['m_TimeScale']==1 and row['m_ClipIn']==0,t['id'])
            start=row['m_Start']
            demand(round(start*1e12)>=round(end*1e12),'overlap')
            end=start+row['m_Duration']
            yield start,end,item['behaviour']
    overrides=[(a,b,{x['TargetMobIndex']:x['OverrideColorTableIndex'] for x in v['Overrides']}) for tr in over for a,b,v in clips(tr)]
    edges={x for a,b,d in overrides for x in (a,b)}
    palette=list(clips(colors))
    demand(palette,'empty palette')
    projected_track=any(v['UseColorProjection'] for _,_,v in palette)
    actor_go={nodes[go]['tr']:go for go in roots} if projected_track else {}
    if projected_track:
        fx['penBounds']=npc_projection_bounds(nodes,atlas,objs)
    out={}
    for slot in slots:
        cues=[]
        for a,b,v in palette:
            seq=[a,*sorted(x for x in edges if a<x<b),b]
            for start,end in zip(seq,seq[1:]):
                index=slot['ColorTableIndex']
                for l,r,changes in overrides:
                    if l<=start<r:index=changes.get(slot['MobActorIndex'],index)
                # UpdateColorTableParams uses max(0,index) modulo the ColorTable length.
                table=v['ColorTable']
                projected=bool(v['UseColorProjection'])
                demand(table or projected,'empty color table')
                rgba=[] if projected else [table[max(index,0)%len(table)][k] for k in 'rgba']
                cue=dict(start=start,end=end,color=rgba,projection=projected)
                if projected:
                    # Authored min/max may be reversed. Preserve each endpoint.
                    cue['uv']=[v['ProjectionUvRect'+endpt][axis] for endpt in ('Min','Max') for axis in 'xy']
                    demand(np.isfinite(cue['uv']).all(),'nonfinite projection endpoints')
                cues.append(cue)
        for rid in slot['PenlightRenderers']:
            if not rid: continue
            go=get(rid)['m_GameObject']
            demand(go in targets and go not in out and rid in nodes[go]['components'],rid)
            demand(slot['Actor'] in {nodes[x]['tr'] for x in parents(go)},'wrong actor '+rid)
            out[go]=dict(go=go,cues=cues,rendererId=rid,actorId=slot['Actor'],actorIndex=slot['MobActorIndex'])
            if projected_track:
                out[go]['actorGo']=actor_go[slot['Actor']]
    demand(not fx['sticks'] or {s['go']for s in fx['sticks']}==set(out),'rig changed')
    fx['sticks']=list(out.values())

def attach(cfg,base,nodes,material,texture,add,atlas,objs):
    fx=read(base/cfg['venueFxPath'])
    if (cfg['venue'],cfg['timeline'])!=(fx['venue'],fx['timeline']):raise ValueError('wrong venue FX source')
    bind_npc_palette(fx,nodes,atlas,objs)
    bind_position_switches(fx,nodes,objs)
    for x in fx['npcNodes']:add(x)
    for x in fx['gates']+fx['animations']:add(x['go'])
    meshes=set()
    for p in fx['particles']:
        add(p['go'])
        if not p['drawable']:continue
        if p['mesh']:meshes.add(p['mesh'])
        for key in p['materials']:
            if key:material(key)
    for d in fx['decals']:
        for key in d['maps']:
            if key:texture(key)
    return fx,meshes

if __name__=='__main__':
    import argparse
    p=argparse.ArgumentParser()
    p.add_argument('config',type=Path)
    p.add_argument('inventory',type=Path)
    p.add_argument('--staff',type=Path)
    a=p.parse_args()
    cfg=read(a.config)
    descriptor(cfg,a.config.resolve().parent,a.inventory,a.staff,a.config.resolve().parent/cfg['venueFxPath'])
