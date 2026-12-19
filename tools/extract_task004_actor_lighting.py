"""从历史 GPA 的实际 PS 绑定与最近上传重建角色灯表。仅离线读取。"""
import gzip
import hashlib
import json
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "unity-live"
RECOVERY = ROOT / "live-re/data-recovery"
ARCHIVES = RECOVERY / "source-shader-programs"
PROGRAMS = ROOT / "handoff/gpt/SHADER-V73-2026-11-18"
CAPTURE = Path("D:/Documents/GPA/gakumas_2026_11_20__09_59_11.gpa_frame")
EVENTS = (204, 205, 206, 208, 222, 223)
sys.path.insert(0, str(ROOT / "tools/studio_pipeline"))
from wardrobe_ui_frames import Capture, u32, u64


def read(path):
    return json.loads(gzip.decompress(path.read_bytes()) if path.suffix == ".gz" else path.read_bytes())


def sha(data):
    return hashlib.sha256(data).hexdigest()


def update_bindings(call, ranged, windows, record):
    start, count, present = struct.unpack_from("<IIB", call, 16)
    cursor = 25
    ids = struct.unpack_from(f"<{count}Q", call, cursor) if present else [0] * count
    cursor += 8 * count * bool(present)
    arrays = []
    if ranged:
        for _ in range(2):
            present = call[cursor]
            cursor += 1
            arrays.append(struct.unpack_from(f"<{count}I", call, cursor) if present else [None] * count)
            cursor += 4 * count * bool(present)
    assert cursor == len(call)
    for i, cb in enumerate(ids):
        first = ((arrays[0][i] or 0) * 16) if ranged else 0
        size = arrays[1][i] * 16 if ranged and arrays[1][i] is not None else None
        windows[start + i] = (cb, first, size, record)


def unpack_window(capture, state, slot, windows, uploads, minimum):
    cb, first, size, setter = windows[slot]
    assert cb == u64(state, 14056 + 8 * slot) and cb
    if cb in uploads:
        update, blob = uploads[cb]
    else:
        update, blob = None, u64(capture.typed(cb, 5, 0x83), 40)
    raw = capture.typed(blob, 9, 1)
    assert u32(raw, 0) == len(raw) - 4
    stop = min(first + size, len(raw) - 4) if size is not None else len(raw) - 4
    data = raw[first + 4:stop + 4]
    assert len(data) >= minimum
    return data, dict(slot=slot, buffer=cb, setterRecord=setter, uploadRecord=update,
                      blob=blob, offset=first, boundBytes=size, sha256=sha(data), payloadBytes=len(data))


def named_programs():
    table = read(PROGRAMS / "program-index-v2.json")
    parameters = {p["index"]:p for p in read(PROGRAMS / "parameter-index-v1.json")["records"]}
    hashes = {p["index"]:p["dxbc_sha256"] for p in table["programs"]}
    result = {}
    for variant in table["references"]:
        if variant["pass_name"] != "GBuffer (Base)" or variant["stage"] != "progFragment":
            continue
        digest = hashes[variant["program"]]
        result.setdefault(digest, []).append((variant, parameters[variant["parameters"]]))
    return result


def vecs(data, offset, count):
    return [list(struct.unpack_from("<4f", data, offset + i * 16)) for i in range(count)]


