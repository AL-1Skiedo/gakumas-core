"""从 Bundle 与 P16/R06 独立观测重算话筒几何、约束和 Rim。"""
import gzip
import hashlib
import json
from pathlib import Path
import runpy

import numpy as np
import UnityPy
from scipy.spatial.transform import Rotation, Slerp
from UnityPy.helpers.MeshHelper import MeshHandler

from asset_binding_source import pointer

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT.parent / 'render-out/_codex_sync'
P16 = ROOT.parent / 'live-re/receiver-validation/v2-20261202/comparison/EA-P16-01/runtime'
RECOVERY = ROOT.parent / 'live-re/data-recovery'
MIC = 'mdl_prp_microphone-normal-00_microphone'
MOTION = 'mot_live_chr_hski_all-001_00_in'
N = 4660
TIMES = np.arange(N) / 30


def read(path):
    return json.loads(path.read_bytes())


def sha(path):
    with path.open('rb') as src:
        return hashlib.file_digest(src, 'sha256').hexdigest()


def save(path, value):
    with path.open('w', encoding='utf8') as out:
        json.dump(value, out, ensure_ascii=False, indent=2, allow_nan=False)
        out.write('\n')


def rows_file(path, rows):
    with path.open('wb') as raw, gzip.GzipFile(filename='', fileobj=raw, mode='wb', mtime=0) as out:
        for row in rows:
            out.write(json.dumps(row, allow_nan=False, ensure_ascii=False, separators=(',', ':')).encode() + b'\n')


def trs(values):
    values = np.atleast_2d(values)
    out = np.tile(np.eye(4), (len(values), 1, 1))
    out[:, :3, :3] = Rotation.from_quat(values[:, 3:7]).as_matrix() * values[:, None, 7:10]
    out[:, :3, 3] = values[:, :3]
    return out


def tip_and_axis(matrices, tip):
    cap = (matrices @ np.array([*tip, 1]))[:, :3]
    axis = matrices[:, :3, 1]
    return cap, axis / np.linalg.norm(axis, axis=1)[:, None]


