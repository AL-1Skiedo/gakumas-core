"""从已验 SHA 的场景与 Timeline 包解析运动学程序。仅导出组件和曲线数据，不展开帧。"""
from pathlib import Path
import argparse,sys,os,math,struct,zlib,hashlib,collections
import orjson as json

def parse():
    p=argparse.ArgumentParser()
    p.add_argument('--atlas',type=Path,required=True)
    p.add_argument('--venue',required=True)
    p.add_argument('--timeline',required=True)
    p.add_argument('--tools',type=Path)
    p.add_argument('--out',type=Path,default=Path(__file__).parent)
    return p.parse_args()

def vec(d,axes='xyz'):
    return [d[c] for c in axes]

def spot_shadow_source(uid,light,extra):
    shadows=light['m_Shadows']
    if light['m_Type']!=0:return None
    # A CampusLightTrack may enable a prefab's disabled spot shadow later.
    # Export the original metadata only, never enable it at assembly time.
    layers=extra['m_ShadowRenderingLayers'] if extra['m_CustomShadowLayers'] else extra['m_RenderingLayers']
    if not shadows['m_Type'] and not (layers & 4):return None
    # CampusRenderPipelineUltimateAsset (globalgamemanagers.assets 14394)
    # serialized resolution tiers at 0xe8, depth and normal biases at 0x120.
    tier=extra['m_AdditionalLightsShadowResolutionTier']
    size=(256,512,1024)[tier] if tier>=0 else shadows['m_CustomResolution']
    pipeline=extra['m_UsePipelineSettings']
    return dict(id=uid,layers=layers,resolution=size,near=shadows['m_NearPlane'],
                strength=shadows['m_Strength'],mode=shadows['m_Type'],quality=extra['m_SoftShadowQuality'],
                bias=1.0 if pipeline else shadows['m_Bias'],
                normal=0.10000000149011612 if pipeline else shadows['m_NormalBias'])

def segments(keys):
    out=[]
    for i,k in enumerate(keys):
        t=k['time'];v=k['value']
        if i==0:out.append(dict(t=t,v=v))
        if i+1==len(keys):break
        l=keys[i+1]
        dt=l['time']-t
        a=k['outWeight'] if k['weightedMode']&2 else 1/3
        b=l['inWeight'] if l['weightedMode']&1 else 1/3
        step=not math.isfinite(k['outSlope']) or not math.isfinite(l['inSlope'])
        if not step: out[-1].update(a=a,b=b,u=v+a*dt*k['outSlope'],w=l['value']-b*dt*l['inSlope'],weighted=bool(k['weightedMode']&2 or l['weightedMode']&1))
        else:out[-1].update(step=True)
        out.append(dict(t=l['time'],v=l['value']))
    return out
def scalar(src):
    if not src['isValid']:return {}
    if src['mode'] not in (0,1):raise ValueError('无法解读曲线类型')
    return dict(valid=True,value=src['constant'],keys=segments(src['curve']['m_Curve']) if src['mode'] else [])
def equipment_light_fields(asset):
    return dict(realLight=scalar(asset['realLightMultiplier']) if 'realLightMultiplier' in asset else {},
                lightSpec=scalar(asset['specularStrength']) if 'specularStrength' in asset else {})

def color(src):
    if not src['isValid']:return {}
    g=src['curve']
    if not src['mode']:return dict(valid=True,rgb=vec(src['constant'],'rgb'),keys=[])
    return dict(valid=True,step=g['m_Mode']==1,keys=[dict(t=g['ctime'+str(i)]/65535,rgb=vec(g['key'+str(i)],'rgb'))for i in range(g['m_NumColorKeys'])])
def placement(c):
    def blend(side):
        b=c['m_Blend'+side+'Duration']
        return b if b>=0 else c['m_Ease'+side+'Duration']
    return dict(start=c['m_Start'],duration=c['m_Duration'],clipIn=c['m_ClipIn'],rate=c['m_TimeScale'],
                pre=c['m_PreExtrapolationMode'],post=c['m_PostExtrapolationMode'],
        preTime=c.get('m_PreExtrapolationTime',0) if math.isfinite(c.get('m_PreExtrapolationTime',0)) else -1,
        postTime=c.get('m_PostExtrapolationTime',0) if math.isfinite(c.get('m_PostExtrapolationTime',0)) else -1,
                fadeIn=blend('In'),fadeOut=blend('Out'),mixIn=segments(c['m_MixInCurve']['m_Curve']) if blend('In') else [],
                mixOut=segments(c['m_MixOutCurve']['m_Curve']) if blend('Out') else [])
