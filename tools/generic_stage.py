"""按 CAB/PPtr 读取当前场景，原生纹理块和顶点流经管道直接交给 Unity。"""
from pathlib import Path
import sys, os, json, struct, collections, hashlib, math, zlib, contextlib
sys.path.insert(0,str(Path(__file__).resolve().parent))
import numpy as np
from build_stage_contract import Objects, ptr
from generic_probes import Probes
from UnityPy.helpers.ResourceReader import get_resource_data

def read(p): return json.loads(Path(p).read_bytes())
def vec(v): return list(v.values())
def tree(obj):
    def convert(v):
        if isinstance(v,dict):
            if 'm_FileID' in v and 'm_PathID' in v:return ptr(obj,v)
            return {k:convert(x) for k,x in v.items()}
        if isinstance(v,(tuple,list)):return [convert(x) for x in v]
        return v
    return convert(obj.read_typetree())

def motion(atlas,objs,nodes,decoder,owned=()):
    sys.path.insert(0,str(decoder.parent))
    from stream_clip import decode_frames
    children=collections.defaultdict(list)
    for i,n in nodes.items():children[n['parent']].append(i)
    parents={r['id']:r for r in atlas['trackRows']}
    for t in atlas['trackRows']:
        root=t.get('targetGo')
        if root not in nodes or t.get('muted') or not t['script'].endswith('.AnimationTrack'):continue
        parent=parents.get(t.get('parent'))
        while parent and not parent.get('muted'):parent=parents.get(parent.get('parent'))
        if parent:continue
        # AnimationTrack in infinite mode serializes the recording directly on the
        # track, without a TimelineClip. Never bind it twice through the light rig.
        clips=t['clips']
        # Empty clip lists may contain an infinite recording omitted by older atlases.
        recording=None
        if not clips and t['id'] not in owned:
            tr=tree(objs.get(t['id']))
            recording=tr.get('m_InfiniteClip')
            if t.get('m_InfiniteClip') and t['m_InfiniteClip']!=recording:
                raise ValueError(('stale recording',t['id']))
        if not clips and not recording:continue
        if recording:
            clips=[dict(refs=dict(m_Clip=recording),m_Start=0.,m_TimeScale=1.,
                        m_ClipIn=float(tr.get('m_InfiniteClipTimeOffset',0.)))]
        prefix=nodes[root]['path']+'/'
        # 同一子树也可有重名节点。保留每个对象，只在动画引用该路径时要求唯一。
        bycrc={0:[root]}
        stack=list(children[root])
        while stack:
            i=stack.pop()
            label=nodes[i]['path']
            if not label.startswith(prefix):raise ValueError((root,i,label))
            crc=zlib.crc32(label[len(prefix):].encode())
            bycrc.setdefault(crc,[]).append(i)
            stack.extend(children[i])
        for c in clips:
            cid=c['refs'].get('m_Clip')
            if not cid:continue
            clip=objs.get(cid).read_typetree()
            bindings=clip['m_ClipBindingConstant']['genericBindings']
            targets={}
            for b in bindings:
                if b['typeID']!=4:continue
                crc=b['path']
                hits=bycrc.get(crc)
                if not hits:continue
                if len(hits)!=1:
                    raise ValueError(('ambiguous Transform path',t['id'],cid,root,crc,sorted(hits)))
                targets[crc]=hits[0]
            if not targets:continue
            data=clip['m_MuscleClip']['m_Clip']['data']
            if recording:
                c['m_Duration']=max(0.,clip['m_MuscleClip']['m_StopTime']-c['m_ClipIn'])
            stream=data['m_StreamedClip']
            if data['m_DenseClip']['m_CurveCount']:continue
            frames,used,bad=decode_frames(stream['data'])
            if bad or used!=len(stream['data']):raise ValueError(cid)
            # Unity 6 stores float and discrete counts separately. Key indices span
            # both groups, including PPtr keys on tracks with Transform bindings.
            n_discrete=stream.get('discreteCurveCount',0)
            curves=[[] for _ in range(stream['curveCount']+n_discrete)]
            for f in frames:
                if not math.isfinite(f['time']):continue
                for k in f['keys']:
                    if not 0<=k['index']<len(curves):
                        raise ValueError(('streamed curve index',cid,k['index'],len(curves)))
                    curves[k['index']].extend([f['time'],k['c0'],k['c1'],k['c2'],k['value']])
            curves.extend([[0,0,0,0,x] for x in data['m_ConstantClip']['data']])
            offset=0
            for b in bindings:
                att=b['attribute']
                dim={1:3,2:4,3:3,4:3}.get(att,1) if b['typeID']==4 else 1
                go=targets.get(b['path'])
                if go and dim>1:
                    # AnimationTrack infinite clips store root motion relative to the
                    # track's serialized offset. A child Transform binding stays local.
                    rootFields={}
                    if att==4:
                        # Transform Euler bindings carry their authored extrinsic
                        # rotation order. Zero is XYZ, distinct from a legacy
                        # stage stream that did not serialize this field.
                        order=b['customType']
                        if order not in range(6):
                            raise ValueError(('unsupported Euler order',cid,go,order))
                        rootFields.update(hasEulerOrder=True,eulerOrder=order)
                    if recording and b['path']==0 and att in (1,2,4):
                        rootFields.update(relativeRoot=True,
                            rootOrigin=[tr['m_InfiniteClipOffsetPosition'][x] for x in 'xyz'],
                            rootAngles=[tr['m_InfiniteClipOffsetEulerAngles'][x] for x in 'xyz'])
                    yield dict(track=t['id'],recording=recording,go=go,attr=att,start=c['m_Start'],duration=c['m_Duration'],scale=c['m_TimeScale'],clipIn=c['m_ClipIn'],
                               curves=[dict(keys=x) for x in curves[offset:offset+dim]],**rootFields)
                offset+=dim
            if n_discrete and offset!=len(curves):
                raise ValueError(('clip binding width',cid,offset,len(curves)))

