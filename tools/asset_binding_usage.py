"""BASE05：在明确的样本范围内逐轨连接离线消费者，保留原始入边。"""
from collections import defaultdict
import json

from asset_binding_source import referenced_fields


def read(root, name):
    return json.loads((root / name).read_bytes())


def code_anchor(root, path, token):
    matches = [i for i, line in enumerate((root / path).read_text('utf-8-sig').splitlines(), 1)
               if token in line and not line.lstrip().startswith(('/', '*'))]
    return [f'{path}:{i}' for i in matches]


def attach_consumers(root, catalog, atlas):
    fixtures = {str(e['equipmentID']): i for i, e in
                enumerate(read(root, 'data/equipment_lights_4660.json')['fixtures'])}
    crowd = {str(t['pathID']): (i, t) for i, t in enumerate(read(root, 'data/mod5/tracks.json')['tracks'])}
    shots = read(root, 'shots.json')['shots']
    audits = {t['id']: t for t in atlas['trackRows']}
    if {r['id'] for t in catalog['timelines'] for r in t['tracks']} != set(audits):
        raise ValueError('消费者审计与源轨道键集合不同')
    m1 = code_anchor(root, 'project/Assets/Editor/Modules/M1_RigCameraSyncModule.cs', '"shots.json"')
    m5 = code_anchor(root, 'project/Assets/Editor/Modules/M5_StageLightsModule.cs', '"equipment_lights_4660.json"')
    for tl in catalog['timelines']:
        for row in tl['tracks']:
            evidence, consumers = [], []
            pid = row['track_path_id']
            if tl['name'] == 'all-001_Equipment' and pid in fixtures:
                evidence.append(f'data/equipment_lights_4660.json#/fixtures/{fixtures[pid]}/equipmentID')
                consumers.extend(m5)
            if tl['name'] in ('all-001_Crowd', 'all-001_AudiencePenlight', 'all-001_Mob') and pid in crowd:
                i, cached = crowd[pid]
                expected = [(c['m_Start'], c['m_Duration'], c['m_Asset']['m_PathID']) for c in row['clips']]
                actual = [(c['start'], c['duration'], str(c['assetPathID'])) for c in cached['clips']]
                if actual == expected:
                    evidence.append(f'data/mod5/tracks.json#/tracks/{i}')
            if tl['name'] == 'all-001_Camera':
                for c in row['clips']:
                    anim = c['reference_keys'].get('m_Clip')
                    if not anim or anim[:2] != row['object_key'][:2]:
                        continue
                    for i, shot in enumerate(shots):
                        cache = shot.get('animation') or {}
                        if anim[2] == str(cache.get('clipId')) and c['m_Start'] == cache.get('start'):
                            evidence.append(f'shots.json#/shots/{i}/animation')
                            consumers.extend(m1)
            audit = audits[row['id']]
            row['consumer_audit'] = dict(case=audit['case'], status=audit['audit_status'],
                                         anchor=f"MASTER-ATLAS-CONTRACT.json#/trackRows (id={row['id']})",
                                         scope='总审计的逐轨命题；本轮未重新验证下游运行时行为')
            row['offline_consumption'] = dict(status='CACHE_ROW_JOINED' if evidence else 'NOT_ESTABLISHED',
                                             evidence=evidence, scope='已核对设备/观众/镜头缓存；其余见逐轨历史审计')
            row['runtime_integration'] = dict(status='CACHE_READER_IN_SOURCE' if consumers else 'NOT_ESTABLISHED',
                                             evidence=sorted(set(consumers)), replay_observed=False,
                                             scope='消费者源码接入；未测逐轨运行时重放')
            row['m1_m9_status'] = row['runtime_integration']['status']


