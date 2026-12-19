"""按 M1 的曲目配置，直接从本地 Octo 原包恢复 ActorSwing 资产和绑定。"""
from __future__ import annotations

import argparse
import collections
import copy
import hashlib
import json
import math
import os
from pathlib import Path
import sys

HERE = Path(__file__).resolve().parent
ROOT = next(d for d in HERE.parents if (d/'tools/studio_pipeline/catalog.py').is_file())
sys.path.insert(0, str(ROOT))
sys.dont_write_bytecode = True

from tools.studio_pipeline.catalog import transform_header
from tools.studio_pipeline.motion_scalar import ScalarClip
import UnityPy

UnityPy.config.FALLBACK_UNITY_VERSION = '6000.0.77f1' if os.getenv('GAKUMAS_PYTHON6_HOST')=='1' else '2022.3.21f1'


def read(p):
    return json.loads(p.read_text('utf-8-sig'))


def sha(data):
    return hashlib.sha256(data).hexdigest()


def write(p, obj):
    if p.resolve().parent != out:
        raise ValueError('只写当前输出的 physics 子目录')
    p.write_text(json.dumps(obj, ensure_ascii=False, indent=2, allow_nan=False)+'\n', encoding='utf8')


def ptr(x):
    if x['m_FileID']:
        raise ValueError(f'不支持未解析的外部引用 {x}')
    return x['m_PathID']


def decode(root, entry):
    key = entry['name']
    stem = ('A'+str(entry['id'])).encode('ascii').hex()
    candidates = [*(ROOT/'gakumas/octo/v1/400').glob(f'*/{stem}/{entry["md5"]}'),
                  *(ROOT/'gakumas/gakumas_Data/Octo').glob('*/'+stem)]
    for file in candidates:
        if not file.is_file():
            continue
        raw = file.read_bytes()
        if hashlib.md5(raw).hexdigest() != entry['md5']:
            continue
        payload = transform_header(raw, key)
        if not payload.startswith(b'UnityFS'):
            raise ValueError(key)
        if root is not None:
            expected = root/'bundles'/(key+'.unity3d')
            if expected.read_bytes() != payload:
                raise ValueError(f'{key}: M1 载入包与原版解包不一致')
        proof = dict(key=key, path=str(file), id=entry['id'], md5=entry['md5'], sha256=sha(raw),
                     decodedSha256=sha(payload), m1ByteIdentical=True if root else None)
        return UnityPy.load(payload), proof
    raise FileNotFoundError(f'原包未缓存或与清单 MD5 不符: {key}')


def bind(rig, parts):
    candidates = [i for i, n in enumerate(rig) if n['name'] == parts[-1]]
    if len(candidates)>1:
        remaining={i:i for i in candidates}
        for name in reversed(parts[:-1]):
            parents={i:rig[p]['parent'] for i,p in remaining.items()}
            remaining={i:p for i,p in parents.items() if p>=0 and rig[p]['name']==name}
            if len(remaining)<=1:
                break
        candidates=list(remaining)
    if len(candidates) != 1:
        raise ValueError(f'无法唯一绑定 {parts}')
    return candidates[0]


def depth(rig, i):
    seen = set()
    while i >= 0:
        if i in seen:
            raise ValueError('循环骨架')
        seen.add(i)
        i = rig[i]['parent']
    return len(seen)


