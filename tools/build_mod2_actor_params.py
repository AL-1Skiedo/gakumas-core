"""从已锁定的 all-001 Volume 原始绑定逐参数烘焙 30 Hz 人物和后处理输入。"""
import gzip
import hashlib
import json
import math
import runpy
import sys
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VOLUME = ROOT.parent / 'live-re/data-recovery/volume-source'
OUT_JSON = ROOT / 'data/mod2_actor_post_4660.json'
ATLAS = ROOT / 'manifest/MASTER-ATLAS-CONTRACT.json'
FPS = 30.0
TOTAL_FRAMES = 4660
LAYER_MASK = 266240
PLAYER = ROOT.parent / 'gakumas/gakumas_Data/data.unity3d'
CLOSURE = VOLUME.parent / 'source-closure/batch-002'
ALIASES = {'colorAdjustments': 'ColorAdjustments', 'vlBloom': 'VLBloom',
           'vignette': 'Vignette', 'paraffin': 'VLParaffin'}
DISCRETE = {'VLActorParameter.mainLightSpace', 'VLActorShadow.directionalType',
            'VLActorParameter.reflectionTexture', 'VLActorParameter.eyeReflectionTexture',
            'Vignette.rounded'}


def read(path):
    return json.loads(path.read_bytes())


def sha(path):
    with path.open('rb') as src:
        return hashlib.file_digest(src, 'sha256').hexdigest()


def components(value):
    if not isinstance(value, dict):
        return value
    if 'type' in value:
        return dict(type=int(value['type']), fixToBaseAspect=bool(value['fixToBaseAspect']),
                    **{k: components(value[k]) for k in ('center', 'color0', 'color1', 'size')})
    channels = 'rgba' if 'r' in value else 'xyzw'
    return [value[k] for k in channels if k in value]


def decode_flare(values):
    mode, fix, *v = values
    return dict(type=int(mode), fixToBaseAspect=bool(fix), center=v[:2],
                color0=v[2:6], color1=v[6:10], size=v[10:12])


def mix(before, after, w):
    if isinstance(after, list):
        return [a + (b-a)*w for a, b in zip(before, after, strict=True)]
    if isinstance(after, dict):
        # 原生 FlareParameter.Interp 以正权重切换枚举及布尔，其他 12 分量线性插值。
        return {k: v if k in ('type', 'fixToBaseAspect') else mix(before[k], v, w)
                for k, v in after.items()}
    return before + (after-before)*w


def player_layers(source):
    """从安装包的 Live.unity 读取基础全局栈；用同类型源树解无类型树的 Player 组件。"""
    import UnityPy
    sys.path.insert(0, str(ROOT.parent/'tools/studio_pipeline'))
    try:
        from catalog import read_locked
    finally:
        sys.path.pop(0)
    UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
    entry, = (e for e in read(CLOSURE/'source-lock.json')['entries'] if e['name']=='tln_live_all-001')
    assets = {a.name:a for a in UnityPy.load(read_locked(entry)).assets}
    trees = {}
    for key, component in source['components'].items():
        cab, pid = key.rsplit(':',1)
        if cab in assets and component['type'] not in trees:
            trees[component['type']] = assets[cab].objects[int(pid)].serialized_type.node
    cab = source['clips'][0]['volume'].rsplit(':',1)[0]
    trees['Volume'] = assets[cab].objects[11931].serialized_type.node
    trees['VolumeProfile'] = assets[cab+'.sharedAssets'].objects[6846].serialized_type.node
    player = next(iter(UnityPy.load(str(PLAYER)).files.values())).files
    settings, = (o.read_typetree() for o in player['globalgamemanagers'].objects.values() if o.type.name=='BuildSettings')
    scene = 'Assets/Campus/Live/Scenes/Live.unity'
    level = 'level'+str(settings['scenes'].index(scene))
    members = player[level].objects
    transforms = {o.read().m_GameObject.m_PathID:o for o in members.values() if o.type.name=='Transform'}
    def resolve(member, pointer):
        i = pointer['m_FileID']
        name = player[member].externals[i-1].path if i else member
        return name, player[name].objects[pointer['m_PathID']]
    def script_class(member, obj):
        # 标准 MonoBehaviour 前缀给出 MonoScript；组件全体随后按源树严格校验字节长度。
        generic = obj.read_typetree(check_read=False)
        script_file, script = resolve(member, generic['m_Script'])
        return script.read().m_ClassName
    result=[]
    wanted={'VLActorParameter','VLActorShadow','VLLightmapVolume','ShadowsMidtonesHighlights',*ALIASES.values()}
    for obj in members.values():
        if obj.type.name!='MonoBehaviour' or script_class(level,obj)!='Volume':
            continue
        v=obj.read_typetree(nodes=trees['Volume'])
        if not v['m_Enabled'] or not v['m_IsGlobal'] or v['weight']<=0:continue
        go=members[v['m_GameObject']['m_PathID']].read()
        tr=transforms[v['m_GameObject']['m_PathID']]
        ancestors=[]
        while tr is not None:
            t=tr.read(); g=members[t.m_GameObject.m_PathID].read()
            ancestors.append([g.m_Name,g.m_IsActive])
            tr=members.get(t.m_Father.m_PathID)
        if not all(active for _,active in ancestors):continue
        prof_file,profile=resolve(level,v['sharedProfile'])
        prof=profile.read_typetree(nodes=trees['VolumeProfile'])
        inputs, typed = {}, []
        for ptr in prof['components']:
            member,rec=resolve(prof_file,ptr)
            cls=script_class(member,rec)
            if cls not in wanted:continue
            fields=rec.read_typetree(nodes=trees[cls])
            typed.append(dict(type=cls,key=[PLAYER.name,member,str(rec.path_id)],fields=fields))
            if not fields['active']:continue
            for name,param in fields.items():
                if not isinstance(param,dict) or not param.get('m_OverrideState'):continue
                val=param['m_Value']
                if isinstance(val,dict) and 'm_PathID' in val:
                    if val['m_PathID']:
                        texfile,tex=resolve(member,val)
                        val=dict(sourceRef=texfile+':'+str(tex.path_id),name=tex.read().m_Name)
                    else:
                        val=dict(sourceRef=None,name=None)
                else:
                    val=components(val)
                inputs[cls+'.'+name]=val
        result.append(dict(scene=scene,volume=level+':'+str(obj.path_id),profile=prof_file+':'+str(profile.path_id),
                           profileName=prof['m_Name'],layer=go.m_Layer,priority=v['priority'],weight=v['weight'],
                           ancestors=ancestors,components=typed,overrides=inputs))
    return result


