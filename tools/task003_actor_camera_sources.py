"""从原动作与时间线导出 M1 使用的流式曲线，保留对象与绑定身份。"""
import json
import math
import sys
import zlib
from pathlib import Path

import UnityPy
from build_asset_binding_manifest import Bundle

ROOT = Path(__file__).resolve().parents[1]
UMA = ROOT.parent
sys.path.insert(0, str(UMA / "tools/studio_pipeline"))
from motion_scalar import ScalarClip

TAKE = UMA / "live-re/receiver-validation/v2-20261202/comparison/EA-P16-01"
ACTOR = UMA / "live-re/data-recovery/actor-components"
OUTPUT = UMA / "render-out/_codex_sync"
MANIFEST = ROOT / "manifest/task003-actor-camera-curves.json"
MOTION = "mot_live_chr_hski_all-001_00_in"
MOTION_CAB = "CAB-e7156d499d390acd356c125b2ada79cb"
BODY = [MOTION, MOTION_CAB, "-6737479177406110051"]
FACE = [MOTION, MOTION_CAB, "7058236887115207798"]
R04 = UMA / "codex-artifacts-archive/TrueLive/independent-unity-load-01"


def read(path):
    return json.loads(path.read_bytes())


def crc(s):
    return zlib.crc32(s.encode())


def curves(clip, offsets):
    out = []
    for i in offsets:
        if i >= len(clip.tracks):
            ci=i-len(clip.tracks)-clip.dense["m_CurveCount"]
            if ci<0:raise ValueError("本消费端仅支持流式或常量曲线")
            out.append(dict(times=[], coefficients=[], value=clip.constants[ci]))
        else:
            keys = [(t, c) for t, c in clip.tracks[i] if math.isfinite(t)]
            assert keys and (keys[0][0] > -1e30 or all(x == 0 for x in keys[0][1][:3]))
            out.append(dict(times=[t for t, _ in keys], coefficients=[x for _, c in keys for x in c]))
    return out


def interval(c):
    return {k:c[k] for k in c if k.startswith(("m_Start", "m_ClipIn", "m_TimeScale", "m_Duration",
        "m_Ease", "m_Blend", "m_Mix", "m_PreExtrapolation", "m_PostExtrapolation"))}


