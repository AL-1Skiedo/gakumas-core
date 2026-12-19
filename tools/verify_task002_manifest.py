"""Issue #2 独立工程验收。只读取契约、源 Bundle 与交付 JSON，不导入生成器。"""
import argparse
import base64
from collections import Counter, defaultdict
from functools import cache
import hashlib
import json
import math
import os
from pathlib import Path
import subprocess
import sys

import numpy as np
import UnityPy


ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "manifest"
ATLAS = Path("manifest/MASTER-ATLAS-CONTRACT.json")
BASELINE = MANIFEST / "task002-baseline"
LOCK_PATH = MANIFEST / "task002-output-locks.json"
REPORT_PATH = MANIFEST / "task002-verification.json"
CONTRACT_SHA = "5658d840dcbc0d0374619d4eac789e3b1fbe2fcbd2a4dfee27717620f45152ac"
OUTPUTS = [
    "tools/build_asset_binding_manifest.py", "tools/asset_binding_source.py", "tools/asset_binding_usage.py",
    "tools/verify_task002_manifest.py", "bundle-inputs.d-drive.json",
    "project/Assets/LiveRebuild/04_Timeline/Editor/AssetBindingValidator.cs",
    "manifest/asset-binding-map.json", "manifest/timeline-track-catalog.json",
    "manifest/prefab-hierarchy-tree.json", "manifest/bundle-usage-evidence.json",
    "manifest/TIMELINE-GUIDE.md", "manifest/ORPHAN-ASSETS-REPORT.md",
]


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False, allow_nan=False) + "\n",
                    encoding="utf-8")


def strict_read(path):
    def invalid(value):
        raise ValueError(f"{path.name} 含非标准 JSON 常量 {value}")
    return json.loads(path.read_bytes(), parse_constant=invalid)


class Audit:
    def __init__(self):
        self.groups = {}

    def test(self, group, key, ok, detail=None):
        result = self.groups.setdefault(group, {"checked": 0, "differences": 0, "examples": []})
        result["checked"] += 1
        if not ok:
            result["differences"] += 1
            if len(result["examples"]) < 6:
                result["examples"].append({"key": str(key), "detail": str(detail or "")[:400]})

    def index(self, group, rows, key):
        found = {}
        for row in rows:
            ident = key(row)
            self.test(group, ident, ident not in found, "重复键")
            found[ident] = row
        return found

    def fields(self, group, key, actual, expected):
        bad = [f for f, value in expected.items() if f not in actual or actual[f] != value]
        self.test(group, key, not bad, bad)

    def passed(self):
        return all(g["differences"] == 0 for g in self.groups.values())


def launch(source, cwd):
    proc = subprocess.run([sys.executable, "-B", "-c", source], cwd=cwd,
                          capture_output=True, encoding="utf-8", errors="replace")
    return {"exit": proc.returncode, "stdout": proc.stdout.strip(), "stderr": proc.stderr.strip()}


def embedded(atlas, audit, report):
    # 历史源文件以独立目录视图重放。绝对路径及 4660 帧缓存仍按原脚本逐字节读取。
    view = ROOT / ".tmp_cache" / "task002-original-contract-view"
    snapshot = [(p, BASELINE / p) for p in atlas["sourceFileLocks"]]
    snapshot.append((ATLAS, ROOT / ATLAS))
    for relative, source in snapshot:
        dest = view / relative
        dest.parent.mkdir(exist_ok=True, parents=True)
        if not dest.exists():
            dest.hardlink_to(source)
        if sha(dest) != sha(source):
            raise ValueError(f"历史视图文件不一致 {relative}")
    frames = view / "data/mod4/video_frames"
    actual = ROOT / "data/mod4/video_frames"
    if not frames.exists():
        subprocess.run(["cmd", "/d", "/c", "mklink", "/J", str(frames), str(actual)],
                       check=True, capture_output=True)
    if not frames.samefile(actual):
        raise ValueError("历史视图与原视频帧目录指向不同位置")
    scripts = atlas["verification"]
    historical = launch(scripts["python"], view)
    current = launch(scripts["python"], ROOT)
    bundles = launch(scripts["fromBundlesPython"], ROOT)
    report["embeddedPrograms"] = {"historicalPython": historical, "livePython": current,
                                  "liveFromBundlesPython": bundles}
    audit.test("historicalEmbeddedPython", "历史源快照", historical["exit"] == 0,
               historical["stderr"])
    audit.test("embeddedFromBundlesPython", "锁定原包", bundles["exit"] == 0, bundles["stderr"])
    changed = report["replacedHistoricalLocks"]
    last = current["stderr"].splitlines()[-1:] if current["stderr"] else []
    expected_result = (current["exit"] == 0 if not changed else
                       current["exit"] != 0 and last == [f"AssertionError: {changed[0]}"])
    audit.test("liveHistoricalLockOutcome", "当前工作区执行旧锁程序", expected_result, last)