def director_clock(source):
    """核对父物体激活、实际主导演引用和源时间轴的终点。"""
    cabs={v['gameObject'].rsplit(':',1)[0] for v in source['volumes'].values()}
    light=source['clips'][0]['director']
    cab=light.rsplit(':',1)[0]
    shared=cab+'.sharedAssets'
    wanted=cabs|{shared}
    states,transforms,parents,tracks,directors,control,timelines={},{},{},{},{},{},{}
    missing_scripts={}
    with gzip.open(CLOSURE/'fields.jsonl.gz','rt',encoding='utf8') as rows:
        for line in rows:
            r=json.loads(line)
            if r['cab'] not in wanted:continue
            d, typ, member=r['fields'],r['type'],r['cab']
            key=member+':'+str(r['pathID'])
            if typ=='GameObject':states[key]=d['m_IsActive']
            elif typ in ('Transform','RectTransform'):
                go=member+':'+str(d['m_GameObject']['m_PathID'])
                transforms[go]=key
                if d['m_Father']['m_PathID']:
                    assert not d['m_Father']['m_FileID']
                    parents[key]=member+':'+str(d['m_Father']['m_PathID'])
            elif typ=='PlayableDirector' and member==cab:
                directors[key]=d
            elif member==shared and 'm_Tracks' in d:timelines[d['m_Name']]=d
            elif member==shared and 'm_Clips' in d:tracks[r['pathID']]=d
            elif member==shared and 'directorReference' in d:control[r['pathID']]=d
            elif member==shared and typ=='MonoBehaviour' and not d['m_Script']['m_PathID']:
                missing_scripts[r['pathID']]=d.get('m_Name')
    active={transforms[go]:on for go,on in states.items() if go in transforms}
    for vol in source['volumes'].values():
        tr=transforms[vol['gameObject']]
        assert vol['activeSelf']==bool(active[tr])
        while tr in parents:
            tr=parents[tr]
            assert active[tr],('源 Volume 有未处理的禁用祖先',vol['objectPath'])
    def walk(timeline):
        rows=[]
        def visit(pid,muted):
            if pid in missing_scripts:
                assert pid==11677 and pid not in tracks
                return
            tr=tracks[pid]
            muted=muted or tr['m_Muted']
            rows.append((pid,tr,muted))
            for child in tr['m_Children']:visit(child['m_PathID'],muted)
        for track in timeline['m_Tracks']:visit(track['m_PathID'],False)
        return rows
    names=['all-001_Master','all-001_Light']
    ends=[]
    for name in names:
        timeline=timelines[name]
        assert timeline['m_DurationMode']==0
        rows=walk(timeline)
        ends.append(max(c['m_Start']+c['m_Duration'] for _,r,m in rows if not m for c in r['m_Clips']))
        if name==names[0]:
            track,=[r for _,r,m in rows if not m and r['m_Name']=='Light']
            c,=track['m_Clips']
            assert c['m_Start']==c['m_ClipIn']==0 and c['m_TimeScale']==1
            ref=control[c['m_Asset']['m_PathID']]['directorReference']['exposedName']
            master,=[k for k,d in directors.items() if dict(d['m_ExposedReferences']['m_References']).get(ref,{}).get('m_PathID')==int(light.rsplit(':',1)[1])]
        else:
            mute={pid:bool(m) for pid,_,m in rows}
            assert all(bool(c['muted'])==mute[int(c['track'].rsplit(':',1)[1])] for c in source['clips'] if c['timeline']==name)
    assert all(directors[k]['m_WrapMode']==0 for k in (light,master))
    tick=1e-12
    end=(int(min(ends)/tick+0.5)-1)*tick
    return dict(master=master,light=light,exposedName=ref,wrapMode='Hold (0)',durationMode='BasedOnClips (0)',
                authoredEnds=ends,tick=tick,heldDirectorTime=end,checkedVolumeAncestors=len(source['volumes']),
                residualTrackWithoutScript=missing_scripts.get(11677))