def inputs_and_geometry():
    UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
    original = ROOT / 'bundles' / (MIC + '.unity3d')
    motion = ROOT / 'bundles' / (MOTION + '.unity3d')
    env = UnityPy.load(str(original))
    objs = {o.path_id: o for o in env.objects}
    def key(k):
        return [MIC, objs[k].assets_file.name, str(k)]
    def vector(d, keys):
        return [d[k] for k in keys]
    mesh, = [o for o in objs.values() if o.type.name == 'Mesh']
    vertices = MeshHandler(mesh.read())
    vertices.process()
    v = np.asarray(vertices.m_Vertices)
    peak, = np.flatnonzero(v[:, 1] == v[:, 1].max())
    tip = v[peak].tolist()
    edges=np.linspace(v[:,1].min(),v[:,1].max(),11)
    radial=np.hypot(v[:,0],v[:,2])
    profile=[]
    for a,b in zip(edges[:-1],edges[1:]):
        mask=(v[:,1]>=a)&(v[:,1]<(b if b<edges[-1] else np.inf))
        profile.append(dict(intervalY=[a,b],vertices=int(mask.sum()),maxRadiusM=float(radial[mask].max()) if mask.any() else None))
    filt, = [o for o in objs.values() if o.type.name == 'MeshFilter']
    render, = [o for o in objs.values() if o.type.name == 'MeshRenderer']
    filter_data, renderer = filt.read_typetree(), render.read_typetree()
    assert filter_data['m_Mesh']['m_PathID'] == mesh.path_id
    assert filter_data['m_GameObject'] == renderer['m_GameObject']
    slot, = renderer['m_Materials']
    material = objs[slot['m_PathID']]
    color = dict(material.read_typetree()['m_SavedProperties']['m_Colors'])['_RimColor']
    by_go = {o.read_typetree()['m_GameObject']['m_PathID']: o for o in objs.values() if o.type.name == 'Transform'}
    obj = by_go[filter_data['m_GameObject']['m_PathID']]
    chain = []
    while obj:
        d = obj.read_typetree()
        go = d['m_GameObject']['m_PathID']
        chain.append(dict(name=objs[go].read_typetree()['m_Name'], objectKey=key(obj.path_id),
                          trs=vector(d['m_LocalPosition'], 'xyz') + vector(d['m_LocalRotation'], 'xyzw') + vector(d['m_LocalScale'], 'xyz')))
        obj = objs.get(d['m_Father']['m_PathID'])
    chain.reverse()
    assert [r['name'] for r in chain] == [MIC, 'Prop_Microphone', 'Geo_Microphone']
    container, = [o.read_typetree() for o in objs.values() if o.type.name == 'AssetBundle']
    entry, = [(name,v['asset']) for name,v in container['m_Container'] if name == MIC]
    assert entry[1]['m_FileID']==0 and objs[entry[1]['m_PathID']].read_typetree()['m_Name']==MIC
    prefab_key=key(entry[1]['m_PathID'])
    env = UnityPy.load(str(motion))
    objs = {o.path_id: o for o in env.objects}
    contract = read(ROOT / 'manifest/MASTER-ATLAS-CONTRACT.json')['checks']['additionalMotion']
    def motion_obj(ref):
        cab, pid = ref.rsplit(':', 1)
        obj = objs[int(pid)]
        assert obj.assets_file.name == cab
        return obj, [MOTION, cab, pid]
    obj, definition_key = motion_obj(contract['definition']['id'])
    definition = obj.read_typetree()
    body, body_key = motion_obj(pointer(obj, definition['baseAnimation']['clip']))
    pose = body.read_typetree()
    curves = pose['m_MuscleClip']['m_Clip']['data']
    constant_offset = curves['m_StreamedClip']['curveCount'] + curves['m_DenseClip']['m_CurveCount']
    bindings = contract['bodyChannels']['weightChannels']
    weights = []
    col = 0
    for i, binding in enumerate(pose['m_ClipBindingConstant']['genericBindings']):
        for record in bindings:
            if i == record['binding']:
                index = col - constant_offset
                assert index >= 0 and binding['path'] == record['raw']['path'] and binding['attribute'] == record['raw']['attribute']
                weights.append(dict(binding=i, channel=col, constantIndex=index, value=curves['m_ConstantClip']['data'][index]))
        col += {1: 3, 2: 4, 3: 3, 4: 3}.get(binding['attribute'], 1) if binding['typeID'] == 4 else 1
    assert [w['value'] for w in weights] == [1, 1, 1]
    props, = definition['propConstraints']
    assert props['constraintTargets'] == ['LeftHand1_I'] and props['isAdaptScale'] == 1
    return dict(bundleKey=MIC, containerName=entry[0], prefabKey=prefab_key, decodedSHA256=sha(original), motionSHA256=sha(motion), meshKey=[MIC, mesh.assets_file.name, str(mesh.path_id)],
                meshName=mesh.read_typetree()['m_Name'], vertexCount=len(v), tipVertex=int(peak), tipLocal=tip,
                tipDefinition='唯一具有最大本地 +Y 的实存顶点；该几何极点作为网罩端点，游戏未命名锚点。',
                vertexMin=v.min(0).tolist(), vertexMax=v.max(0).tolist(), axialRadiusProfile=profile, prefabChain=chain,
                materialKey=[MIC, material.assets_file.name, str(material.path_id)], savedRim=vector(color, 'rgba'),
                definitionKey=definition_key, bodyKey=body_key, constraints=props, constantWeights=weights)


def bounds(times, segments, t):
    i = int(np.searchsorted(times, t))
    if i < len(times) and times[i] == t:
        return i, i, 0.0
    if 0 < i < len(times) and segments[i-1] == segments[i]:
        return i-1, i, (t-times[i-1])/(times[i]-times[i-1])
    return None


def estimate(a, b, w):
    return a * (1-w) + b * w


def distance(a, b):
    return float(np.linalg.norm(a-b))


def angle(a, b):
    return float(np.degrees(np.arctan2(np.linalg.norm(np.cross(a, b)), np.dot(a, b))))


def rim_direction(angles):
    yaw,pitch = angles
    return Rotation.from_euler('YX',[yaw,pitch],degrees=True).apply([0,0,1])


def sample_channels(track,grid):
    result=[]
    for curve in track['curves']:
        keys=np.asarray(curve['times'])
        if not len(keys):
            result.append(np.full(len(grid),curve['value'],np.float32))
            continue
        t=np.minimum(grid,track['stop'])
        i=np.maximum(0,np.searchsorted(keys,t,side='right')-1)
        dt=t-keys[i]
        dt[keys[i]<-1e30]=0
        a,b,c,d=np.asarray(curve['coefficients']).reshape(-1,4)[i].T
        result.append(np.asarray(((a*dt+b)*dt+c)*dt+d,dtype=np.float32))
    return np.column_stack(result)


def explicit_steps(track,cols):
    records=[]
    for j in cols:
        c=track['curves'][j]
        cf=np.asarray(c['coefficients']).reshape(-1,4)
        times=np.asarray(c['times'])
        for i in range(1,len(times)):
            if cf[i-1,3]!=cf[i,3] and not np.any(cf[i-1,:3]):
                records.append(dict(time=float(times[i]),channel=j,before=float(cf[i-1,3]),after=float(cf[i,3])))
    return records