def material_colors(shader,keywords,properties):
    # A disabled particle fade can retain an infinite reciprocal in saved material data.
    # Omit only that inactive sentinel. Any active or unrecognized invalid value must fail.
    disabled=(shader=='Campus/Effect/Particle'
              and dict(properties['m_Floats']).get('_CameraFadingEnabled')==0
              and not any('FADING' in k.upper() or 'CAMERAFADE' in k.upper() for k in keywords))
    rows=[]
    for key,color in properties['m_Colors']:
        value=vec(color)
        if disabled and key=='_CameraFadeParams' and value==[0.0,math.inf,0.0,0.0]:
            continue
        if not all(math.isfinite(x) for x in value):
            raise ValueError(('nonfinite material vector',shader,key,value))
        rows.append(dict(name=key,value=value))
    return rows

def scene_constraints(program,nodes,bytr,objs):
    """Recover scene targets from the serialized constraint, never a global name search."""
    for item in program.get('nodes',()):
        name=item.get('target')
        if not name or item.get('targetActor') or item.get('serializedActorBind'):continue
        owner=item['id']
        kind='LookAtConstraint' if item.get('aim') else 'PositionConstraint'
        def active(go,typ):
            for ref in nodes[go]['components']:
                obj=objs.get(ref)
                if obj.type.name!=typ:continue
                c=tree(obj)
                if c['m_Active'] and c['m_Enabled'] and c['m_Sources']:yield ref,c
        links=list(active(owner,kind))
        if not links and name in ('Head','Hips-PosXZ'):continue
        if len(links)!=1:raise ValueError(('ambiguous scene constraint',owner,kind,len(links)))
        ref,c=links[0]
        seen={owner}
        while True:
            sources=c['m_Sources']
            if len(sources)!=1 or sources[0]['weight']!=1:
                raise ValueError(('unsupported scene source mix',owner,ref))
            ptr=sources[0]['sourceTransform']
            if not ptr:
                if name not in ('Head','Hips-PosXZ'):raise ValueError(('missing scene source',owner,ref))
                break
            go=bytr[ptr]
            if go in seen:raise ValueError(('cyclic scene constraint',owner,go))
            seen.add(go)
            chain=list(active(go,'PositionConstraint'))
            if not chain:
                if nodes[go]['path'].split('/')[-1]!=name:raise ValueError(('stale scene source',owner,go,name))
                if name in ('Head','Hips-PosXZ') and any(x.startswith('VirtualActor_') for x in nodes[go]['path'].split('/')):
                    if name=='Hips-PosXZ':
                        yield dict(owner=owner,source=go)
                    break
                yield dict(owner=owner,source=go)
                break
            if len(chain)!=1:raise ValueError(('ambiguous chained source',owner,go))
            ref,c=chain[0]
            if c['m_Weight']!=1 or not all(c['m_AffectTranslation'+axis] for axis in 'XYZ'):
                raise ValueError(('unsupported chained source',owner,go))

def camera_overlays(nodes,objs,particles):
    """Resolve serialized behaviours on rendered particle hierarchies, including ancestors."""
    visited=set()
    for emitter in particles:
        go=emitter['go']
        while go and go not in visited:
            visited.add(go)
            node=nodes[go]
            for ref in node['components']:
                obj=objs.get(ref)
                if obj.type.name!='MonoBehaviour':continue
                raw=obj.read_typetree()
                if '_scalerMagnification' not in raw or not raw.get('m_Enabled'):continue
                script=objs.get(ptr(obj,raw['m_Script'])).read_typetree()
                if (script['m_Namespace'],script['m_Name'])!=('Campus.Common.Live','CampusLiveCameraOverlay'):continue
                if ptr(obj,raw['m_GameObject'])!=go:raise ValueError(('overlay owner mismatch',ref))
                yield dict(go=go,source=ref,offset=raw['_offset'],magnification=raw['_scalerMagnification'])
            go=node['parent']

def shader_asset(objs,shader_id):
    # Decode the same locked bundle as Objects.get. The AssetBundle entry
    # must resolve to this exact compiled shader, not an identically named asset.
    import base64
    cab,number=shader_id.rsplit(':',1)
    key=objs.owners[cab]
    ref=objs.locks[key]
    data=bytearray(Path(ref['path']).read_bytes())
    if hashlib.sha256(data).hexdigest()!=ref['sha256']:raise ValueError('changed shader source '+key)
    prefix=base64.b64decode(objs.locators[key].get('prefix',''))
    data[:len(prefix)]=prefix
    if hashlib.sha256(data).hexdigest()!=ref['decodedSha256']:raise ValueError('changed decoded shader '+key)
    env=objs.bundle(key)
    # Read only this bundle's native m_Container. Building the aggregate
    # preload index can resolve unrelated externals and mutate env.cabs.
    entries=[name for asset in env.assets for name,item in asset.container.items()
             if item.path_id==int(number) and item.deref().assets_file.name==cab]
    if len(entries)!=1:raise ValueError(('unresolved shader container entry',shader_id,entries))
    src=objs.get(shader_id).read_typetree()
    return ref['decodedSha256'],entries[0],src,bytes(data)

