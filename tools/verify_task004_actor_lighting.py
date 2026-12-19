"""Task004 R2。用原 Forward DXBC 和工程 HLSL 在同一 WARP 像素核对角色光照。"""
from __future__ import annotations

from copy import deepcopy
from hashlib import file_digest
import gzip
import json
from pathlib import Path
import struct
import subprocess
import time

import numpy as np

LIVE = Path(__file__).resolve().parents[1]
UMA = LIVE.parent
ARCHIVE = UMA / "handoff/gpt/SHADER-V73-2026-11-18"
SYNC = UMA / "render-out/_codex_sync"
SHADER = LIVE / "project/Assets/Shaders/GakumasActorDefaultSpec.shader"
MANIFEST = LIVE / "manifest/task004-r2-actor-lighting.json"
FXC = Path("C:/Program Files (x86)/Windows Kits/10/bin/10.0.26100.0/x64/fxc.exe")
GPP = Path("D:/mingw64/bin/g++.exe")
PROGRAMS = {
    "m_fce": "e70acb5a6dad6ff78ea518e6ba49832989c708607f225338c17e553fdb1d51b8",
    "m_bdy": "f52d45f400153e5c0722e2cac50b7b99fd06e1cc1ca3e8d76eef0c207fcf6488",
    "m_eye": "c4fca61557a521c849211af7aebfb41273278ea1cdd7adf9916fd48a920a255f",
}
KEYS = ("_LightPositions", "_LightColors", "_LightAttenuations", "_LightDirections")
FRAMES = (15, 555, 2100, 2375)