def animation(clip,identity,stats):
    muscle=clip['m_MuscleClip']; data=muscle['m_Clip']['data']
    sc=data['m_StreamedClip'];dense=data['m_DenseClip'];fixed=data['m_ConstantClip']['data']
    streams=[[] for _ in range(sc['curveCount'])]
    b=struct.pack('<%dI'%len(sc['data']),*sc['data'])
    p=0
    while p<len(b):
        t,count=struct.unpack_from('<fi',b,p);p+=8
        for _ in range(count):
            index,c0,c1,c2,v=struct.unpack_from('<iffff',b,p);p+=20
            if t>muscle['m_StopTime'] and t>1e30:continue
            streams[index].append(dict(t=t if t>=0 else min(0,muscle['m_StartTime']),a=c0,b=c1,u=c2,v=v))
    channels=[]
    props={zlib.crc32(k.encode()):k for k in ('m_Intensity','m_Color.r','m_Color.g','m_Color.b','m_Range','m_SpotAngle','m_InnerSpotAngle','intensityOutside','m_Enabled','m_SpecularStrength','m_MainLightShadowStrength','m_BackLightingIntensity')}
    index=0
    for binding in clip['m_ClipBindingConstant']['genericBindings']:
        a=binding['attribute'];typ=binding['typeID']
        fields={1:['px','py','pz'],2:['qx','qy','qz','qw'],3:['sx','sy','sz'],4:['ex','ey','ez']}.get(a,[]) if typ==4 else [props.get(a)]
        if binding['path']: stats['hierarchy_binding']+=1
        if not fields: raise ValueError((identity,binding))
        for field in fields:
            out=dict(prop=field,path=binding['path'])
            if index<len(streams):
                out['keys']=streams[index]
            elif index<len(streams)+dense['m_CurveCount']:
                out.update(begin=dense['m_BeginTime'],rate=dense['m_SampleRate'],values=dense['m_SampleArray'][index-len(streams)::dense['m_CurveCount']])
            else:out['constant']=fixed[index-len(streams)-dense['m_CurveCount']]
            if field:channels.append(out)
            else:stats[f'ignored_property_{typ}_{a}']+=1
            index+=1
    assert index==len(streams)+dense['m_CurveCount']+len(fixed),(identity,index)
    return dict(id=identity,begin=muscle['m_StartTime'],end=muscle['m_StopTime'],loop=muscle['m_LoopTime'],channels=channels)

def source_offset(source,nodes,objects,get):
    # A virtual bone can itself be an offset position constraint. Its offset
    # applies before both the lamp look-at and its local position constraint.
    for key in nodes[source]['components']:
        if objects.get(key).type.name!='PositionConstraint':continue
        c=get(key)
        if not (c['m_Active'] and c['m_Enabled']):continue
        inputs=c['m_Sources']
        if (len(inputs)!=1 or inputs[0]['sourceTransform']['m_PathID'] or
            inputs[0]['weight']!=1 or c['m_Weight']!=1 or
            not all(c['m_AffectTranslation'+x] for x in 'XYZ')):
            raise ValueError(('Unsupported virtual bone position constraint',key))
        return key,vec(c['m_TranslationOffset'])
    return None,[0,0,0]

