"""Bake the real all-001 stage hierarchy. CAB and path ID jointly identify each resource."""
import argparse
import base64
from collections import defaultdict
import hashlib
import json
from pathlib import Path
import numpy as np
import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler

ROOT = Path(__file__).resolve().parents[1]
CONTRACT = ROOT / "manifest/MASTER-ATLAS-CONTRACT.json"
UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.21f1"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def ptr(owner, ref):
    pid = ref["m_PathID"]
    if not pid:
        return None
    index = ref["m_FileID"]
    cab = owner.assets_file.externals[index - 1].path.rsplit("/", 1)[-1] if index else owner.assets_file.name
    return f"{cab}:{pid}"


class Objects:
    def __init__(self, atlas):
        self.owners = {cab: key for key, cabs in atlas["bundleFiles"].items() for cab in cabs}
        self.locks = atlas["inputLocks"]
        self.locators = {row["key"]: row for row in json.loads((ROOT / "bundle-inputs.d-drive.json").read_bytes())["bundles"]}
        self.cache = {}

    def bundle(self, key):
        if key not in self.cache:
            lock = self.locks[key]
            data = bytearray(Path(lock["path"]).read_bytes())
            if sha(data) != lock["sha256"]:
                raise ValueError(f"Source lock mismatch for {key}")
            header = base64.b64decode(self.locators[key].get("prefix", ""))
            data[:len(header)] = header
            if sha(data) != lock["decodedSha256"]:
                raise ValueError(f"Decoded lock mismatch for {key}")
            self.cache[key] = UnityPy.load(bytes(data))
        return self.cache[key]

    def get(self, ref):
        cab, pid = ref.rsplit(":", 1)
        return self.bundle(self.owners[cab]).file.files[cab].objects[int(pid)]