def check_locks(atlas, catalog, audit, report):
    allowed = set(OUTPUTS)
    changed = []
    for rel, lock in atlas["sourceFileLocks"].items():
        audit.test("baselineSourceSha256", rel, sha(BASELINE / rel) == lock["sha256"])
        actual = sha(ROOT / rel)
        if actual != lock["sha256"]:
            changed.append(rel)
        audit.test("liveHistoricalLockScope", rel, actual == lock["sha256"] or rel in allowed)
    report["replacedHistoricalLocks"] = changed
    records = audit.index("catalogUniqueKeys", catalog["bundles"], lambda x: x["key"])
    audit.test("bundleKeys", "全部输入锁", records.keys() == atlas["inputLocks"].keys())
    for key, lock in atlas["inputLocks"].items():
        record = records[key]
        p = Path(record["path"])
        audit.test("bundleInputLocks", key, p.drive.upper() == "D:" and
                   p == Path(lock["path"]) and sha(p) == record["sha256"] == lock["sha256"] and
                   record["decodedSha256"] == lock["decodedSha256"])
    extra = atlas["checks"]["additionalMotion"]
    audit.test("additionalMotionInput", "咲季动作包", sha(Path(extra["path"])) == extra["sha256"])


def local_matrix(trs):
    position, (x, y, z, w), scale = trs
    rotation = np.array([
        [1-2*(y*y+z*z), 2*(x*y-z*w), 2*(x*z+y*w)],
        [2*(x*y+z*w), 1-2*(x*x+z*z), 2*(y*z-x*w)],
        [2*(x*z-y*w), 2*(y*z+x*w), 1-2*(x*x+y*y)]])
    matrix = np.identity(4)
    matrix[:3, :3] = rotation * np.asarray(scale)
    matrix[:3, 3] = position
    return matrix


def check_nodes(atlas, hierarchy, audit, report):
    rows = [n for group in hierarchy["bundles"] for n in group["nodes"]]
    owners = {cab: b for b, table in atlas["bundleFiles"].items() for cab in table}
    def triple(identity):
        if identity is None:
            return None
        cab, pid = identity.rsplit(":", 1)
        return [owners[cab], cab, pid]
    observed = audit.index("uniqueGameObjectTriples", rows, lambda n: tuple(n["object_key"]))
    key = lambda r: (r["bundle"], *r["go"].rsplit(":", 1))
    expected = {key(n): n for n in atlas["nodes"]}
    audit.test("gameObjectSet", "原始对象键集合", observed.keys() == expected.keys())

    @cache
    def world(identity):
        row = expected[identity]
        local = local_matrix(row["local"])
        if row["parent"]:
            return world((row["bundle"], *row["parent"].rsplit(":", 1))) @ local
        return local

    maximum = {"local": 0.0, "world": 0.0}
    for k, n in expected.items():
        a = observed.get(k, {})
        audit.fields("gameObjectFields", k, a,
                     {**{f: n[f] for f in ("go", "tr", "bundle", "local", "active", "path")},
                      "full_path": n["path"], "path_id": k[2], "cab": k[1],
                      "component_keys": n["components"]})
        parent = n["parent"]
        parent_path = expected[(k[0], *parent.rsplit(":", 1))]["path"] if parent else ""
        audit.fields("parentKeysAndPaths", k, a, {"parent": parent, "parent_path": parent_path,
                     "parent_key": triple(parent), "transform_key": triple(n["tr"]),
                     "component_object_keys": [triple(x) for x in n["components"]]})
        if "parent_path" in n["legacyDiff"]:
            audit.test("correctedLegacyParentPaths", k, a.get("parent_path") == parent_path)
        if "transform" in n["legacyDiff"]:
            audit.test("correctedTransformIdentities", k, a.get("tr") == n["tr"])
        for label, m in (("local", local_matrix(n["local"])), ("world", world(k))):
            actual = a.get(label + "_matrix")
            equal = isinstance(actual, list) and len(actual) == 16
            if equal:
                delta = np.abs(np.asarray(actual).reshape(4, 4) - m)
                maximum[label] = max(maximum[label], float(delta.max()))
                equal = np.array_equal(np.asarray(actual), m.ravel())
            audit.test(label + "AffineMatrices", k, equal)
    report["maxAbsoluteMatrixElementError"] = maximum
    restored = [k for k, n in expected.items() if k[-1] == "2737" and n["path"].split("/")[-1] == "ps_air"]
    audit.test("psAir", "ps_air", len(restored) == 1 and restored[0] in observed)


