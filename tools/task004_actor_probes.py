"""从锁定场馆导出角色 SH，复算历史 draw 与 P16 Head 的内部四面体插值。"""
import argparse
import gzip
import hashlib
import json
from pathlib import Path

import numpy as np

from build_asset_binding_manifest import Bundle, ROOT

KEY = "env_3d_live_all001-00-noon"
CAB = "CAB-ad677b42086a9752bef9ab1519ea4f89"
BUNDLE_SHA = "8e69926cfb864095dde838a3ee3021059c9348bf1b3819fb901c37f191d462b2"
DATA = ROOT / "data/task004-r2-actor-probes.json.gz"
REPORT = ROOT / "manifest/task004-r2-actor-probes.json"
RUNTIME = ROOT.parent / "live-re/receiver-validation/v2-20261202/comparison/EA-P16-01/runtime"
NATIVE = ROOT.parent / "il2cpp_re/GameAssembly_mem_loadable.dll"


def read(path):
    return json.loads(path.read_bytes())


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def extract():
    rec, = (r for r in read(ROOT / "bundle-inputs.d-drive.json")["bundles"] if r["key"] == KEY)
    assert rec["decodedSha256"] == BUNDLE_SHA
    bundle = Bundle(KEY, rec).load()
    probes, = (o for o in bundle.all_objects() if o.type.name == "LightProbes"
               and o.assets_file.name == CAB + ".sharedAssets" and o.path_id == 24)
    settings, = (o for o in bundle.all_objects() if o.type.name == "LightmapSettings"
                 and o.assets_file.name == CAB and o.path_id == 2057)
    ref = settings.read_typetree()["m_LightProbes"]
    assert ref["m_PathID"] == 24 and settings.assets_file.externals[ref["m_FileID"] - 1].path.endswith(probes.assets_file.name)
    tree = probes.read_typetree()
    data = tree["m_Data"]
    tets = data["m_Tetrahedralization"]["m_Tetrahedra"]
    indices = np.array([[t[f"indices[{i}]"] for i in range(4)] for t in tets])
    neighbors = np.array([[t[f"neighbors[{i}]"] for i in range(4)] for t in tets])
    matrices = np.array([[[t["matrix"][f"e{r}{c}"] for c in range(4)] for r in range(3)] for t in tets])
    positions = np.array([[p[k] for k in "xyz"] for p in data["m_Positions"]])
    sh = np.array([[v[f"sh[{i:2d}]"] for i in range(27)] for v in tree["m_BakedCoefficients"]]).reshape(-1, 3, 9)
    assert sh.shape == (968, 3, 9) and positions.shape == (968, 3) and indices.shape == (5468, 4)
    assert np.isfinite(sh).all() and np.isfinite(positions).all() and np.isfinite(matrices).all()
    assert np.all((neighbors >= 0) & (neighbors < len(tets)))
    assert np.all((indices[:, :3] >= 0) & (indices[:, :3] < len(sh))) and np.all((indices[:, 3] >= -2) & (indices[:, 3] < len(sh)))
    doc = dict(bundleSHA256=BUNDLE_SHA, positions=data["m_Positions"], coefficients=sh.ravel().tolist(),
               indices=indices.ravel().tolist(), neighbors=neighbors.ravel().tolist(), matrices=matrices.ravel().tolist(),
               hullRays=data["m_Tetrahedralization"]["m_HullRays"], sets=data["m_ProbeSets"])
    return doc, positions, sh, indices, matrices


def pack(sh):
    a = sh[..., [3, 1, 2, 0]].copy()
    a[..., 3] -= sh[..., 6]
    b = sh[..., [4, 5, 6, 7]].copy()
    b[..., 2] *= 3
    c = np.concatenate([sh[..., 8], np.ones(sh.shape[:-2] + (1,))], axis=-1)
    return np.concatenate([a, b, c[..., None, :]], axis=-2)


