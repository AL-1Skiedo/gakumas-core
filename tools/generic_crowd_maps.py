"""Export the source crowd BC7 mip chains and penlight mesh attributes.

Usage: py -3.12 -B generic_crowd_maps.py song.json output_dir [--verify-against old_dir]
"""
import argparse
import base64
from hashlib import sha256
import io
import json
from pathlib import Path

import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler


def load_model(config):
    cfg = json.loads(config.read_bytes())
    catalog = config.parent / cfg['actorRoot'] / 'bundle-inputs.d-drive.json'
    records = json.loads(catalog.read_bytes())['bundles']
    record, = [row for row in records if row['key'] == cfg['crowdBundle']]
    data = bytearray((catalog.parent / record['path']).read_bytes())
    if sha256(data).hexdigest() != record['sha256']:
        raise ValueError(f"Source hash mismatch for {record['key']}")
    prefix = base64.b64decode(record.get('prefix') or '')
    data[:len(prefix)] = prefix
    if sha256(data).hexdigest() != record['decodedSha256']:
        raise ValueError(f"Decoded hash mismatch for {record['key']}")
    UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
    env = UnityPy.load(io.BytesIO(bytes(data)))
    models = [(obj, obj.read_typetree()) for obj in env.objects if obj.type.name == 'MonoBehaviour']
    selected, = [(obj, m) for obj, m in models if 'crowdMeshData' in m and 'penlightMeshData' in m]
    return selected


def local_object(owner, ref, kind):
    if ref['m_FileID'] != 0:
        raise ValueError(f"External {kind} reference outside crowd model bundle: {ref}")
    obj = owner.assets_file.objects[ref['m_PathID']]
    if obj.type.name != kind:
        raise ValueError(f"Expected {kind} for {ref}, found {obj.type.name}")
    return obj


def add_map(owner, slot, payloads):
    mat = local_object(owner, slot['material'], 'Material')
    props = mat.read_typetree()['m_SavedProperties']
    ref = dict(props['m_TexEnvs']).get('_BaseMap', {}).get('m_Texture')
    row = dict(material=str(mat.path_id), texture='None', floats=dict(props['m_Floats']))
    if not ref or not ref['m_PathID']:
        return row
    obj = local_object(mat, ref, 'Texture2D')
    tex = obj.read()
    data = bytes(tex.get_image_data())
    name = tex.m_Name
    if not name or any(ch in name for ch in '/\\:') or name in ('.', '..'):
        raise ValueError(f"Invalid texture filename: {name!r}")
    w, h, mips = tex.m_Width, tex.m_Height, tex.m_MipCount
    if tex.m_TextureFormat != 25 or min(w, h, mips) < 1:
        raise ValueError(f"Expected BC7 texture and mip chain for {name}")
    def blocks(size, level):
        return (max(1, size >> level) + 3) // 4
    expected = sum(16 * blocks(w, level) * blocks(h, level) for level in range(mips))
    if expected != len(data) or payloads.setdefault(name + '.bin', data) != data:
        raise ValueError(f"Invalid mip length or conflicting texture name: {name}")
    row.update(texture=str(obj.path_id), name=name, width=w, height=h, format=tex.m_TextureFormat,
               mips=mips, space=tex.m_ColorSpace, sha256=sha256(data).hexdigest(), length=len(data))
    return row


def xyz(values, slot):
    start, count = slot['vertexStart'], slot['vertexCount']
    if values is None or start < 0 or count <= 0 or start + count > len(values):
        raise ValueError(f"Invalid vertex range {start}+{count}")
    vectors = values[start:start + count]
    if any(len(v) != 3 for v in vectors):
        raise ValueError('Expected XYZ vertex components')
    return [float(x) for v in vectors for x in v]


def export(config, output, verify_against=None):
    owner, model = load_model(config)
    doc, payloads = {}, {}
    for kind in ('crowdMeshData', 'penlightMeshData'):
        mesh_data = model[kind]
        doc[kind] = [add_map(owner, slot, payloads) for slot in mesh_data['subMeshes']]
    pen = model['penlightMeshData']
    mesh = MeshHandler(local_object(owner, pen['mesh'], 'Mesh').read())
    mesh.process()
    for slot, row in zip(pen['subMeshes'], doc['penlightMeshData'], strict=True):
        row['vertexNormals'] = xyz(mesh.m_Normals, slot)
        row['vertexPositions'] = xyz(mesh.m_Vertices, slot)

    if verify_against is not None:
        prior = json.loads((verify_against / 'textures.json').read_bytes())
        legacy = {k: [{field: v for field, v in row.items()
                       if field not in ('vertexNormals', 'vertexPositions')} for row in rows]
                  for k, rows in doc.items()}
        if legacy != prior:
            raise ValueError('Legacy slot metadata differs from original export')
        for filename, data in payloads.items():
            if (verify_against / filename).read_bytes() != data:
                raise ValueError(f"Legacy texture bytes differ for {filename}")

    manifest = json.dumps(doc, ensure_ascii=False, indent=2, allow_nan=False).encode('utf-8')
    output.mkdir(parents=True, exist_ok=True)
    for filename, data in payloads.items():
        (output / filename).write_bytes(data)
    (output / 'textures.json').write_bytes(manifest)
    return dict(bodySlots=len(doc['crowdMeshData']), penlightVertices=[
        len(p['vertexPositions']) // 3 for p in doc['penlightMeshData']],
        bc7Maps=len(payloads), payloadBytes=sum(map(len, payloads.values())),
        legacyVerified=verify_against is not None)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('config', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--verify-against', type=Path)
    args = parser.parse_args()
    print(json.dumps(export(args.config, args.output, args.verify_against)))
