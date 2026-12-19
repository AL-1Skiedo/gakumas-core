"""R5b 脸部片元的只读光项审计。用原 Forward PS163 的输入重算主光、SH 和八灯。"""

import gzip
import hashlib
import json
from pathlib import Path

import numpy as np

import verify_task004_r3_captures as raw
from task004_r5b_face_metrics_verified import FACE, R4, R5, SYNC, PROJECT, saved
from task004_r6_fog_condition import clip_components, densities_from_archive, summarize as conditional_fog


Y = np.array([.2126, .7152, .0722])
DATA = PROJECT / "data"
MAN = PROJECT / "manifest"
ARCH = PROJECT.parent / "handoff/gpt/SHADER-V73-2026-11-18"
PS = "e70acb5a6dad6ff78ea518e6ba49832989c708607f225338c17e553fdb1d51b8"


def peak(x):
    return float(np.max(np.abs(x), initial=0))


def rowdot(a, b):
    return np.sum(a*b, axis=1, keepdims=True)


def normal(a):
    return a / np.sqrt(rowdot(a, a))


def sh9(n, vectors, gain):
    """原 PS 行 64–80. 输入为已经归一化的世界法线。"""
    a = np.column_stack((n, np.ones(len(n))))
    b = n[:, [1, 2, 2, 0]] * n[:, [0, 1, 2, 2]]
    total = a @ vectors[:3].T + b @ vectors[3:6].T
    total += (n[:, :1]**2-n[:, 1:2]**2) * vectors[6, :3]
    return np.maximum(0, total) * gain


def actor_lamp(cb, i, world, n, view, surface, f0, rough, spec_mask, param):
    """原 PS 163 行 294–349、745。仅复算原无 cookie 分支。"""
    if not int(cb[0, 0]) & (1 << i):
        return np.zeros_like(surface)
    pos, color, att, direction = (cb[k+i] for k in (1, 9, 17, 25))
    to_light = pos[:3] - world * pos[3]
    d2 = np.maximum(rowdot(to_light, to_light), 2.0**-14)
    light = to_light / np.sqrt(d2)
    cone = np.clip((light @ direction[:3])[:, None] * att[2] + att[3], 0, 1)
    radiance = color[:3] * cone**2
    if direction[3] == 1:
        return surface * radiance * param["additiveLightScale"]
    fade = np.maximum(0, 1 - (d2 * att[0])**2)
    nl = np.maximum(0, rowdot(n, light))
    wrap = (nl + 1) * .5
    u = np.clip((wrap**2 * 2.356194496 - (param["matCapOffset"]-.0004883)) * 1024.17041015625, 0, 1)
    gate = np.clip(u**2*(3-2*u) + param["shadeApplyRatio"], 0, 1)
    radiance = radiance * fade**2 / d2 * gate
    half_dir = normal(light+view)
    nh = np.clip(rowdot(n, half_dir), 0, 1)
    lh = np.clip(rowdot(light, half_dir), 0, 1)
    a2 = rough**2
    den = nh**2 * (a2-1) + 1.00001
    spec = a2/(den**2 * np.maximum(.1, lh**2) * (rough*4+2))
    return radiance * (surface + f0 * spec * np.minimum(1, nl) * spec_mask * param["additiveLightSpecularScale"]) * param["additiveLightScale"]


def packed_source(info):
    path = PROJECT/info["file"]
    raw.require(raw.sha(path) == info["sha256"], "Timeline 数据不符")
    return np.fromfile(path, dtype="<f4").reshape(info["frames"], info["slotCount"], info["floatsPerSlot"])