def main(a):
    sys.path.insert(0,str(a.tools or a.atlas.resolve().parent.parent/'tools'))
    from build_stage_contract import Objects,ptr
    atlas=json.loads(a.atlas.read_bytes())
    objects=Objects(atlas)
    for key,lock in atlas['inputLocks'].items():
        if 'prefix' in lock:objects.locators[key]=lock
    def get(k):return objects.get(k).read_typetree()
    def ref(k,d):return ptr(objects.get(k),d)
    nodes={x['go']:x for x in atlas['nodes'] if x['bundle'] in (a.venue,a.timeline)}
    byComponent={c:r['go'] for r in nodes.values() for c in r['components']}
    active=set()
    def include(go):
        while go and go not in active:
            active.add(go);go=nodes[go]['parent']
    beams=[];lights=[];decals=[];planars=[];textures=set();extras=set();mapping={};stats=collections.Counter()
    custom={};masks=0
    for go,n in nodes.items():
        for c in n['components']:
            obj=objects.get(c)
            typ=obj.type.name
            if typ=='Light':
                include(go);t=get(c);cookie=ref(c,t['m_Cookie'])
                if cookie:textures.add(cookie)
                lights.append(dict(id=c,go=go,enabled=bool(t['m_Enabled']),kind=t['m_Type'],rgb=vec(t['m_Color'],'rgb'),
                       power=t['m_Intensity'],range=t['m_Range'],outer=t['m_SpotAngle'],inner=t['m_InnerSpotAngle'],
                       cookie=cookie,mask=t['m_RenderingLayerMask'],size=t['m_CookieSize']))
            elif typ=='MonoBehaviour' and n['bundle']==a.venue:
                t=get(c)
                if 'maskType' in t and 'fullResolution' in t:
                    script=get(ref(c,t['m_Script']))
                    if (script.get('m_Namespace'),script.get('m_ClassName'))==('VL.Rendering','PlanarReflection'):
                        include(go)
                        planars.append(dict(id=c,go=go,enabled=bool(t['m_Enabled']),maskType=t['maskType'],
                            size=vec(t['size'],'xy'),fullResolution=bool(t['fullResolution']),mesh=ref(c,t['mesh']),
                            layerMask=t['layerMask']['m_Bits'],renderingLayerMask=t['renderingLayerMask'],
                            minimumRenderQueue=t['minimumRenderQueue'],maximumRenderQueue=t['maximumRenderQueue'],
                            additionalShaderTagId=t['additionalShaderTagId'],shaderTagNames=t['shaderTagNames']))
                        continue
                if '_lightType' not in t or '_uvPivot' not in t:continue
                include(go);decals.append(dict(id=c,go=go,enabled=bool(t['m_Enabled']),kind=t['_lightType'],size=vec(t['_size']),area=vec(t['_area'],'xy'),
                     flatColor=bool(t['_isFlatColor']),specular=bool(t['_specularOn']),
                     uvPivot=vec(t['_uvPivot'],'xy'),uvSize=vec(t['_uvSize'],'xy'),rgb=[z*t['_intensity'] for z in vec(t['_color'],'rgb')]))
            elif typ=='MeshRenderer' and n['bundle']==a.venue:masks |= get(c)['m_RenderingLayerMask']
    for r in atlas['receiver']:
        c=r['object']
        if c not in byComponent:continue
        t=get(c)
        if not r['beam']:
            if '_light' in t:mapping[ref(c,t['_light'])]=(t['id'],t.get('_intensityScale',1))
            continue
        h,v=[byComponent.get(ref(c,t[k])) for k in ('horizontal','vertical')]
        assert h and v
        for k in (h,v):include(k)
        beams.append(dict(id=c,source=r['beam'],address=t['id'],horizontal=h,vertical=v,direct=False))
        if r['flares']:
            f=next((q for q in r['flares'] if q),None)
            if f:
                atlasKey=ref(f,get(f)['_Atlas']);extras.add(ref(atlasKey,get(atlasKey)['texture']))
    for c in atlas['directBeamComponents']:
        if c in byComponent:beams.append(dict(id=c,source=c,direct=True,address=-1))
    for b in beams:
        c=b['source'];t=get(c);go=byComponent[c];include(go)
        attached=next((r['id'] for r in lights if r['go']==go),None)
        b.update(go=go,enabled=bool(t['m_Enabled']),rgb=vec(t['color'],'rgb'),power=t['intensityOutside'],
                 attached=attached,multiplier=t['intensityMultiplier'],**{p:t[p] for p in ('fallOffStart','fallOffEnd','fresnelPow','coneRadiusStart','noiseIntensity','depthBlendDistance','spotAngle')})
        if b['direct'] and attached:
            # VolumetricLightBeamSD.GenerateGeometry copies the initial spot once.
            # CoPlaytimeUpdate only refreshes the selected fields while tracking.
            spot=next(l for l in lights if l['id']==attached)
            track=bool(t['_TrackChangesDuringPlaytime'])
            rules=[('intensityFromLight','power','power','intensityMultiplier'),
                   ('colorFromLight','rgb','rgb',None),
                   ('spotAngleFromLight','outer','spotAngle','spotAngleMultiplier'),
                   ('fallOffEndFromLight','range','fallOffEnd','fallOffEndMultiplier')]
            b['sourceLight']=attached
            b['trackChanges']=track
            b['inheritVersion']=1
            b['inheritMask']=0
            for bit,(name,key,dest,mul) in enumerate(rules):
                if not t[name] or spot['kind']!=0:continue
                b['inheritMask']|=1<<bit
                if mul:b[mul]=t[mul]
                if not track:b[dest]=spot[key]*t[mul] if mul else spot[key]
            if not track or not b['inheritMask']:b['attached']=None
    spot_shadows=[]
    for light in lights:
        c=light['id'];go=light['go']
        light['address'],light['scale']=mapping.get(c,(-1,1))
        for item in nodes[go]['components']:
            if objects.get(item).type.name!='MonoBehaviour':continue
            t=get(item)
            if 'm_CustomLightingType' in t:
                light.update(emission=t['m_CustomLightingType']==1,cookieSize=vec(t['m_LightCookieSize'],'xy'),cookieOffset=vec(t['m_LightCookieOffset'],'xy'))
                if light['kind']==0:
                    shadow=spot_shadow_source(c,get(c),t)
                    if shadow:spot_shadows.append(shadow)
    assert len(extras)<=1,'同一曲目存在多套耀斑图集，应按图集分批'
    tracks={r['id']:r for r in atlas['trackRows'] if r['source_key'][0]==a.timeline}
    routes={r['track']:r for r in atlas['equipmentRoutes']}
    equipment=[];bpm=[];animations=[];assets={}
    def inherited(r,key):
        while r:
            if r.get(key): return r[key]
            r=tracks.get(r['parent'])
    for key,r in tracks.items():
        if inherited(r,'muted'):continue
        if r['script'].endswith('CampusBpmTimelineTrack'):
            for c in r['clips']:
                q=get(c['asset'])['behaviour']
                bpm.append(dict(start=c['m_Start'],value=q['Bpm']))
        if not r['script'].endswith(('LiveEquipmentLightTrack','LiveEquipmentDirectionalLightTrack')):continue
        route=routes.get(key) or routes.get(r['parent'])
        if route is None:stats['unbound_equipment']+=1;continue
        src=get(key);clips=[]
        for c in r['clips']:
            asset=c['asset'];v=get(asset)
            if 'curves' not in v:stats['non_light_asset']+=1;continue
            q=v['curves'];target=byComponent.get(c['exposed'].get('_lookAtTarget'))
            if target:include(target)
            flags=src.get('_reverseFlags',{});ig=v['_ignoreReverseFlags']
            clips.append(dict(id=asset,time=placement(src['m_Clips'][c['index']]),mode=v['_movingMode'],target=target,sub=bool(v['isSubTrack']),
                angle=v.get('spotAngle',0),edge=v.get('sideThickness',0),limit=v.get('rangeLimit',0),noise=v.get('noiseIntensity',0),flare=v.get('flareIndex',0),flareScale=v.get('flareScale',0),
                bpm=bool(v['_useBpm']),beat=v['_beat'],offset=v['_beatOffset'],fire=v['_fireType'],interval=v['_delayInterval'],delay=v['_delayOffset'],
                reverseYaw=bool(flags.get('v0')),reversePitch=bool(flags.get('v1')),ignoreYaw=bool(ig['v0']),ignorePitch=bool(ig['v1']),
                **equipment_light_fields(v),
                yaw=scalar(q['Yow']),pitch=scalar(q['Pitch']),mix=scalar(q['v3']),power=scalar(q['intensity']),tint=color(q['colorGradient'])))
        equipment.append(dict(id=key,owner=route['binding'],targets=[dict(address=i,reverse=i in route['reverseIds']) for i in route['ids']],clips=clips))
    for key,r in tracks.items():
        if inherited(r,'muted') or not r['script'].endswith('.AnimationTrack'):continue
        go=inherited(r,'targetGo')
        if go not in active:continue
        src=get(key);clips=[]
        def add(asset,duration,loop):
            if asset not in assets:assets[asset]=animation(get(asset),asset,stats)
            for path in {ch['path'] for ch in assets[asset]['channels']}:
                dest=go
                if path:
                    prefix=nodes[go]['path']+'/'
                    dest=next(g for g,n in nodes.items() if n['path'].startswith(prefix) and zlib.crc32(n['path'][len(prefix):].encode())==path)
                    include(dest)
                offset={}
                if duration.get('infinite') and not path:
                    fields={ch['prop'] for ch in assets[asset]['channels']}
                    if 'px' in fields or 'ex' in fields or 'qx' in fields:
                        offset.update(offset=vec(src['m_InfiniteClipOffsetPosition']),basis=vec(src['m_InfiniteClipOffsetEulerAngles']),
                                      moves='px' in fields,turns='ex' in fields or 'qx' in fields)
                clips.append(dict(asset=asset,time=duration,loop=loop,go=dest,path=path,**offset))
        infinite=ref(key,src['m_InfiniteClip'])
        if infinite:add(infinite,dict(infinite=True,rate=1,clipIn=src['m_InfiniteClipTimeOffset']),src['mInfiniteClipLoop'])
        for c in r['clips']:
            asset=c['refs'].get('m_Clip')
            if asset:add(asset,placement(src['m_Clips'][c['index']]),get(c['asset'])['m_Loop'])
        if clips:animations.append(dict(id=key,go=go,clips=clips))
    tree=[]
    for go in sorted(active,key=lambda k:(nodes[k]['path'].count('/'),k)):
        n=nodes[go];p,q,s=n['local']
        row=dict(id=go,parent=n['parent'],p=p,q=q,s=s,active=n['active'])
        for c in n['components']:
            typ=objects.get(c).type.name
            if typ not in ('PositionConstraint','LookAtConstraint'):continue
            t=get(c)
            if not t['m_Active'] or not t['m_Enabled'] or not t['m_Sources']:continue
            source=byComponent[ref(c,t['m_Sources'][0]['sourceTransform'])]
            target=nodes[source]['path'].split('/')[-1]
            row.update(target=target,weight=t['m_Weight'],aim=typ=='LookAtConstraint',
                       offset=vec(t['m_TranslationOffset']) if typ=='PositionConstraint' else [0,0,0])
            driver,delta=source_offset(source,nodes,objects,get)
            if driver:
                row.update(sourceConstraint=driver,sourceOffset=delta,localOffset=row['offset'])
                row['offset']=[v+d for v,d in zip(row['offset'],delta)]
        tree.append(row)
    textures.update(extras)
    for c in equipment:
        stats['clipCount']+=len(c['clips'])
    stats.update(dict(beams=len(beams),direct=sum(b['direct']for b in beams),lights=len(lights),decals=len(decals),
        emissionCookies=sum(1 for l in lights if l.get('emission') and l['cookie']),nativeMapped=len(mapping),environmentMask=masks,
        tracks=len(equipment),animatedTracks=len(animations),assets=len(assets),nodes=len(tree)))
    document=dict(venue=a.venue,timeline=a.timeline,inputs=[dict(name=k,sha=atlas['inputLocks'][k]['sha256']) for k in (a.venue,a.timeline)],
        textures=sorted(textures),atlas=next(iter(extras),None),nodes=tree,lights=lights,beams=beams,environmentMask=masks,decals=decals,
        animations=animations,assets=list(assets.values()),equipment=equipment,bpm=sorted(bpm,key=lambda x:x['start']),planars=planars,
        spotShadowSources=spot_shadows)
    a.out.mkdir(parents=True,exist_ok=True)
    for name,v in [('textures',sorted(textures)),('motion',document),('build',dict(stats))]:
        data=json.dumps(v)
        (a.out/(name+'.json')).write_bytes(data)
        print(name,len(data),hashlib.sha256(data).hexdigest())
    print(stats)

if __name__=='__main__':main(parse())