def historical(positions, sh, indices, matrices):
    hist = read(ROOT / "manifest/task004-r2-actor-lighting.json")["historical"]
    draws = hist["draws"]
    assert [r["event"] for r in draws] == [204, 205, 206, 208, 222, 223]
    target = np.array(draws[0]["unitySH"]).ravel()
    assert target[-1] == 1 and all(np.array_equal(np.array(r["unitySH"]).ravel(), target) for r in draws)
    finite = np.flatnonzero(indices[:, 3] >= 0)
    ids = indices[finite]
    values = pack(sh).reshape(len(sh), 28)[:, :27]
    base = values[ids[:, 3]]
    edges = (values[ids[:, :3]] - base[:, None]).transpose(0, 2, 1)
    w = np.einsum("nij,nj->ni", np.linalg.pinv(edges), target[:27] - base)
    weights = np.column_stack((w, 1 - w.sum(axis=1)))
    errors = np.max(np.abs(np.einsum("ni,nij->nj", weights, values[ids]) - target[:27]), axis=1)
    matches = np.flatnonzero((weights.min(axis=1) >= 0) & (errors < 1e-6))
    hit, = matches
    tid = int(finite[hit])
    pos = weights[hit] @ positions[ids[hit]]
    wf = matrices[tid, :, :3] @ (pos - positions[ids[hit, 3]])
    fwd = np.append(wf, 1 - wf.sum())
    forward_sh = pack(np.einsum("i,ijk->jk", fwd, sh[ids[hit]]))
    forward_error = float(np.abs(forward_sh.ravel() - target).max())
    assert forward_error < 1e-6
    return dict(capture=hist["capture"], sha256=hist["sha256"], events=[r["event"] for r in draws],
                performer=hist["performer"], matchedInteriorCount=len(matches), residualThreshold=1e-6,
                tetrahedron=tid, indices=ids[hit].tolist(), weights=weights[hit].tolist(),
                inferredWorldPosition=pos.tolist(), inverseMaxAbs=float(errors[hit]), forwardMaxAbs=forward_error,
                forwardSH=forward_sh.tolist(), scope="从同一组 b1 反求的位置。历史捕获未独立记录 Head 世界坐标。")