def input_sources(fi, cb, lamps, others, selected):
    ss = packed_source(lamps["partialSource"]["inputs"])[fi]
    ps = packed_source(others["inputs"])[fi]
    gs = packed_source(others["goboInputs"])[fi]
    rows = {}
    for lamp, state in zip(lamps["partialSource"]["lights"], ss):
        rows[lamp["sourceLightID"]] = (lamp, state[3:6], state[6], "Spot")
    for lamp, state in zip(others["lights"], ps):
        rows[lamp["sourceLightID"]] = (lamp, state[3:6], state[6], "Point")
    for lamp, state in zip(others["goboLights"], gs):
        rows[lamp["sourceLightID"]] = (lamp, lamp["srgb"], state[0], "Gobo")
    positive = [k for k, (_, _, power, _) in rows.items() if power>0]
    out = []
    for i, sid in enumerate(selected):
        lamp, color, power, kind = rows[sid]
        srgb = np.asarray(color, dtype="f8")
        linear = np.where(srgb <= .04045, srgb/12.92, ((srgb + .055)/1.055)**2.4)
        variable = "positionClip" if kind=="Spot" else "clip"
        out.append(dict(slot=i, sourceLightID=sid, kind=kind, sRGB=srgb.tolist(), intensity=float(power),
                        colorCB=cb[9+i].tolist(), maxAbsVsLinearColorTimesIntensity=peak(linear*power-cb[9+i, :3]),
                        path=lamp["path"], track=lamp.get("parentTrack", lamp.get("track")), clip=lamp.get(variable)))
    return dict(allPositiveIDs=positive, selected=out, positiveIDsOutsideSelected=sorted(set(positive)-set(selected)))


