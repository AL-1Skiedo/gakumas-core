# -*- coding: utf-8 -*-
"""M7 offline extract: CrowdData.personInfos -> data/crowd_layout_7142.json.

Read-only w.r.t. the bundle; writes exactly one JSON to D:\\uma\\unity-live\\data.
The runtime M7 module reads this JSON (same pattern as stage_geometry_manifest.json).
"""
import base64, io, json
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

INPUTS = json.load(open(r"D:\uma\unity-live\bundle-inputs.d-drive.json", encoding="utf-8"))
BY_KEY = {b["key"]: b for b in INPUTS["bundles"]}

def restore(rec):
    data = bytearray(open(rec["path"], "rb").read())
    if rec.get("prefix"):
        head = base64.b64decode(rec["prefix"])
        data[:len(head)] = head
    return bytes(data)

env = UnityPy.load(io.BytesIO(restore(BY_KEY["crw_layout_env_3d_live_all001-00-noon"])))
crowd = None
for obj in env.objects:
    if obj.type.name != "MonoBehaviour":
        continue
    tt = obj.read_typetree()
    if isinstance(tt, dict) and "personInfos" in tt and "length" in tt:
        crowd = tt
        break
if crowd is None:
    raise SystemExit("CrowdData not found in crw_layout bundle")

infos = crowd["personInfos"]
n = crowd["length"]
# Unity serializes a fixed-capacity array (here 8192 slots); only first `length` are real.
infos = infos[:n]
assert len(infos) == n, (len(infos), n)

out = []
xs = set(); zs = set()
for p in infos:
    out.append({
        "flags": int(p["flags"]),
        "x": round(float(p["position"]["x"]), 4),
        "y": round(float(p["position"]["y"]), 4),
        "z": round(float(p["position"]["z"]), 4),
        "rotX": round(float(p["rotation"]["x"]), 6),
        "rotY": round(float(p["rotation"]["y"]), 6),
        "scale": round(float(p["scale"]), 6),
        "intensity": round(float(p["intensity"]), 6),
    })
    xs.add(round(float(p["position"]["x"]), 1))
    zs.add(round(float(p["position"]["z"]), 1))

doc = {"version": int(crowd["version"]), "length": n, "personInfos": out}
dst = r"D:\uma\unity-live\data\crowd_layout_7142.json"
open(dst, "w", encoding="utf-8").write(json.dumps(doc, ensure_ascii=False, separators=(",", ":")))
print("wrote", dst, "persons=%d bytes=%d" % (n, len(json.dumps(doc))))
print("x range", min(xs), max(xs), "z range", min(zs), max(zs))
print("y range", min(p["y"] for p in out), max(p["y"] for p in out))
print("scale range", min(p["scale"] for p in out), max(p["scale"] for p in out))
print("intensity range", min(p["intensity"] for p in out), max(p["intensity"] for p in out))
