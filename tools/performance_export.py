"""Export native camera controller identities, facial tracks and BC7 overrides for M1."""
import argparse
import base64
import hashlib
import json
import math
import sys
import zlib
from pathlib import Path

import numpy as np
import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler

_local_pipeline = Path(__file__).resolve().parent / 'studio_pipeline'
if _local_pipeline.is_dir():
    sys.path.insert(0, str(_local_pipeline))
else:
    sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tools/studio_pipeline'))
from motion_scalar import ScalarClip
from web_camera import _controllers

UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'


def read(path):
    return json.loads(path.read_bytes())


def digest(data):
    return hashlib.sha256(data).hexdigest()


def single(items):
    result, = items
    return result


def export(cfg, dest, programs, program_id):
    root = Path(cfg['actorRoot'])
    bundles = root / 'bundles'
    dest.mkdir(parents=True, exist_ok=True)
    evidence = {'inputs': {}, 'resources': {}}

    def publish(raw, suffix):
        name = digest(raw) + suffix
        path = dest / name
        if not path.exists():
            path.write_bytes(raw)
        if digest(path.read_bytes()) != digest(raw):
            raise ValueError('Resource mismatch: ' + name)
        evidence['resources'][name] = len(raw)
        return name

    def source(path):
        raw = path.read_bytes()
        evidence['inputs'][str(path)] = digest(raw)
        return raw

    cameras = json.loads(source(Path(cfg['cameraPath'])))
    entry = single(e for e in read(programs / 'catalog.json')['programs'] if e['id'] == program_id)
    stage_raw = source(programs / entry['stage'])
    if digest(stage_raw) != entry['stage'].partition('.')[0]:
        raise ValueError('Invalid stage digest')
    stage = json.loads(stage_raw)
    actor = single(a for a in stage['actors'] if cfg['face'].startswith('mdl_chr_' + a['character'] + '-'))
    track = actor['track']
    controls = _controllers(cfg, entry)
    bindings = []
    for shot, row in zip(cameras['shots'], entry['shots'], strict=True):
        key = shot['cameraKey'][2]
        if key != row['virtualCameraId'] or shot['name'] != row['name'] or shot['start'] != row['start']:
            raise ValueError('Shot identity differs: ' + shot['name'])
        if key in controls:
            idx, component = controls[key]
            role = f'Actor_{idx:02}'
            if role != track:
                raise ValueError('Camera targets another actor: ' + role)
            bindings.append(dict(camera=key, component=component, actor=role))
    if 'cameraHeightBinding' in stage:
        assert bindings == [{k: x[k] for k in ('camera', 'component', 'actor')}
                            for x in stage['cameraHeightBinding']['bindings']]

    # Follow the actor motion asset and its external PPtrs. Texture names alone
    # do not identify an override, nor do they determine its activation interval.
    key, cab, clip_id = cameras['face']['clipKey']
    motion = UnityPy.load(source(bundles / (key + '.unity3d')))
    clip = single(o for o in motion.objects if o.assets_file.name == cab and str(o.path_id) == clip_id)
    motion_def = single(v for o in motion.objects if o.type.name == 'MonoBehaviour'
                        for v in [o.read_typetree()] if str(v.get('faceAnimation', {}).get('clip', {}).get('m_PathID')) == clip_id)
    atlas = {}
    for path in bundles.glob('mef_*.unity3d'):
        env = UnityPy.load(source(path))
        for obj in env.objects:
            atlas[(obj.assets_file.name, obj.path_id)] = obj
    catalog = json.loads(source(root / 'manifest/timeline-track-catalog.json'))
    tracks = [tr for tl in catalog['timelines'] for tr in tl['tracks']
              if tr['object_key'][0] == cfg['timeline'] and not tr['effective_muted']]
    actor_clip = single(single(tr['clips']) for tr in tracks if tr['name'] == track)
    effects = []
    for event in motion_def['effects']:
        ptr = event['effect']
        if not ptr['m_FileID']:
            raise ValueError('Missing external motion effect reference')
        ext = clip.assets_file.externals[ptr['m_FileID'] - 1].path.split('/')[-1]
        obj = atlas[ext, ptr['m_PathID']]
        spec = obj.read_typetree()['overrideProperty']
        textures = []
        for k, prop in [('col', '_BaseMap'), ('sdw', '_ShadeMap'), ('def', '_DefMap')]:
            ref = spec[k]
            if not ref['m_PathID']:
                continue
            assert ref['m_FileID'] == 0
            tex = obj.assets_file.objects[ref['m_PathID']].read()
            if tex.m_TextureFormat != 25:
                raise ValueError('Unsupported texture format: ' + tex.m_Name)
            textures.append(dict(property=prop, name=tex.m_Name, file=publish(tex.get_image_data(), '.bc7'),
                                 width=tex.m_Width, height=tex.m_Height, mips=tex.m_MipCount,
                                 linear=tex.m_ColorSpace == 0, filter=tex.m_TextureSettings.m_FilterMode,
                                 wrap=tex.m_TextureSettings.m_WrapU))
        effects.append(dict(material=spec['materialName'], start=event['startTime'], duration=event['duration'],
                            columns=spec['tileX'], rows=spec['tileY'], fps=spec['tileFPS'],
                            cab=ext, pathId=str(obj.path_id), maps=textures))
    face = UnityPy.load(source(bundles / (cfg['face'] + '.unity3d')))
    face_component = single(o.read_typetree() for o in face.objects if o.type.name == 'MonoBehaviour'
                            and 'boneWeightAndIndices' in o.read_typetree())
    obj = single(o for o in face.objects if o.type.name == 'Mesh' and o.path_id == face_component['mesh']['m_PathID'])
    mesh = MeshHandler(obj.read())
    mesh.process()
    attributes = np.column_stack([mesh.m_Tangents, mesh.m_UV1]).astype('<f4')
    assert attributes.shape == (len(mesh.m_Vertices), 6) and np.isfinite(attributes).all()
    channels = publish(attributes.tobytes(), '.tangent-uv1.f32')
    layers = []
    for obj in face.objects:
        if obj.type.name != 'Material':
            continue
        material = obj.read_typetree()
        saved = material['m_SavedProperties']
        floats = dict(saved['m_Floats'])
        if not floats.get('_EnableLayerMap'):
            continue
        tex_id = dict(saved['m_TexEnvs'])['_LayerMap']['m_Texture']['m_PathID']
        tex = obj.assets_file.objects[tex_id].read()
        layers.append(dict(material=material['m_Name'], texture=tex.m_Name, defaultWeight=floats['_LayerWeight']))
    # Use the Animator binding of the VirtualActor's infinite Recorded clip.
    rec = single(r for r in read(Path(cfg.get('bundleInputs') or root / 'bundle-inputs.d-drive.json'))['bundles']
                 if r['key'] == cfg['timeline'])
    prefix = base64.b64decode(rec['prefix'])
    raw = source(Path(rec['path']))
    decoded = prefix + raw[len(prefix):]
    assert digest(raw) == rec['sha256'] and digest(decoded) == rec['decodedSha256']
    timeline = UnityPy.load(decoded)
    objects = {(o.assets_file.name, str(o.path_id)): o for o in timeline.objects}
    sweat = []
    for tr in tracks:
        if (tr.get('binding_target') or {}).get('name') != 'Virtual' + track:
            continue
        data = objects[tuple(tr['object_key'][1:])].read_typetree()
        ptr = data.get('m_InfiniteClip')
        if not ptr or not ptr['m_PathID']:
            continue
        assert ptr['m_FileID'] == 0
        asset = objects[tr['track_cab'], str(ptr['m_PathID'])]
        curve = ScalarClip(asset.read_typetree())
        for binding in curve.bindings:
            if (binding['path'], binding['typeID'], binding['attribute']) != (0, 114, zlib.crc32(b'_sweatWeight')):
                continue
            ix = binding['scalar_offset']
            keys = [(t, c) for t, c in curve.tracks[ix] if math.isfinite(t)]
            sweat.append(dict(track=tr['id'], clip=str(asset.path_id), offset=data['m_InfiniteClipTimeOffset'],
                              times=[t for t, _ in keys], coefficients=[v for _, row in keys for v in row]))
    face_clip = ScalarClip(clip.read_typetree())
    evidence['decalChannels'] = {}
    for item in motion_def['faceAnimation']['bindings']:
        if item['properties'] != ['m_FadeFactor']:
            continue
        binding = single(b for b in face_clip.bindings if b['path'] == zlib.crc32(item['path'].encode()))
        ix = binding['scalar_offset']
        evidence['decalChannels'][item['name']] = (face_clip.sample(0)[ix] if ix >= len(face_clip.tracks)
                                                   + face_clip.dense['m_CurveCount'] else 'animated-unbound')
    evidence['irisWeights'] = {name: curve.get('value', 'animated') for name, curve in
                               zip(cameras['face']['names'], cameras['face']['curves']) if 'iris' in name}
    performance = dict(program=program_id, track=track, face=cfg['face'], vertices=len(attributes), channels=channels,
                       bindings=bindings, effects=effects, layers=layers, sweat=single(sweat) if sweat else None,
                       start=actor_clip['m_Start'], speed=actor_clip['m_TimeScale'], clipIn=actor_clip['m_ClipIn'],
                       duration=actor_clip['m_Duration'])
    evidence.update(shots=len(entry['shots']), bound=len(bindings), vertices=len(attributes), effects=len(effects),
                    limitations=['Atlas row order inferred from Unity UV convention; not validated by per-tile captures.',
                                 'Iris blendshape weights use existing source curves. No synthesized gaze.'])
    for name, obj in [('performance.json', performance), ('export-evidence.json', evidence)]:
        (dest / name).write_text(json.dumps(obj, indent=2, allow_nan=False), encoding='utf-8')
    print(dest / 'performance.json', len(bindings), len(attributes), len(effects), layers, sweat)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('config', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--programs', type=Path)
    parser.add_argument('--id')
    args = parser.parse_args()
    config = read(args.config)
    for key in ('actorRoot', 'cameraPath', 'bundleInputs', 'programDir'):
        if config.get(key):
            config[key] = str((args.config.parent / config[key]).resolve())
    export(config, args.output, args.programs or Path(config['programDir']), args.id or config['programId'])