def build(out):
    atlas = json.loads(CONTRACT.read_bytes())
    panels = atlas["detail"]["panelInstances"]
    nodes = {n["go"]: n for n in atlas["nodes"]}
    objects = Objects(atlas)
    children = defaultdict(list)
    for n in nodes.values():
        children[n["parent"]].append(n["go"])
    source_bundle = nodes[panels[0]["sourceInstance"]]["bundle"]
    roots = [(p["sourceInstance"], "panel", p["bakeIndex"]) for p in panels]
    for n in nodes.values():
        if n["bundle"] != source_bundle:
            continue
        leaf = n["path"].rsplit("/", 1)[-1]
        if leaf.startswith("mdl_env_cmn-parts_live-foh-00_"):
            roots.append((n["go"], "foh", -1))
        elif n["path"].startswith("decal/") and leaf.startswith("mdl_env_decal_live-all-00_"):
            roots.append((n["go"], "decal", -1))

    owners = {}
    included = set()
    for key, kind, index in roots:
        stack = [key]
        while stack:
            go = stack.pop()
            if go in owners:
                raise ValueError(f"Overlapping instances: {go}")
            owners[go] = key
            included.add(go)
            stack.extend(children[go])
        parent = nodes[key]["parent"]
        while parent:
            included.add(parent)
            parent = nodes[parent]["parent"]

    def depth(go):
        parent = nodes[go]["parent"]
        return 1 + depth(parent) if parent else 0

    rows = []
    resources = set()
    for go in sorted(included, key=lambda key: (depth(key), nodes[key]["path"], key)):
        n = nodes[go]
        pos, rot, scale = n["local"]
        row = dict(go=go, parent=n["parent"], path=n["path"], active=n["active"], pos=pos, rot=rot, scale=scale,
                   owner=owners.get(go), mesh=None, slots=None, meshFilter=None, renderer=None, decal=None)
        if go in owners:
            for ref in n["components"]:
                obj = objects.get(ref)
                kind = obj.type.name
                if kind not in ("MeshFilter", "MeshRenderer", "MonoBehaviour"):
                    continue
                t = obj.read_typetree()
                if kind == "MeshFilter":
                    row.update(meshFilter=ref, mesh=ptr(obj,t["m_Mesh"]))
                elif kind == "MeshRenderer":
                    row.update(renderer=ref, enabled=bool(t["m_Enabled"]), slots=[ptr(obj,r) for r in t["m_Materials"]])
                elif "m_DecalLayerMask" in t:
                    row["decal"] = dict(id=ref, material=ptr(obj,t["m_Material"]), properties=t)
                    resources.add(row["decal"]["material"])
        resources.update(ref for ref in [row["mesh"], *(row["slots"] or [])] if ref)
        rows.append(row)
    by_id = {row["go"]:row for row in rows}
    for p in panels:
        for ref in p["originalRendererTree"]:
            row = by_id[ref["go"]]
            if ref["mesh"] and (row["mesh"],row["meshFilter"]) != (ref["mesh"],ref["component"]):
                raise ValueError(ref)
            if ref["slots"] is not None and (row["slots"],row["renderer"]) != (ref["slots"],ref["component"]):
                raise ValueError(ref)
    assets = []
    batches = defaultdict(list)
    for ref in sorted(resources):
        obj = objects.get(ref)
        key = objects.owners[obj.assets_file.name]
        alias = "stage_" + str(obj.path_id).replace("-", "n")
        spec = dict(id=ref, key=key, alias=alias, name=obj.peek_name(), type=obj.type.name, sourceObjectSHA=sha(obj.get_raw_data()))
        if obj.type.name == "Mesh":
            mesh = obj.read()
            h = MeshHandler(mesh)
            h.process()
            verts = np.asarray(h.m_Vertices, dtype="<f4").reshape(-1,3)
            vbuf = bytes(mesh.m_VertexData.m_DataSize)
            if not vbuf and getattr(mesh, "m_StreamData", None) and mesh.m_StreamData.size:
                from UnityPy.helpers.ResourceReader import get_resource_data
                stream = mesh.m_StreamData
                vbuf = get_resource_data(stream.path, obj.assets_file, stream.offset, stream.size)
            spec.update(vertexCount=len(verts), indexCount=sum(s.indexCount for s in mesh.m_SubMeshes),
                        vertexSHA=sha(verts.tobytes()), vertexBytesSHA=sha(vbuf), indexBytesSHA=sha(bytes(mesh.m_IndexBuffer)),
                        vertexBytes=len(vbuf), indexBytes=len(mesh.m_IndexBuffer), bboxMin=verts.min(0).tolist(),bboxMax=verts.max(0).tolist())
        assets.append(spec)
        batches[key].append((obj,alias))
    out.mkdir(exist_ok=True, parents=True)
    bundle_rows = []
    if out:
        shader = objects.bundle("shader")
        # Keep the original CAB filenames and payloads. Only asset lookup tables change.
        keys=["shader",*sorted(batches)]
        for key in keys:
            env=objects.bundle(key)
            if key in batches:
                ab=next(o for o in env.objects if o.type.name=="AssetBundle")
                tree=ab.read_typetree()
                tree["m_Container"]=[]
                tree["m_PreloadTable"]=[]
                for obj,alias in batches[key]:
                    if obj.assets_file.name!=ab.assets_file.name:
                        raise ValueError(f"Asset and container do not share a CAB: {obj.path_id}")
                    ref={"m_FileID":0,"m_PathID":obj.path_id}
                    tree["m_Container"].append((alias,{"preloadIndex":len(tree["m_PreloadTable"]),"preloadSize":1,"asset":ref}))
                    tree["m_PreloadTable"].append(ref)
                tree["m_IsStreamedSceneAssetBundle"]=False
                ab.save_typetree(tree)
            # Uncompressed on purpose. The source record IDs must survive the lookup-table rewrite.
            data=env.file.save(packer="none")
            path=out / (key+".bundle")
            path.write_bytes(data)
            bundle_rows.append(dict(key=key,file=path.name,sha256=sha(data)))
    doc=dict(version=1, contractSHA=sha(CONTRACT.read_bytes()),count=len(panels),roots=[dict(go=g,kind=k,index=i) for g,k,i in roots],
             nodes=rows,assets=assets,bundles=bundle_rows)
    (out/"stage.json").write_text(json.dumps(doc,ensure_ascii=False,separators=(",",":"),allow_nan=False)+"\n",encoding="utf-8",newline="\n")
    return doc


if __name__ == "__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--out",type=Path,required=True)
    doc=build(parser.parse_args().out)
    print(f"{doc['count']} panels, {len(doc['roots'])} roots, {len(doc['nodes'])} nodes, {len(doc['assets'])} assets")