def analyze(fi, par, maps, probes, density_tests):
    old, new = saved(R4, fi, 4), saved(R5, fi, 5)
    id5 = new.data("id-depth-alpha-facing")
    eligible = raw.same_actor(id5, old.data("id-depth-alpha-facing"))
    for arm in (old, new):
        eligible &= (arm.data("scene-before-post")[..., :3] == arm.data("probe-before-post")[..., :3]).all(2)
    ctrl = new.doc["controls"]
    cb32 = new.data("actor-cb-numeric").reshape(33, 4)
    raw.require(hashlib.sha256(cb32.tobytes()).hexdigest() == ctrl["actorCbNumericSha256"], "演员灯CB哈希不符")
    cb = cb32.astype("f8")  # 首行是 GPU uint4 经诊断 PS 数值转换成 float4
    encode = lambda d: np.array([d[k] for k in "xyzw"])
    sh = np.array([encode(d) for d in ctrl["sh"]])
    main_col = encode(ctrl["lightColor"])[:3]
    view = np.array([[ctrl["view"][f"e{r}{k}"] for k in range(4)] for r in range(4)])
    camera = np.linalg.inv(view)[:3, 3]
    roll = np.arctan2(view[0, 1],view[1, 1])
    yaw, pitch = np.deg2rad(par["mainLightAngle"])
    front = np.array([np.sin(yaw)*np.cos(pitch), np.sin(pitch), np.cos(yaw)*np.cos(pitch)])
    camera_basis_light = np.array([[np.cos(roll),np.sin(roll),0],[-np.sin(roll),np.cos(roll),0],[0,0,1]])@front
    selected = [int(s) for s in ctrl["actorLights"].split("source IDs=")[1].split(",")]
    p16 = probes["p16"]["nearestDirectorSamples"][str(fi)]
    fog_source=clip_components(PROJECT,fi)
    mask_expected = (1<<len(selected))-1
    raw.require(int(cb[0,0])==mask_expected and int(cb[0,3])==mask_expected<<24, "GPU灯掩码不连续，不能按日志顺序配ID")
    status = dict(support="R4b/R5b same slot/depth, each normal/probe HDR matches; >=16",
                  captureSHA256=raw.sha(new.capture_path),referenceCaptureSHA256=raw.sha(old.capture_path),
                  actorCBNumericSHA256=ctrl["actorCbNumericSha256"], numericMaskWords=cb[0].tolist(),
                  color=main_col.tolist(),sourceGlobalScales=[par[k] for k in ("giScale","additiveLightScale","additiveLightSpecularScale")],
                  uploadedScales=encode(ctrl["globalLight"]).tolist(),uploadDir=encode(ctrl["main"]).tolist(),
                  rollDegrees=float(np.rad2deg(roll)),rawMainAngle=par["mainLightAngle"],mainOrientationFromSource=camera_basis_light.tolist(),
                  maxDirError=peak(camera_basis_light-encode(ctrl["main"])[:3]),lightingSource=input_sources(fi,cb,*maps,selected),
                  fogSource=fog_source,P16Reference=dict(headWorld=p16["headWorld"],timeDifference=p16["directorTimeMinusTarget"],
                                    tetrahedron=p16["tetrahedron"],maxAbsCoefficientVsLocal=peak(np.array(p16["unitySH"])-sh)),
                  slots={})
    raw.require(par["mainLightSpace"] == ctrl["main"]["w"] == 0, "非已核原相机空间光方向")
    for slot in FACE:
        mask = eligible & (id5[...,0]==slot)
        count = int(mask.sum())
        if count < 16:
            status["slots"][slot]=dict(count=count,terms=None)
            continue
        def get(name):
            return new.data(name)[mask].astype("f8")
        samples={k:get(k)[:,:3] for k in ("main","SH","rim","shade-add","lights-total","before-scale","fragment-hdr",
                                          "env-spec","direct-spec","SH-irradiance","scale-alpha")}
        dx=get("D")
        d=dx[:,:3]
        world,n=get("world")[:,:3],get("normal")[:,:3]
        irr=sh9(n,sh,par["giScale"])
        surface=d+samples["env-spec"]+samples["direct-spec"]
        spec_main=(samples["env-spec"]+samples["direct-spec"])*main_col
        kws=get("keyword-mask")
        raw.require(np.all(kws[:,3]==1) and np.all(kws[:,1]==9) and np.all(kws[:,2]==slot), "SH 开关、槽、类型不符")
        terms={"main":samples["main"],"SH":samples["SH"],"rim":samples["rim"],"shade-add":samples["shade-add"]}
        residuals=dict(main=peak(samples["main"]-surface*main_col),SHirradiance=peak(irr-samples["SH-irradiance"]),
                       SH=peak(samples["SH"]-d*irr))
        f0=get("F0")[:,:3]
        spec_mask=get("lit-albedo")[:,3:4]
        v=normal(camera-world)
        actual_sum=np.zeros_like(d)
        for i in range(8):
            key=f"light{i}"
            actual=get(key)[:,:3]
            terms[key]=actual
            expected=actor_lamp(cb,i,world,n,v,surface,f0,dx[:,3:4],spec_mask,par)
            residuals[key]=peak(actual-expected)
            actual_sum+=actual
        residuals.update(eightLightSum=peak(actual_sum-samples["lights-total"]),
                         weightedSumVsPreScale=peak(sum(terms.values())-samples["before-scale"]),
                         scaledSumVsFragment=peak(np.clip(sum(terms.values())*samples["scale-alpha"],.00001,100)-samples["fragment-hdr"]))
        denominator=float((samples["before-scale"]@Y).mean())
        def describe(rgb):
            mean=rgb.mean(axis=0)
            return dict(rgb=mean.tolist(),Y=float(mean@Y),shareOfPreScaleY=float(mean@Y/denominator))
        values={k:describe(rgb) for k,rgb in terms.items()}
        values.update(additionalTotal=describe(actual_sum),preScale=describe(samples["before-scale"]),fragment=describe(samples["fragment-hdr"]),
                      D=describe(d),mainDiffuseSubset=describe(d*main_col),mainSpecSubset=describe(spec_main))
        raw.require(max(residuals.values())<3e-5, f"f{fi} 槽{slot} 原公式/读回超差 {residuals}")
        eq=sh9(n,np.array(p16["unitySH"]),par["giScale"])
        depth=id5[mask,1].astype("f8")
        raw.require(peak(depth+world@view[2,:3]+view[2,3]) < 2e-5,"眼深与重建世界坐标/相机矩阵不符")
        status["slots"][slot]=dict(count=count,maskBits=np.unique(kws[:,0]).tolist(),venueSH=np.unique(kws[:,3]).tolist(),
                                   perTermMaxAbsError=residuals,terms=values,specMaskRange=[float(spec_mask.min()),float(spec_mask.max())],
                                   scaleRange=[float(samples["scale-alpha"].min()),float(samples["scale-alpha"].max())],
                                   P16CoefficientsOnlyMaxAbsSHContributionChange=peak((eq-irr)*d),
                                   conditionalForwardFog=conditional_fog(world,depth,camera,fog_source,samples["before-scale"],Y,density_tests))
    return status