def sky_program(host):
    # The scene material supplies parameters. Campus3DRenderer 14396 actually
    # draws globalgamemanagers.assets:110 through its separate VLSkyPass.
    from copy import copy
    import UnityPy
    digest='2c1fd982ed93b21f13501a6ac10fd630ae89eb65b4e92f66d3e5f23c14c2a531'
    raw=(Path('D:/uma/live-re/data-recovery/player-pipeline/objects')/(digest+'.bin')).read_bytes()
    if hashlib.sha256(raw).hexdigest()!=digest:raise ValueError('Changed original VL sky shader')
    # Reuse only the serialized-file layout of the validated stage shader
    # bundle. The original program and its constant layout remain byte-exact.
    env=UnityPy.load(host)
    container,=[o for o in env.objects if o.type.name=='AssetBundle']
    src=container.assets_file
    slot=copy(next(o for o in src.objects.values() if o.type.name=='Shader'))
    slot.path_id=110;slot.set_raw_data(raw)
    src.objects={container.path_id:container,slot.path_id:slot}
    cab='CAB-'+digest[:32];entry='native/sky.shader'
    ptr=dict(m_FileID=0,m_PathID=slot.path_id)
    meta=container.read_typetree()
    if meta['m_Dependencies'] or meta['m_MainAsset']['asset']['m_PathID']:raise ValueError('Invalid sky host')
    meta.update(m_Name=cab,m_AssetBundleName=cab,m_PreloadTable=[ptr],
        m_Container=[(entry,dict(preloadIndex=0,preloadSize=1,asset=ptr))])
    container.save_typetree(meta)
    env.file.files={cab:src};src.name=cab
    data=env.file.save(packer='lz4')
    view=UnityPy.load(data)
    obj=view.container[entry].deref()
    if obj.path_id!=110 or obj.get_raw_data()!=raw:raise ValueError('Sky program round-trip failed')
    spec=dict(reference='globalgamemanagers.assets:110',digest=hashlib.sha256(data).hexdigest(),entry=entry,shader='Hidden/VL/Sky')
    return spec,data

def laser_reference(objs,shader_id):
    from UnityPy.helpers import CompressionHelper
    digest,entry,src,data=shader_asset(objs,shader_id)
    parsed=src['m_ParsedForm']
    if src['m_Dependencies'] or src.get('m_NonModifiableTextures') or parsed['m_Name']!='Campus/LaserShader':
        raise ValueError(('unsupported laser shader dependencies',shader_id))
    passes=[p for sub in parsed['m_SubShaders']for p in sub['m_Passes']]
    if len(passes)!=1:raise ValueError(('laser pass count',len(passes)))
    p=passes[0]
    tags={k.lower():v for k,v in p['m_State']['m_Tags']['tags']}
    if tags.get('lightmode')!='UniversalForward' or tags.get('queue')!='Transparent':
        raise ValueError(('laser draw queue changed',tags))
    props=[x['m_Name']for x in parsed['m_PropInfo']['m_Props']]
    if set(props)!={'_BaseMap','_NoiseMap','_SoftParticleNear','_SoftParticleFar'}:raise ValueError(('unknown laser properties',props))
    variants={}
    for stage in ('progVertex','progFragment'):
        variants[stage]=[tuple(parsed['m_KeywordNames'][n]for n in v['m_KeywordIndices'])
                   for group in p[stage]['m_PlayerSubPrograms']for v in group]
        if () not in variants[stage]:raise ValueError(('no base laser variant',stage))
    if b'DXBC' not in CompressionHelper.decompress_lz4(bytes(src['compressedBlob']),src['decompressedLengths'][0][0]):
        raise ValueError('missing DXBC laser shader')
    descriptor=dict(reference=shader_id,digest=digest,entry=entry,shader=parsed['m_Name'],
        lightMode=tags['lightmode'],properties=props,variants=variants,length=len(data))
    return descriptor,bytes(data)

def motion_mesh_surface(objs,material):
    """Use the locked forward variant. A fullscreen keyword is not a screen-space quad."""
    source=tree(objs.get(material['id']))
    ref=source['m_Shader']
    digest,entry,src,data=shader_asset(objs,ref)
    parsed=src['m_ParsedForm']
    if (parsed['m_Name']!=material['shader'] or material['shader']!='Campus/Effect/Particle'
        or material['keywords']!=['_FULLSCREENMODE_ON'] or 4 not in src['platforms']
        or src.get('m_NonModifiableTextures') or parsed['m_Dependencies']):
        raise ValueError(('unsupported motion mesh shader',ref))
    # Resolve the actual PPtr against the digest-locked player resource.
    # No arbitrary external dependency is permitted on a motion material.
    dep,=src['m_Dependencies']
    asset=ptr(objs.get(ref),dep).rsplit(':',1)[0]
    if asset.casefold()!='unity default resources':raise ValueError(('motion shader dependency',ref,asset))
    fallback=builtin_mesh_objects()[dep['m_PathID']]
    if (fallback.type.name!='Shader' or parsed['m_FallbackName']!='Hidden/InternalErrorShader'
        or fallback.read_typetree()['m_ParsedForm']['m_Name']!=parsed['m_FallbackName']):
        raise ValueError(('motion shader fallback',ref))
    forward,=[p for sub in parsed['m_SubShaders'] for p in sub['m_Passes']
              if dict(p['m_State']['m_Tags']['tags']).get('LIGHTMODE')=='UniversalForward']
    variants=lambda stage:[[parsed['m_KeywordNames'][k] for k in row['m_KeywordIndices']]
                           for group in forward[stage]['m_PlayerSubPrograms'] for row in group]
    if ([] not in variants('progVertex') or material['keywords'] not in variants('progFragment')
        or forward['m_State']['m_Name'] in source['disabledShaderPasses']):
        raise ValueError(('motion mesh variant',ref))
    material.update(shaderReference=ref,disabledPasses=source['disabledShaderPasses'])
    return dict(reference=ref,digest=digest,entry=entry,shader=material['shader']),data