def bundle_usage(root, index, bundles, catalog, atlas):
    refs = defaultdict(list)
    file_edges = defaultdict(list)
    target_refs = defaultdict(list)
    target_fields = {}
    source = 'tln_live_all-001'
    for bundle in bundles:
        for cab, sf in bundle.serial_by_name.items():
            for fid, ext in enumerate(sf.externals, 1):
                dest = ext.path.rsplit('/', 1)[-1]
                if dest in index.files and index.files[dest] is not bundle:
                    file_edges[index.files[dest].key].append(
                        dict(bundle=bundle.key, file=cab, fileID=fid, path=ext.path))
    for tl in catalog['timelines']:
        for row in tl['tracks']:
            target = row['sceneBinding']
            if target in index.objects:
                if target not in target_fields:
                    obj = index.objects[target]
                    target_fields[target] = list(referenced_fields(obj, obj.read_typetree()))
                for field, ref in target_fields[target]:
                    key = index.key(ref)
                    if key and key[0] is not None and key[0] != source:
                        target_refs[key[0]].append(dict(track=row['object_key'], target=index.key(target),
                                                       field=field, reference=key))
            for d in row['clip_dependencies']:
                owner = d['object_key'][0]
                if owner is not None and owner != source:
                    refs[owner].append(dict(track=row['object_key'], clip=d['clip_index'],
                                            playable=row['clips'][d['clip_index']]['asset_key'],
                                            field=d['field'], target=d['object_key']))
    legacy = {r['bundle']: r for r in atlas['detail']['legacyOrphanBundles']}
    scope = ('34 个输入的 SerializedFile.externals；15 个导演、768 轨的 5196 个 clip、'
             'Playable 全部嵌套 PPtr、exposed 引用与 438 个静态绑定目标的直接序列化引用；历史 12 项另附契约逐包记录。')
    rows = []
    for bundle in bundles:
        key = bundle.key
        previous = legacy.get(key)
        edges = refs[key]
        anchors = []
        if key.startswith('t_evm_chr-'):
            token = '"eye-decoded.bin"' if '-eye_' in key else '"reflection-decoded.bin"'
            anchors = code_anchor(root, 'project/Assets/Editor/Modules/M2_ActorMaterialModule.cs', token)
        elif key == atlas['crowd']['bundle']:
            anchors = code_anchor(root, 'project/Assets/Editor/Modules/M7_CrowdAndBeamsModule.cs', '"crowd_layout_7142.json"')
        offline = {'status': 'NOT_ESTABLISHED', 'evidence': []}
        if previous:
            offline = {'status': previous['source_status'], 'scope': previous['role'],
                       'evidence': previous['evidence'], 'basis': '权威总审计；实际源引用另列 incoming_clip_references'}
        rows.append(dict(bundle=key, files=sorted(bundle.serial_by_name), previously_classed_orphan=bool(previous),
                         incoming_clip_references=edges, incoming_target_references=target_refs[key],
                         incoming_file_declarations=file_edges[key],
                         search_scope=scope, offline_consumption=offline,
                         runtime_integration=dict(status='CACHE_READER_IN_SOURCE' if anchors else 'NOT_ESTABLISHED',
                                                  evidence=anchors, replay_observed=False),
                         source_status='EXACT_ORIGINAL', source_scope='文件归属、externals 声明和已枚举的片段引用'))
    return dict(schema_version=2, search_scope=scope, bundles=rows)


def write_usage_report(path, usage):
    lines = ['# all-001 资产归属和消费证据', '', usage['search_scope'], '',
             '文件级声明只说明依赖文件。对象级入边保留轨、片段序号、Playable、字段和完整目标键。详细记录见 bundle-usage-evidence.json。', '',
             '| 曾列为孤儿的包 | 片段对象入边 | 绑定目标入边 | 外部文件声明 | 离线证据 | 运行时接入证据 |',
             '| --- | ---: | ---: | ---: | --- | --- |']
    for r in usage['bundles']:
        if r['previously_classed_orphan']:
            off = r['offline_consumption']
            runtime = r['runtime_integration']['evidence']
            lines.append(f"| {r['bundle']} | {len(r['incoming_clip_references'])} | {len(r['incoming_target_references'])} | {len(r['incoming_file_declarations'])} | "
                         f"{off['status']} · {off.get('scope', '')} | {', '.join(runtime) or '在本次检索范围内未建立'} |")
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')