def main():
    params=raw.read(DATA/"mod2_actor_post_4660.json")["frames"]
    maps=(raw.read(MAN/"task004-r2-actor-lighting.json"),raw.read(MAN/"task004-r2-point-lighting.json"))
    probes=raw.read(MAN/"task004-r2-actor-probes.json")
    rows=raw.read(ARCH/"binding-crosscheck-v2.json")["rows"]
    program=next(x for x in rows if x["dxbc_sha256"]==PS and x["program"]==163)
    fields={p["name"]:p["byte_offset"] for buf in program["constant_buffers"] for p in buf["parameters"]}
    report=dict(schema="task004-r6-lighting-audit/1",scope="APPROX_TEMP R5b; EXACT_ORIGINAL limited to archived program, source fields, or historical binding",
                historicalF02Draw=None,sourceProgram=PS,nativeGISetterRVA="0x2B06945..0x2B069DE",
                nativeRawArgOffsets=[0x98,0xa0,0xa8],nativePacked="float4(giScale, additiveLightScale, additiveLightSpecularScale, 0)",
                globalByteOffsets={k:fields.get(k) for k in ("_GlobalLightParameter","_MatCapLightColor","_VLFogParams","_LightmapScaleColor","_LitColorMultiplier")},
                shareDefinition="Y(mean component RGB) / mean before-scale Y; D, main subsets, additionalTotal, preScale and fragment are reference rows, exclude when totaling independent terms",
                codeSHA256=raw.sha(Path(__file__)),inputsSHA256={},frames={})
    for path in [ARCH/"programs-v2"/(PS+".dxbc"),ARCH/"assembly"/(PS+".asm"),PROJECT.parent/"il2cpp_re/GameAssembly_mem.dll",
                 MAN/"task004-r2-actor-lighting.json",MAN/"task004-r2-point-lighting.json",MAN/"task004-r2-actor-probes.json",DATA/"mod2_actor_post_4660.json",
                 PROJECT/"project/Assets/Editor/Modules/M2_ActorMaterialModule.cs",PROJECT/"project/Assets/Shaders/GakumasActorDefaultSpec.shader",
                 PROJECT/"project/Assets/Editor/Task004ActorLightingSource.cs",PROJECT/"project/Assets/Editor/Task004ActorProbeSource.cs"]:
        report["inputsSHA256"][str(path)]=raw.sha(path)
    raw.require(report["inputsSHA256"][str(ARCH/"programs-v2"/(PS+".dxbc"))]==PS,"原 PS 身份不符")
    report["nativeDensityTests"]=densities_from_archive(PROJECT)
    for n in (2375,2100):
        report["frames"][n]=analyze(n,params[n]["params"]["VLActorParameter"],maps,probes,report["nativeDensityTests"])
        report["frames"][n]["fieldOrigins"]=raw.read(SYNC/"TASK004-R4-FACE-SOURCE-AUDIT.json")["localEvidence"]["perFrame"][str(n)]["timelineActorClipsAtTime"]
    extra_inputs = [Path(__file__).with_name("task004_r6_fog_condition.py"),
                    PROJECT.parent/"live-re/data-recovery/volume-source/original-volume-program.json.gz",
                    PROJECT.parent/"live-re/data-recovery/volume-source/R06-whole-song/volume-values.jsonl.gz"]
    for path in extra_inputs:
        report["inputsSHA256"][str(path)]=raw.sha(path)
    assert report["inputsSHA256"][str(extra_inputs[-1])]=="afda645a62ce6d2d18f8bf286e52de6a318fc879e2613a3127b6eee50aa1cd4a"
    with gzip.open(extra_inputs[-1],"rt",encoding="utf8") as stream:
        for line in stream:
            obs=json.loads(line)
            for n in (2375,2100):
                if abs(obs["time"]-n/30)>.032:
                    continue
                keys=("lightColor","giScale","mainLightAngle","mainLightSpace","additiveLightScale","additiveLightSpecularScale","skinSaturation")
                fields={k:obs["fields"]["VLActorParameter."+k] for k in keys}
                report["frames"][n].setdefault("R06NearObservations",[]).append(dict(frame=obs["frame"],time=obs["time"],deltaT=obs["time"]-n/30,
                                    camera=obs["camera"],target=obs["target"],fields=fields))
    report["nativeAndShaderContracts"] = dict(
        archivePE=PROJECT.parent.joinpath("il2cpp_re/GameAssembly_mem.dll").as_posix(),
        mainSetter=dict(scope="EXACT_ORIGINAL archive PC non-null Volume branch",staticID="0x0",volumeField="0x38",window="0x2B064CF..0x2B06524",
                        call="CommandBuffer.SetGlobalColor, 16 bytes",local="M2_ActorMaterialModule.cs:414; shader:553",
                        finalF02Uniform=None),
        globalLightSetter=dict(scope="EXACT_ORIGINAL archive PC non-null Volume branch",fieldSymbols="il2cpp_re/d7/dump.cs:1572518,1693015..1693019",
                               staticIdLoad="0x2B06945",fieldLoads=["0x2B06948","0x2B0696B","0x2B06991"],
                               getterCalls=["0x2B06969","0x2B0698F","0x2B069B5"],stores=["0x2B069BA","0x2B069C5","0x2B069CD","0x2B069D6"],
                               call="0x2B069DE -> 0x7D7B4B0 SetGlobalVector",local="M2_ActorMaterialModule.cs:434"),
        mainDirection=dict(scope="EXACT_ORIGINAL archive method and APPROX_TEMP on R5 camera input",
                           function="CalcLightVector 0x2B05D30; local-space path 0x2B05DC1,0x2B05E0C",
                           localPath="M2_ActorMaterialModule.cs:346..358"),
        sh=dict(scope="EXACT_ORIGINAL source asset and archive semantics; APPROX_TEMP local anchor and normal",
                source=probes["source"],lightmapSettingsSource=probes["lightmapSettings"],
                anchor=probes["anchor"],forwardLines="64..80,264..265",local="Task004ActorProbeSource.cs:57..106; GakumasActorDefaultSpec.shader:239..253,548..554"),
        extraLights=dict(scope="EXACT_ORIGINAL archived filter and shader; APPROX_TEMP original culling and supplied local pose",
                         nativeSources=maps[0]["native"]["ranges"],cpuCommon="0x2B3C11D -> InitializeLightConstants_Common 0x7B4E2E0",
                         shaderLines="PS 163:278..349, remaining slots through 745",local="Task004ActorLightingSource.cs:120..235; GakumasActorDefaultSpec.shader:265..306"),
        historicalGBuffer=dict(scope="EXACT_ORIGINAL historical Yume event204; no F02 draw",
                               ps=maps[0]["historical"]["draws"][0]["program"],frameSHA256=maps[0]["historical"]["sha256"],
                               archiveLines="204-ps.asm:76..88,303..305,335,785..806",actorMask=maps[0]["historical"]["draws"][0]["actorMask"]),
        lightmap=dict(scope="EXACT_ORIGINAL alternate global setter; no such symbol in actor PS163",
                      original="0x2B06D1D..0x2B06E47, color.rgb * intensity then reflectionScale in alpha",
                      evidence="live-re/data-recovery/lightmap-global-source-route-001/README.md; binding-crosscheck-v2.json program 163"),
        fog=dict(scope="EXACT_ORIGINAL archived source/forward instruction; APPROX_TEMP applicability to F02",
                 shaderLines="PS163 750..808 vs historical GBuffer204 end and local shader:548..570",
                 nativeWriter="FogUtility.UpdateProperties 0x7A22290; depth/sphere getter values each passed to 0x96AD40 with second float 4.0",
                 rawVolumeComponents={"2375":["1910","1550"],"2100":["1777","1358"]},f02ActiveFogPass=None),
        conditionalWorldSpaceDirectSpec=dict(scope="EXACT_ORIGINAL instruction difference on an inactive branch of both measured closeups",
                                             original="PS163:119,122,251 uses pre-selection camera-basis dot for direct spec",
                                             local="GakumasActorDefaultSpec.shader:383..384,534 uses selected basis; .w=0 here"))
    out=SYNC/"TASK004-R6-LIGHTING-AUDIT.json"
    out.write_text(json.dumps(report,ensure_ascii=False,indent=2,allow_nan=False)+"\n",encoding="utf-8")
    print(out)


if __name__=="__main__":
    main()