def bound_flares(flares,atlas,nodes,objs,program):
    '''Only omit a disabled fixture when neither the hierarchy nor the device can be driven.'''
    devices={b['id'] for b in program['beams']}
    unresolved={f['device'] for f in flares if f['device'] and f['device'] not in devices}
    if not unresolved:return flares
    inactive={n['id'] for n in program['nodes'] if n['active'] is False}
    routes={i for r in atlas['equipmentRoutes'] for i in r['ids']+r['reverseIds']}
    routes.update(t['address'] for r in program['equipment'] for t in r['targets'])
    controls=json.dumps([atlas['trackRows'],atlas['equipmentRoutes'],program['animations'],program['equipment'],program['campus']])
    def chain(go):
        while go:
            yield go
            go=nodes[go]['parent']
    for key in sorted(unresolved):
        owner=tree(objs.get(key))
        go=owner['m_GameObject']
        group=[f for f in flares if f['device']==key]
        ancestry=list(chain(go))
        refs=[cid for p in ancestry for cid in nodes[p]['components']]
        if (nodes[go]['active'] is not False or go not in inactive or owner['id'] in routes
                or any(f['clips'] or go not in chain(f['go']) for f in group)
                or any(objs.get(cid).type.name in ('Animator','Animation') for cid in refs)
                or any(json.dumps(cid) in controls for cid in ancestry+refs)):
            raise ValueError(('unresolved ProFlare device',key,go))
        print(f'[StageFlareInactive] device={key} go={go} count={len(group)} reason=disabled-in-source-and-program,no-route-or-controls',file=sys.stderr)
    return [f for f in flares if f['device'] not in unresolved]

def builtin_mesh_objects():
    # Unity's built-in file is addressed by a PPtr just like a CAB, but is
    # supplied by the target player rather than by the scene asset bundles.
    import UnityPy
    default=('D:/Unity/Editor/6000.0.77f1/Editor/Data/PlaybackEngines/WindowsStandaloneSupport/'
             'Variations/win64_player_nondevelopment_mono/Data/Resources/unity default resources')
    source=Path(os.environ.get('GAKUMAS_UNITY_DEFAULT_RESOURCES',default))
    raw=source.read_bytes()
    digest=hashlib.sha256(raw).hexdigest()
    if digest!='2fab7b306cbac3d4d98bbfdfe8a9fd503a2013c4b2afbc719358e1613a527972':
        raise ValueError(('Unity player resource lock mismatch',str(source),digest))
    return UnityPy.load(raw).file.objects

def unbound_collider(objs,nodes,atlas,go,cid,mid,controls):
    # Null is meaningful only on an isolated collider mesh. Never guess a material.
    refs=[x['component'] for x in tree(objs.get(go))['m_Component']]
    parts={objs.get(x).type.name:x for x in refs}
    if len(refs)!=4 or set(parts)!={'Transform','MeshFilter','MeshRenderer','MeshCollider'}:return False
    if parts['MeshRenderer']!=cid or parts['Transform']!=nodes[go]['tr']:return False
    if any(tree(objs.get(x))['m_GameObject']!=go for x in refs):return False
    collider=tree(objs.get(parts['MeshCollider']))
    if not collider['m_Enabled'] or collider['m_Mesh']!=mid or tree(objs.get(parts['MeshFilter']))['m_Mesh']!=mid:return False
    if any(p['m_FileID'] or p['m_PathID'] for p in objs.get(cid).read_typetree()['m_Materials']):return False
    targets={t.get('targetGo') for t in atlas['trackRows']}
    owner=go
    while owner:
        if owner in targets:return False
        owner=nodes[owner]['parent']
    if any(json.dumps(x).encode() in data for f in controls for data in [f.read_bytes()] for x in [go,*refs]):return False
    # Require only reciprocal owner and hierarchy PPtrs in the scene. Reject any
    # external CAB linking into this scene, even when its purpose is unknown.
    scene=objs.get(cid).assets_file
    if scene.header.version<14 or scene.header.endian!='<':return False
    if any(x.rsplit(':',1)[0]!=scene.name for x in [go,*refs]):return False
    for cab,bundle in objs.owners.items():
        other=objs.bundle(bundle).file.files[cab]
        if any(e.path.rsplit('/',1)[-1].casefold()==scene.name.casefold() for e in other.externals):return False
    tr=parts['Transform']
    hierarchy=tree(objs.get(tr))
    allowed={x:{go} for x in refs}
    allowed[go]=set(refs)
    allowed[tr].update([hierarchy['m_Father'],*hierarchy['m_Children']])
    needles=[(struct.pack('<iq',0,int(k.rsplit(':',1)[1])),owners) for k,owners in allowed.items()]
    for obj in scene.objects.values():
        raw=obj.get_raw_data()
        if any(key in raw and f'{scene.name}:{obj.path_id}' not in owners for key,owners in needles):return False
    return True

