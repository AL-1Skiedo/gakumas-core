"""复验 30Hz 输出及两份不同 take 的原导演时刻，保存同刻原值和来源。"""
import base64
import bisect
import gzip
import json
import math
import struct
from collections import Counter, defaultdict
from pathlib import Path

from build_mod2_actor_params import (ALIASES, ATLAS, CLOSURE, DISCRETE, FPS, LAYER_MASK, OUT_JSON, PLAYER,
                                     ROOT, TOTAL_FRAMES, VOLUME, VolumeProgram, as_blocks,
                                     decode_flare, read, sha)

OUT = ROOT.parent / 'render-out/_codex_sync'
FRAMES = OUT / 'TASK004-ACTOR-SHADER-FRAMES.jsonl.gz'
REPORT = OUT / 'TASK004-VOLUME.json'
R06 = VOLUME / 'R06-whole-song/volume-values.jsonl.gz'
P16 = VOLUME / 'P16-volume-observations.jsonl.gz'
P16_FLARE = VOLUME / 'P16-paraffin-raw.jsonl.gz'
TOL = 1e-4


def lines(path):
    with gzip.open(path, 'rt', encoding='utf8') as src:
        for line in src:
            yield json.loads(line)


def expanded(values):
    result = {}
    for k, v in values.items():
        if k in ('VLParaffin.flare0', 'VLParaffin.flare1'):
            for name, member in v.items():
                if isinstance(member, list):
                    channels = 'rgba' if name.startswith('color') else 'xy'
                    for channel, x in zip(channels, member, strict=True):
                        result[k+'.'+name+'.'+channel] = x
                else:
                    result[k+'.'+name] = member
        else:
            result[k] = v
    return result


def observations(take):
    if take == 'R06':
        for row in lines(R06):
            fields = row['fields']
            assert all(v['status'] == 'observed' for v in fields.values())
            yield row, {k:v['value'] for k,v in fields.items()}, {k:v['override'] for k,v in fields.items()}, {
                k:v['active'] for k,v in fields.items()}
        return
    for row, raw in zip(lines(P16), lines(P16_FLARE), strict=True):
        assert row['frame'] == raw['frame'] and row['time'] == raw['directorTime']
        out, flags = {}, {}
        for i, (data, override) in enumerate(zip(raw['raw'], raw['override'], strict=True)):
            key = 'VLParaffin.flare'+str(i)
            value = decode_flare(struct.unpack('<i?3x12f', base64.b64decode(data, validate=True)))
            out.update(expanded({key:value}))
            flags.update(dict.fromkeys(expanded({key:value}), override))
        for key, (v, flag) in row['values'].items():
            cls, field = key.split('.')
            if cls in ALIASES and v is not None:
                k = ALIASES[cls]+'.'+field
                out[k], flags[k] = v, flag
        yield row, out, flags, {}


def texture_name(x):
    return x.get('name') if isinstance(x, dict) else None


def delta(key, expected, actual):
    if key.endswith('Texture'):
        return 0 if texture_name(actual) == texture_name(expected) else 1
    if isinstance(expected, list):
        return max(abs(a-b) for a,b in zip(expected, actual, strict=True))
    return abs(expected-actual)


def summarize(stats, k, e, source, target, row, threshold):
    s = stats.setdefault(k, dict(expected=0, observed=0, comparable=0, within=0, worst=None))
    s['observed'] += 1
    if source is None:
        return
    s['expected'] += 1
    s['comparable'] += 1
    s['within'] += int(e <= threshold)
    if s['worst'] is None or e > s['worst']['error']:
        s['worst'] = dict(error=e, engineFrame=row['frame'], directorTime=row['time'],
                          source=source, observed=target)