def encoded(value):
    # JSON 不能表达 IEEE 非有限值；路径 ID 按契约保留十进制整数精度。
    if isinstance(value, dict):
        return {k: (str(v) if k == "m_PathID" else encoded(v)) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [encoded(item) for item in value]
    if isinstance(value, float) and not math.isfinite(value):
        return "NaN" if math.isnan(value) else "Infinity" if value > 0 else "-Infinity"
    return value


def pointer(owner, ptr):
    if not ptr or ptr["m_PathID"] == 0:
        return None
    source = owner.assets_file
    destination = source.name
    fid = ptr["m_FileID"]
    if fid:
        if not 0 < fid <= len(source.externals):
            raise ValueError(f"非法外部引用 {source.name}, {fid}")
        destination = source.externals[fid - 1].path.rsplit("/", 1)[-1]
    return f"{destination}:{ptr['m_PathID']}"


def check_timelines(atlas, catalog, timelines, bindings, usage, audit):
    name = "tln_live_all-001"
    bundle = next(b for b in catalog["bundles"] if b["key"] == name)
    raw = Path(bundle["path"]).read_bytes()
    if bundle["sha256"] != bundle["decodedSha256"]:
        prefix = base64.b64decode(bundle["prefix"])
        raw = prefix + raw[len(prefix):]
    if hashlib.sha256(raw).hexdigest() != bundle["decodedSha256"]:
        raise ValueError("Timeline 解码 SHA256 不符")
    UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.21f1"
    env = UnityPy.load(raw)
    objects = {f"{o.assets_file.name}:{o.path_id}": o for o in env.objects}
    cab_owners = {cab: bundle_name for bundle_name, table in atlas["bundleFiles"].items()
                  for cab in table}

    def triple(identity):
        if identity is None:
            return None
        cab, pid = identity.rsplit(":", 1)
        return [cab_owners.get(cab), cab, pid]

    def pointer_fields(owner, fields, path=""):
        if isinstance(fields, dict):
            if {"m_PathID", "m_FileID"} <= fields.keys():
                yield path, pointer(owner, fields)
            else:
                for k, v in fields.items():
                    yield from pointer_fields(owner, v, ".".join(filter(None, (path, k))))
        elif isinstance(fields, (tuple, list)):
            for i, item in enumerate(fields):
                yield from pointer_fields(owner, item, f"{path}[{i}]")

    @cache
    def tree(identity):
        return objects[identity].read_typetree()

    actual_tls = audit.index("uniqueTimelines", timelines["timelines"], lambda r: r["id"])
    actual_tracks = audit.index("uniqueTracks",
                                (r for t in actual_tls.values() for r in t["tracks"]), lambda r: r["id"])
    actual_bindings = audit.index("uniqueBindingRows", bindings["bindings"], lambda r: r["track_key"])
    track_rows = {r["id"]: r for r in atlas["trackRows"]}
    audit.test("timelineSet", "15 timelines", actual_tls.keys() == {r["id"] for r in atlas["timelines"]})
    audit.test("trackSet", "768 tracks", actual_tracks.keys() == track_rows.keys())
    audit.test("bindingSet", "768 rows", actual_bindings.keys() == track_rows.keys())

    @cache
    def effective_mute(identity):
        row = track_rows[identity]
        return bool(row["muted"] or row["parent"] in track_rows and effective_mute(row["parent"]))

    def check_markers(group, owner, source, rows):
        audit.test(group + "Order", owner, [m["id"] for m in rows] == [m["id"] for m in source])
        for idx, marker in enumerate(source):
            row = rows[idx] if idx < len(rows) else {}
            audit.fields(group, f"{owner}[{idx}]", row, {**marker, "object_key": triple(marker["id"]),
                         "raw": encoded(tree(marker["id"]))})

    for tl in atlas["timelines"]:
        tid = tl["id"]
        actual = actual_tls[tid]
        audit.fields("timelines", tid, actual, {k: tl[k] for k in
                     ("id", "name", "director", "fps", "markerTrack")})
        audit.fields("directorTimelineRaw", tid, actual,
                     {"raw": encoded(tree(tid)), "director_raw": encoded(tree(tl["director"])),
                      "object_key": triple(tid), "director_key": triple(tl["director"]),
                      "marker_track_key": triple(tl["markerTrack"])})
        check_markers("timelineMarkers", tid, tl["markers"], actual["markers"])
        in_tl = {r["id"] for r in atlas["trackRows"] if r["timeline"] == tl["name"]}
        audit.test("timelineTrackMembership", tid, {r["id"] for r in actual["tracks"]} == in_tl)

    timeline_by_name = {t["name"]: t for t in atlas["timelines"]}
    clip_edges, target_edges, file_edges = (defaultdict(list) for _ in range(3))
    for identity, expected in track_rows.items():
        row = actual_tracks[identity]
        mapping = actual_bindings[identity]
        tl = timeline_by_name[expected["timeline"]]
        ownership = {"director": tl["director"], "timeline": tl["id"], "parent": expected["parent"]}
        ownership.update({f + "_key": triple(k) for f, k in ownership.copy().items()})
        ownership.update(scene_binding_kind=expected["binding_kind"], scene_target_key=triple(expected["sceneBinding"]),
                         group=expected["script"].endswith(".GroupTrack"),
                         exposed_ref_count=sum(len(c["exposed"]) for c in expected["clips"]))
        expected_track = {f: expected[f] for f in (
            "timeline", "parent", "name", "script", "muted", "sceneBinding", "hasKey", "targetGo",
            "targetPath", "binding_kind", "scriptRef", "clipCurves")}
        if "m_InfiniteClip" in expected:
            expected_track["m_InfiniteClip"] = expected["m_InfiniteClip"]
        audit.fields("tracks", identity, row, {**expected_track, "object_key": expected["source_key"],
                     "parent_key": triple(expected["parent"]),
                     "effective_muted": effective_mute(identity)})
        source_tree = tree(identity)
        audit.fields("trackRaw", identity, row, {"raw": encoded(source_tree)})
        audit.test("trackOwnership", identity, all(
            all(v.get(k) == val for k, val in ownership.items())
            for v in [row.get("original_ownership", {}), mapping.get("original_ownership", {})]))
        audit.test("trackConsumptionColumns", identity, all(row.get(f) == mapping.get(f) and row.get(f)
                   for f in ["offline_consumption", "runtime_integration"]))
        kind = expected["binding_kind"]
        fields = {f: expected[f] for f in ("binding_kind", "sceneBinding", "hasKey")}
        fields["object_key"] = expected["source_key"]
        audit.fields("bindingClassification", identity, mapping, fields)
        target = expected["sceneBinding"]
        if target:
            for field, ref in pointer_fields(objects[target], tree(target)):
                dest = triple(ref)
                if dest and dest[0] not in (name, None):
                    target_edges[dest[0]].append({"track": triple(identity), "target": triple(target),
                                                  "field": field, "reference": dest})
        for rec in (row, mapping):
            t = rec.get("binding_target")
            if target:
                valid = t is not None and all(t.get(k) == v for k, v in {
                    "id": target, "go": expected["targetGo"], "full_path": expected["targetPath"],
                    "object_key": triple(target)}.items())
            else:
                valid = t is None
            if not valid:
                break
        audit.test(kind + "Bindings", identity, valid)
        if "target_path" in expected["legacyDiff"]:
            audit.test("correctedLegacyStaticTargetPaths", identity, valid)
        check_markers("trackMarkers", identity, expected["markers"], row["markers"])
        raw_clips = source_tree.get("m_Clips", [])
        clips = row["clips"]
        audit.test("clipCountsByTrack", identity, len(raw_clips) == len(clips) == len(expected["clips"]))
        expected_deps = []
        for i, contract_clip in enumerate(expected["clips"]):
            actual = clips[i] if i < len(clips) else {}
            raw_clip = raw_clips[i]
            key = f"{identity}[{i}]"
            audit.fields("clips", key, actual, contract_clip)
            audit.fields("clipRawAndInterval", key, actual, {
                **encoded(raw_clip), "interval": [raw_clip["m_Start"], raw_clip["m_Start"] + raw_clip["m_Duration"]]})
            audit.test("halfOpenClipIntervals", key,
                       "[start,end)" in actual.get("interval_semantics", "").replace(" ", ""))
            asset = pointer(objects[identity], raw_clip["m_Asset"])
            source = tree(asset) if asset in objects else None
            audit.fields("clipAssetRaw", key, actual, {"asset": asset, "asset_raw": encoded(source)})
            nested = dict(pointer_fields(objects[asset], source)) if source else {}
            direct = {f: pointer(objects[asset], v) for f, v in (source or {}).items()
                      if isinstance(v, dict) and "m_PathID" in v and f not in ("m_Script", "m_GameObject")}
            curves = pointer(objects[identity], raw_clip.get("m_AnimationCurves"))
            exposed = contract_clip["exposed"]
            audit.fields("clipSourceReferences", key, actual,
                         {"refs": direct, "asset_key": triple(asset), "animation_curves": triple(curves),
                          "reference_keys": {f: triple(v) for f,v in nested.items()},
                          "exposed_keys": {f: triple(v) for f,v in exposed.items()}})
            edges = {"m_Asset": asset, "m_AnimationCurves": curves,
                     **{"asset."+f: v for f,v in nested.items()},
                     **{"exposed."+f: v for f,v in exposed.items()}}
            expected_deps.extend((i,f,v) for f,v in edges.items() if v)
            for field, ref in edges.items():
                dest = triple(ref)
                if dest and dest[0] not in (name, None):
                    clip_edges[dest[0]].append({"track": triple(identity), "clip": i, "playable": triple(asset),
                                                "field": field, "target": dest})
        actual_deps = [(d["clip_index"],d["field"],d["id"]) for d in row["clip_dependencies"]]
        audit.test("allPlayableEdgesByTrack", identity, Counter(actual_deps) == Counter(expected_deps))
        for dep in row["clip_dependencies"]:
            audit.test("dependencyTriples", dep.get("id"), dep.get("object_key") == triple(dep["id"]))
        for dep in mapping["dependency_assets"]:
            dep_id = dep.get("id")
            audit.test("bindingDependencyTriples", identity,
                       dep_id is not None and dep.get("object_key") == triple(dep_id), dep_id)
    counts = Counter(r["binding_kind"] for r in actual_bindings.values())
    audit.test("bindingKindTotals", "逐轨统计", counts == {"static": 438, "no_scene_key": 320, "explicit_null": 10})
    for owner, files in atlas["bundleFiles"].items():
        for cab, info in files.items():
            for i, path in enumerate(info["externals"], 1):
                dest = cab_owners.get(path.rsplit("/", 1)[-1])
                if dest is not None and dest != owner:
                    file_edges[dest].append({"bundle": owner, "file": cab, "fileID": i, "path": path})
    usage_rows = audit.index("uniqueBundleUsage", usage["bundles"], lambda r: r["bundle"])
    audit.test("usageBundleSet", "输入范围", usage_rows.keys() == atlas["inputLocks"].keys())
    previous = {r["bundle"] for r in atlas["detail"]["legacyOrphanBundles"]}
    def bag(records):
        return Counter(json.dumps(rec, sort_keys=True) for rec in records)
    for owner, row in usage_rows.items():
        audit.test("usageScopeAndFiles", owner, bool(row.get("search_scope")) and
                   sorted(row["files"]) == sorted(atlas["bundleFiles"][owner]) and
                   row["previously_classed_orphan"] == (owner in previous))
        for field, edges in (("incoming_file_declarations", file_edges),
                             ("incoming_clip_references", clip_edges),
                             ("incoming_target_references", target_edges)):
            audit.test(field, owner, bag(row[field]) == bag(edges[owner]))
    crowd = {k: members for k,members in clip_edges.items() if k.startswith("crw_mot_live_audience_") and members}
    audit.test("crowdMotionSourceEdges", "6 个动作包 / 36 处片段引用",
               len(crowd) == 6 and sum(map(len, crowd.values())) == 36)
    video = target_edges["eff_cav_mov_all-001"]
    audit.test("videoPlayerSourceEdge", "VideoPlayer 11483 / m_VideoClip", len(video) == 1
               and video[0]["target"][-1] == "11483" and video[0]["field"] == "m_VideoClip"
               and objects[":".join(video[0]["target"][-2:])].type.name == "VideoPlayer")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--freeze", action="store_true", help="全检通过后，为本次签核显式生成新的产物锁")
    args = cli.parse_args()
    if sys.version_info[:2] != (3, 12) or UnityPy.__version__ != "1.25.2":
        raise RuntimeError("需 Python 3.12 与 UnityPy 1.25.2")
    cache_dir = ROOT / ".tmp_cache"
    if any(Path(os.environ.get(k, "")).resolve() != cache_dir for k in ("TEMP", "TMP")):
        raise RuntimeError(f"TEMP 和 TMP 需先设置为 {cache_dir}")
    if sha(ROOT / ATLAS) != CONTRACT_SHA:
        raise ValueError("权威契约 SHA256 已变动")
    atlas = json.loads((ROOT / ATLAS).read_bytes())
    catalog = strict_read(ROOT / "bundle-inputs.d-drive.json")
    audit = Audit()
    report = {"contractSha256": CONTRACT_SHA, "python": sys.version.split()[0], "UnityPy": UnityPy.__version__}
    check_locks(atlas, catalog, audit, report)
    embedded(atlas, audit, report)
    check_nodes(atlas, strict_read(MANIFEST / "prefab-hierarchy-tree.json"), audit, report)
    check_timelines(atlas, catalog, strict_read(MANIFEST / "timeline-track-catalog.json"),
                    strict_read(MANIFEST / "asset-binding-map.json"),
                    strict_read(MANIFEST / "bundle-usage-evidence.json"), audit)
    for group, total in {
        "gameObjectFields": 6049, "parentKeysAndPaths": 6049, "worldAffineMatrices": 6049,
        "localAffineMatrices": 6049, "correctedLegacyParentPaths": 881,
        "correctedTransformIdentities": 15, "correctedLegacyStaticTargetPaths": 21,
        "staticBindings": 438, "explicit_nullBindings": 10, "no_scene_keyBindings": 320,
        "tracks": 768, "clips": 5196, "trackMarkers": 1325, "timelineMarkers": 1134,
    }.items():
        audit.test("gateCoverage", group, audit.groups.get(group, {}).get("checked") == total, total)
    hashes = {p: sha(ROOT / p) for p in OUTPUTS}
    if args.freeze:
        if audit.passed():
            write(LOCK_PATH, {"contractSha256": CONTRACT_SHA, "sha256": hashes})
    else:
        saved = strict_read(LOCK_PATH)
        audit.test("newOutputLockSet", "新版产物", saved["sha256"].keys() == hashes.keys()
                   and saved["contractSha256"] == CONTRACT_SHA)
        for p,v in hashes.items():
            audit.test("newOutputLocks", p, saved["sha256"].get(p) == v)
    report["outputSha256"] = hashes
    report["checks"] = audit.groups
    report["passed"] = audit.passed()
    write(REPORT_PATH, report)
    print(json.dumps({k: v for k, v in audit.groups.items() if v["differences"]}, ensure_ascii=False))
    print("PASS" if report["passed"] else "FAIL", REPORT_PATH)
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())