def sibling_positions(rows,nodes,bytr,objs,add,track_rows):
    """Single-source position constraints inside the same animated parent."""
    animated_parents={t['targetGo'] for t in track_rows if t.get('targetGo') and
                      not t.get('muted') and t['script'].endswith('.AnimationTrack')}
    links={}
    for go in sorted({r['go'] for r in rows}):
        node=nodes[go]
        if node['parent'] not in animated_parents:continue
        for cid in node['components']:
            if not cid:continue
            obj=objs.get(cid)
            if obj.type.name!='PositionConstraint':continue
            c=tree(obj)
            if not c['m_Enabled'] or not c['m_Active'] or c['m_Weight']!=1:continue
            sources=c['m_Sources']
            if len(sources)!=1 or sources[0]['weight']!=1:continue
            if not all(c['m_AffectTranslation'+k] for k in 'XYZ'):continue
            source=bytr.get(sources[0]['sourceTransform'])
            if not source or source==go or nodes[source]['parent']!=node['parent']:continue
            if go in links or c['m_GameObject']!=go:
                raise ValueError(('ambiguous sibling position constraint',go,cid))
            offset=[c['m_TranslationOffset'][k] for k in 'xyz']
            if not all(math.isfinite(x) for x in offset):raise ValueError(('invalid constraint offset',cid))
            add(source)
            links[go]=(source,cid,offset)
    return links

def constrained_positions(links,tracks):
    # Identical parent space, XYZ, unit weights: the constrained object's local
    # position is source.localPosition + serialized translation offset.
    positions=collections.defaultdict(list)
    for tr in tracks:
        if tr['attr']==1:positions[tr['go']].append(tr)
    for go,(source,cid,offset) in links.items():
        if not positions[source]:continue
        if source in links or positions[go]:
            raise ValueError(('overlapping sibling position drives',go,source,cid))
        for original in positions[source]:
            origin=original.get('rootOrigin',[0.,0.,0.]) if original.get('relativeRoot') else [0.,0.,0.]
            angles=original['rootAngles'] if original.get('relativeRoot') else [0.,0.,0.]
            yield dict(original,go=go,relativeRoot=True,rootAngles=angles,
                       rootOrigin=[a+b for a,b in zip(origin,offset)],
                       constraintId=cid,constraintSource=source)