def avatar_source(clock):
    folder=RECOVERY/'actor-components/r04-avatar'
    locks=read(folder/'cross-take-comparison-ik-off.json')['hashes']
    desc=read(folder/'human-description.json')
    path=ROOT.parent/'codex-artifacts-archive/TrueLive/independent-unity-load-01/observed-avatar/source-clip-local-pose-ik-off.bin'
    digest, = [v for k,v in locks.items() if Path(k).name==path.name]
    assert sha(path)==digest
    names=[b['boneName'] for b in desc['humanBones']]
    data=np.fromfile(path,dtype=[('frame','<i4'),('time','<f8'),('pose','<f4',(len(names),7))])
    assert np.array_equal(data['time'],clock[:,0]) and np.array_equal(data['frame'],clock[:,3])
    return names,data,str(path),digest


def candidate(man, chain, apply_source=True, times=TIMES, avatar=None):
    actor = read(ROOT / 'actor.json')
    nodes = actor['nodes']
    body = np.memmap(ROOT / actor['pose'], '<f4', 'r', shape=(N, len(nodes), 10))
    swing = np.memmap(ROOT / 'data/pose_swing_gentle_4660.f32', '<f4', 'r', shape=body.shape)
    layout = np.memmap(ROOT / 'layout-face.f32', '<f4', 'r', shape=(N, 87))
    indices=np.minimum(np.rint(times*30).astype(int),N-1)
    matrices = np.tile(np.eye(4), (len(times), 1, 1))
    matrices[:, :3, 3] = layout[indices, :3]
    names = [n['name'] for n in nodes]
    idx = names.index('LeftHand1_I')
    ancestor = []
    while idx >= 0:
        ancestor.append(idx)
        idx = nodes[idx]['parent']
    overrides={}
    if apply_source:
        source=read(ROOT/'manifest/task003-actor-camera-curves.json')
        active=indices<N-1
        grid=times[active]
        move=sample_channels(source['move'],grid)
        hand_curve=source['hand']
        assert hand_curve['rotationOrder']=='extrinsic XYZ: Rz*Ry*Rx'
        quats=Rotation.from_euler('xyz',sample_channels(hand_curve,grid),degrees=True).as_quat().astype(np.float32)
        hips=body[indices,names.index('Hips')].copy()
        if avatar:
            human,export,_,_=avatar
            valid=(times>=export['time'][0]) & (times<=export['time'][-1]) & active
            for idx in ancestor:
                name=names[idx]
                if name not in human:
                    continue
                v=body[indices,idx].copy()
                original=export['pose'][:,human.index(name)]
                if np.array_equal(times,export['time']):
                    v[valid,:7]=original[valid]
                else:
                    # 只将同段估值交给上游；间隙超界将在行级显式置 null。
                    for j in range(3):
                        v[valid,j]=np.interp(times[valid],export['time'],original[:,j])
                    sampler=Slerp(export['time'],Rotation.from_quat(original[:,3:7]))
                    v[valid,3:7]=sampler(times[valid]).as_quat()
                overrides[name]=v
            hips=overrides['Hips']
        hips[active,0]=move[:,0]
        hips[active,2]=move[:,2]
        hand_data=body[indices,names.index(hand_curve['node'])].copy()
        hand_data[active,3:7]=quats
        overrides.update({'Hips':hips,hand_curve['node']:hand_data})
    for j in reversed(ancestor):
        # M4 改次骨旋转。单独验证手骨祖先未被 gentle-swing 覆盖。
        assert np.array_equal(body[:, j, 3:7], swing[:, j, 3:7])
        matrices = matrices @ trs(overrides.get(names[j],body[indices,j]))
    hand = matrices.copy()
    for item in chain:
        v = np.array(item['trs'])
        if item['name'] == 'Prop_Microphone':
            v[7:10] *= man['propScaleMultiplier']
        matrices = matrices @ trs(v)
    cap,axis = tip_and_axis(matrices, man['tipLocal'])
    return cap,axis,hand,overrides