def quartz(script,t,trees,go_tr,rig,binding):
    """ConvertToUnity 仅一次，保留原配置在 components.json，拒绝未核对的驱动分支。"""
    setting=copy.deepcopy(t['setting'])
    def convert_limits(prefix, axes):
        low=setting[prefix+'LimitMin' if prefix else 'limitMin']
        high=setting[prefix+'LimitMax' if prefix else 'limitMax']
        for axis in axes:
            low[axis],high[axis]=-high[axis],-low[axis]
    if script=='ActorAnimationQuartzDriverHairBone':
        if (setting['translateConnectionAxis'],setting['rotateConnectionAxis'],setting['rotationOrder'],
                setting['composeType']) != (3,0,0,0):
            raise NotImplementedError('Quartz 发根轴序或合成类型未经核对')
        def ref(role):
            go=ptr(setting['reference'+role+'Bone'])
            return bind(rig,[trees[go]['m_Name'] if go else role])
        binding.update(head=ref('Head'),neck=ref('Neck'),kind='Hair')
        for prefix in ('headTranslate','headRotate','neckRotate'):
            convert_limits(prefix,'yz')
            for axis in 'xyz':
                coefficient=setting[prefix+'Coefficient']
                coefficient[axis]*=((-0.01 if axis=='z' else 0.01) if prefix=='headTranslate' else -1)
    else:
        if (setting['rotationOrder'],setting['connectionAxis'],setting['innerCoefficient']['x'],
                setting['limitMin']['x'],setting['limitMax']['x']) != (0,0,0,-180,180):
            raise NotImplementedError('Quartz 裙根参考轴或限位未经核对')
        go=ptr(setting['referenceBone'])
        reference=trees[go]['m_Name']
        initial=trees[go_tr[go]]['m_LocalRotation']
        binding.update(reference=bind(rig,[reference]),kind='Skirt',initial=initial)
        axes='yz' if 'Left' in reference else 'z'
        convert_limits('',axes)
        for axis in axes:
            setting['innerCoefficient'][axis]*=-1
            setting['outerCoefficient'][axis]*=-1
    return dict(binding,**{k:v for k,v in setting.items() if not k.startswith('reference')})


def extract(env, key, rig, raw, target):
    objs = {o.path_id: o for o in env.objects}
    if len(objs) != len(env.objects):
        raise ValueError('当前提取器需单 CAB 包')
    trees = {i:o.read_typetree() for i,o in objs.items()
             if o.type.name in ('GameObject', 'Transform', 'MonoBehaviour', 'MonoScript')}
    go_tr = {ptr(t['m_GameObject']):i for i,t in trees.items() if objs[i].type.name=='Transform'}
    names = {i:trees[go]['m_Name'] for go, i in go_tr.items()}
    # 使用 Prefab 层级子序和 GameObject 组件序，绝不把 PathID 解释为运行时 Job 索引。
    index = {}
    rows = []
    seen = set()
    def visit(i, parts):
        if i in seen:
            raise ValueError('循环 Prefab')
        seen.add(i)
        tr = trees[i]
        go = trees[ptr(tr['m_GameObject'])]
        path = parts + [names[i]]
        for holder in go['m_Component']:
            cid = ptr(holder['component'])
            if objs[cid].type.name != 'MonoBehaviour':
                continue
            t = trees[cid]
            script = trees[ptr(t['m_Script'])]['m_ClassName']
            if not script.startswith(('ActorSwing','ActorAnimationQuartz')):
                continue
            raw.append(dict(bundle=key, path=path, script=script, component=str(cid),
                            transform=str(i), source=t))
            if not t['m_Enabled'] or script not in ('ActorSwingDynamicBone','ActorSwingStaticBone','ActorSwingChain',
                    'ActorAnimationQuartzDriverHairBone','ActorAnimationQuartzDriverSkirtBone'):
                continue
            bone = bind(rig, path)
            if script == 'ActorSwingDynamicBone':
                if i in index:
                    raise ValueError(f'多重动态组件: {path}')
                index[i] = bone
            rows.append((cid, i, bone, script, t))
        for c in tr['m_Children']:
            child = ptr(c)
            if ptr(trees[child]['m_Father']) != i:
                raise ValueError('父子引用不对称')
            visit(child, path)
    for i in names:
        if not ptr(trees[i]['m_Father']):
            visit(i, [])
    if len(seen) != len(go_tr):
        raise ValueError('未遍历全部 Transform')
    by_cid = {cid:bone for cid,i,bone,k,t in rows if k=='ActorSwingDynamicBone'}
    for cid,i,bone,k,t in rows:
        item = dict(bundle=key, component=str(cid), node=bone, name=names[i], parent=rig[bone]['parent'])
        if k.startswith('ActorAnimationQuartz'):
            try:
                target['quartz'].append(quartz(k,t,trees,go_tr,rig,item))
            except NotImplementedError as exc:
                # 保留未覆盖的原始字段，显式标记缺口。禁止将其他驱动器的近似参数替上。
                target['unresolved'].append(dict(item,script=k,reason=str(exc)))
        elif k == 'ActorSwingStaticBone':
            c = t['staticCollider']
            if c['type'] not in (0,1,2,4) or (c['type']==1 and c['vector3_B']['x'] not in (0,1,2)):
                raise ValueError(f'不支持的静态碰撞类型 {c}')
            target['statics'].append(dict(item, shape=c))
        elif k == 'ActorSwingDynamicBone':
            tr = trees[i]
            ch = tr['m_Children']
            child = index.get(ptr(ch[0]), -1) if ch else -1
            if child != -1 and rig[child]['parent'] != bone:
                raise ValueError(f'动态子骨未直接绑定 {item}')
            if t['dynamicType'] not in (0,1) or t['dynamicCollider']['type'] not in (0,4):
                raise ValueError(f'不支持的动态类型 {item}')
            ref = t['referenceLimitInfo']
            ref_id = ptr(ref['bone'])
            values = {x:t[x] for x in ('damping','stiffness','spring','pendulum','pendulumRange',
                      'mass','rootWeight','axisAddXToY','axisAddXToZ','wind','useWindGlobalForce',
                      'dynamicType','resetType','seatDynamicCorrection','limitInfo')}
            target['bones'].append(dict(item, depth=depth(rig,bone), child=child,
                   reference=by_cid[ref_id] if ref_id else -1, refMin=ref['min'], refMax=ref['max'],
                   shape=t['dynamicCollider'], **values))
        elif k == 'ActorSwingChain':
            for idx,layer in enumerate(t['chains']['layers']):
                if not layer['active']:
                    continue
                members = [by_cid[ptr(x)] for x in layer['bones']]
                target['chains'].append(dict(item, layer=idx, nodes=members, radius=layer['radius'],
                    around=layer['around'], smoothing=layer['smoothing']))