def build_sources():
    actor = read(ROOT / "actor.json")
    original = UnityPy.load(str(ROOT / "bundles" / (MOTION + ".unity3d")))
    objects = {(o.assets_file.name, str(o.path_id)):o for o in original.objects}
    face = ScalarClip(objects[tuple(FACE[1:])].read_typetree())
    body = ScalarClip(objects[tuple(BODY[1:])].read_typetree())
    names, offsets, mapping = [], [], []
    for target in actor["targets"]:
        i = target["index"]
        prop = f"blendShapeWeights.w{i//16}.w{i%16}"
        binding, = [b for b in face.bindings if b["typeID"] == 114 and b["path"] == crc("Root_Face")
                    and b["attribute"] == crc(prop)]
        names.append(target["name"])
        offsets.append(binding["scalar_offset"])
        mapping.append(dict(name=target["name"], index=i, path="Root_Face", property=prop, binding=binding))
    assert len(set(names)) == len(set(offsets)) == 84
    move, = [b for b in body.bindings if (b["path"],b["typeID"],b["attribute"])==(crc("Root_Body/Move"),4,1)]
    hand_path="Root_Body/Reference/Hips/Spine/Spine1/Spine2/LeftShoulder/LeftArm/LeftForeArm/LeftHand/LeftHand1_I"
    hand, = [b for b in body.bindings if (b["path"],b["typeID"],b["attribute"])==(crc(hand_path),4,4)]
    data = dict(move=dict(node="Move",binding=move,stop=body.stop,
                          curves=curves(body,range(move["scalar_offset"],move["scalar_offset"]+3))),
                hand=dict(node="LeftHand1_I",path=hand_path,binding=hand,stop=body.stop,unit="degrees",
                          rotationOrder="extrinsic XYZ: Rz*Ry*Rx",curves=curves(body,range(hand["scalar_offset"],hand["scalar_offset"]+3))),
                face=dict(clipKey=FACE, stop=face.stop, names=names, mapping=mapping, curves=curves(face, offsets)),
                body=dict(clipKey=BODY, stop=body.stop, bindings=body.bindings), shots=[])
    data["humanoid"]=read(ACTOR/"r04-avatar/human-description.json")
    data["humanoid"]["aliasPath"]="../codex-artifacts-archive/TrueLive/independent-unity-load-01/clip-alias/"+MOTION+".unity3d"
    data["humanoid"]["aliasSha256"]="6b5fa22d89b2be33118bba0c70c66dd9ea99845efe169b4470dd1e4ce3755bfd"
    data["humanoid"]["assetName"]=MOTION+"_b"
    data["humanoid"]["stop"]=body.stop
    catalog = read(ROOT / "manifest/timeline-track-catalog.json")
    timeline, = [tl for tl in catalog["timelines"] if any(t["name"] == "Cinemachine" and t["clip_count"] == 81 for t in tl["tracks"])]
    master, = [t for t in timeline["tracks"] if t["name"] == "Cinemachine"]
    motion_tracks = {t["name"]:t for t in timeline["tracks"] if t["clip_count"] == 1}
    rec, = [r for r in read(ROOT / "bundle-inputs.d-drive.json")["bundles"] if r["key"] == master["object_key"][0]]
    bundle = Bundle(rec["key"], rec).load()
    def obj(key):
        assert key[0] == bundle.key
        return bundle.serial_by_name[key[1]].objects[int(key[2])]
    raw_shots = obj(master["object_key"]).read_typetree()["m_Clips"]
    direct = []
    for i, shot in enumerate(master["clips"]):
        name = shot["m_DisplayName"]
        anim_track = motion_tracks[name]
        anim, = anim_track["clips"]
        anim_key = anim["reference_keys"]["m_Clip"]
        vcam_key = shot["exposed_keys"]["VirtualCamera"]
        vcam = obj(vcam_key).read_typetree()
        lens = vcam["m_Lens"]
        assert raw_shots[i]["m_Start"] == shot["m_Start"]
        assert raw_shots[i]["m_Asset"]["m_PathID"] == int(shot["asset_key"][2])
        assert anim_track["binding_target"]["go"] == vcam_key[1]+":"+str(vcam["m_GameObject"]["m_PathID"])
        assert max(shot[k] for k in ("m_BlendInDuration","m_BlendOutDuration","m_EaseInDuration","m_EaseOutDuration")) <= 0
        sc = ScalarClip(obj(anim_key).read_typetree())
        lookup = {(b["typeID"], b["attribute"]):b["scalar_offset"] for b in sc.bindings if b["path"] == 0}
        p,q,f = (lookup[k] for k in ((4,1),(4,2),(20,2499785852)))
        ids = list(range(p,p+3))+list(range(q,q+4))+[f]
        clock = dict(start=shot["m_Start"], end=shot["interval"][1], animStart=anim["m_Start"], speed=anim["m_TimeScale"],
                     clipIn=anim["m_ClipIn"], stop=sc.stop)
        data["shots"].append(dict(name=name, **clock, shotKey=shot["asset_key"], cameraKey=vcam_key, animationKey=anim_key,
                         trackKey=anim_track["object_key"], shotFields=interval(shot), animFields=interval(anim),
                         lens=lens, near=lens["NearClipPlane"], far=lens["FarClipPlane"], dutch=lens["Dutch"],
                         shiftX=lens["LensShift"]["x"], shiftY=lens["LensShift"]["y"], curves=curves(sc,ids)))
        direct.append((sc,ids))
    # 输出相机 aspect 有同阶段场内测量。传感器宽度和 gate 的配置缺乏直接观测。
    props = read(UMA / "live-re/data-recovery/camera-output-P16/receipt.json")["observed"]
    data["aspect"], = props["aspect"]
    data["directorWrapMode"] = timeline["director_raw"]["m_WrapMode"]
    data["actorTracks"] = [dict(key=t["object_key"], clip=interval(t["clips"][0])) for tl in catalog["timelines"]
                           for t in tl["tracks"] if t["name"] in ("ActorLayout","Actor_00") and t["clip_count"]==1]
    for a,b in zip(data["shots"],data["shots"][1:]):
        assert abs(a["end"]-b["start"]) < 1e-12
    MANIFEST.write_text(json.dumps(data, ensure_ascii=False, allow_nan=False, separators=(",",":")), encoding="utf8")
    return data, direct, face, offsets


if __name__ == "__main__":
    build_sources()