def game_mic(man):
    desc = read(P16 / 'all-bone-observations.json')
    paths = desc['bonePaths']
    raw = P16 / desc['file']
    timing = P16 / desc['timing']['file']
    for path in (raw, timing):
        assert sha(path) == path.stem
    data = np.memmap(raw, '<f4', 'r', shape=(desc['observedRows'], len(paths), 17))
    clock = np.memmap(timing, '<f8', 'r', shape=(len(data), 4))
    assert desc['componentLayout'] == dict(localPosition=[0,3],localQuaternion=[3,4],localScale=[7,3],worldPosition=[10,3],worldQuaternion=[13,4])
    names = [path.rsplit('/',1)[-1].rsplit('[',1)[0] for path in paths]
    geo = names.index('Geo_Microphone')
    hand = names.index('LeftHand1_I')
    prop = names.index('Prop_Microphone')
    assert paths[geo] == paths[prop] + '/Geo_Microphone[0]'
    sc = data[:, prop, 7:10]
    assert np.all(sc == sc[0,0])
    man['propScaleMultiplier'] = float(sc[0,0]) / man['prefabChain'][1]['trs'][7]
    man['scaleEvidence'] = dict(take=desc['takeId'], phase='LateUpdate CPU', localScale=sc[0].tolist(), rows=len(sc),
                                directorRange=clock[[0,-1],0].tolist(), boneDataSHA256=raw.stem, timingSHA256=timing.stem,
                                tail='末次观测后沿用当前演员常量；其超范围行为及原算法仍未采证。')
    cols = paths[geo].split('/')
    # 最上层使用直接实测世界位姿。该层 localScale=1；再按现场层级合成子节点。
    root = data[:, paths.index(cols[0])]
    assert np.all(root[:,7:10] == 1)
    root_trs = np.column_stack((root[:,10:17], root[:,7:10]))
    matrix = trs(root_trs)
    for i in range(1,len(cols)):
        matrix = matrix @ trs(data[:, paths.index('/'.join(cols[:i+1])), :10])
    cap, axis = tip_and_axis(matrix, man['tipLocal'])
    # 以实际几何节点的 worldPose 对连乘结果作独立验证。
    g = data[:,geo]
    max_pos = np.linalg.norm(matrix[:,:3,3] - g[:,10:13],axis=1).max()
    q = Rotation.from_quat(g[:,13:17])
    sc_world = np.linalg.norm(matrix[:,:3,:3],axis=1)
    direct_cap = g[:,10:13] + q.apply(np.asarray(man['tipLocal']) * sc_world)
    direct_axis = q.apply([0,1,0])
    chain_error = np.linalg.norm(direct_cap-cap,axis=1)
    h = data[:,hand]
    hr = Rotation.from_quat(h[:,13:17])
    # 证实 Unity 将道具挂手后的世界比例与游戏施加于 Prop 的适配缩放可比较。
    prefix = paths[hand].split('/')
    for i in range(len(prefix)):
        j = paths.index('/'.join(prefix[:i+1]))
        assert np.all(data[:,j,7:10] == 1)
    rigid_cap = h[:,10:13] + hr.apply(np.asarray(man['tipLocal']) * float(sc[0,0]))
    delta = np.linalg.norm(rigid_cap-direct_cap,axis=1)
    native = dict(rows=len(sc), gamePath=paths[geo], handPath=paths[hand],
                  actualGeoVsComposedOriginMaxM=float(max_pos), actualGeoVsComposedCapMaxM=float(chain_error.max()),
                  handVsGeoOriginMaxM=float(np.linalg.norm(h[:,10:13]-g[:,10:13],axis=1).max()),
                  handVsGeoRotationMaxDeg=float(np.degrees((hr.inv()*q).magnitude()).max()),
                  handAndScaledPrefabVsGeoCapMaxM=float(delta.max()), worstEngineFrame=int(clock[np.argmax(delta),3]),
                  coordinateSpace='游戏世界坐标（米）；使用原始几何世界位姿与层级计算出的尺度。极点由绑定到原网格的点定义。')
    segments = np.full(len(sc), -1)
    for i,seg in enumerate(desc['segments']):
        segments[seg['firstSample']:seg['lastSample']+1] = i
    assert np.all(segments>=0)
    return clock,segments,direct_cap,direct_axis,native,h


