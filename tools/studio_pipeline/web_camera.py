"""Apply a Cinemachine height binding to the source camera keys in Unity space."""
import base64
import gzip
import hashlib
import json
from pathlib import Path

import numpy as np


def _checked(path, name):
    raw = (path / name).read_bytes()
    if hashlib.sha256(raw).hexdigest() != name.partition('.')[0]:
        raise ValueError('Invalid camera input digest: ' + name)
    return raw


def _actor_pivot(assets, ref):
    actor = json.loads(_checked(assets, ref if isinstance(ref, str) else ref['asset']))
    nodes = actor['nodes']
    markers = [n for n in nodes if n['name'] == 'BodyScaleRatio_DIS']
    if len(markers) != 1 or actor.get('motionReveals'):
        return None
    # BodyScaleRatio_DIS encodes a unit ratio in one decimetre. Never derive
    # performer scale from the image, the camera trajectory or a song profile.
    scale = markers[0]['trs'][1] / 0.1
    if not np.isfinite(scale) or scale <= 0:
        return None
    offset = 0
    hip = None
    animated = set()
    for index, channel, width in actor['channels']:
        animated.add(index)
        if nodes[index]['name'] == 'Hips' and channel == 0 and width == 3:
            hip, ancestor = offset, nodes[index]['parent']
        offset += width
    if hip is None or offset + 3 > actor['stride']:
        return None
    # A nontrivial parent requires a full actor hierarchy evaluation.
    while ancestor >= 0:
        node = nodes[ancestor]
        if ancestor in animated or node['trs'] != [0, 0, 0, 0, 0, 0, 1, 1, 1, 1]:
            return None
        ancestor = node['parent']
    raw = _checked(assets, actor['motion'])
    if actor['motion'].endswith('.gz'):
        raw = gzip.decompress(raw)
    data = np.frombuffer(raw, '<f4').reshape(actor['frames'], actor['stride'])
    layout = data[:, offset:offset + 3].astype(float)
    layout[:, [0, 2]] += data[:, [hip, hip + 2]]
    return scale, np.arange(actor['frames']) / actor['fps'], layout


def _controllers(config, entry):
    table = config.get('bundleInputs')
    if not table and config.get('actorRoot'):
        table = Path(config['actorRoot']) / 'bundle-inputs.d-drive.json'
    if not table or not Path(table).is_file():
        return {}
    records = json.loads(Path(table).read_bytes())['bundles']
    source = next((item for item in records if item['key'] == config['timeline']), None)
    if not source or not Path(source['path']).is_file():
        return {}
    raw = Path(source['path']).read_bytes()
    prefix = base64.b64decode(source['prefix'])
    data = prefix + raw[len(prefix):]
    if (hashlib.sha256(raw).hexdigest() != source['sha256'] or
            hashlib.sha256(data).hexdigest() != source['decodedSha256'] or
            entry['source']['timeline'] not in (source['sha256'], source['decodedSha256'])):
        raise ValueError('Camera timeline digest mismatch')
    import UnityPy
    from performance_programs import bundle_references
    UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
    env = UnityPy.load(data)
    resolve = bundle_references(env)
    result = {}
    cameras = {int(s['virtualCameraId']) for s in entry['shots'] if s.get('virtualCameraId')}
    for obj in env.objects:
        if obj.type.name != 'MonoBehaviour' or obj.path_id not in cameras:
            continue
        camera = obj.read_typetree()
        if 'm_Lens' not in camera or not camera.get('m_Enabled'):
            continue
        owner = resolve(obj.assets_file, camera['m_GameObject'])
        go = owner.read_typetree()
        if not go['m_IsActive']:
            continue
        for part in go['m_Component']:
            component = resolve(owner.assets_file, part['component'])
            if component.type.name != 'MonoBehaviour':
                continue
            c = component.read_typetree()
            link = c.get('_virtualActorController')
            if (not c.get('m_Enabled') or not link or not link['m_PathID']
                    or c.get('_useCampusActorControllerMatrix') != 0):
                continue
            script = resolve(component.assets_file, c['m_Script']).read_typetree()
            if script['m_ClassName'] != 'CampusCinemachineHeightController':
                continue
            actor = resolve(component.assets_file, link).read_typetree()
            if actor['m_Enabled'] and any(b['name'] == 'Hips-PosXZ' for b in actor['_binds']):
                result[str(obj.path_id)] = (actor['index'], component.path_id)
    return result


def bind_camera(config, assets, entry, stage, publish):
    """Keep the original track on unbound shots, unsupported rigs and re-export."""
    w, h = config.get('sourceRasterWidth'), config.get('sourceRasterHeight')
    if w and h and w > 0 and h > 0:
        stage['cinemaProjectionAspect'] = w / h
    if (stage.get('cameraHeightBinding') or stage.get('directorPoseTrack')
            or not stage.get('cameraMotion') or not stage.get('actors')):
        return dict(status='unchanged')
    controls = _controllers(config, entry)
    if not controls:
        return dict(status='no_supported_binding')
    actors = {a.get('track', f'Actor_{i:02}') if isinstance(a, dict) else f'Actor_{i:02}': a
              for i, a in enumerate(stage['actors'])}
    pivots = {}
    original = stage['cameraMotion']
    keys = np.frombuffer(_checked(assets, original), '<f4').reshape(-1, 8).copy()
    used = np.zeros(len(keys), dtype=bool)
    bindings = []
    for shot in entry['shots']:
        a = shot['animation']
        start, count = a['frameOffset'], a['frames']
        span = slice(start, start + count)
        if used[span].any() or len(keys[span]) != count:
            raise ValueError('Camera sample spans overlap or exceed the source')
        used[span] = True
        mode = controls.get(str(shot.get('virtualCameraId')))
        if not mode or not a['speed']:
            continue
        index, component = mode
        role = f'Actor_{index:02}'
        if role not in actors:
            continue
        if role not in pivots:
            pivots[role] = _actor_pivot(assets, actors[role])
        if pivots[role] is None:
            continue
        scale, times, track = pivots[role]
        # Invert live-stage's local clip clock for each authored camera sample.
        clock = a['start'] + (np.arange(count) / a['fps'] + a['firstTime'] - a['clipIn']) / a['speed']
        pivot = np.column_stack([np.interp(clock, times, axis) for axis in track.T])
        keys[span, :3] = pivot + (keys[span, :3] - pivot) * scale
        bindings.append(dict(camera=shot['virtualCameraId'], component=component,
                             actor=role, scale=scale, samples=count))
    if bindings:
        stage['cameraMotion'] = publish(keys.tobytes(), '.bin')
        stage['cameraHeightBinding'] = dict(source=original, bindings=bindings)
    return dict(source=original, result=stage['cameraMotion'], controllers=len(controls),
                applied=len(bindings), bindings=bindings)