def p16(positions, sh, indices, matrices):
    doc = read(RUNTIME / "all-bone-observations.json")
    bone, = (i for i, path in enumerate(doc["bonePaths"]) if path.endswith("/Head[0]"))
    assert doc["componentLayout"]["worldPosition"] == [10, 3]
    path, timefile = RUNTIME / doc["file"], RUNTIME / doc["timing"]["file"]
    assert digest(path) == path.stem and digest(timefile) == timefile.stem
    obs = np.memmap(path, dtype="<f4", mode="r").reshape(doc["observedRows"], doc["boneCount"], 17)
    time = np.fromfile(timefile, dtype="<f8").reshape(-1, 4)
    heads = obs[:, bone, 10:13]
    finite = np.flatnonzero(indices[:, 3] >= 0)
    verts = positions[indices[finite]]
    box_min, box_max = verts.min(axis=1), verts.max(axis=1)
    frames = (15, 555, 2100, 2375)
    selected = {int(np.argmin(np.abs(time[:, 0] - f / 30))): f for f in frames}
    targets = {}
    visits = set()
    tid = -1
    for i, point in enumerate(heads):
        # 先检查上次命中，再以包含点的 AABB 缩小范围。最终只用原矩阵判定。
        if tid >= 0:
            wt = matrices[tid, :, :3] @ (point - positions[indices[tid, 3]])
        if tid < 0 or min(wt.min(), 1 - wt.sum()) < 0:
            candidates = finite[((point >= box_min) & (point <= box_max)).all(axis=1)]
            bary = np.einsum("nij,nj->ni", matrices[candidates, :, :3], point - positions[indices[candidates, 3]])
            best = np.flatnonzero((bary.min(axis=1) >= 0) & (1 - bary.sum(axis=1) >= 0))
            if not len(best):
                raise ValueError(f"P16 sample {i} outside verified interior")
            tid = int(candidates[best[0]])
            wt = bary[best[0]]
        visits.add(tid)
        if i in selected:
            weights = np.append(wt, 1 - wt.sum())
            frame = selected[i]
            targets[str(frame)] = dict(targetTime=frame / 30, directorTimeMinusTarget=float(time[i, 0] - frame / 30),
                directorTime=float(time[i, 0]), engineFrame=int(time[i, 3]), headWorld=point.tolist(),
                tetrahedron=tid, weights=weights.tolist(), unitySH=pack(np.einsum("i,ijk->jk", weights, sh[indices[tid]])).tolist())
    return dict(take=doc["takeId"], worldBone=doc["bonePaths"][bone], originalNumericSHA=doc["sourceNumericSha256"],
                worldDataSHA=path.stem, timingSHA=timefile.stem, insideSamples=len(heads), visited=sorted(visits),
                nearestDirectorSamples=targets, scope="P16 记录的 Head 与场馆推算，非 F02 同帧 GPU 常量。")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true", help="更新角色探针数据与收据；默认独立重算核对")
    args = parser.parse_args()
    doc, positions, sh, indices, matrices = extract()
    raw = json.dumps(doc, separators=(",", ":"), allow_nan=False).encode()
    # GzipFile 固定 OS 字段，mtime=0 令文件哈希可复现。
    if args.write:
        with DATA.open("wb") as out, gzip.GzipFile(filename="", fileobj=out, mode="wb", mtime=0) as stream:
            stream.write(raw)
    assert gzip.decompress(DATA.read_bytes()) == raw
    good = indices[:, 3] >= 0
    verts = positions[indices[good]]
    edges = (verts[:, :3] - verts[:, 3:4]).transpose(0, 2, 1)
    err = np.abs(matrices[good, :, :3] @ edges - np.eye(3)).max()
    assert np.all(matrices[good, :, 3] == 0) and err < .002
    native_sha = digest(NATIVE)
    assert native_sha == "aa7e2bd420c71f34f2ac43b7282a34fd6780d429e5a41ea491ddec850247b739"
    report = dict(source=[KEY, CAB + ".sharedAssets", "24"], lightmapSettings=[KEY, CAB, "2057"],
                  bundleSHA256=BUNDLE_SHA, dataFile=DATA.relative_to(ROOT).as_posix(), dataSHA256=digest(DATA),
                  positions=len(positions), coefficientsPerPosition=27, interior=int(good.sum()), hull=int((~good).sum()),
                  vertexWeightIdentityMaxAbs=float(err), sets=[[s["m_Offset"],s["m_Size"]] for s in doc["sets"]],
                  anchor=dict(archiveSHA256=native_sha, method="CampusActorController.InitializeRenderer",
                              call="0x2b23752..0x2b2376d: vtable+0x458, slot 50 GetHumanBodyBoneTransform(10 = Head), r14",
                              binding="0x2b23940..0x2b23946: Renderer.set_probeAnchor(renderer, r14)",
                              types="il2cpp_re/d7/il2cpp.h:1248086; il2cpp_re/d7/dump.cs:2559188,2742204"),
                  historical=historical(positions, sh, indices, matrices), p16=p16(positions, sh, indices, matrices),
                  f02Draw=None, runtimeScope="all-001 单角色，原场馆内部四面体。外侧 Hull 尚无验证，显式回退 UnityPerDraw。")
    if args.write:
        REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf8")
    assert read(REPORT) == report
    print(f"968 probes, {report['interior']} interior cells; historical tetra {report['historical']['tetrahedron']}, "
          f"max SH error {report['historical']['forwardMaxAbs']:.3g}; P16 samples {report['p16']['insideSamples']}")


if __name__ == "__main__":
    main()