def residual_at(f, clock, segments, p16_hand, observed, cap, hand, overrides):
    """将极点误差向量拆为手骨原点平移和从手到极点的方向/长度项。"""
    t = f/30
    l,r,w = bounds(clock[:,0],segments,t)
    game_hand = estimate(p16_hand[l,10:13].astype(float),p16_hand[r,10:13],w)
    game_cap = estimate(observed[l],observed[r],w)
    delta_origin = hand[f,:3,3]-game_hand
    delta_arm = (cap[f]-hand[f,:3,3])-(game_cap-game_hand)
    desc=read(P16/'all-bone-observations.json')
    paths=desc['bonePaths']
    game=np.memmap(P16/desc['file'],'<f4','r',shape=(len(clock),len(paths),17))
    n=read(ROOT/'actor.json')['nodes']
    body=np.memmap(ROOT/'pose.f32','<f4','r',shape=(N,len(n),10))
    names=[x['name'] for x in n]
    chain=[]
    idx=names.index('LeftHand1_I')
    while idx>=0:
        chain.append(idx)
        idx=n[idx]['parent']
    names16 = [p.rsplit('/',1)[-1].rsplit('[',1)[0] for p in paths]
    components=[]
    for idx in reversed(chain):
        j=names16.index(names[idx])
        v=overrides.get(names[idx],body[:,idx])[f]
        lp=estimate(game[l,j,:3].astype(float),game[r,j,:3],w)
        qa,qb=Rotation.from_quat(game[[l,r],j,3:7])
        qmid = qa * Rotation.from_rotvec((qa.inv()*qb).as_rotvec()*w)
        error=(qmid.inv()*Rotation.from_quat(v[3:7])).magnitude()
        components.append(dict(bone=names[idx],localTranslationErrorM=distance(v[:3],lp),
                               localRotationErrorDeg=float(np.degrees(error))))
    old_hips_path=RECOVERY/'actor-components/r04-avatar/hips-receipt.json'
    old_hips=read(old_hips_path)
    prior_outliers=[v for v in old_hips['residual']['over1cmWindows'] if v[0]<=clock[l,0]<=v[1] or v[0]<=clock[r,0]<=v[1]]
    return dict(frame=f, sourceFramePair=clock[[l,r],3].astype(int).tolist(), sourceTimePair=clock[[l,r],0].tolist(),
                offsetsMs=((clock[[l,r],0]-t)*1000).tolist(),sourceIntervalMs=float((clock[r,0]-clock[l,0])*1000), weight=float(w),
                handOriginErrorM=float(np.linalg.norm(delta_origin)),handOriginErrorVectorM=delta_origin.tolist(),
                handToCapVectorErrorM=float(np.linalg.norm(delta_arm)),handToCapErrorVectorM=delta_arm.tolist(),
                totalCapDistanceM=float(np.linalg.norm(delta_origin+delta_arm)),handChain=components,
                priorNativeR04HipsComparison=dict(path=str(old_hips_path),sha256=sha(old_hips_path),over1cmWindowsAtThisBracket=prior_outliers,
                    totalSamples=old_hips['count'],over1cm=old_hips['residual']['framesOver1cm'],sourceScope=old_hips['limits']),
                sameGameEstimateVsNeighborModelFrameM={str(i):distance(cap[i],game_cap) for i in range(max(0,f-2),min(N,f+3))},
                scope='段内插值估算，含角速度及位置非线性的未知插值误差。邻帧诊断不用于全曲移相。')


def read_rim():
    folder = RECOVERY / 'volume-source/R06-whole-song'
    path = folder / 'volume-values.jsonl.gz'
    receipt = read(folder/'receipt.json')
    assert sha(path) == receipt['carrierSHA256']
    names = ['rimAngle','rimPower','rimBaseColorRatio','rimColor']
    times, frames, values = [], [], []
    with gzip.open(path,'rt') as f:
        for line in f:
            r = json.loads(line)
            fields = [r['fields']['VLActorParameter.'+n] for n in names]
            if not all(x['status']=='observed' for x in fields):
                raise ValueError('R06 字段状态不完整')
            angle_,power,ratio,color = [x['value'] for x in fields]
            times.append(r['time'])
            frames.append(r['frame'])
            values.append([*angle_,power,ratio,*color])
    assert np.all(np.diff(times)>0)
    return np.asarray(times),frames,np.asarray(values),path


def source_rim(rt,rv):
    # 继承仅按原包剪辑、优先级、相机层和已覆写字段求值的程序。
    folder=RECOVERY/'volume-source'
    program=folder/'original-volume-program.json.gz'
    assert sha(program)==read(folder/'receipt.json')['programSHA256']
    script=folder/'R03-expectations.py'
    source=runpy.run_path(str(script))
    evaluate=source['evaluate']
    fields=['rimAngle','rimPower','rimBaseColorRatio','rimColor']
    rim_keys={'VLActorParameter.'+k for k in fields}
    boundaries=sorted({edge for clip in source['clips'] if rim_keys.intersection(source['overrides'][clip['volume']])
                       for edge in (clip['timing']['m_Start'],clip['timing']['m_Start']+clip['timing']['m_Duration'])})
    parts=[slice(0,2),slice(2,3),slice(3,4),slice(4,8)]
    known=np.zeros(4,int)
    max_abs=np.zeros(4)
    for i,t in enumerate(rt):
        values=evaluate(t,266240)['rawSourceExpected']
        for j,name in enumerate(fields):
            key='VLActorParameter.'+name
            if key in values:
                known[j]+=1
                error=float(np.max(np.abs(np.array(values[key])-rv[i,parts[j]])))
                max_abs[j]=max(max_abs[j],error)
    if np.any(max_abs>1e-4):
        raise ValueError(f'R06 native-time Volume regression: {max_abs}')
    frames=[]
    for f,t in enumerate(TIMES):
        values=evaluate(t,266240)
        row=dict(frame=f,sourceVolumes={})
        for name in fields:
            key='VLActorParameter.'+name
            if key in values['rawSourceExpected']:
                row[name]=values['rawSourceExpected'][key]
                row['sourceVolumes'][name]=values['provenance'][key]
        row['hasPower']='rimPower' in row
        row['hasRatio']='rimBaseColorRatio' in row
        frames.append(row)
    doc=dict(programSHA256=sha(program),evaluatorSHA256=sha(script),cameraLayerMask=266240,frames=frames)
    dest=ROOT/'manifest/task003-rim-volume.json'
    with dest.open('w',encoding='utf8') as out:
        json.dump(doc,out,ensure_ascii=False,separators=(',',':'),allow_nan=False)
    return frames,np.array(boundaries),dict(fields=fields,nativeSamples=len(rt),nativeComparable=known.tolist(),maxErrorByField=max_abs.tolist(),
                       outputKnown=[sum(k in row for row in frames) for k in fields],source=doc['programSHA256'],sourceFile=str(program),
                       evaluator=str(script),evaluatorSHA256=sha(script),derivedSHA256=sha(dest),tolerance=1e-4)