def native(program, take):
    rows = []
    overall, authored, baseline = {}, {}, {}
    all_fields = None
    flags = Counter()
    for row, observation, override, active in observations(take):
        t = row['time']
        assert row['layerMask'] == LAYER_MASK
        values, uses_base, owners, stack = program.evaluate(t, row['layerMask'])
        flat = expanded(values)
        if all_fields is None:
            all_fields = sorted(observation)
        assert set(all_fields) == observation.keys()
        expected, actual, kinds = [], [], []
        for k in all_fields:
            target = observation[k]
            source = flat.get(k)
            root = '.'.join(k.split('.')[:2])
            e = delta(k, source, target) if source is not None else None
            threshold = (0 if k in DISCRETE or k.endswith(('.type','.fixToBaseAspect','.diffusion')) else TOL)
            summarize(overall, k, e, source, target, row, threshold)
            summarize(authored, k, e, source if root not in uses_base else None, target, row, threshold)
            if root in uses_base:
                summarize(baseline, k, e, source, target, row, threshold)
            if root in owners and not override[k]:
                flags[k] += 1
            expected.append(source)
            actual.append(target)
            kinds.append('U' if source is None else 'B' if root in uses_base else 'A')
        rows.append(dict(frame=row['frame'], t=t, actual=actual, expected=expected, scope=''.join(kinds),
                         overrides=''.join('1' if override[k] else '0' for k in all_fields),
                         active=(''.join('1' if active[k] else '0' for k in all_fields) if active else None)))
    assert all(a['t'] < b['t'] and a['frame']+1 == b['frame'] for a,b in zip(rows, rows[1:]))
    return rows, dict(fieldOrder=all_fields, rows=len(rows), range=[rows[0]['t'],rows[-1]['t']],
                      allValues=overall, authoredOnly=authored, includingBaseline=baseline,
                      observedFalseDespiteSourceOverride=dict(flags))


def reference(rows, times, t, edges, keys):
    i = bisect.bisect_left(times,t)
    if i < len(rows) and times[i]==t:
        return dict(frames=[rows[i]['frame']], ts=[times[i]], kind='direct', observed=rows[i]['actual'])
    if i == 0 or i == len(rows):
        return dict(frames=[], ts=[], kind='outside', observed=None)
    a,b = rows[i-1:i+1]
    pair = dict(frames=[a['frame'], b['frame']], ts=[a['t'], b['t']])
    if bisect.bisect_right(edges, a['t']) != bisect.bisect_right(edges, b['t']):
        return dict(**pair, kind='boundary', observed=None,
                    observedLeft=a['actual'], observedRight=b['actual'])
    w = (t-a['t'])/(b['t']-a['t'])
    vals, kinds = [], []
    for k, x, y in zip(keys,a['actual'],b['actual'], strict=True):
        if x == y:
            vals.append(x); kinds.append('S')
        elif k in DISCRETE or k.endswith(('.type','.fixToBaseAspect','.diffusion')):
            vals.append(None); kinds.append('U')
        elif isinstance(x,list):
            vals.append([u+(v-u)*w for u,v in zip(x,y,strict=True)]); kinds.append('I')
        else:
            vals.append(x+(y-x)*w); kinds.append('I')
    return dict(**pair, kind='bracket', observed=vals, fieldKinds=''.join(kinds), rightWeight=w)