def extract():
    table = named_programs()
    stage = read(ARCHIVES / "archived-stage-with-player-program-matches.json.gz")["events"]
    use = {e["event"]:e for e in stage if e["capture"] == CAPTURE.name and e["slot"] == "ps" and e["event"] in EVENTS}
    event_index = read(ROOT / "audit/gpa-scenes-20261120/gpa-frame-events.json")
    frames = event_index["frames"] if isinstance(event_index,dict) else event_index
    catalog = next(f for f in frames if f["file"] == CAPTURE.name)
    wanted = {e["record"]: e["event"] for e in catalog["events"] if e["event"] in EVENTS}
    assert len(use) == len(wanted) == len(EVENTS)
    observed = []
    with CAPTURE.open("rb") as stream:
        digest = hashlib.file_digest(stream,"sha256").hexdigest()
        assert digest == read(ARCHIVES / "archived-stage-with-player-receipt.json")["captures"][CAPTURE.name]["captureSHA256"]
        stream.seek(0)
        capture = Capture(stream)
        windows, uploads = {}, {}
        for rec, (_, _, group, op) in capture.rows.items():
            if rec > max(wanted):
                break
            if group != 7:
                continue
            if op in (0x24d, 0x253):
                update_bindings(capture.read(rec), op == 0x253, windows, rec)
            elif op == 0x246:
                raw = capture.read(rec)
                uploads[u64(raw,20)] = (rec, u64(raw,len(raw)-8))
            elif op == 0x247:
                raw = capture.read(rec)
                uploads[u64(raw,16)] = (rec, u64(raw,29) if len(raw) == 45 and not raw[28] else None)
            if rec not in wanted:
                continue
            event = wanted[rec]
            state = capture.typed(u64(capture.read(rec),0),3,3)
            assert len(state) == 22320
            program_id = u64(state,14296)
            code = capture.read(u64(capture.read(program_id),48))
            ps = sha(code[8:8+u64(code,0)])
            assert program_id == use[event]["programId"] and ps == use[event]["bytecodeSHA256"]
            (variant, param), = table[ps]
            buffers, proof = [], []
            groups = [g for g in param["groups"] if g["name"]]
            assert [g["name"] for g in groups] == ["$Globals", "UnityPerDraw", "ShaderVariablesActorLighting", "UnityPerMaterial"]
            for slot, group_info in enumerate(groups):
                data, meta = unpack_window(capture,state,slot,windows,uploads,group_info["bytes"])
                buffers.append(data)
                proof.append(meta)
            g0, sh, lamps, mat = buffers
            offsets = {p["name"]:p["fields"][-1] for g in groups for p in g["parameters"]}
            ai, = struct.unpack_from("<f",mat,offsets["_ActorIndex"])
            assert ai.is_integer() and 0 <= ai < 16
            idx = int(ai)
            masks = list(struct.unpack_from("<4I",lamps,0))
            actor_mask = (masks[idx//4] >> ((idx%4)*8)) & 255
            vectors = {name: vecs(lamps,offsets[name],8) for name in ("_LightPositions","_LightColors","_LightAttenuations","_LightDirections")}
            global_fields = {
                p["name"]:list(struct.unpack_from(f"<{p['fields'][2]}f",g0,p["fields"][-1]))
                for p in groups[0]["parameters"]
            }
            observed.append(dict(event=event, drawRecord=rec, program=ps, programIndex=variant["program"],
                parameterIndex=variant["parameters"], keywords=variant["keywords"], buffers=proof,
                actorIndex=idx, actorMask=actor_mask, maskWords=masks, selectedSlots=[i for i in range(8) if actor_mask & 1<<i],
                variantGlobalFields=global_fields,
                globalLightParameter=vecs(g0,offsets["_GlobalLightParameter"],1)[0], unitySH=vecs(sh,400,7),
                matCapLightColor=vecs(g0,offsets["_MatCapLightColor"],1)[0], lampPayloadSHA256=sha(lamps[:528]), **vectors))
    return dict(capture=str(CAPTURE), sha256=digest, performer="hume", parameterEvidence="EXACT_ORIGINAL raw PS windows", timeInSong=None,
                matchedF02Draw=None, draws=observed)


def source_reconstruction(historical):
    import bisect
    import csv
    import itertools
    import numpy as np
    from scipy.spatial.transform import Rotation
    from build_mod3_lighting_vfx import decode_clip

    timeline = RECOVERY / "unpacked-timeline-20261205"
    light_run = timeline / "unity-light-source-first"
    bindings_path = light_run / "source-fields/three-lights-bindings.json"
    clip_path = timeline / "raw-v2/infinite-tracks.json.gz"
    csv_path = light_run / "output/fullsong-lights.csv"
    readback_path = light_run / "output/unity-readback.json"
    additional_path = RECOVERY / "venue-direct-light-input-route-001/source-venue-lights.json.gz"
    constraint_path = RECOVERY / "light-source/R04-constraint-targets.json"
    sources = read(additional_path)
    all_lights = sources["lights"]
    eligible = [s for s in all_lights if s["additional"]["m_RenderingLayers"] & 4]
    owners = {b["trackPathID"]: b for b in read(bindings_path)["lights"]}
    constraints = {row["light"]: row for row in read(constraint_path)["rows"] if row["sourceType"]=="LookAtConstraint"}
    readback = read(readback_path)["rows"]
    rgbi = {}
    with csv_path.open(newline="", encoding="utf-8-sig") as stream:
        for row in csv.DictReader(stream):
            frame = int(row["tick"])
            assert abs(frame/30 - float(row["time"])) < 1e-8
            key = (frame, "RealLight/"+row["light"])
            assert key not in rgbi
            rgbi[key] = [float(row[k]) for k in ("r","g","b","intensity")]
    assert len(rgbi) == 4660*3
    sampled = {}
    descriptors = {}
    worst_error = 0
    for row in read(clip_path):
        track = row["trackTree"]
        parent = track["m_Parent"]["m_PathID"]
        if parent not in owners:
            continue
        owner = owners[parent]
        name = owner["path"]
        assert name not in sampled
        pid, = owner["lightComponentPathIDs"]
        source = next(s for s in eligible if s["sourceLightID"] == pid)
        assert source["path"] == name and track["m_InfiniteClipTimeOffset"] == 0
        assert track["m_Muted"] == 0 and track["m_InfiniteClipRemoveOffset"] == 0
        first = row["animationTree"]["m_ClipBindingConstant"]["genericBindings"][0]
        assert (first["typeID"],first["path"],first["attribute"]) == (4,0,1)
        raw = decode_clip(row["animationTree"])["frames"]
        curves = []
        for channel in range(3):
            keys = [(f["time"],k) for f in raw for k in f["keys"] if k["index"]==channel]
            # 首条负无穷哨兵给出首关键帧之前的常值；末条哨兵不参与外推。
            assert keys[0][0] < -1e30
            finite = [(t,k) for t,k in keys if abs(t)<1e30]
            assert finite
            curves.append(([t for t,_ in finite],[k for _,k in finite],keys[0][1]["value"]))
        def position_at(t):
            values = []
            for times, keys, initial in curves:
                i = bisect.bisect_right(times,t)-1
                if i < 0:
                    values.append(initial)
                    continue
                k = keys[i]
                dt = t-times[i] if i+1<len(times) else 0
                values.append(((k["c0"]*dt+k["c1"])*dt+k["c2"])*dt+k["value"])
            return rotation.apply(values) + offset

        angles = track["m_InfiniteClipOffsetEulerAngles"]
        rotation = Rotation.from_euler("YXZ",[angles[c] for c in "yxz"],degrees=True)
        offset = np.asarray([track["m_InfiniteClipOffsetPosition"][c] for c in "xyz"])
        tests = [r for r in readback if r["path"] == name]
        assert len(tests) == 8
        for ref in tests:
            point = np.asarray([ref["position"][c] for c in "xyz"])
            worst_error = max(worst_error,float(np.max(abs(position_at(ref["time"])-point))))
        sampled[name] = [position_at(f/30).tolist() + rgbi[(f,name)] for f in range(4660)]
        l = source["light"]
        constraint = constraints[name]
        assert constraint["target"] == "VirtualActor_00/Head" and abs(constraint["authoredVirtualHeadTranslationOffset"][1]-.2)<1e-7
        assert constraint["sourceConstraint"]["m_Active"] and constraint["sourceConstraint"]["m_Weight"]==1
        assert l["m_Range"]==25 and l["m_SpotAngle"]==40 and l["m_InnerSpotAngle"]==35
        assert l["m_Cookie"]["m_PathID"]==0 and source["additional"]["m_CustomLightingType"]==0
        descriptors[name] = dict(path=name,sourceLightID=pid,additionalLightID=source["additionalLightID"],
                      sourceAnimator=owner["boundObjectPathID"],transformID=owner["transformPathID"],
                      parentTrack=parent,positionTrack=row["track"]["pathID"],positionClip=row["clip"]["pathID"],
                      lookAtConstraint=constraint["constraint"], renderingLayers=source["additional"]["m_RenderingLayers"],
                      range=l["m_Range"],spotAngle=l["m_SpotAngle"],innerSpotAngle=l["m_InnerSpotAngle"],
                      customLightingType=source["additional"]["m_CustomLightingType"],cookie=None)
    assert worst_error < 0.00001 and len(sampled)==3
    # 比较历史 draw 中的三盏实灯与全曲独立源轨。匹配只给出最邻近的轨迹与演员机位候选。
    archived = historical["draws"][0]
    hdr = np.array(archived["_LightColors"][:3])[:,:3]
    xyz = np.array(archived["_LightPositions"][:3])[:,:3]
    associations = []
    for names in itertools.permutations(sorted(sampled)):
        series = np.swapaxes(np.array([sampled[n] for n in names]),0,1)
        rgbs = series[:,:,3:6]
        linear = np.where(rgbs<=0.04045,rgbs/12.92,((rgbs+0.055)/1.055)**2.4)*series[:,:,6:7]
        position_error = np.max(abs(series[:,:,:3]-xyz),axis=(1,2))
        color_error = np.max(abs(linear-hdr),axis=(1,2))
        nearest = int(np.argmin(position_error))
        associations.append((float(position_error[nearest]),float(color_error[nearest]),nearest,names))
    distance, color_error, tick, names = min(associations)
    # 该最近邻无法唯一证明历史灯身份，仅作三灯重建的固定排列。
    blob = b"".join(struct.pack("<7f",*sampled[n][f]) for f in range(4660) for n in names)
    output = PROJECT / "data/task004-r2-spot-inputs.f32"
    output.write_bytes(blob)
    binary = dict(file="data/"+output.name, sha256=sha(blob),frames=4660,slotCount=3,
                  floatsPerSlot=7, fields=["worldX","worldY","worldZ","r_sRGB","g_sRGB","b_sRGB","intensity"])
    provenance = {str(p.relative_to(ROOT)):sha(p.read_bytes()) for p in
                  (bindings_path,clip_path,csv_path,readback_path,additional_path,constraint_path)}
    return dict(schema="task004-r2-actor-lighting/1", sourceCAB=sources["cab"], basis="APPROX_TEMP",
        native=dict(archive="il2cpp_re/GameAssembly_mem_loadable.dll",sha256="aa7e2bd420c71f34f2ac43b7282a34fd6780d429e5a41ea491ddec850247b739",
                    symbolTable="il2cpp_re/script_methods_current.tsv",symbolSHA256="e12ec970c35e2a98a2f759609fead4e415c7f4ecce17555b37b10b0ca512ce8d",
                    setupRVA="0x2b3bc20",setupWindowBytes=0xa40,
                    setupWindowSHA256=sha(native_window(0x2b3bc20,0xa40)),
                    currentNativePair=None, rejectAnyActorIndexAtLeast=15,visibleFilter="first eight visible lights in original camera cull order with additional.m_RenderingLayers & 4",
                    eligibility="Bounds.SqrDistance(slot.position.xyz) <= sphereRadius^2; directional radius 1000, otherwise VisibleLight.range",
                    maskPacking="maskWords[actorIndex/4] |= slotMask << ((actorIndex%4)*8); actor 15 reserved, receives all candidate bits",
                    ranges=dict(filter="0x2b3beb3..0x2b3bef4",common="0x2b3c11d",cookieW="0x2b3c175..0x2b3c195",
                                customTypeW="0x2b3c1fc..0x2b3c21b",bounds="0x2b3c3c8..0x2b3c45e",
                                pack="0x2b3c49e..0x2b3c4fa",allSlots="0x2b3c570..0x2b3c5c0", sphereAABB="0x7a3a090",actorGuard="0x2b4f73e")),
        partialSource=dict(lights=[descriptors[n] for n in names], sourceEligibleCount=len(eligible),
                            allEligible=[dict(light=s["sourceLightID"],path=s["path"],additional=s["additionalLightID"],renderingLayers=s["additional"]["m_RenderingLayers"]) for s in eligible],
                            directional10981AdditionalMask=next(s["additional"]["m_RenderingLayers"] for s in all_lights if s["sourceLightID"]==10981),
                            bounds="union of actor reconstruction renderer bounds; original controller bounds at target time unavailable",
                            visibility="candidate camera-frustum / range tests on these three original spotlight tracks; other 20 eligible source objects and source camera CullingResults ordering unresolved",
                            direction="negative forward from world lamp to reconstructed Head + (0,0.2,0); source LookAtConstraint and PositionConstraint",
                            sourceSceneUnityComparison=dict(readbackRows=24, worldPositionComponentMaxAbs=worst_error),
                            historicalTrajectoryFit=dict(nearest30HzTick=tick,slotOrder=names,maxPositionAxisError=distance,maxLinearRGBError=color_error,actualCaptureTime=None),
                            inputs=binary, provenanceSHA256=provenance),
        targetFrames=[dict(frame=f,F02Draw=None,sourceInputs=[dict(path=n,position=sampled[n][f][:3],srgb=sampled[n][f][3:6],intensity=sampled[n][f][6]) for n in names],
                           F02ActorIndex=None,F02Mask=None,F02LampSlots=None) for f in (15,555,2100,2375)])


def native_window(rva,size):
    with (ROOT/"il2cpp_re/GameAssembly_mem_loadable.dll").open("rb") as fd:
        assert hashlib.file_digest(fd,"sha256").hexdigest()=="aa7e2bd420c71f34f2ac43b7282a34fd6780d429e5a41ea491ddec850247b739"
        fd.seek(60)
        pe, = struct.unpack("<I",fd.read(4))
        fd.seek(pe+6)
        count, = struct.unpack("<H",fd.read(2))
        fd.seek(pe+20)
        optional_size, = struct.unpack("<H",fd.read(2))
        fd.seek(pe+24+optional_size)
        for _ in range(count):
            _,start,raw_size,raw = struct.unpack_from("<4I",fd.read(40),8)
            if start<=rva and rva+size<=start+raw_size:
                fd.seek(raw+rva-start)
                return fd.read(size)
        raise ValueError("归档函数越过 PE 节边界")


def append_p16_vectors(payload):
    # P16 使用该次独立演出的真实世界 Head 和输出相机。它与 F02 录像分开标记。
    import numpy as np
    folder = ROOT / "codex-artifacts-archive/TrueLive/effect-audit-takes/EA-20261203-P16/numeric"
    cat_path, samples = folder / "catalog.json", folder / "samples.jsonl"
    cat = read(cat_path)
    head, = [i for i,p in enumerate(cat["bonePaths"]) if p.rsplit("/",1)[-1].startswith("Head[")]
    frames = payload["targetFrames"]
    nearest = [None]*len(frames)
    with samples.open("rb") as stream:
        for raw in stream:
            r = json.loads(raw)
            t = r["directorTime"]
            if r["masterState"] == "Playing" and not r["invalid"]:
                for i,row in enumerate(frames):
                    diff = abs(t-row["frame"]/30)
                    if nearest[i] is None or diff < nearest[i][0]:
                        nearest[i] = diff,r,sha(raw)
            if t>frames[-1]["frame"]/30+0.2:
                break
    for row, hit in zip(frames,nearest):
        dt, r, digest = hit
        assert dt < 0.05
        point = np.array(r["bones"][head]["p"])
        target = point + np.array([0.,.2,0.])
        camera, = [c for c in r["cameras"] if c["active"] and c["enabled"] and c["depth"]==-10 and c["targetTexture"]]
        vp = np.reshape(camera["P"],(4,4),order="F") @ np.reshape(camera["V"],(4,4),order="F")
        planes = [vp[3]+sign*vp[axis] for axis in range(3) for sign in (-1,1)]
        planes = [p/np.linalg.norm(p[:3]) for p in planes]
        vectors = {k:[] for k in ("_LightPositions","_LightColors","_LightAttenuations","_LightDirections")}
        selected, mask = [],0
        for lamp,l in zip(row["sourceInputs"],payload["partialSource"]["lights"]):
            pos = np.array(lamp["position"])
            forward = target-pos
            forward /= np.linalg.norm(forward)
            radius = l["range"]*np.tan(np.deg2rad(l["spotAngle"]*.5))
            end = pos+forward*l["range"]
            visible = all(max(n[:3]@pos+n[3], n[:3]@end+n[3]+radius*np.sqrt(max(0.,1-(n[:3]@forward)**2)))>=0 for n in planes)
            if not visible or lamp["intensity"]<=0:
                continue
            # 头骨处在球内时，以头骨所在的演员包围盒作交集证人。否则此样本不能确定候选 mask。
            assert np.linalg.norm(pos-point) <= l["range"]
            mask |= 1<<len(selected)
            selected.append(l["sourceLightID"])
            linear = [float(np.float32((v/12.92 if v<=0.04045 else ((v+0.055)/1.055)**2.4)*lamp["intensity"])) for v in lamp["srgb"]]
            f=np.float32
            outer=f(np.cos(f(f(np.pi/180)*f(l["spotAngle"])*f(.5))))
            inner=f(np.cos(f(f(np.pi/180)*f(l["innerSpotAngle"])*f(.5))))
            scale=f(1)/max(f(.001),f(inner-outer)); squared=f(l["range"]**2)
            values = ([*pos,1.], [*linear,-1.],
                      [f(1)/squared, -squared/(f(.8)*f(.8)*squared-squared),scale,f(-outer*scale)],
                      [*(-forward),float(l["customLightingType"])])
            for k,v in zip(vectors,values):
                vectors[k].append([float(f(x)) for x in v])
        for a in vectors.values():
            a.extend([[0.]*4 for _ in range(8-len(a))])
        row["P16Reconstruction"] = dict(phase="APPROX_TEMP source Timeline + nearest measured P16 LateUpdate head and camera",
                  take=r["takeId"], engineFrame=r["frame"],directorTime=r["directorTime"],deltaFromSampleSeconds=r["directorTime"]-row["frame"]/30,
                  sampleLineSHA256=digest, sourceCameraTarget=camera["targetTexture"], headWorld=point.tolist(),
                  targetWorld=target.tolist(),actorIndex=0, maskWords=[mask,0,0,((1<<len(selected))-1)<<24],
                  selectedSourceIDs=selected, slotArrays=vectors)
    payload["partialSource"]["p16"]=dict(file=str(samples.relative_to(ROOT)), catalogFile=str(cat_path.relative_to(ROOT)),
           catalogSHA256=sha(cat_path.read_bytes()),boneIndex=head,bonePath=cat["bonePaths"][head],
           scope="target clock joined to nearest measured P16 LateUpdate row; auxiliary numeric fixture for the three source lamps, independent of F02 and reconstruction renderer bounds")


if __name__ == "__main__":
    historical = extract()
    out = PROJECT / "manifest/task004-r2-actor-lighting.json"
    payload = source_reconstruction(historical)
    append_p16_vectors(payload)
    payload["historical"] = historical
    out.write_text(json.dumps(payload, ensure_ascii=False, indent=2, allow_nan=False)+"\n", encoding="utf8")
    print(out, [r["event"] for r in historical["draws"]], payload["partialSource"]["inputs"]["sha256"])
