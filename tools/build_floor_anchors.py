# -*- coding: utf-8 -*-
"""M7 offline extract v2: bake stage_floor_light_anchors.json from stage_light_positions.json.

The source file is a bare JSON array (JsonUtility cannot parse top-level arrays).
We dedupe the "Campus Decal Light (N)" floor lights into a clean object the
runtime M7 module can deserialize.
"""
import json

src = r"D:\uma\unity-live\data\stage_light_positions.json"
dst = r"D:\uma\unity-live\data\stage_floor_light_anchors.json"

data = json.load(open(src, encoding="utf-8"))
anchors = []
seen = set()
for e in data:
    name = e.get("name") or ""
    if not name.startswith("Campus Decal Light"):
        continue
    x = round(float(e["x"]), 4)
    y = round(float(e["y"]), 4)
    z = round(float(e["z"]), 4)
    key = (round(x, 2), round(z, 2))
    if key in seen:
        continue
    seen.add(key)
    anchors.append({"x": x, "y": y, "z": z})

anchors.sort(key=lambda a: (a["z"], a["x"]))
doc = {"anchors": anchors}
open(dst, "w", encoding="utf-8").write(json.dumps(doc, ensure_ascii=False, separators=(",", ":")))
print("wrote", dst, "anchors=%d" % len(anchors))
for a in anchors:
    print("  (%7.3f, %6.3f, %7.3f)" % (a["x"], a["y"], a["z"]))
