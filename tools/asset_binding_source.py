"""BASE01–07 原始对象读取；仅从当前 Bundle 取值，不从验收契约填充结果。"""
from collections import Counter
import math
import numpy as np


def object_id(o):
    return o.assets_file.name + ':' + str(o.path_id)


def pointer(owner, ptr):
    if not ptr or not ptr.get('m_PathID'):
        return None
    fid = ptr.get('m_FileID', 0)
    f = owner.assets_file
    if fid < 0 or fid > len(f.externals):
        raise ValueError(f'无效的 m_FileID {fid} in {f.name}')
    name = f.name if fid == 0 else f.externals[fid - 1].path.rsplit('/', 1)[-1]
    return name + ':' + str(ptr['m_PathID'])


def json_value(value):
    """保全 Unity 标量；标准 JSON 用字符串携带非有限浮点与 int64 对象 ID。"""
    if isinstance(value, dict):
        return {k: str(v) if k == 'm_PathID' else json_value(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [json_value(v) for v in value]
    if isinstance(value, float) and not math.isfinite(value):
        return 'NaN' if math.isnan(value) else 'Infinity' if value > 0 else '-Infinity'
    return value


class SourceIndex:
    """34 个已锁输入的实际 SerializedFile；未提供的外部 CAB 保留其文件名。"""
    def __init__(self, bundles):
        self.files = {}
        self.objects = {}
        for bundle in bundles:
            for cab in bundle.serial_by_name:
                if cab in self.files:
                    raise ValueError('SerializedFile 归属不唯一: ' + cab)
                self.files[cab] = bundle
            self.objects.update((object_id(o), o) for o in bundle.all_objects())

    def key(self, ref):
        if ref is None:
            return None
        cab, pid = ref.rsplit(':', 1)
        bundle = self.files.get(cab)
        return [bundle.key if bundle else None, cab, pid]

    def script(self, owner, tree):
        script = self.objects.get(pointer(owner, tree.get('m_Script')))
        if script is None:
            return owner.type.name
        data = script.read_typetree()
        return '.'.join(filter(None, [data.get('m_Namespace'), data.get('m_ClassName')]))


def referenced_fields(owner, value, prefix=''):
    """枚举序列化对象中所有嵌套 PPtr，保留每条引用的原始字段路径。"""
    if isinstance(value, dict):
        if 'm_PathID' in value and 'm_FileID' in value:
            yield prefix, pointer(owner, value)
        else:
            for k, v in value.items():
                yield from referenced_fields(owner, v, prefix + '.' + k if prefix else k)
    elif isinstance(value, (list, tuple)):
        for i, v in enumerate(value):
            yield from referenced_fields(owner, v, f'{prefix}[{i}]')


def scan_hierarchy(bundle, index):
    from build_asset_binding_manifest import local_matrix
    objects = {object_id(o): o for o in bundle.all_objects()}
    gos = {k: o.read_typetree() for k, o in objects.items() if o.type.name == 'GameObject'}
    transforms = {k: o.read_typetree() for k, o in objects.items()
                  if o.type.name in ('Transform', 'RectTransform')}
    go_tr = {pointer(objects[k], t['m_GameObject']): k for k, t in transforms.items()}
    if len(go_tr) != len(transforms):
        raise ValueError('Transform 与 GameObject 非一对一: ' + bundle.key)
    cache = {}

    def visit(key, stack):
        if key in cache:
            return cache[key]
        if key in stack:
            raise ValueError('父链环: ' + key)
        stack = stack | {key}
        go = gos[key]
        tr_key = go_tr.get(key)
        local = None
        parent = None
        lm = np.eye(4)
        if tr_key:
            tr = transforms[tr_key]
            local = [[tr[field][axis] for axis in axes] for field, axes in
                     [('m_LocalPosition', 'xyz'), ('m_LocalRotation', 'xyzw'), ('m_LocalScale', 'xyz')]]
            lm = local_matrix(*local)
            father = pointer(objects[tr_key], tr['m_Father'])
            if father:
                if father not in transforms:
                    raise ValueError('父 Transform 未加载: ' + father)
                parent = pointer(objects[father], transforms[father]['m_GameObject'])
        parent_row = visit(parent, stack) if parent else None
        wm = np.array(parent_row['world_matrix']).reshape(4, 4) @ lm if parent_row else lm
        path = (parent_row['full_path'] + '/' if parent_row else '') + go['m_Name']
        components = [pointer(objects[key], c['component']) for c in go['m_Component']]
        classes = []
        for c in components:
            co = index.objects.get(c)
            classes.append((index.script(co, co.read_typetree())
                            or co.type.name) if co and co.type.name == 'MonoBehaviour'
                           else co.type.name if co else 'UNLOADED_EXTERNAL')
        row = dict(bundle=bundle.key, go=key, tr=tr_key, parent=parent, path=path,
                   local=local, active=bool(go['m_IsActive']), component_keys=components, component_object_keys=[index.key(c) for c in components],
                   parent_key=index.key(parent), transform_key=index.key(tr_key),
                   components=classes, cab=objects[key].assets_file.name,
                   path_id=str(objects[key].path_id),
                   object_key=[bundle.key, objects[key].assets_file.name, str(objects[key].path_id)],
                   transform_path_id=tr_key.rsplit(':', 1)[-1] if tr_key else None,
                   transform_type=objects[tr_key].type.name if tr_key else None,
                   name=go['m_Name'], full_path=path,
                   parent_path=parent_row['full_path'] if parent_row else '',
                   local_pos=local[0] if local else None,
                   local_rot=local[1] if local else None,
                   local_scale=local[2] if local else None,
                   local_matrix=lm.reshape(-1).tolist() if local else None,
                   world_matrix=wm.reshape(-1).tolist() if local else None,
                   world_pos=wm[:3, 3].tolist() if local else None,
                   world_scale=np.linalg.norm(wm[:3, :3], axis=0).tolist() if local else None,
                   matrix_layout='row-major; column vectors; world=parent@local; authoritative affine (includes shear)',
                   source_status='EXACT_ORIGINAL',
                   source_anchor=key + '/m_Component; ' + str(tr_key) + '/m_Father/localTRS')
        cache[key] = row
        return row

    return [visit(k, set()) for k in gos]


def scan_timelines(bundle, hierarchy, source):
    from build_asset_binding_manifest import TIMELINE_TO_MODULE
    objects = source.objects
    trees = {}

    def tree(k):
        if k not in trees:
            trees[k] = objects[k].read_typetree()
        return trees[k]

    def cls(k):
        o = objects[k]
        return (source.script(o, tree(k))
                if o.type.name == 'MonoBehaviour' else o.type.name)

    def markers(k):
        if not k:
            return []
        o = objects[k]
        return [dict(id=mk, time=tree(mk).get('m_Time'), type=cls(mk),
                     object_key=source.key(mk), raw=json_value(tree(mk)), source_status='EXACT_ORIGINAL')
                for p in tree(k).get('m_Markers', {}).get('m_Objects', [])
                for mk in [pointer(o, p)]]

    node_index = {n['go']: n for n in hierarchy}
    comp_index = {c: n for n in hierarchy for c in n['component_keys']}
    result = {'schema_version': 2, 'timelines': []}
    for director in bundle.all_objects():
        did = object_id(director)
        if director.type.name != 'PlayableDirector':
            continue
        dt = tree(did)
        tk = pointer(director, dt['m_PlayableAsset'])
        if tk not in objects or 'm_Tracks' not in tree(tk):
            continue
        tl = tree(tk)
        bindings = {pointer(director, b['key']): pointer(director, b['value'])
                    for b in dt['m_SceneBindings']}
        exposed_bindings = {str(pair[0]): pointer(director, pair[1])
                            for pair in dt.get('m_ExposedReferences', {}).get('m_References', [])}
        director_go = pointer(director, dt['m_GameObject'])
        rows = []
        seen = set()

        def walk(k, inherited_muted=False):
            if k in seen:
                raise ValueError('重复轨道: ' + k)
            seen.add(k)
            o = objects[k]
            t = tree(k)
            target = bindings.get(k)
            has_key = k in bindings
            kind = 'static' if target else 'explicit_null' if has_key else 'no_scene_key'
            target_node = None
            if target:
                owner_node = node_index.get(target) or comp_index.get(target)
                target_node = dict(object_key=source.key(target), id=target,
                                   type=objects[target].type.name if target in objects else 'UNLOADED_EXTERNAL',
                                   path_id=target.rsplit(':', 1)[-1],
                                   name=owner_node['name'] if owner_node else None,
                                   go=owner_node['go'] if owner_node else None,
                                   full_path=owner_node['full_path'] if owner_node else None,
                                   source_status='EXACT_ORIGINAL')
            clips = []
            deps = []
            clip_classes = Counter()
            for index, c in enumerate(t.get('m_Clips', [])):
                asset = pointer(o, c['m_Asset'])
                at = tree(asset) if asset in objects else None
                refs, exposed = {}, {}
                if at:
                    for field, value in at.items():
                        if isinstance(value, dict) and 'm_PathID' in value and field not in ('m_GameObject', 'm_Script'):
                            refs[field] = pointer(objects[asset], value)
                        elif isinstance(value, dict) and 'exposedName' in value:
                            exposed[field] = exposed_bindings.get(
                                str(value['exposedName']), pointer(objects[asset], value.get('defaultValue')))
                nested = dict(referenced_fields(objects[asset], at)) if at is not None else {}
                clip = json_value(c)
                clip.update(index=index, asset=asset, refs=refs, exposed=exposed,
                            asset_key=source.key(asset), asset_raw=json_value(at),
                            animation_curves=source.key(pointer(o, c.get('m_AnimationCurves'))),
                            reference_keys={f: source.key(v) for f, v in nested.items()},
                            exposed_keys={f: source.key(v) for f, v in exposed.items()}, interval=[c['m_Start'], c['m_Start'] + c['m_Duration']],
                            interval_semantics='[start,end); double seconds; extrapolation/mix retained in raw fields',
                            source_status='EXACT_ORIGINAL')
                clips.append(clip)
                clip_cls = cls(asset) if asset in objects else 'UNLOADED_EXTERNAL'
                clip_classes[clip_cls] += 1
                links = {'m_Asset': asset, **{'asset.' + f: v for f, v in nested.items()},
                         **{'exposed.' + f: v for f, v in exposed.items()},
                         'm_AnimationCurves': pointer(o, c.get('m_AnimationCurves'))}
                for field, ref in links.items():
                    if ref:
                        dep = objects.get(ref)
                        deps.append(dict(id=ref, object_key=source.key(ref), clip_index=index, field=field,
                                         kind=cls(ref) if dep else 'UNLOADED_EXTERNAL',
                                         name=tree(ref).get('m_Name') if dep and dep.type.name not in
                                         ('Texture2D', 'Mesh', 'AnimationClip', 'AudioClip', 'Cubemap') else None,
                                         path_id=ref.rsplit(':', 1)[-1]))
            muted = bool(t.get('m_Muted', False))
            parent = pointer(o, t.get('m_Parent'))
            script = cls(k)
            row = dict(id=k, object_key=source.key(k),
                       timeline=tl['m_Name'], timeline_name=tl['m_Name'], parent=parent,
                       name=t.get('m_Name'), track_name=t.get('m_Name'),
                       track_path_id=str(o.path_id), track_cab=o.assets_file.name,
                       script=script, track_script=script, scriptRef=pointer(o, t.get('m_Script')),
                       parent_group=tree(parent).get('m_Name') if parent in objects else None,
                       muted=t.get('m_Muted', 0), effective_muted=inherited_muted or muted,
                       raw=json_value(t), parent_key=source.key(parent), sceneBinding=target, hasKey=has_key, binding_kind=kind,
                       binding_type={'static': 'STATIC_SCENE_BINDING', 'explicit_null': 'EXPLICIT_NULL',
                                     'no_scene_key': 'NO_SCENE_KEY'}[kind],
                       binding_target=target_node, targetGo=target_node['go'] if target_node else None,
                       targetPath=target_node['full_path'] if target_node else None,
                       markers=markers(k), clips=clips, clip_count=len(clips),
                       marker_count=len(markers(k)), clip_classes=dict(clip_classes),
                       clip_dependencies=deps,
                       time_span=[min((c['m_Start'] for c in clips), default=None),
                                  max((c['interval'][1] for c in clips), default=None)],
                       target_module=TIMELINE_TO_MODULE.get(tl['m_Name'], '04_Timeline'),
                       original_ownership=dict(director=did, timeline=tk, parent=parent,
                           director_key=source.key(did), timeline_key=source.key(tk), parent_key=source.key(parent),
                           scene_binding_kind=kind, scene_target_key=source.key(target),
                           exposed_ref_count=sum(len(c['exposed']) for c in clips), group=script.endswith('.GroupTrack')),
                       offline_consumption={'status': 'NOT_ESTABLISHED', 'scope': 'source extraction only'},
                       runtime_integration={'status': 'NOT_ESTABLISHED', 'scope': 'not a runtime replay test'},
                       m1_m9_status='未验证逐轨消费者', source_status='EXACT_ORIGINAL',
                       source_anchor=k + '/m_Clips/m_Markers/m_Parent; ' + did + '/m_SceneBindings')
            row['clipCurves'] = {str(i): pointer(o, c['m_Curves']) for i, c in enumerate(t.get('m_Clips', []))
                                 if pointer(o, c.get('m_Curves'))}
            row['animationCurveKeys'] = {str(c['index']): c['animation_curves'] for c in clips if c['animation_curves']}
            for field in ('m_AnimClip', 'm_Curves'):
                if pointer(o, t.get(field)):
                    row[field] = pointer(o, t[field])
            if 'm_InfiniteClip' in t:
                row['m_InfiniteClip'] = pointer(o, t['m_InfiniteClip'])
            rows.append(row)
            for child in t.get('m_Children', []):
                walk(pointer(o, child), inherited_muted or muted)

        for p in tl['m_Tracks']:
            walk(pointer(objects[tk], p))
        mk = pointer(objects[tk], tl['m_MarkerTrack'])
        result['timelines'].append(dict(
            id=tk, name=tl['m_Name'], path_id=str(objects[tk].path_id), director=did,
            director_path_id=str(director.path_id), director_gameobject=tree(director_go)['m_Name'],
            fps=tl['m_EditorSettings']['m_Framerate'], markerTrack=mk, markers=markers(mk),
            object_key=source.key(tk), director_key=source.key(did), marker_track_key=source.key(mk),
            raw=json_value(tl), director_raw=json_value(dt), root_track_count=len(tl['m_Tracks']),
            track_count=len(rows), clip_count=sum(r['clip_count'] for r in rows),
            marker_count=sum(r['marker_count'] for r in rows), timeline_marker_count=len(markers(mk)),
            timeline_marker_classes=dict(Counter(m['type'] for m in markers(mk))),
            tracks=rows, source_status='EXACT_ORIGINAL'))
    tls = result['timelines']
    result['summary'] = dict(timelines=len(tls), tracks=sum(t['track_count'] for t in tls),
                             clips=sum(t['clip_count'] for t in tls),
                             track_markers=sum(t['marker_count'] for t in tls),
                             timeline_markers=sum(t['timeline_marker_count'] for t in tls))
    result['summary']['markers_total'] = result['summary']['track_markers'] + result['summary']['timeline_markers']
    return result