class VolumeProgram:
    def __init__(self):
        self.program_path = VOLUME / 'original-volume-program.json.gz'
        if sha(self.program_path) != read(VOLUME / 'receipt.json')['programSHA256']:
            raise ValueError('原始 Volume 程序哈希不匹配')
        # 此脚本的写文件入口有 __main__ 保护。复用源曲线、外部纹理解析与字段签名。
        ref = runpy.run_path(str(VOLUME / 'R03-expectations.py'))
        self.clipweight = ref['clipweight']
        self.source = ref['program']
        self.clock = director_clock(self.source)
        self.player = player_layers(self.source)
        self.fields = set(ref['fields'])
        atlas = read(ATLAS)
        self.routes = self.source['clips']
        route_index = {(r['track'], r['index']): r for r in atlas['detail']['volumeRoutes']}
        assert len(route_index) == len(self.routes) == 825
        vols = self.source['volumes']
        self.tracks = defaultdict(list)
        self.edges = []
        for i, clip in enumerate(self.routes):
            row = route_index.pop((clip['track'], clip['index']))
            vol = vols[clip['volume']]
            prof = vol['profile']
            cids = self.source['profiles'][prof]['components'] if prof else []
            assert (row['playable'], row['volume'], row['profile'], row['components'], row['priority'], row['weight']) == (
                clip['playable'], clip['volume'], prof, cids, vol['values']['priority'], vol['values']['weight'])
            f = clip['timing']
            assert not f['m_PostExtrapolationMode'] and not f['m_PreExtrapolationMode']
            if clip['muted'] or not prof:
                continue
            assert clip['timeline'] == 'all-001_Light' and vol['values']['m_IsGlobal'] and vol['values']['m_Enabled']
            self.tracks[clip['track']].append((i, clip))
            self.edges.extend([f['m_Start'], f['m_Start'] + f['m_Duration']])
        assert not route_index
        self.edges = sorted(set(self.edges))
        bound = {r['volume'] for r in self.routes}
        self.static = [(v['values']['priority'], v['values']['weight'], k, None)
                       for k, v in vols.items() if k not in bound and v['activeSelf'] and v['profile']
                       and v['values']['m_Enabled'] and v['values']['m_IsGlobal'] and v['values']['weight'] > 0]
        self.overrides = {vid: dict(vals) for vid, vals in ref['overrides'].items()}
        self.layer_by_volume={vid:v['layer'] for vid,v in vols.items()}
        for v in self.player:
            self.static.append((v['priority'],v['weight'],v['volume'],None))
            self.overrides[v['volume']]=v['overrides']
            self.layer_by_volume[v['volume']]=v['layer']
        for vid, vol in vols.items():
            if not vol['profile']:
                continue
            for cid in self.source['profiles'][vol['profile']]['components']:
                if not cid:
                    continue
                comp = self.source['components'][cid]
                if comp['type'] not in ALIASES.values() or not comp['fields']['active']:
                    continue
                for name, field in comp['fields'].items():
                    if not isinstance(field, dict) or 'm_OverrideState' not in field:
                        continue
                    key = comp['type'] + '.' + name
                    self.fields.add(key)
                    if field['m_OverrideState']:
                        self.overrides[vid][key] = components(field['m_Value'])
        self.defaults = {}
        self.origins = {}
        for k, (value, _) in read(VOLUME / 'P16-monitor-initial-values.json').items():
            cls, name = k.split('.')
            if cls in ALIASES:
                if value is None:
                    initial = read(VOLUME / 'paraffin-vs-P16.json')['initialReference']
                    value = decode_flare(initial[int(name[-1])])
                self.baseline(ALIASES[cls]+'.'+name, value, 'P16_Monitor_before')
        for k, entry in read(VOLUME / 'R03V2-consumed-01/baseline-check.json')['fields'].items():
            observed, = entry['observedValues']
            self.baseline(k, json.loads(observed), 'R03V2_Game3D_short_window')
        # 包内未覆盖时分开标识依赖的基线。构造器不证明游戏层后续没有写入。
        actor = dict(lightColor=[1,1,1,1], shadeColorMultiply=[1,1,1,1], mainLightAngle=[-7,7],
                     rimAngle=[0,0], rimBaseColorRatio=1.0, rimPower=8.0,
                     rimColor=[0,0,0,1], skinSaturation=0.0)
        for k, v in actor.items():
            self.baseline('VLActorParameter.'+k, v, 'archive_actor_ctor_0x7A277C0')
        for k,v in dict(shadows=[1,1,1,0], shadowsStart=0., shadowsEnd=.3, highlightsEnd=1.).items():
            self.baseline('ShadowsMidtonesHighlights.'+k, v, 'project_URP14_component_default')

    def baseline(self, key, value, origin):
        self.defaults[key] = value
        self.origins[key] = origin

    def layers(self, t, mask):
        layers = self.static.copy()
        for track in self.tracks.values():
            active = []
            for i, clip in track:
                w = self.clipweight(clip['timing'], t)
                if w > 0:
                    active.append((i, clip, w))
            # 输入按源索引枚举。双输入以 authored start 排序，先开始的一方满权。
            if len(active) > 2:
                raise ValueError(f'超过两个正权输入 {t}, {active}')
            for j, (i, clip, w) in enumerate(sorted(active, key=lambda pair: pair[1]['startTime'])):
                layers.append((clip['initialVolumePriority']+j, 1. if len(active)==2 and j==0 else w,
                               clip['volume'], i))
        return sorted((r for r in layers if (1 << self.layer_by_volume[r[2]]) & mask),
                      key=lambda r: r[0])

    def evaluate(self, t, mask=LAYER_MASK, *, hold=True):
        stack = self.layers(min(t,self.clock['heldDirectorTime']) if hold else t, mask)
        values = self.defaults.copy()
        base = set(values)
        owners = defaultdict(list)
        for priority, w, vid, route in stack:
            for k, v in self.overrides[vid].items():
                if w == 1 or k in DISCRETE:
                    values[k] = v
                    base.discard(k)
                    owners[k] = [vid]
                elif k in values:
                    values[k] = mix(values[k], v, w)
                    if k == 'VLBloom.diffusion':
                        values[k] = math.trunc(values[k])
                    owners[k].append(vid)
        return values, base, owners, stack