def rig_from_prefabs(packages):
    # 单独验证换装和跨角色提取。按 tools/studio_pipeline/live_actor.py 的装配方式挂头。
    rig=[]
    for env,_ in packages:
        trees={o.path_id:o.read_typetree() for o in env.objects if o.type.name in ('GameObject','Transform')}
        tr={i:t for i,t in trees.items() if 'm_Father' in t}
        idx={i:k for k,i in enumerate(tr,start=len(rig))}
        for t in tr.values():
            rig.append(dict(name=trees[ptr(t['m_GameObject'])]['m_Name'],parent=idx.get(ptr(t['m_Father']),-1)))
    head=bind(rig,['Head'])
    for b in rig:
        if b['name'] in ('Head_Hair','Head_Face'):
            b['parent']=head
    return rig


def humanoid_quartz(config, cfg, root, entries, raw, rig, target):
    # Same Humanoid muscle indices as roster_drivers.MUSCLE and the 42-scalar
    # root/IK prefix in web_live_physics.py. Resolve the actual M1 body clip.
    muscles = {('Hand',4):43, ('Hand',5):52, ('Arm',4):41, ('Arm',5):50,
               ('UpLeg',2):23, ('UpLeg',3):31}
    meta=read(config.parent/cfg['cameraPath'])
    key,cab,pid=meta['body']['clipKey']
    env,proof=decode(root,entries[key])
    obj,=[o for o in env.objects if o.assets_file.name==cab and o.path_id==int(pid)]
    clip=ScalarClip(obj.read_typetree())
    if clip.bindings!=meta['body']['bindings'] or clip.stop!=meta['body']['stop']:
        raise ValueError('M1 motion clip differs from the Quartz source')
    offsets={b['attribute']:b['scalar_offset'] for b in clip.bindings if b['typeID']==95}
    used={d['node'] for d in target['quartz']+target['bones']}
    human={b['boneName'] for b in meta['humanoid']['humanBones']}
    tracks={}
    drivers=[]
    for c in raw:
        s=c['source']
        if not s['m_Enabled'] or not c['script'].startswith('ActorAnimationQuartzDriverHumanoid'):
            continue
        kind=c['script'].removeprefix('ActorAnimationQuartzDriverHumanoid').removesuffix('Bone')
        setting=s['setting']
        muscle=muscles[kind,setting['humanPartDof']]
        node=bind(rig,c['path'])
        if node in used or rig[node]['name'] in human:
            raise ValueError('Conflicting muscle targets: '+rig[node]['name'])
        used.add(node)
        if muscle not in tracks:
            column=offsets[42+muscle]-len(clip.tracks)
            dense=clip.dense
            track=dict(index=muscle,start=clip.start,stop=clip.stop)
            if column<0:
                keys=[(t,c) for t,c in clip.tracks[offsets[42+muscle]] if math.isfinite(t)]
                if not keys or keys[0][0]>clip.start or (keys[0][0]<-1e30 and any(keys[0][1][:3])):
                    raise ValueError('Missing initial muscle key '+str(muscle))
                track.update(times=[t for t,_ in keys],coefficients=[v for _,c in keys for v in c])
            elif column<dense['m_CurveCount']:
                track.update(begin=dense['m_BeginTime'],rate=dense['m_SampleRate'],
                             values=dense['m_SampleArray'][column::dense['m_CurveCount']])
            else:
                track.update(begin=clip.start,rate=cfg['fps'],values=[clip.constants[column-dense['m_CurveCount']]])
            tracks[muscle]=track
        drivers.append(dict(node=node,name=rig[node]['name'],kind=kind,component=c['component'],
                            muscle=muscle,coefficient=setting['coefficient']))
    target['humanoid']=drivers
    target['muscles']=list(tracks.values())
    return dict(source=proof,clipKey=meta['body']['clipKey'],drivers=len(drivers),
                muscleTracks={k:len(t.get('values',t.get('times'))) for k,t in tracks.items()})