def stage(config,pipe):
    cfg=read(config)
    path=lambda k:config.parent/cfg[k]
    atlas=read(path('atlasPath'))
    if cfg.get('venueIndex'):
        extra=read(path('venueIndex'))
        for k in ('bundleFiles','inputLocks'):atlas[k].update(extra[k])
        atlas['nodes'].extend(extra['nodes'])
        atlas['detail']['sceneComponents'].update(extra['sceneComponents'])
    objs=Objects(atlas)
    for name,v in atlas['inputLocks'].items():
        if v.get('prefix'):objs.locators[name]=v
    venue,song=cfg['venue'],cfg['timeline']
    nodes={n['go']:n for n in atlas['nodes'] if n['bundle'] in (venue,song)}
    comps=atlas['detail']['sceneComponents']
    filters={v['m_GameObject']:v['m_Mesh'] for v in comps.values() if v['type']=='MeshFilter' and v['bundle'] in (venue,song)}
    bytr={n['tr']:i for i,n in nodes.items()}
    used=set()
    ordered=[]
    def add(go):
        if not go or go in used:return
        n=nodes[go]
        add(n['parent'])
        used.add(go)
        p,q,s=n['local']
        ordered.append(dict(id=go,parent=n['parent'],name=n['path'].split('/')[-1],pos=p,rot=q,scale=s,active=n['active']))
    if cfg.get('propsPath'):
        prop_path=path('propsPath')
        prop_list=read(prop_path)
        if prop_list['timeline']!=song:raise ValueError('mismatched prop program')
        for spec in prop_list['props']:
            grip=read(prop_path.parent/spec['binding'])
            if grip.get('fieldGo'):add(grip['fieldGo'])
    materials={};meshes={};textures={};raw=[];rows=[];skipped=[]
    def blob(buf):
        raw.append(buf)
        return len(buf)
    def texture(key):
        if not key or key in textures:return key
        obj=objs.get(key);v=obj.read()
        buf=v.get_image_data()
        settings=v.m_TextureSettings
        textures[key]=dict(id=key,name=v.m_Name,fmt=v.m_TextureFormat,w=v.m_Width,h=v.m_Height,mips=v.m_MipCount,linear=v.m_ColorSpace==0,
                           wrap=settings.m_WrapU,filter=settings.m_FilterMode,cube=obj.type.name=='Cubemap',length=blob(buf),sha=hashlib.sha256(buf).hexdigest())
        return key
    sky=None;panorama=None;probes=[];maps=[];light=None
    for obj in objs.bundle(venue).objects:
        if obj.type.name=='RenderSettings':
            settings=tree(obj)
            sky=texture(settings['m_GeneratedSkyboxReflection'])
            key=settings['m_SkyboxMaterial']
            if key:
                shader_id=tree(objs.get(key))['m_Shader']
                if objs.get(shader_id).read_typetree()['m_ParsedForm']['m_Name']=='Environment/Skybox/Panoramic':
                    panorama=key
        if obj.type.name=='LightmapSettings':
            light=tree(obj)
            maps=[texture(x['m_Lightmap']) for x in light['m_Lightmaps']]
        if obj.type.name=='ReflectionProbe':
            v=tree(obj);go=v['m_GameObject'];add(go)
            probes.append(dict(go=go,cube=texture(v['m_BakedTexture'] or v['m_CustomBakedTexture']),center=vec(v['m_BoxOffset']),size=vec(v['m_BoxSize']),
             box=v['m_BoxProjection'],importance=v['m_Importance'],blend=v['m_BlendDistance'],intensity=v['m_IntensityMultiplier'],enabled=bool(v['m_Enabled'])))
    sh=Probes({'sceneLightmaps':{'venue':light}},objs) if light and light['m_LightProbes'] else None
    for k in read(path('textureList')) if cfg.get('textureList') else []:texture(k)
    from generic_canvas import program
    canvas=program(atlas,nodes,objs,tree,texture,cfg)
    native={}
    def material(key):
        if key in materials:return materials[key]
        d=tree(objs.get(key));p=d['m_SavedProperties']
        shader=objs.get(d['m_Shader']).read_typetree()['m_ParsedForm']['m_Name']
        tex=[dict(name=k,id=texture(v['m_Texture']),scale=vec(v['m_Scale']),offset=vec(v['m_Offset'])) for k,v in p['m_TexEnvs'] if v['m_Texture']]
        materials[key]=dict(id=key,name=d['m_Name'],shader=shader,keywords=d['m_ValidKeywords'],textures=tex,queue=d['m_CustomRenderQueue'],
          colors=material_colors(shader,d['m_ValidKeywords'],p),floats=[dict(name=k,value=v) for k,v in p['m_Floats']])
        if shader=='Campus/Effect/Particle' and '_DISTORTION_TEXTURE' in d['m_ValidKeywords']:
            materials[key]['disabledPasses']=d['disabledShaderPasses']
            base=dict(p['m_TexEnvs']).get('_BaseMap')
            if base is not None and not base['m_Texture']:
                materials[key]['defaultBase']=dict(name='_BaseMap',scale=vec(base['m_Scale']),offset=vec(base['m_Offset']))
        if shader=='Campus/LaserShader':
            ref=d['m_Shader']
            if ref not in native:native[ref]=laser_reference(objs,ref)
            if d.get('disabledShaderPasses') or not {'_BaseMap','_NoiseMap'}<={x['name']for x in tex} or not {'_SoftParticleNear','_SoftParticleFar'}<=dict(p['m_Floats']).keys():
                raise ValueError(('incomplete laser material',key))
            materials[key]['shaderReference']=ref
        return materials[key]
    # The reflection cubemap is not the visible background. Keep the original
    # panorama and vegetation shaders in a shared, hash-verified bundle.
    environment={}
    def source_surface(m):
        ref=tree(objs.get(m['id']))['m_Shader']
        if ref not in environment:
            digest,entry,src,data=shader_asset(objs,ref)
            if src['m_ParsedForm']['m_Name']!=m['shader'] or 4 not in src['platforms'] or src.get('m_NonModifiableTextures') or any(d['m_FileID'] for d in src['m_Dependencies']):
                raise ValueError(('unsupported environment shader',ref))
            environment[ref]=(dict(reference=ref,digest=digest,entry=entry,shader=m['shader']),data)
        m['shaderReference']=ref
    special_maps={'Campus/Cloud':{'_Basemap'},'Environment/SimpleWater':{'_SurfaceMap'},
                  'Environment/Diamond':{'_InsideNormal','_InsideRandomReflectionMap'}}
    if panorama:
        surface=material(panorama)
        if not any(t['name']=='_MainTex' for t in surface['textures']):
            raise ValueError(('panorama without source image',panorama))
        source_surface(surface)
        program,sky_data=sky_program(environment[surface['shaderReference']][1])
        environment[program['reference']]=(program,sky_data)
    sceneTargets=[]
    if cfg.get('motionPath'):
        program_data=read(path('motionPath'))
        sceneTargets=list(scene_constraints(program_data,nodes,bytr,objs))
        for binding in sceneTargets:add(binding['source'])
        for device in program_data.get('lasers',[]):
            for key in ('h','v','beam'):add(device[key])
            material(device['material'])
        for track in program_data.get('laserTracks',[]):
            for cue in track['clips']:
                # Scene targets for laser v3 use GenericStage.PropAnchor. Actor
                # markers instead come from the live cast binding at sample time.
                go=cue.get('target')
                if not go or cue.get('mode',0)!=0 or cue.get('laserActor',0)>0:continue
                chain=set()
                while go and go not in used:
                    if go in chain:raise ValueError('cyclic laser target '+go)
                    chain.add(go)
                    go=nodes[go]['parent']
                add(cue['target'])
        for group in program_data.get('campus',[]):
            for c in group['clips']:
                if c['actor']<0 or c.get('bone')=='Hips-PosXZ':add(c.get('anchor'))
                if c.get('proxyPosition'):add(c['authoredAnchor'])
                for source in c.get('sceneConstraintSources',[]):
                    if source['slot']<0:add(source['go'])
    fx=None; extraMeshes=set()
    if cfg.get('venueFxPath'):
        from generic_vfx import attach
        fx,extraMeshes=attach(cfg,config.parent,nodes,material,texture,add,atlas,objs)
        if canvas is None and fx.get('penBounds'):
            canvas=program(atlas,nodes,objs,tree,texture,cfg,require_canvas=True)
    attachments=atlas.get('motionMeshes',[])
    if attachments!=(fx or {}).get('motionMeshes',[]):raise ValueError('motion mesh program mismatch')
    draws={d['renderer']:d for a in attachments for d in a['draws']}
    if len(draws)!=sum(len(a['draws']) for a in attachments):raise ValueError('duplicate motion mesh')
    for cid,v in comps.items():
        if v['bundle'] not in (venue,song) or v['type'] not in ('MeshRenderer','SkinnedMeshRenderer'):continue
        go=v['m_GameObject'];mid=filters.get(go) or v.get('m_Mesh')
        if not mid:continue
        d=tree(objs.get(cid));slots=d['m_Materials']
        if None in slots:
            controls=(path(k) for k in ('motionPath','venueFxPath','propsPath','directorPath') if cfg.get(k))
            if any(slots) or not unbound_collider(objs,nodes,atlas,go,cid,mid,controls):
                raise ValueError(('unresolved renderer material',go,cid,slots))
            add(go)
            skipped.append([go,'unbound material on collider mesh'])
            print(f'[StageUnboundMaterial] go={go} renderer={cid} mesh={mid} slots={len(slots)} draw=none',file=sys.stderr)
            continue
        mats=[material(k) for k in slots]
        if cid in draws:
            if draws[cid]!=dict(go=go,renderer=cid,mesh=mid,materials=slots) or not d['m_Enabled']:
                raise ValueError(('motion mesh source mismatch',cid))
            for m in mats:
                spec,data=motion_mesh_surface(objs,m)
                environment[spec['reference']]=(spec,data)
        for m in mats:
            if m['shader'] in special_maps and 'shaderReference' not in m:
                if not special_maps[m['shader']] <= {t['name'] for t in m['textures']}:
                    raise ValueError(('missing native stage map',m['id']))
                source_surface(m)
                m['disabledPasses']=tree(objs.get(m['id'])).get('disabledShaderPasses',[])
            elif m['shader']=='Environment/Vegetation' and 'shaderReference' not in m:
                if '_ALPHATEST_ON' not in m['keywords'] or not {'_BaseMap','_BumpMap','_DefMap'}<={t['name']for t in m['textures']}:
                    raise ValueError(('unsupported vegetation mesh',m['id']))
                source_surface(m)
            elif m['shader']=='Environment/Emission' and '_ALPHATEST_ON' in m['keywords'] and 'shaderReference' not in m:
                if '_SURFACE_TYPE_TRANSPARENT' in m['keywords'] or not any(t['name']=='_BaseMap' for t in m['textures']):
                    raise ValueError(('unsupported emission cutout',m['id']))
                source_surface(m)
        if any(m['shader']=='Environment/MobPenlight' for m in mats) and (not fx or go not in fx['npcDraws']):
            skipped.append([go,'crowd']);continue
        for m in mats:
            if m['shader']=='Environment/MobPenlight' and 'shaderReference' not in m:
                source_surface(m)
                m['disabledPasses']=tree(objs.get(m['id'])).get('disabledShaderPasses',[])
        add(go);lm=d['m_LightmapIndex']
        bones=[bytr[x] for x in d.get('m_Bones',[]) if x]
        for x in bones:add(x)
        root=bytr.get(d.get('m_RootBone'));add(root)
        rows.append(dict(go=go,id=cid,mesh=mid,slots=slots,lm=maps[lm] if 0<=lm<len(maps) else None,st=vec(d['m_LightmapTilingOffset']),
                         enabled=bool(d['m_Enabled']),bones=bones,root=root,anchor=bytr.get(d.get('m_ProbeAnchor')),cast=d['m_CastShadows'],layers=d['m_RenderingLayerMask'],
                         sourceLayerBit=1<<int(objs.get(go).read_typetree()['m_Layer'])))
    from generic_particles import program as particle_program,leaf_billboards
    particles=[] if fx else particle_program(atlas,nodes,objs,tree,material,add)
    billboard_leaves,fx=leaf_billboards(nodes,objs,tree,material,add,source_surface,fx,cfg)
    from generic_flares import program as flare_program
    flares=flare_program(atlas,nodes,objs,tree,texture,add)
    if cfg.get('motionPath'):flares=bound_flares(flares,atlas,nodes,objs,program_data)
    builtins=None
    for key in sorted({x['mesh'] for x in rows}|extraMeshes):
        owner,pid=key.rsplit(':',1)
        builtin=owner.casefold()=='unity default resources'
        if builtin:
            if builtins is None:builtins=builtin_mesh_objects()
            obj=builtins[int(pid)]
            if obj.type.name!='Mesh':raise ValueError(('builtin mesh type',key,obj.type.name))
        else:obj=objs.get(key)
        v=obj.read();vd=v.m_VertexData;buf=bytes(vd.m_DataSize);st=v.m_StreamData
        if not buf and st.size:buf=get_resource_data(st.path,obj.assets_file,st.offset,st.size)
        if not buf or not v.m_IndexBuffer:
            if builtin:raise ValueError(('empty builtin mesh',key))
            continue
        attrs=[dict(attr=i,dim=c.dimension&15,stream=c.stream,fmt=c.format,offset=c.offset) for i,c in enumerate(vd.m_Channels) if c.dimension&15]
        box=v.m_LocalAABB
        xyz=lambda p:[p.x,p.y,p.z]
        meshes[key]=dict(id=key,name=v.m_Name,vertexCount=vd.m_VertexCount,attrs=attrs,vb=blob(buf),ib=blob(bytes(v.m_IndexBuffer)),wide=bool(v.m_IndexFormat),
          subs=[dict(first=x.firstByte,count=x.indexCount,base=x.baseVertex,topology=x.topology) for x in v.m_SubMeshes],
          center=xyz(box.m_Center),extent=xyz(box.m_Extent),bind=[getattr(m,f'e{r}{c}') for m in v.m_BindPose for r in range(4) for c in range(4)])
    for x in rows:
        if x['mesh'] not in meshes:skipped.append([x['go'],'empty'])
    rows=[x for x in rows if x['mesh'] in meshes]
    if draws.keys()-{row['id'] for row in rows}:raise ValueError('missing motion mesh renderer')
    animated=set(fx['npcNodes']) if fx else set()
    owned={t['id'] for t in program_data.get('animations',())} if cfg.get('motionPath') else set()
    sibling_links=sibling_positions(rows,nodes,bytr,objs,add,atlas['trackRows'])
    tracks=list(motion(atlas,objs,{i:nodes[i] for i in used-animated},path('streamDecoder'),owned))
    tracks.extend(list(constrained_positions(sibling_links,tracks)))
    if os.environ.get('M9_OUT_DIR'):
        dst=Path(os.environ['M9_OUT_DIR'])/'stage-recordings.json'
        dst.write_text(json.dumps([t for t in tracks if t['recording']],allow_nan=False),'utf8')
    doc=dict(venue=venue,timeline=song,canvas=canvas,nodes=ordered,sceneTargets=sceneTargets,meshes=list(meshes.values()),textures=list(textures.values()),materials=list(materials.values()),renderers=rows,
             probes=probes,sky=sky,hasSH=bool(sh),tracks=tracks)
    if sh and len(sh.ids):
        q=sh.sh
        a=q[:,:,[3,1,2,0]].copy();a[:,:,3]-=q[:,:,6]
        b=q[:,:,[4,5,6,7]].copy();b[:,:,2]*=3
        c=np.column_stack((q[:,:,8],np.ones(len(q))))
        rays=np.zeros_like(sh.pos);rays[sh.ext]=sh.rays
        doc['hull']=dict(cells=sh.ids.flatten().tolist(),matrices=sh.matrix.flatten().tolist(),faces=sh.ext.flatten().tolist(),positions=sh.pos.flatten().tolist(),rays=rays.flatten().tolist(),
                         packed=np.hstack((a.reshape(-1,12),b.reshape(-1,12),c)).astype('f').flatten().tolist())
    doc['flares']=flares
    doc['particles']=particles
    doc['billboardLeaves']=billboard_leaves
    doc['cameraOverlays']=list(camera_overlays(nodes,objs,fx['particles']+particles if fx else particles))
    if fx:
        missing=set(fx['npcDraws'])-{x['go'] for x in rows}
        if missing or extraMeshes-set(meshes):raise ValueError(('unresolved venue draw',missing,extraMeshes-set(meshes)))
        doc['venueFx']=fx
    if native:
        doc['nativeLasers']=[descriptor for descriptor,data in native.values()]
        for descriptor,data in native.values():blob(data)
    if panorama:doc['panorama']=panorama
    if environment:
        doc['nativeEnvironment']=[]
        sent=set()
        for spec,data in environment.values():
            digest=spec['digest']
            doc['nativeEnvironment'].append(dict(spec,length=0 if digest in sent else blob(data)))
            sent.add(digest)
    meta=json.dumps(doc,ensure_ascii=False,allow_nan=False,separators=(',',':')).encode()
    if pipe:
        pipe.write(struct.pack('<I',len(meta)));pipe.write(meta)
        for buf in raw:pipe.write(buf)
        pipe.flush()
        raw.clear()
        # 仅重算移动物体，探针几何按场馆常驻，关闭输入即退出。
        source=sys.stdin.buffer
        while header:=source.read(4):
            n,=struct.unpack('<I',header)
            points=np.frombuffer(source.read(n*12),'<f4').reshape(n,3)
            out=np.array([sh.solve(p)['packedSH'] for p in points],dtype='<f4')
            pipe.write(out.tobytes());pipe.flush()
    else:
        import csv
        audit=Path(sys.argv[2])
        ref=read(audit/'B.json')
        missing={x['go']:x for x in csv.DictReader(open(audit/'A_missing_source.tsv',encoding='utf-8-sig'),delimiter='\t')}
        linked=[x['go'] for x in rows if x['go'] in missing and x['mesh']==missing[x['go']]['mesh'] and missing[x['go']]['material'] in x['slots'] and x['id']==missing[x['go']]['renderer']]
        checks=[] if cfg.get('venueIndex') else [float(abs(np.array(sh.solve(np.array(x['p']))['packedSH'])-x['actualSH']).max()) for x in ref['probeChecks']]
        summary=dict(source=venue,loaded=list(objs.cache),counts={k:len(v) for k,v in doc.items() if isinstance(v,list)},skipped=skipped,linked=linked,sh=sh.info,errors=checks,
                     textureBytes=sum(x['length'] for x in textures.values()),textures=list(textures.values()),meshBytes=sum(x['vb']+x['ib'] for x in meshes.values()))
        (config.parent/(config.stem+'-stage-check.json')).write_text(json.dumps(summary,indent=2),'utf8')
        print(summary['counts'],len(linked),max(checks,default=None),summary['textureBytes'],file=sys.stderr)
if __name__=='__main__':
    pipe=sys.stdout.buffer if len(sys.argv)==2 else None
    with contextlib.redirect_stdout(sys.stderr):stage(Path(sys.argv[1]).resolve(),pipe)