def run():
    man = inputs_and_geometry()
    clock, seg, observed, observed_axis, native, p16_hand = game_mic(man)
    avatar=avatar_source(clock)
    save(ROOT/'manifest/task003-rig-mic-inputs.json',man)
    oldcap,oldaxis,oldhand,no_overrides=candidate(man,man['prefabChain'],False)
    cap, axis, hand, overrides = candidate(man, man['prefabChain'],avatar=avatar)
    native_old,_,_,_=candidate(man,man['prefabChain'],False,clock[:,0])
    native_new,native_axis,_,_=candidate(man,man['prefabChain'],True,clock[:,0],avatar=avatar)
    post = read(ROOT/'data/mod2_actor_post_4660.json')['frames']
    rt, rf, rv, rimpath = read_rim()
    authored,rim_edges,rim_source_test=source_rim(rt,rv)
    same_rim = np.zeros(len(rt),dtype=int)
    rows = []
    curves=read(ROOT/'manifest/task003-actor-camera-curves.json')
    steps=[dict(track=track,**s) for track,cols in [('move',[0,2]),('hand',[0,1,2])] for s in explicit_steps(curves[track],cols)]
    step_times=np.array([s['time'] for s in steps])
    for f,t in enumerate(TIMES):
        match = bounds(clock[:,0],seg,t)
        row = dict(frame=f, time=float(t), grid='30Hz', modeledWorldCapM=cap[f].tolist(), modeledWorldAxis=axis[f].tolist(),
                   sourceWeights=[w['value'] for w in man['constantWeights']], sourceTrackActiveAtEndpoint=None if f==N-1 else True,
                   originalPose=None, capDistanceM=None, axisAngleDeg=None,
                   poseAvailability='outside' if t>clock[-1,0] else 'segment_gap')
        if match:
            l,r,w = match
            pt = estimate(observed[l],observed[r],w)
            direction = estimate(observed_axis[l],observed_axis[r],w)
            direction /= np.linalg.norm(direction)
            row.update(poseAvailability='direct' if l==r else 'interpolated',originalPose=dict(engineFrames=clock[[l,r],3].astype(int).tolist(),
                       directorTimes=clock[[l,r],0].tolist(),weight=float(w),worldCapM=pt.tolist(),worldAxis=direction.tolist()),
                       capDistanceM=distance(cap[f],pt),axisAngleDeg=angle(axis[f],direction))
            row['oldBoneCacheCapDistanceM']=distance(oldcap[f],pt)
            row['candidateHumanPoseSource']='archived native exact time' if l==r else 'archived native pose segment interpolation'
            indices=np.flatnonzero((step_times>clock[l,0]) & (step_times<=clock[r,0])) if l!=r else []
            if len(indices):
                row['poseAvailability']='source_step_between_samples'
                row['rejectedLinearEstimate']=dict(capDistanceM=row['capDistanceM'],axisAngleDeg=row['axisAngleDeg'],
                    oldBoneCacheCapDistanceM=row['oldBoneCacheCapDistanceM'],crossedKeys=[steps[i] for i in indices])
                row['originalPose']['worldCapM']=None
                row['originalPose']['worldAxis']=None
                row['capDistanceM']=row['axisAngleDeg']=None
        elif f!=N-1:
            row['modeledWorldCapM']=None
            row['modeledWorldAxis']=None
            row['candidateHumanPoseSource']='no continuous native source bracket'
        else:
            row['candidateHumanPoseSource']='documented terminal cache fallback'
        assert post[f]['frame']==f
        old = post[f]['params'].get('VLActorParameter',{})
        p = dict(rimAngle=[0,0],rimPower=20,rimBaseColorRatio=0.5,rimColor=[1,1,1,1])
        p.update(old)
        if p['rimPower']<=0:
            p['rimPower']=20
        p.update({key:authored[f][key] for key in ('rimAngle','rimPower','rimBaseColorRatio','rimColor') if key in authored[f]})
        rim = dict(localSavedRim=man['savedRim'], originalFinalPerDraw=None, originalPerRendererOverride=None,
                   volumeReference=None,volumeMaxAbs=None,modeledFields=None)
        if all(k in p for k in ('rimAngle','rimPower','rimBaseColorRatio','rimColor')):
            model = [*p['rimAngle'],p['rimPower'],p['rimBaseColorRatio'],*p['rimColor']]
            rim['modeledFields'] = model
            source_dir = rim_direction(p['rimAngle'])
            yaw,pitch=np.radians(p['rimAngle'])
            analytic=np.array([np.cos(pitch)*np.sin(yaw),-np.sin(pitch),np.cos(pitch)*np.cos(yaw)])
            assert np.max(np.abs(source_dir-analytic))<1e-12
            rim['modeledGlobalDirection']=source_dir.tolist()
            rim['oldGlobalDirectionErrorDegAtSameInput']=angle(source_dir,analytic*np.array([1,-1,1]))
            rim['sourceVolumes']=authored[f]['sourceVolumes']
            br = bounds(rt,same_rim,t)
            if br and br[0]!=br[1] and np.any((rim_edges>rt[br[0]]) & (rim_edges<=rt[br[1]])):
                l,r,_=br
                rim['volumeReference']=dict(take='LD-20261203-R06',engineFrames=[rf[l],rf[r]],
                                            times=rt[[l,r]].tolist(),kind='source_clip_boundary',fields=None)
                br=None
            if br:
                l,r,w = br
                ref = estimate(rv[l],rv[r],w)
                rim['volumeReference'] = dict(take='LD-20261203-R06',engineFrames=[rf[l],rf[r]],times=rt[[l,r]].tolist(),
                                              weight=float(w),kind='direct' if l==r else 'linear_estimate',fields=ref.tolist())
                rim['volumeMaxAbs'] = np.abs(ref-model).tolist()
                rim['volumeDirectionErrorDeg']=angle(source_dir,rim_direction(ref[:2]))
                rim['oldBakedDirectionVsR06Deg']=angle(rim_direction(old.get('rimAngle',[0,0])),rim_direction(ref[:2]))
        row['rim'] = rim
        rows.append(row)
    native_rows = []
    for i,t in enumerate(clock[:,0]):
        l=int(np.floor(t*30)); r=min(l+1,N-1); w=t*30-l
        # 这里只与 30Hz 输出的线性估算比较，不能冒充 Unity 非网格求值。
        ca = estimate(cap[l],cap[r],w); ax = estimate(axis[l],axis[r],w); ax/=np.linalg.norm(ax)
        native_rows.append(dict(engineFrame=int(clock[i,3]),time=float(t),gameCapM=observed[i].tolist(),gameAxis=observed_axis[i].tolist(),
                                modelFrames=[l,r],weight=float(w),modelSampling='interpolated 30Hz outputs' if w else 'direct 30Hz',
                                capDistanceM=distance(ca,observed[i]) if rows[l]['modeledWorldCapM'] is not None and rows[r]['modeledWorldCapM'] is not None else None,
                                axisAngleDeg=angle(ax,observed_axis[i]) if rows[l]['modeledWorldAxis'] is not None and rows[r]['modeledWorldAxis'] is not None else None,
                                evaluatedAtNativeTime=dict(oldCapDistanceM=distance(native_old[i],observed[i]),capDistanceM=distance(native_new[i],observed[i]),
                                    axisAngleDeg=angle(native_axis[i],observed_axis[i]),mode='CandidateRig.Set(t) model: archived original-clip native evaluation for 54 bones; new hand/Move source curves at P16 time; remaining channels nearest cache.')))
    rows_file(OUT/'TASK003-MIC-P16.jsonl.gz',native_rows)
    rows_file(OUT/'TASK003-MIC-FRAMES.jsonl.gz',rows)
    from collections import Counter
    measured = [row for row in rows if row['capDistanceM'] is not None]
    worst = max(measured,key=lambda r:r['capDistanceM'])
    native['modeledVsGameCapMaxM'] = max(row['capDistanceM'] for row in native_rows if row['capDistanceM'] is not None)
    native['atNativeDirectorTimes']={k:max(row['evaluatedAtNativeTime'][k] for row in native_rows) for k in
                                    ['oldCapDistanceM','capDistanceM','axisAngleDeg']}
    peak = max((r for r in native_rows if r['axisAngleDeg'] is not None),key=lambda r:r['axisAngleDeg'])
    native['modeledVsGameAxisMaxDeg'] = peak['axisAngleDeg']
    native['worstAxisEngineFrame'] = peak['engineFrame']
    rim_coverage = Counter('absent' if not row['rim']['volumeReference'] else row['rim']['volumeReference']['kind'] for row in rows)
    compared = [r['rim']['volumeMaxAbs'] for r in rows if r['rim']['volumeMaxAbs'] is not None]
    report = dict(microphoneSource=man, P16=native, outputCoverage=dict(Counter(row['poseAvailability'] for row in rows)),
                  rowHashes={name:sha(OUT/name) for name in ['TASK003-MIC-P16.jsonl.gz','TASK003-MIC-FRAMES.jsonl.gz']},
                  gridModel='Archived native R04 54 human local position/rotation; source Move XZ hips and hand Euler Rz*Ry*Rx; layout translation, cached remaining transforms; M4 no swing on hand ancestors. No new native scene readback.',
                  archivedAvatarPose=dict(path=avatar[2],sha256=avatar[3],actualNativeTimes=len(clock),usesObservedHipsBypass=False),
                  knownDiscontinuityRule='All original Move X/Z and hand Euler source keys whose incoming polynomial is exactly constant and changes value at this key. Any P16 bracket crossing such a key has no linear reference; rejected diagnostic retained.',
                  outputWorst=dict(frame=worst['frame'],capDistanceM=worst['capDistanceM'],axisAngleMaxDeg=max(x['axisAngleDeg'] for x in measured),
                                   decomposition=residual_at(worst['frame'],clock,seg,p16_hand,observed,cap,hand,overrides),
                                   beforeHandHipsSourceMaxM=max(r['oldBoneCacheCapDistanceM'] for r in measured),
                                   frame3088Before=residual_at(3088,clock,seg,p16_hand,observed,oldcap,oldhand,no_overrides),
                                   frame3088After=residual_at(3088,clock,seg,p16_hand,observed,cap,hand,overrides)),
                  MIC01=dict(binding='EXACT_ORIGINAL',weightSwitchesInSerializedClip=0,gestureWeightDistinct=True,observedPropScale=man['propScaleMultiplier'],originalAdaptScaleAlgorithm=None),
                  MIC02=dict(geometry='EXACT_ORIGINAL',trajectory='UNMAPPED_TODO',directWorldMeasurement='Geo world position/quaternion; vertex transformed using source geometry and hierarchy scales. No GPU-transformed vertex readback.',terminalError=None),
                  MIC03=dict(materialSaved='EXACT_ORIGINAL',dynamic='APPROX_TEMP',volumeSamples=len(rt),coverage=dict(rim_coverage),
                             fieldOrder=['angleX','angleY','power','baseColorRatio','colorR','colorG','colorB','colorA'],
                             volumeFieldMaxAbs=np.max(compared,axis=0).tolist(),effectiveMaterialInstanceOrMPB=None,originalPerDrawRim=None,
                             globalDirectionFormula='Quaternion.Euler(rimAngle.y,rimAngle.x,0)*Vector3.forward; shared actor and mic setter',
                             globalDirectionSource=read(ROOT/'manifest/MASTER-ATLAS-CONTRACT.json')['native']['rim'],
                             authoredVsNativeR06=rim_source_test,oldBakedVsR06DirectionMaxDeg=max(row['rim']['oldBakedDirectionVsR06Deg'] for row in rows if 'oldBakedDirectionVsR06Deg' in row['rim']),
                             maximumOldDirectionErrorDegAtSameInput=max(row['rim']['oldGlobalDirectionErrorDegAtSameInput'] for row in rows if row['rim']['modeledFields']),
                             modelVsR06VolumeDirectionMaxDeg=max(row['rim']['volumeDirectionErrorDeg'] for row in rows if 'volumeDirectionErrorDeg' in row['rim']),
                             consumptionOrder=['M3 binds renderer','M2 Initialize copies saved _RimColor including zero','M2 EvaluateFrame writes global _MatCapRimLight/Color','DefaultSpec fragment uses global vectors plus mask; saved local _RimColor is unused in that fragment'],
                             unresolved='无完整原覆写的字段沿用旧逐帧值。R06 Volume 读数不含最终 draw 的实例覆盖、GPU 常量或原片像素。'),
                  sourceHashes={str(p):sha(p) for p in (ROOT/'pose.f32',ROOT/'layout-face.f32',ROOT/'data/pose_swing_gentle_4660.f32',
                        ROOT/'actor.json',ROOT/'data/mod2_actor_post_4660.json',rimpath, P16/'all-bone-observations.json',
                        RECOVERY/'actor-components/assembly/microphone-source-binding.json')})
    save(OUT/'TASK003-MIC.json',report)
    print(report['outputCoverage'],native,report['outputWorst'],report['MIC03']['coverage'])


if __name__ == '__main__':
    run()