def as_blocks(values):
    out = defaultdict(dict)
    for k, v in sorted(values.items()):
        cls, name = k.split('.')
        out[cls][name] = v
    return dict(out)


def main():
    program = VolumeProgram()
    frames = []
    for i in range(TOTAL_FRAMES):
        t = i / FPS
        values, base, owners, stack = program.evaluate(t)
        frames.append(dict(frame=i, time=t, evaluatedTime=min(t,program.clock['heldDirectorTime']),params=as_blocks(values),
                           baselineFields=sorted(base), unknownFields=sorted(program.fields-values.keys())))
    out = dict(schema='uma.mod2_actor_post/v2', source='tln_live_all-001', fps=FPS, totalFrames=TOTAL_FRAMES,
               sourceProgramSHA256=sha(program.program_path), cameraLayerMask=LAYER_MASK,
               baselineSources=program.origins, baselineValues=program.defaults,
               directorClock=program.clock, terminalPolicy='Serialized Hold at the one-tick-shorter BasedOnClips duration; original final camera stack unobserved',
               frames=frames)
    payload = json.dumps(out, ensure_ascii=False, separators=(',', ':'), allow_nan=False)
    OUT_JSON.write_text(payload, encoding='utf8')
    print(f'{OUT_JSON}: {len(frames)} frames / {len(program.routes)} routes / {sha(OUT_JSON)}')


if __name__ == '__main__':
    main()