def build(config, manifest, probe=None):
    cfg = read(config) if probe is None else dict(zip(('body','hair','face'),probe))
    root = (config.parent/cfg['actorRoot']).resolve() if probe is None else None
    cat = read(manifest)
    entries = {x['name']:x for x in cat['assetBundleList']}
    packages = [decode(root,entries[cfg[k]]) for k in ('body','hair','face')]
    rig = read(root/'actor.json')['nodes'] if root else rig_from_prefabs(packages)
    target = dict(schema=1, body=cfg['body'], hair=cfg['hair'], face=cfg['face'], rigNodes=len(rig),
        hips=bind(rig,['Reference','Hips']), bones=[], statics=[], chains=[], quartz=[], unresolved=[])
    raw = []
    sources = []
    for env, proof in packages:
        sources.append(proof)
        extract(env,proof['key'],rig,raw,target)
    bones = target['bones']
    bones.sort(key=lambda x:x['depth'])
    by_index = {b['node']:b for b in bones}
    segments = {b['child']:b for b in bones if b['child']>=0}
    if not segments or len(by_index)!=len(bones):
        raise ValueError('动态映射为空或重复')
    for chain in target['chains']:
        members = [segments[n] for n in chain['nodes']]
        if len({m['depth'] for m in members})!=1 or len(members)<2:
            raise ValueError(f'链层越级或缺失 {chain}')
        chain['depth'] = members[0]['depth']
    drivers={q['node'] for q in target['quartz']}
    if len(drivers)!=len(target['quartz']) or any(d in by_index for d in drivers):
        raise ValueError('Quartz 与动态驱动目标冲突')
    for d in target['quartz']:
        d['children']=[b['node'] for b in bones if b['parent']==d['node']]
        if not d['children']:
            raise ValueError('未确认的 Quartz 间接驱动拓扑')
    # 同一深度内优先提交被引用骨，保留其余组件的 Prefab 枚举顺序。
    ordered = []
    remaining = list(bones)
    while remaining:
        first = remaining[0]['depth']
        group = {b['node'] for b in remaining if b['depth']==first}
        valid = next((b for b in remaining if b['depth']==first and b['reference'] not in group),None)
        if not valid:
            raise ValueError('同层引用成环')
        ordered.append(valid)
        remaining.remove(valid)
    target['bones']=ordered
    proof = dict(schema=1, provenance='EXACT_ORIGINAL', revision=cat['revision'],
        catalog=str(manifest), catalogSha256=sha(manifest.read_bytes()), actorRoot=str(root) if root else None,
        rigSha256=sha((root/'actor.json').read_bytes()) if root else None, sources=sources,
        prefabProbeOnly=probe is not None,
        unresolvedDrivers=target['unresolved'],
        unityPy=UnityPy.__version__, parserFallback=UnityPy.config.FALLBACK_UNITY_VERSION,
        counts=dict(components=collections.Counter(r['script'] for r in raw), dynamic=len(bones),
            segments=len(segments), slide=sum(by_index[c]['dynamicType']==1 for c in segments),
            swing=sum(by_index[c]['dynamicType']==0 for c in segments), references=sum(b['reference']>=0 for b in bones),
            staticTypes=collections.Counter(s['shape']['type'] for s in target['statics']),
            activeLayers=len(target['chains']),quartzDrivers=collections.Counter(x['kind'] for x in target['quartz'])),
        runtimeOrderVerified=False, binding='Prefab 子序与组件序，按 Rig 深度分层，同层引用拓扑顺序',
        originalTrajectoryVerified=False)
    if probe is None and any(c['script'].startswith('ActorAnimationQuartzDriverHumanoid') for c in raw):
        proof['humanoidQuartz']=humanoid_quartz(config,cfg,root,entries,raw,rig,target)
    if not target['unresolved']:
        target.pop('unresolved')
    return target, proof, raw


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('--config', type=Path, required=True)
    ap.add_argument('--catalog', type=Path, default=ROOT/'audit/2026-10-27/game_current_manifest.json')
    ap.add_argument('--probe', nargs=3, metavar=('BODY','HAIR','FACE'))
    args=ap.parse_args()
    cfg = read(args.config)
    out=(args.config.parent / (os.environ.get('M9_OUT_DIR') or cfg['outputPath']) / 'physics').resolve()
    if not out.is_relative_to(ROOT/'render-out'):
        raise ValueError('物理输出路径必须位于 render-out 中')
    args.out=out
    target, proof, raw = build(args.config,args.catalog,args.probe)
    if proof['unresolvedDrivers']:
        print('BOUNDED: 未覆盖的 Quartz 组件',json.dumps(proof['unresolvedDrivers'],ensure_ascii=False),file=sys.stderr)
        if args.probe is None:
            raise ValueError('当前服装含未验证的 Quartz 分支，拒绝生成不完整的 M1 运行时配置')
    args.out.mkdir(parents=True,exist_ok=True)
    if args.probe:
        write(args.out/('probe-'+'-'.join(args.probe)+'.json'),proof)
        print(json.dumps(proof['counts'],ensure_ascii=False))
        raise SystemExit()
    write(args.out/'actor-swing.json',target)
    write(args.out/'components.json',raw)
    proof['assetSha256']=sha((args.out/'actor-swing.json').read_bytes())
    proof['rawComponentsSha256']=sha((args.out/'components.json').read_bytes())
    write(args.out/'source-proof.json',proof)
    print(json.dumps(proof['counts'],ensure_ascii=False))