def sha(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def run(args, work):
    result = subprocess.run(list(map(str, args)), cwd=work, capture_output=True)
    if result.returncode:
        raise RuntimeError((result.stderr + result.stdout).decode(errors="replace"))


def tools(work):
    # 原回放器支持 VS 3 + PS 3 个 CB。增加 PS b3，保留 WARP 与原绘制/读回路径。
    source = (ARCHIVE / "native_pixels.cpp").read_text()
    for old, new in (("sizes[6]", "sizes[7]"), ("cb[6]", "cb[7]"), ("i<6;i++", "i<7;i++"),
                     ("PSSetConstantBuffers(0,3,cb+3)", "PSSetConstantBuffers(0,4,cb+3)")):
        assert source.count(old) == 1, old
        source = source.replace(old, new)
    cpp = work / "native_pixels_r2.cpp"
    exe = work / "native_pixels_r2.exe"
    cpp.write_text(source)
    run([GPP, "-std=c++17", "-O2", "-static", cpp, "-ld3d11", "-o", exe], work)
    # 两个生产函数逐字提取，诊断 PS 仅显式供给控制量和相同片元输入。
    production = SHADER.read_text(encoding="utf-8-sig")
    entry = production[production.index("float3 ActorSH9("):production.index("// ---- 顶点输入/输出")]
    program = ["#define _ADDITIONAL_ACTOR_LIGHTS 1",
               "#define CBUFFER_START(name) cbuffer name : register(b2) {",
               "#define CBUFFER_END };",
               "cbuffer Test : register(b0) {float4 _MatCapParam, _GlobalLightParameter, InputPosition, InputNormal, InputView, Surface, D, F0, Inputs;};",
               "#define _ActorIndex Inputs.x",
               "cbuffer Draw : register(b1) {float4 unused[25]; float4 unity_SHAr, unity_SHAg, unity_SHAb, unity_SHBr, unity_SHBg, unity_SHBb, unity_SHC;};",
               "cbuffer Venue : register(b3) {float _Task004UseVenueSH; float4 _Task004VenueSH[7];};",
               entry, "float4 diagnostic() : SV_Target {",
               "float3 c = ActorAdditionalLighting(InputPosition.xyz,InputNormal.xyz,InputView.xyz,Surface.xyz,F0.xyz,Inputs.y,Inputs.z);",
               "return float4(c + D.xyz * (ActorSH9(InputNormal.xyz * Inputs.w) * _GlobalLightParameter.x), 1); }"]
    hlsl = work / "source-functions.hlsl"
    hlsl.write_text("\n".join(program), encoding="utf8")
    binary = work / "source-functions.dxbc"
    run([FXC, "/nologo", "/T", "ps_5_0", "/E", "diagnostic", "/Fo", binary, hlsl], work)
    return exe, binary


def floats(values):
    return np.asarray(values, dtype="<f4").tobytes()


def lamp_bytes(draw, override=None):
    return struct.pack("<4I", *(draw["maskWords"] if override is None else override)) + b"".join(
        floats(draw[key]) for key in KEYS)


def pixel(work, exe, vs, ps, case, buffers, name):
    path = work / (name + ".input")
    out = work / (name + ".rgba")
    textures = case["textures"]
    header = struct.pack("<12I", 0x53544831, 16, 16, 3, *map(len, buffers), len(textures))
    path.write_bytes(header + floats(case["vertices"]) + b"".join(buffers) + b"".join(
        struct.pack("<II4f", tex["slot"], tex["dimension"], *tex["rgba"]) for tex in textures))
    run([exe, vs, ps, path, out], work)
    rgba = np.frombuffer(out.read_bytes(), dtype="<f4").reshape(16, 16, 4)
    rgb = rgba[8, 8, :3].astype(float)
    assert np.isfinite(rgb).all() and (rgb >= 0).all(), (name, rgb)
    return rgb


def exercise(work, exe, diagnostic, fixture, material, draw, actor, name, state, vertex_normal=(0., 0., 1.)):
    case = deepcopy(fixture)
    vs = ARCHIVE / "programs-v2" / (case["vs"] + ".dxbc")
    ps = ARCHIVE / "programs-v2" / (PROGRAMS[material] + ".dxbc")
    assert sha(vs) == case["vs"] and sha(ps) == PROGRAMS[material]
    # 可解析的常量材质：原程序仍运行全部纹理/分支与原顶点着色；中心像素远离 UV 边界。
    for tex in case["textures"]:
        tex["rgba"] = [1, 1, 1, 1]
        if tex["name"] == "_DefMap":
            tex["rgba"] = [0.5, 0.6, 0.2, 0.8]
    vertex_normal = np.asarray(vertex_normal, dtype=float)
    vertex_normal /= np.linalg.norm(vertex_normal)
    for vertex in range(3):
        base = vertex * 28
        case["vertices"][base + 4:base + 7] = vertex_normal.tolist()
    vertex_cbs = list(map(floats, case["buffers"][0]))
    global_cb, per_draw, per_mat = case["buffers"][1]
    per_mat.extend([0.] * (72 - len(per_mat)))
    per_mat[12:16] = [0.7, 0.55, 0.4, 1]
    per_mat[68:70] = [0, actor]
    per_draw[100:128] = np.ravel(draw["unitySH"]).tolist()
    global_cb[25 * 4 + 3] = 1.0  # 正交相机，视向 (0,0,1)
    global_cb[138 * 4:139 * 4] = [state["matCapOffset"], 1, state["shadeApplyRatio"], 0]
    global_cb[139 * 4:140 * 4] = [1, 1, 1, 1]
    global_cb[140 * 4:142 * 4] = [0.] * 8
    per_draw_bytes = floats(per_draw)
    lighting = lamp_bytes(draw)
    serial = 0

    def original(main, scales, custom_draw=None):
        nonlocal serial
        serial += 1
        global_cb[136 * 4:137 * 4] = [*main, 1]
        global_cb[143 * 4:144 * 4] = [*scales, 0]
        return pixel(work, exe, vs, ps, case, [*vertex_cbs, floats(global_cb),
                     per_draw_bytes if custom_draw is None else custom_draw, lighting, floats(per_mat)],
                     name + "-original-" + str(serial))

    surface = original([1, 1, 1], (0, 0, 0))
    # 以单位常量 SH 再跑一次原PS，在同像素测得单独的 D（主项保持正值避免输出下限）。
    unit_draw = per_draw.copy()
    unit_draw[100:128] = [0, 0, 0, 1] * 3 + [0.] * 16
    d = original([1, 1, 1], (1, 0, 0), floats(unit_draw)) - surface
    main_color = state["lightColor"][:3]
    gi, add, spec = [state[key] for key in ("giScale", "additiveLightScale", "additiveLightSpecularScale")]
    main = original(main_color, (0, 0, 0))
    sh = original(main_color, (gi, 0, 0)) - main
    add_base = original(main_color, (gi, add, 0)) - (main + sh)
    total = original(main_color, (gi, add, spec))
    add_spec = total - (main + sh + add_base)
    metallic = 0.0 if material == "m_fce" else 0.2
    f0 = 0.04 + metallic * (d / (0.96 * (1. - metallic)) - 0.04)
    if material == "m_eye":
        f0 = d / 0.96
    vec = lambda x: [*x, 0.]
    world = [0.0625, -0.0625, 0.5]
    face_sign = -1.0 if material == "m_eye" and case["id"].endswith("-ccw") else 1.0
    normal, view = (vertex_normal * face_sign).tolist(), [0., 0., 1.]

    def impl(scales):
        nonlocal serial
        serial += 1
        params = [global_cb[138 * 4:139 * 4], [*scales, 0.], vec(world), vec(normal), vec(view),
                  vec(surface), vec(d), vec(f0), [actor, (1 - 0.6) ** 2, 0.8, face_sign]]
        use_venue = float(material == "m_bdy")
        venue = floats([[use_venue, 0, 0, 0], *draw["unitySH"]])
        draw_input = floats([0.] * 128) if use_venue else per_draw_bytes
        return pixel(work, exe, vs, diagnostic, case, [*vertex_cbs, floats(params), draw_input,
                     lighting, venue], name + "-production-" + str(serial))

    ish = impl((gi, 0, 0))
    ibase = impl((0, add, 0))
    iall = impl((gi, add, spec))
    # 原额外灯 surface 包含 D 与已经得到的高光。按分量比例把两部分明确分列。
    ratio = np.divide(d, surface, out=np.zeros_like(d), where=surface != 0)
    def items(a, b, c, e, h):
        return dict(D=d.tolist(), surface=surface.tolist(), main=a.tolist(), SH=b.tolist(),
                    additionalDiffuse=(c * ratio).tolist(), additionalSurfaceSpec=(c * (1 - ratio)).tolist(),
                    additionalGGX=e.tolist(), hdr=h.tolist())
    ref = items(main, sh, add_base, add_spec, total)
    predicted = items(surface * main_color, ish, ibase, iall - ish - ibase, surface * main_color + iall)
    errors = {key: float(np.max(np.abs(np.array(ref[key]) - predicted[key]))) for key in ref}
    return dict(case=name, material=material, originalVs=vs.stem, originalPs=ps.stem, pixelXY=[8, 8],
                actorIndex=actor, maskWords=draw["maskWords"], globalLightParameter=[gi, add, spec, 0],
                original=ref, productionFunctions=predicted, errors=errors,
                sharedInput={"world": world, "normal": normal, "view": view, "F0": f0.tolist(),
                             "drawSource":"historical CB or explicitly identified control", "realF02Pixel":None})


def frame_samples(probe):
    # 原 P16 头骨数值与时间流在源探针收据中各自锁定。只联系 50 ms 内的近邻。
    folder = UMA / "live-re/receiver-validation/v2-20261202/comparison/EA-P16-01/runtime"
    doc = json.loads((folder / "all-bone-observations.json").read_bytes())
    observation, clock = folder / doc["file"], folder / doc["timing"]["file"]
    assert sha(observation) == probe["p16"]["worldDataSHA"] and sha(clock) == probe["p16"]["timingSHA"]
    bone = doc["bonePaths"].index(probe["p16"]["worldBone"])
    hips, = (i for i, path in enumerate(doc["bonePaths"]) if path.endswith("/Hips[1]"))
    values = np.memmap(observation, dtype="<f4", mode="r").reshape(doc["observedRows"], doc["boneCount"], 17)
    heads = values[:, bone, 10:13]
    times = np.fromfile(clock, dtype="<f8").reshape(-1, 4)
    with gzip.open(LIVE / "data/task004-r2-actor-probes.json.gz", "rt") as stream:
        grid = json.load(stream)
    ids = np.asarray(grid["indices"]).reshape(-1, 4)
    finite = np.flatnonzero(ids[:, 3] >= 0)
    positions = np.array([[row[k] for k in "xyz"] for row in grid["positions"]])
    coeff = np.asarray(grid["coefficients"]).reshape(-1, 3, 9)
    matrices = np.asarray(grid["matrices"]).reshape(-1, 3, 4)[:, :, :3]
    vertices = positions[ids[finite]]
    low, high = vertices.min(axis=1), vertices.max(axis=1)
    cell = None
    for frame in range(4660):
        idx = int(np.argmin(np.abs(times[:, 0] - frame / 30)))
        delta = float(times[idx, 0] - frame / 30)
        if abs(delta) > .05:
            yield delta, None
            continue
        point = heads[idx].astype(float)
        candidates = finite[((point >= low) & (point <= high)).all(axis=1)]
        if cell is not None:
            candidates = np.r_[cell, candidates]
        bary = np.einsum("nij,nj->ni", matrices[candidates], point - positions[ids[candidates, 3]])
        weights = np.column_stack((bary, 1. - bary.sum(axis=1)))
        hit = np.flatnonzero(weights.min(axis=1) >= 0)[0]
        cell = int(candidates[hit])
        sh = np.einsum("i,ijk->jk", weights[hit], coeff[ids[cell]])
        # 同一控制像素世界法线 (0,0,1)，原 SH9 = Ar.w + Ar.z + Br.z - C.x*0。
        sh_z = np.maximum(0., sh[:, 0] + sh[:, 2] + 2 * sh[:, 6])
        yield delta, (point, int(times[idx, 3]), cell, sh_z, values[idx, hips, 10:13].astype(float))


def frame_terms(sample, lamps, p, fixture, extra=None):
    head, engine_frame, cell, sh_z, hips = sample
    pos, srgb, intensity = lamps[:, :3], lamps[:, 3:6], lamps[:, 6]
    spot_axis = pos - (head + [0, .2, 0])
    spot_axis /= np.linalg.norm(spot_axis, axis=1)[:, None]
    outer = np.full(3, np.cos(np.deg2rad(20.)))
    width = np.full(3, np.cos(np.deg2rad(17.5)) - outer[0])
    ranges = np.full(3, 25.)
    special = np.zeros(3, dtype=bool)
    if extra:
        pt, point_desc, gobo, gobo_desc = extra
        point_ids = np.flatnonzero(pt[:, 6] > 0)
        gobo_ids = np.flatnonzero(gobo > 0)
        rows = [(pt[i, :3] + head if point_desc[i]["headRelative"] else pt[i, :3],
                 pt[i,3:6], pt[i,6], pt[i,7], [0,0,0], -1., 1., False) for i in point_ids]
        for i in gobo_ids:
            desc = gobo_desc[i]
            o = np.cos(np.deg2rad(desc["spotAngle"]*.5))
            w = np.cos(np.deg2rad(desc["innerSpotAngle"]*.5)) - o
            rows.append((hips*[1,0,1]+desc["relativeToHipsXZ"],desc["srgb"],gobo[i],desc["range"],
                         -np.asarray(desc["forward"]),o,w,True))
        if rows:
            positions, colors, powers, radius, axes, offsets, widths, types = zip(*rows)
            pos, srgb = np.vstack((pos,positions)), np.vstack((srgb,colors))
            intensity, ranges = np.r_[intensity,powers],np.r_[ranges,radius]
            outer, width = np.r_[outer,offsets],np.r_[width,widths]
            spot_axis, special = np.vstack((spot_axis,axes)),np.r_[special,types]
        assert np.sum(intensity > 0) <= 8
    to_light = pos - head
    d2 = np.maximum(np.einsum("ij,ij->i", to_light, to_light), 2 ** -14)
    direction = to_light / np.sqrt(d2)[:, None]
    cone = np.clip((np.einsum("ij,ij->i", spot_axis, direction) - outer) / width, 0., 1.) ** 2
    linear = np.where(srgb <= .04045, srgb / 12.92, ((srgb + .055) / 1.055) ** 2.4)
    nl = np.maximum(0., direction[:, 2])
    u = np.clip(((.5 * nl + .5) ** 2 * 2.356194496 - (p["matCapOffset"] - .0004883)) * 1024.170410, 0, 1)
    gate = np.clip(u*u*(3.-2.*u) + p["shadeApplyRatio"], 0., 1.)
    factor = np.where(special, 1., (np.maximum(0., 1.-(d2 / ranges**2)**2)**2 / d2) * gate)
    radiance = linear * (intensity * cone * factor)[:, None]
    half = direction + [0., 0., 1.]
    half /= np.linalg.norm(half, axis=1)[:, None]
    roughness = .16
    nh = np.clip(half[:, 2], 0., 1.)
    lh = np.clip(np.einsum("ij,ij->i", half, direction), 0., 1.)
    direct = roughness**2 / ((nh*nh*(roughness**2-1.)+1.00001)**2 *
                              np.maximum(.1, lh*lh) * (roughness*4.+2.))
    d = np.asarray(fixture["original"]["D"])
    surface = np.asarray(fixture["original"]["surface"])
    f0 = np.asarray(fixture["sharedInput"]["F0"])
    rgb = p["additiveLightScale"] * radiance.sum(axis=0)
    main = surface * p["lightColor"][:3]
    sh = d * sh_z * p["giScale"]
    base_spec = (surface - d) * rgb
    ggx = f0 * p["additiveLightScale"] * p["additiveLightSpecularScale"] * (
        radiance * (.8*direct*np.minimum(nl, 1.)*(~special))[:, None]).sum(axis=0)
    return dict(p16Frame=engine_frame, headWorld=head.tolist(), cell=cell, D=d.tolist(), main=main.tolist(),
                SH=sh.tolist(), additionalDiffuse=(d*rgb).tolist(), additionalSurfaceSpec=base_spec.tolist(),
                additionalGGX=ggx.tolist(), hdr=(main+sh+d*rgb+base_spec+ggx).tolist())


def main():
    work = LIVE / ".tmp_cache" / ("task004-r2-pixels-" + str(time.time_ns()))
    work.mkdir()
    exe, diagnostic = tools(work)
    source = json.loads(MANIFEST.read_bytes())
    historical = source["historical"]["draws"][0]
    probe = json.loads((LIVE / "manifest/task004-r2-actor-probes.json").read_bytes())
    other = json.loads((LIVE / "manifest/task004-r2-point-lighting.json").read_bytes())
    frames = json.loads((LIVE / "data/mod2_actor_post_4660.json").read_bytes())["frames"]
    fixtures = json.loads((ARCHIVE / "pixel-fixtures-v2/fixtures.json").read_bytes())["cases"]
    records = []
    for material in PROGRAMS:
        case = next(x for x in fixtures if x["id"] == material + "-0-cw")
        for frame in FRAMES:
            p = frames[frame]["params"]["VLActorParameter"]
            result = exercise(work, exe, diagnostic, case, material, historical, 0,
                              f"{material}-historical-cb-frame-controls-{frame}", p)
            records.append(result)
            source_frame = next(x for x in source["targetFrames"] if x["frame"] == frame)["P16Reconstruction"]
            nearby = probe["p16"]["nearestDirectorSamples"][str(frame)]
            assert source_frame["engineFrame"] == nearby["engineFrame"] and np.allclose(source_frame["headWorld"], nearby["headWorld"])
            draw = deepcopy(source_frame["slotArrays"])
            draw.update(unitySH=nearby["unitySH"], maskWords=source_frame["maskWords"])
            # 同时平移灯与测试片元，保持原 VS 覆盖中心像素；正交 V 和所有方向、距离不变。
            delta = np.array([.0625, -.0625, .5]) - np.asarray(nearby["headWorld"])
            for position in draw["_LightPositions"]:
                position[:3] = (np.asarray(position[:3]) + delta * position[3]).tolist()
            result = exercise(work, exe, diagnostic, case, material, draw, 0,
                              f"{material}-P16-source-subset-{frame}", p)
            result.update(p16EngineFrame=nearby["engineFrame"], directorTimeMinusTarget=nearby["directorTimeMinusTarget"],
                          sourceWorld=nearby["headWorld"], translationToFixture=delta.tolist(),
                          sourceIds=source_frame["selectedSourceIDs"], fixtureScope="APPROX_TEMP; three source spots at P16 head")
            records.append(result)
            all_draw = deepcopy(draw)
            ids = list(result["sourceIds"])
            point_frame = next(r for r in other["P16Fixture"] if r["frame"] == frame)
            assert point_frame["p16Frame"] == nearby["engineFrame"]
            for row in point_frame["lights"]:
                if row["sourceIntensity"] <= 0:
                    continue
                slot = len(ids)
                ids.append(row["id"])
                assert slot < 8
                if row["type"] == "Point":
                    vals = [row[k].copy() for k in ("position", "color", "attenuation", "direction")]
                else:
                    outer = np.cos(np.deg2rad(row["halfOuterDeg"]))
                    width = np.cos(np.deg2rad(row["halfInnerDeg"])) - outer
                    vals = [[*row["world"],1.],[*row["linearColor"],-1.],
                            [1/row["range"]**2,1/.36,1/width,-outer/width],
                            [*(-np.asarray(row["forward"])),1.]]
                vals[0][:3] = (np.asarray(vals[0][:3]) + delta).tolist()
                for key, value in zip(KEYS, vals):
                    all_draw[key][slot] = value
            bits = (1 << len(ids)) - 1
            all_draw["maskWords"] = [bits,0,0,bits<<24]
            result = exercise(work, exe, diagnostic, case, material, all_draw, 0,
                              f"{material}-P16-all-source-forward-{frame}", p)
            result.update(p16EngineFrame=nearby["engineFrame"], sourceWorld=nearby["headWorld"],
                          translationToFixture=delta.tolist(), sourceIds=ids,
                          fixtureScope="Conditional unmasked Forward under reconstructed P16 geometry; real F02 draw unknown")
            records.append(result)
        if material == "m_eye":
            back = next(x for x in fixtures if x["id"] == "m_eye-0-ccw")
            records.append(exercise(work, exe, diagnostic, back, material, historical, 0,
                                    "m_eye-back-face", frames[2375]["params"]["VLActorParameter"]))
        # 分别检查四个字的最高/低字节和第8灯，覆盖特殊 direction.w、背向与锥边。
        for index, actor in enumerate((0, 5, 10, 15)):
            draw = deepcopy(historical)
            draw["maskWords"] = [0] * 4
            draw["maskWords"][actor // 4] = 128 << ((actor % 4) * 8)
            draw["_LightPositions"][7] = [0.6, 0.4, 1.8, 1.]
            draw["_LightColors"][7] = [3, 2, 1, -1]
            draw["_LightDirections"][7] = [0, 0, 1, float(index == 1)]
            draw["_LightAttenuations"][7] = [0.04, 0, 0.7, 0.25]
            p = frames[2375]["params"]["VLActorParameter"].copy()
            p["shadeApplyRatio"] = 0.0 if index == 2 else 1.0
            p["matCapOffset"] = 3.0 if index == 2 else 0.3
            records.append(exercise(work, exe, diagnostic, case, material, draw, actor,
                                    f"{material}-synthetic-mask-{actor}", p))
        # 非轴法线激活 B/C 与 N·H，同时检验 3..6 槽。脸/衣分别走 UnityPerDraw/场馆上传分支。
        for slot, direction in enumerate(((.3,.5,.8),(-.6,.2,.7),(.65,-.5,.41),(-.35,-.62,.57)), 3):
            draw = deepcopy(historical)
            draw["maskWords"] = [1 << slot, 0, 0, (1<<slot)<<24]
            for key in KEYS:
                draw[key][slot] = draw[key][0].copy()
            draw["_LightPositions"][slot] = [.4,.2,2.,1.]
            draw["_LightAttenuations"][slot] = [.01, 0., .5, .4]
            draw["_LightDirections"][slot] = [0.,0.,1.,0.]
            draw["_LightColors"][slot] = [1.,.4,.7,-1.]
            records.append(exercise(work, exe, diagnostic, case, material, draw, 0,
                                    f"{material}-oblique-slot-{slot}", frames[2375]["params"]["VLActorParameter"], direction))
    max_error = max(max(r["errors"].values()) for r in records)
    output = SYNC / "TASK004-R2-LIGHTING-NUMERICS.json"
    output.write_text(json.dumps(dict(backend="D3D11 WARP RGBA32F, source vertex/fragment + extracted production functions",
                      scope="Controlled constant material at one pixel. Original PS supplies upstream surface/D; F02 draw unavailable.",
                      scratch=str(work), tolerance=2e-5, maxAbsError=max_error, passed=max_error <= 2e-5,
                      records=records, tools={str(x):sha(x) for x in (FXC,GPP,ARCHIVE/"native_pixels.cpp",exe,diagnostic,SHADER)}),
                      ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf8")
    print(output, max_error, flush=True)
    assert max_error <= 2e-5
    # 每帧把 R1 冻结的原 Volume 来源与生产输入逐项独立比对。
    ref_path = SYNC / "TASK004-ACTOR-SHADER-FRAMES.jsonl.gz"
    with gzip.open(ref_path, "rt", encoding="utf8") as ref:
        reference = [json.loads(line) for line in ref]
    assert len(reference) == len(frames) == 4660
    dest = SYNC / "TASK004-R2-ACTOR-LIGHTING-FRAMES.jsonl.gz"
    spots = source["partialSource"]["inputs"]
    assert sha(LIVE / spots["file"]) == spots["sha256"]
    lamps = np.fromfile(LIVE / spots["file"], dtype="<f4").astype(float).reshape(4660,3,7)
    fixtures_by_frame = {f: next(r for r in records if r["case"] == f"m_fce-P16-source-subset-{f}") for f in FRAMES}
    all_fixtures = {f:next(r for r in records if r["case"]==f"m_fce-P16-all-source-forward-{f}") for f in FRAMES}
    point_stream, gobo_stream = other["inputs"], other["goboInputs"]
    assert sha(LIVE/point_stream["file"]) == point_stream["sha256"] and sha(LIVE/gobo_stream["file"]) == gobo_stream["sha256"]
    points = np.fromfile(LIVE/point_stream["file"],dtype="<f4").astype(float).reshape(4660,17,8)
    gobos = np.fromfile(LIVE/gobo_stream["file"],dtype="<f4").astype(float).reshape(4660,3)
    with dest.open("wb") as raw, gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as out:
        for i, (row, orig, (delta, sample)) in enumerate(zip(frames, reference, frame_samples(probe), strict=True)):
            assert row["frame"] == orig["frame"] == i
            p = row["params"]["VLActorParameter"]
            scales = [p[k] for k in ("giScale","additiveLightScale","additiveLightSpecularScale")] + [0]
            assert all(np.isfinite(scales))
            for key in ("giScale", "additiveLightScale", "additiveLightSpecularScale",
                        "lightColor", "matCapOffset", "shadeApplyRatio", "rimColor", "rimPower"):
                assert orig["params"]["VLActorParameter"][key] == p[key], (i, key)
            assert orig["params"]["ColorAdjustments"]["postExposure"] == row["params"]["ColorAdjustments"]["postExposure"]
            # 全帧条件数值：假设这三个源灯均为 visible 候选，在近邻实测头骨处计算同一个合成脸片元。
            # 缺少 50 ms 内头骨的帧只保留 Timeline 原输入。目标实机 draw/可见灯顺序另记 null。
            parts = None if sample is None else frame_terms(sample, lamps[i], p, fixtures_by_frame[15])
            full = None if sample is None else frame_terms(sample, lamps[i], p, fixtures_by_frame[15],
                                       (points[i],other["lights"],gobos[i],other["goboLights"]))
            if i in fixtures_by_frame:
                expected = fixtures_by_frame[i]["original"]
                for key in ("D","main","SH","additionalDiffuse","additionalSurfaceSpec","additionalGGX","hdr"):
                    assert np.allclose(parts[key], expected[key], atol=2e-5, rtol=0), (i,key,parts[key],expected[key])
                    assert np.allclose(full[key], all_fixtures[i]["original"][key], atol=2e-5, rtol=0), (i,key)
            info = dict(frame=i, sourceTime=row["evaluatedTime"], globalLightParameter=scales,
                        matCapLightColor=p["lightColor"], ev=row["params"]["ColorAdjustments"]["postExposure"],
                        sourceSpotPositionSrgbIntensity=lamps[i].tolist(), nearestP16DeltaSeconds=delta,
                        conditionalFaceIfThreeSpotsVisible=parts,
                        positiveExtraPointIds=[other["lights"][j]["sourceLightID"] for j in np.flatnonzero(points[i,:,6]>0)],
                        positiveGoboIds=[other["goboLights"][j]["sourceLightID"] for j in np.flatnonzero(gobos[i]>0)],
                        conditionalFaceIfAllPositiveLightsVisible=full,
                        originalF02Draw=None, originalF02HDR=None)
            out.write((json.dumps(info, separators=(",",":"))+"\n").encode())


if __name__ == "__main__":
    main()