def main():
    program = VolumeProgram()
    output = read(OUT_JSON)
    assert len(output['frames']) == TOTAL_FRAMES
    series, stats = {}, {}
    for take in ('R06', 'P16'):
        series[take], stats[take] = native(program, take)
    assert [len(series[k]) for k in ('R06','P16')] == [12618,5015]
    regressions=[]
    for take,s in stats.items():
        for key,v in s['allValues'].items():
            if v['comparable']!=s['rows'] or v['within']!=s['rows']:
                if take!='R06' or key not in ('VLLightmapVolume.color','VLLightmapVolume.intensity'):
                    regressions.append([take,key,v['comparable'],v['within']])
    if regressions:
        raise ValueError(f'人物或后处理逐时刻回归失败 {regressions}')
    native_bins = {take:defaultdict(list) for take in series}
    times = {}
    for take, rows in series.items():
        times[take] = [r['t'] for r in rows]
        for row in rows:
            native_bins[take][math.floor(row['t']*FPS)].append(row)
    rim_path = ROOT / 'manifest/task003-rim-volume.json'
    rim = read(rim_path)
    assert rim['programSHA256'] == sha(program.program_path)
    rim_counts = Counter()
    bracket_counts = defaultdict(Counter)
    anchors = []
    max_ties = 0
    terminal = None
    with FRAMES.open('wb') as raw, gzip.GzipFile(fileobj=raw, filename='', mtime=0, mode='wb', compresslevel=6) as gz:
        for i, frame in enumerate(output['frames']):
            t = i/FPS
            vals, base, owners, stack = program.evaluate(t)
            assert frame['time']==t and frame['evaluatedTime']==min(t,program.clock['heldDirectorTime'])
            assert frame['frame']==i and frame['params']==as_blocks(vals)
            assert frame['baselineFields']==sorted(base) and frame['unknownFields']==sorted(program.fields-vals.keys())
            assert rim['frames'][i]['frame']==i
            for k in ('rimAngle','rimColor','rimPower','rimBaseColorRatio'):
                if k in rim['frames'][i]:
                    assert delta(k, vals['VLActorParameter.'+k], rim['frames'][i][k]) < 1e-9
                    rim_counts[k]+=1
            max_ties = max(max_ties,max(Counter(p for p,_,_,_ in stack).values()))
            refs = {take:reference(rows,times[take],t,program.edges,stats[take]['fieldOrder']) for take,rows in series.items()}
            for take, r in refs.items():
                bracket_counts[take][r['kind']]+=1
            if i in (0,15,555,2100,2375,4659):
                anchors.append(dict(frame=i,t=t,light=vals['VLActorParameter.lightColor'],EV=vals['ColorAdjustments.postExposure'],
                                    references={take:dict(kind=r['kind'], frames=r['frames'], ts=r['ts'],
                                    lightOrEV=r['observed'][stats[take]['fieldOrder'].index('VLActorParameter.lightColor' if take=='R06' else 'ColorAdjustments.postExposure')] if r['observed'] else None) for take,r in refs.items()}))
            if i == TOTAL_FRAMES-1:
                counter,*_=program.evaluate(t,hold=False)
                terminal=dict(lastClipEnd=max(program.edges),time=t,evaluatedTime=frame['evaluatedTime'],
                              heldEV=vals['ColorAdjustments.postExposure'],heldLight=vals['VLActorParameter.lightColor'],
                              unwrappedCounterexample=dict(EV=counter['ColorAdjustments.postExposure'],light=counter['VLActorParameter.lightColor']),
                              activeRoutes=[r for _,_,_,r in stack if r is not None], directorClock=program.clock,
                              staticVolumes=[vid for _,_,vid,r in stack if r is None], exposedOriginalStack=None)
            rec=dict(frame=i,time=t,evaluatedTime=frame['evaluatedTime'],params=frame['params'],baselineFields=sorted(base),unknownFields=frame['unknownFields'],
                     layers=[dict(priority=p,weight=w,volume=vid,route=r) for p,w,vid,r in stack],
                     owners=owners,references=refs,native={take:bins[i] for take,bins in native_bins.items()})
            gz.write((json.dumps(rec,ensure_ascii=False,separators=(',',':'),allow_nan=False)+'\n').encode())
    f2375=anchors[-2]
    assert f2375['light']==[.25,.25,.25,1] and f2375['EV']==-1.
    assert f2375['references']['R06']['lightOrEV']==f2375['light'] and f2375['references']['P16']['lightOrEV']==-1
    # 另在半帧、交叠及片段左右评价两侧；端点用源 double 算术，保留亚帧间隙。
    probes={}
    for i,c in enumerate(program.routes):
        f=c['timing']; start=f['m_Start']; end=start+f['m_Duration']
        if c['timeline']=='all-001_Light' and abs(start*30 % 1-.5)<1e-7 and 'halfFrame' not in probes:
            probes['halfFrame'] = dict(route=i,time=start,weight=program.clipweight(f,start))
        if f['m_BlendInDuration']>0 and 'overlap' not in probes:
            t=start+f['m_BlendInDuration']/2
            probes['overlap']=dict(route=i,time=t,layers=program.layers(t,LAYER_MASK))
        if f['m_EaseInDuration']>0 and 'ease' not in probes:
            probes['ease']=dict(route=i,samples=[[t,program.clipweight(f,t)] for t in
                               [math.nextafter(start,-math.inf),start,start+f['m_EaseInDuration']/2,
                                start+f['m_EaseInDuration'],math.nextafter(end,-math.inf),end]])
    native_file=ROOT.parent/'il2cpp_re/GameAssembly_mem.dll'
    regions={}
    with native_file.open('rb') as f:
        import hashlib
        for name,rva,size,expected in [
            ('FlareParameter.Interp',0x7A21C00,0x296,'30d6113d7c8362053e99abdf7688c6ac4adf8c548af7fb7d4f96370e43d46666'),
            ('CampusVolumeTimelineMixerBehaviour.ProcessFrame',0x2ABF340,0x366,'c95ffa1ab4464d93697890df6833db08e7b63afbba04358b38a4864a616c1167'),
            ('VLActorParameter.ctor.prefix',0x7A277C0,0x63e,'833ed12ae4dc1532540802cb0a1cfea44d2e8759a839fc496f3c8ffaf123f76f'),
            ('TimelineAsset.get_duration',0x7C1AC50,0xcb,'20e6de2160a8e4aa3a2055bcc88f65a84cee9a7c973fb9f43450a6aa7b5686bf')]:
            f.seek(rva); actual=hashlib.sha256(f.read(size)).hexdigest()
            assert actual==expected
            regions[name]=dict(rva=hex(rva),length=size,sha256=actual)
    old_rim=OUT/'TASK003-MIC.json'
    timeline_scripts=VOLUME.parent/'unpacked-timeline-20261205/unity-actor-full-baseline/project/Assets/SourcePackages/Timeline/Runtime'
    inputs=[program.program_path,ATLAS,R06,P16,P16_FLARE,rim_path,VOLUME/'R03-expectations.py',PLAYER,old_rim,
            timeline_scripts/'TimelineAsset.cs',timeline_scripts/'DiscreteTime.cs',
            CLOSURE/'fields.jsonl.gz',CLOSURE/'source-lock.json',ROOT.parent/'tools/studio_pipeline/catalog.py',
            VOLUME/'R03V2-consumed-01/baseline-check.json',VOLUME/'P16-monitor-initial-values.json',
            VOLUME/'paraffin-vs-P16.json',VOLUME.parent/'R03-volume-fields.json',Path(__file__),
            ROOT/'tools/build_mod2_actor_params.py', VOLUME/'R06-whole-song/activation-order-candidate.json',
            VOLUME/'R06-whole-song/authored-priority-tie-candidate.json',
            ROOT/'project/Library/PackageCache/com.unity.render-pipelines.universal@14.0.12/Runtime/Overrides/ShadowsMidtonesHighlights.cs']
    receipts=read(ATLAS)
    bundle_map={cab:bundle for bundle,cabs in receipts['bundleFiles'].items() for cab in cabs}
    cabs={r['volume'].rsplit(':',1)[0] for r in program.routes}
    cabs.update(k.rsplit(':',1)[0] for k in program.source['components'])
    cabs.update(v['sourceRef'].rsplit(':',1)[0] for row in program.overrides.values() for v in row.values()
                if isinstance(v,dict) and v.get('sourceRef'))
    # 两段同时起始，实际观测可以区分部分注册次序；不可用结果拟合游戏排序。
    lightmap_rows=[]
    for row in series['R06']:
        indices=[stats['R06']['fieldOrder'].index('VLLightmapVolume.'+k) for k in ('color','intensity')]
        if any(delta('VLLightmapVolume',row['expected'][j],row['actual'][j])>TOL for j in indices):
            t=row['t']
            layers=[dict(route=i, volume=vid, effectivePriority=p, effectiveWeight=w,
                         serializedPriority=program.routes[i]['initialVolumePriority'],
                         startTime=program.routes[i]['startTime'],
                         sourceTarget=[program.overrides[vid].get('VLLightmapVolume.'+k) for k in ('color','intensity')])
                    for p,w,vid,i in program.layers(t,LAYER_MASK) if i is not None
                    and 'VLLightmapVolume.color' in program.overrides[vid]]
            lightmap_rows.append(dict(engineFrame=row['frame'],time=t,layers=layers,
                                      actual=[row['actual'][j] for j in indices],predicted=[row['expected'][j] for j in indices]))
    rim_index=stats['R06']['fieldOrder'].index('VLActorParameter.rimPower')
    gap,=[row for row in series['R06'] if row['frame']==30571]
    values,base,owners,stack=program.evaluate(gap['t'])
    assert owners['VLActorParameter.rimPower']==['level4:716'] and 'VLActorParameter.rimPower' not in base
    assert values['VLActorParameter.rimPower']==gap['actual'][rim_index]==30
    saved=dict(schema='uma.task004.volume/2',frames=TOTAL_FRAMES,inputs={str(p):sha(p) for p in inputs},
               products={str(p):sha(p) for p in [OUT_JSON, FRAMES]}, prechange=str(OUT/'TASK004-VOLUME-PRECHANGE.json'),
               routeCount=len(program.routes),routeSource='original-volume-program.json.gz#/clips; zero-based route',
               assetKey='[bundleFromCAB[CAB], CAB, decimal pathID] for each CAB:pathID',
               bundleFromCAB={cab:bundle_map[cab] for cab in sorted(cabs)},
               withProfile=sum(bool(program.source['volumes'][r['volume']]['profile']) for r in program.routes),
               profileAbsent=[i for i,r in enumerate(program.routes) if not program.source['volumes'][r['volume']]['profile']],
               nativeRegionsArchive=regions,archiveIdentity=receipts['native']['archivePE'],installedParity=None,
               liveScenePlayerLayers=program.player,
               repairedRimPower=dict(engineFrame=gap['frame'],time=gap['t'],source=values['VLActorParameter.rimPower'],
                                     observed=gap['actual'][rim_index],owners=owners['VLActorParameter.rimPower'],
                                     componentKey=[PLAYER.name,'sharedassets2.assets','41'],profileKey=[PLAYER.name,'sharedassets2.assets','49'],
                                     formerCtorCandidate=8, originalRuntimeVolumeInstancePointer=None),
               cpuTakeStages={'P16':'EA-20261203-P16, Game3DManager Playing, volume_after_update.managerStack; flare <i?3x12f', 'R06':'LD-20261203-R06 r05_actor_volume_after_update, Game3DManager.managerStack'},
               native=stats,frameBrackets=bracket_counts,anchors=anchors,terminal=terminal,sourceBoundaryProbes=probes,
               baselineSources=program.origins,rimSourceOnlyGridCoverage=rim_counts,
               task003RimOriginalCoverage=read(old_rim)['MIC03']['authoredVsNativeR06'],
               comparison='Native expected independently evaluated at original directorTime, A=full authored, B=baseline-dependent, U=source unknown. Texture equality only compares captured name. Exact enum/int/bool, other float component max absolute <=1e-4 in source units.',
               frameLedger='Exactly 4660 JSON rows. Native raw values, flags and continuous-time predictions grouped by floor(t*30), vector columns in native[take].fieldOrder. Grid bracket S=both sides identical, I=linear estimate, U=unavailable. A source edge anywhere between adjacent observations disables interpolation. Out of range null.',
               order={'maximumEqualPriorityLayersOnGrid':max_ties,
                      'model':'Equal effective priorities use stable source enumeration; actual VolumeManager registration history unavailable. Archived alternatives measured only as candidates.',
                      'archiveActivationOrder':read(VOLUME/'R06-whole-song/activation-order-candidate.json')['counts'],
                      'archiveInitialPriorityTie':read(VOLUME/'R06-whole-song/authored-priority-tie-candidate.json')['counts']},
               extraLightmapDiscrepancies=lightmap_rows,
               limitations=['Serialized binding and profile payloads EXACT_ORIGINAL. CPU evaluation is a measured reconstruction. Baselines are explicitly separated from authored overrides. Archived native method versions are not paired to the recorded take.',
                            'Snapshot volume weights on animated targets are overwritten by the mixer. Empty Crowd profiles have no post-processing payload. Stack after director wrap/stop, final material/GPU constants, rendering order, and actual terminal F02 image remain unmeasured.'])
    REPORT.write_text(json.dumps(saved,indent=2,ensure_ascii=False,allow_nan=False),encoding='utf8')
    print('frames',sha(FRAMES),'anchors',anchors)
    for take in series:
        misses={k:(v['within'],v['comparable'],v['worst']['error'] if v['worst'] else None)
                for k,v in stats[take]['allValues'].items() if v['within'] < v['comparable']}
        print(take,'outside threshold',misses)


if __name__=='__main__':
    main()

