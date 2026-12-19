"""仅读取原始 SRP 光晕组件、设备插槽及控制片段，相机投影留给运行时。"""
from collections import defaultdict


def _elements(source, atlas):
    for e in source["Elements"]:
        index = e["elementTextureID"]
        if not e["Visible"] or not 0 <= index < len(atlas):
            continue
        rect = atlas[index]["UV"]
        uv = dict(x=rect["x"], y=rect["y"], z=rect["x"] + rect["width"], w=rect["y"] + rect["height"])
        multi = e["type"] == 1
        # ScheduleFlares 以 elementTextureID 取 UV，部分 SpriteName 与索引实际指向的元素不一致。
        for part in e["subElements"] if multi else (None,):
            ranged = multi and e["useRangeOffset"]
            def override(name):
                return e[name + "Override"] if e["Override" + name] else source[name]
            yield dict(uv=uv, size=e["size"], tint=part["color"] if multi else e["ElementTint"],
                       angle=e["angle"] + (part["angle"] if multi else 0),
                       scale=e["Scale"] * (part["scale"] if multi else 1),
                       position=part["position"] if ranged else e["position"],
                       simpleOffset=bool(multi and not ranged), anamorphic=e["Anamorphic"],
                       offset=e["OffsetPostion"], rotate=bool(e["rotateToFlare"]),
                       speed=e["rotationSpeed"], spin=e["rotationOverTime"],
                       centerScale=override("DynamicCenterBoost"), centerAlpha=override("DynamicCenterBrightness"),
                       edgeScale=override("DynamicEdgeBoost"), edgeAlpha=override("DynamicEdgeBrightness"))


def program(atlas, nodes, objs, tree, texture, add):
    """沿当前场景的序列化类型树、PPtr 查找设备和独立 Timeline 挂点。"""
    routes, controls, atlases, sources = {}, defaultdict(list), {}, []
    tracks = {r["id"]: r for r in atlas["trackRows"]}
    for r in tracks.values():
        if not r["script"].endswith(".ControlTrack"):
            continue
        tr = r
        while tr and not tr.get("muted"):
            tr = tracks.get(tr.get("parent"))
        if tr:
            continue
        for clip in r["clips"]:
            go = clip.get("exposed", {}).get("sourceGameObject")
            if go in nodes:
                controls[go].append(clip)
    for go, node in nodes.items():
        for cid in node["components"]:
            obj = objs.get(cid)
            if obj.type.name != "MonoBehaviour":
                continue
            root = obj.serialized_type.nodes
            if not root:
                continue
            fields = {n.m_Name for n in root.m_Children}
            if {"flares", "beam", "horizontal", "vertical"} <= fields:
                device = tree(obj)
                for index, target in enumerate(device["flares"]):
                    if not target:
                        continue
                    if target in routes:
                        raise ValueError(("ProFlare 组件重复绑定", target))
                    routes[target] = (cid, index)
            if {"_Atlas", "Elements", "GlobalTintColor", "OffScreenFadeDist"} <= fields:
                sources.append((go, cid, obj))
    result = []
    for go, cid, obj in sources:
        s = tree(obj)
        if not s["m_Enabled"] or s["DisabledPlayMode"] or not s["_Atlas"]:
            continue
        atlas_id = s["_Atlas"]
        if atlas_id not in atlases:
            a = tree(objs.get(atlas_id))
            atlases[atlas_id] = texture(a["texture"]), a["elementsList"]
        image, sprites = atlases[atlas_id]
        device, index = routes.get(cid, (None, -1))
        clips = [dict(start=c["m_Start"], end=c["m_Start"] + c["m_Duration"])
                 for c in controls.get(go, ()) if tree(objs.get(c["asset"])).get("active")]
        if not device and not s["isVisible"]:
            continue
        add(go)
        result.append(dict(id=cid, go=go, image=image, device=device, index=index, clips=clips,
                           tint=s["GlobalTintColor"], scale=s["GlobalScale"], brightness=s["GlobalBrightness"],
                           useScale=bool(s["MultiplyScaleByTransformScale"]), fade=s["OffScreenFadeDist"],
                           maxDistance=s["GlobalMaxDistance"] if s["useMaxDistance"] else 0,
                           scaleDistance=bool(s["useDistanceScale"]), fadeDistance=bool(s["useDistanceFade"]),
                           maxAngle=s["maxAngle"] if s["UseAngleLimit"] else 0,
                           scaleAngle=bool(s["UseAngleScale"]), fadeAngle=bool(s["UseAngleBrightness"]),
                           angleCurve=s["AngleCurve"]["m_Curve"] if s["UseAngleCurve"] else [],
                           center=s["DynamicCenterRange"] if s["useDynamicCenterBoost"] else 0,
                           edge=s["DynamicEdgeRange"] if s["useDynamicEdgeBoost"] else 0,
                           bias=s["DynamicEdgeBias"], edgeCurve=s["DynamicEdgeCurve"]["m_Curve"] if s["useDynamicEdgeBoost"] else [],
                           scaleSpeed=s["occlusionScaleSpeed"], brightnessSpeed=s["occlusionBrightnessSpeed"],
                           elements=list(_elements(s, sprites))))
    return result
