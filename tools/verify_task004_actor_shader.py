"""Task004 离线重读原材质、反射与 GPU 程序。数值样例的范围在收据中逐项记录。"""
import argparse
import hashlib
import json
import math
from pathlib import Path
import struct
import sys

import lz4.block
import numpy as np
import UnityPy

ROOT = Path(__file__).resolve().parents[1]
UMA = ROOT.parent
SYNC = UMA / "render-out/_codex_sync"
REF = UMA / "live-re/data-recovery/volume-source/reflection-source"
ARCHIVE = UMA / "handoff/gpt/SHADER-V73-2026-11-18"
ATLAS = ROOT / "manifest/MASTER-ATLAS-CONTRACT.json"
UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.21f1"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def filehash(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def source_key(asset, ptr):
    pid = ptr["m_PathID"]
    file_id = ptr["m_FileID"]
    cab = asset.name if not file_id else asset.externals[file_id - 1].path.rsplit("/", 1)[-1]
    return f"{cab}:{pid}" if pid else None


def materials(atlas):
    bundles = {}
    rows = []
    for source in atlas["materials"]:
        name = source["bundle"]
        if name not in bundles:
            bundles[name] = UnityPy.load(str(ROOT / "bundles" / (name + ".unity3d")))
        cab, pid = source["id"].split(":")
        asset = next(a for a in bundles[name].assets if a.name == cab)
        obj = asset.objects[int(pid)]
        raw = obj.read_typetree()
        props = raw["m_SavedProperties"]
        assert source["properties"] == {k: dict(props[k]) for k in source["properties"]}
        for key, value in source["renderState"].items():
            assert json.loads(json.dumps(raw[key])) == value, (pid, key)
        slots = []
        for key, env in props["m_TexEnvs"]:
            expected = source["slots"][key]
            target = source_key(asset, env["m_Texture"])
            assert target == expected["texture"] and expected["scale"] == env["m_Scale"] and expected["offset"] == env["m_Offset"]
            if target:
                tcab, tpid = target.split(":")
                tasset = next(a for a in bundles[name].assets if a.name == tcab)
                texture = tasset.objects[int(tpid)].read_typetree()
                assert texture["m_Name"] == expected["name"] and texture["m_ColorSpace"] == expected["colorSpace"]
                assert all(texture["m_TextureSettings"][k] == v for k, v in expected["sampler"].items())
                assert texture["m_TextureFormat"] == expected["format"]
            slots.append(dict(slot=key, **expected, disposition="source-object" if target else "source-null", drawReadback=None))
        assert len(slots) == 11
        rows.append(dict(key=[name, cab, pid], name=raw["m_Name"], objectSHA256=digest(obj.get_raw_data()),
                         state=source["renderState"], slots=slots, shader=source_key(asset, raw["m_Shader"]),
                         sourceFloats=source["properties"]["m_Floats"], sourceColors=source["properties"]["m_Colors"]))
    bindings = []
    for row in atlas["detail"]["actorMicRendererSlots"]:
        cab, pid = row["renderer"].split(":")
        asset = next(a for a in bundles[row["bundle"]].assets if a.name == cab)
        values = [source_key(asset, p) for p in asset.objects[int(pid)].read_typetree()["m_Materials"]]
        assert values == row["slots"]
        bindings.append(dict(bundle=row["bundle"], renderer=row["renderer"], slots=values))
    present = sum(bool(slot["texture"]) for row in rows for slot in row["slots"])
    assert (len(rows), present) == (9, 38)
    return dict(materials=rows, rendererSlots=bindings, sourceNonempty=present, sourceNull=99-present,
                unresolvedSourceReferences=0, liveDrawVerified=None)


def cubemaps(atlas, rebuild):
    from UnityPy.helpers.ResourceReader import get_resource_data
    sys.path.insert(0, str(UMA / "tools/studio_pipeline"))
    from catalog import read_locked
    entries = json.loads((UMA / "live-re/data-recovery/source-closure/batch-002/source-lock.json").read_bytes())["entries"]
    results = []
    for cube in atlas["detail"]["cubemaps"][:2]:
        entry = next(e for e in entries if e["name"] == cube["bundle"])
        env = UnityPy.load(read_locked(entry))
        cab, pid = cube["id"].split(":")
        asset = next(a for a in env.assets if a.name == cab)
        tree = asset.objects[int(pid)].read_typetree()
        stream = tree["m_StreamData"]
        raw = get_resource_data(stream["path"], asset, stream["offset"], stream["size"])
        assert (tree["m_Width"],tree["m_Height"],tree["m_MipCount"],tree["m_ImageCount"],tree["m_TextureFormat"]) == (64,64,7,6,22)
        assert raw == (REF / (cube["name"] + ".rgb9e5")).read_bytes() and digest(raw) == cube["bytesSHA256"]
        cache = ROOT / cube["offline"]
        words = np.frombuffer(raw, dtype="<u4")
        expected = np.ones((len(words),4),dtype="<f4")
        for channel in range(3):
            expected[:,channel] = np.ldexp((words >> (9*channel)) & 511, (words >> 27).astype(int) - 24)
        if rebuild and cache.read_bytes() != expected.tobytes():
            cache.write_bytes(expected.tobytes())
        stored = cache.read_bytes()
        maximum = 0
        count = 0
        slices = []
        for face in range(6):
            for mip in range(7):
                start = count
                for _ in range((64 >> mip)**2):
                    word, = struct.unpack_from("<I",raw,count*4)
                    scalar = [math.ldexp((word >> s) & 511, (word >> 27)-24) for s in (0,9,18)] + [1.]
                    actual = struct.unpack_from("<4f",stored,count*16)
                    maximum = max(maximum, max(abs(a-b) for a,b in zip(actual,scalar)))
                    count += 1
                slices.append(dict(face=face,mip=mip,offsetTexels=start,texels=count-start))
        assert maximum == 0 and count * 16 == len(stored)
        results.append(dict(key=cube["id"], bundle=cube["bundle"], sourceBundleSHA256=entry["sha256"],
                            name=cube["name"], sourceSHA256=digest(raw), sourceStream=stream, textureSettings=tree["m_TextureSettings"], file=str(cache),
                            outputSHA256=digest(stored), exactComponents=count*4, maximum=maximum,
                            faceMipSlices=slices, originalDrawOrientation=None))
    return results


def programs(shader):
    env = UnityPy.load(shader["bundle"])
    asset = next(f for f in env.assets if f.name == "globalgamemanagers.assets")
    obj = asset.objects[70]
    assert digest(obj.get_raw_data()) == shader["objectSHA256"]
    sh = obj.read()
    blob = lz4.block.decompress(bytes(sh.compressedBlob), uncompressed_size=sh.decompressedLengths[0][0])
    found = set()
    j = 0
    while (j := blob.find(b"DXBC", j)) >= 0:
        length, = struct.unpack_from("<I",blob,j+24)
        found.add(digest(blob[j:j+length]))
        j += length
    assert found == {r["sha256"] for r in shader["programs"].values()}
    return {v["passName"]:shader["programs"][str(v["program"])]["sha256"] for v in shader["variants"] if v["stage"]=="progFragment"}


def evaluate_program(assembly, uv, settings, c0, c1):
    """只解释四个已锁定 PS 实际出现的算术指令，用原 swizzle 和目标写掩码。"""
    import re
    registers = {k:np.asarray(v,dtype=np.float32) for k,v in
                 {"v1":[*uv,0,0], "cb0[134]":settings, "cb0[135]":c0, "cb0[136]":c1,
                  "r0":[0]*4, "o0":[0]*4}.items()}

    def fetch(operand):
        negative = operand.startswith("-")
        token = operand.lstrip("-")
        if token.startswith("l("):
            val = np.array([float(x.strip()) for x in token[2:-1].split(",")],dtype=np.float32)
        else:
            absolute = token.startswith("|")
            reg, swizzle = token.strip("|").split(".")
            val = registers[reg][["xyzw".index(c) for c in swizzle]]
            if absolute:
                val = abs(val)
        return -val if negative else val

    for line in assembly.splitlines():
        op, _, args = line.strip().partition(" ")
        if op not in ("add","mul","mad","sqrt","dp2","min","max","mov"):
            continue
        dest, *operands = re.split(r",\s*(?![^()]*\))",args)
        reg, mask = dest.split(".")
        values = [fetch(s) for s in operands]
        if op == "dp2":
            result = np.atleast_1d(np.dot(values[0][:2],values[1][:2]))
        else:
            def component(value, lane):
                return value[0] if value.size == 1 else value[lane]
            result = []
            for lane in ["xyzw".index(c) for c in mask]:
                v = [component(x, lane) for x in values]
                if op == "mad": output = v[0]*v[1]+v[2]
                elif op == "add": output = v[0]+v[1]
                elif op == "mul": output = v[0]*v[1]
                elif op == "sqrt": output = np.sqrt(v[0])
                elif op == "min": output = min(v)
                elif op == "max": output = max(v)
                else: output = v[0]
                result.append(output)
        registers[reg][["xyzw".index(c) for c in mask]] = result
    return registers["o0"]


def optics(shader):
    c0,c1=np.array([4.,.4,.15,.5]), np.array([.2,.3,1.4,.75])
    uv_points = [(x,y) for x in (0.,.125,.5,.68,.875,1.) for y in (0.,.2,.5,.9,1.)]
    trials=[]
    for mode in range(1,5):
        assembly=shader["programs"][str(mode+1)]["assembly"]
        maximum = 0.
        for aspect in (1.,2.,1280/544/(16/9)):
            settings=np.array([.17,aspect,.6,.7]) if mode == 4 else np.array([-.05/aspect,.125,aspect/.7,1/.9])
            for uv in uv_points:
                result=evaluate_program(assembly, uv, settings, c0, c1)
                if mode in (1,2):
                    r=min(1.,np.linalg.norm((uv+settings[:2]-.5)*settings[2:]))
                    alpha=1-r if mode==1 else r
                    rgb=alpha*((1-r)*c0[:3]+r*c1[:3] if mode==1 else (1-r)*c1[:3]+r*c0[:3])
                elif mode == 3:
                    alpha, rgb = 1., c0[:3]
                else:
                    q=np.abs(np.array(uv)-.5)*[aspect,1]*2-settings[2:]+settings[0]
                    alpha=max(0.,np.linalg.norm(np.maximum(q,0))+min(max(q),0)-settings[0])
                    rgb=alpha*np.maximum(alpha*c0[:3],1)
                maximum=max(maximum,float(max(abs(result-np.r_[rgb,alpha]))))
        assert maximum<2e-6
        trials.append(dict(passIndex=mode-1, cases=len(uv_points)*3, maxAbs=maximum))
    return dict(originalPassHashes=programs(shader), independentDXBCInterpreterVsEquation=trials,
                colorInputs="线性 HDR；C# 使用 Mathf.GammaToLinearSpace RGB 一次，alpha 原样。", 
                injection="APPROX_TEMP BeforeRenderingPostProcessing", originalFramePlacement=None,
                drawReadback=None, squareNativePackingRVA="0x7aa706c..0x7aa7116", squareSizeFloor=0.1)


def actor_variants(atlas):
    shader_bundle = ROOT / "bundles/actor-shader.unity3d"
    env = UnityPy.load(str(shader_bundle))
    cab, pid = atlas["materials"][0]["shader"].split(":")
    asset = next(a for a in env.assets if a.name == cab)
    obj = asset.objects[int(pid)]
    raw = obj.get_raw_data()
    assert raw == (ARCHIVE / "default-object.bin").read_bytes()
    tree = obj.read()
    platform = list(tree.platforms).index(4)
    blob = bytes(tree.compressedBlob)
    stored = set()
    for off, size, length in zip(tree.offsets[platform],tree.compressedLengths[platform],tree.decompressedLengths[platform]):
        segment = lz4.block.decompress(blob[off:off+size], uncompressed_size=length)
        cursor = 0
        while (cursor := segment.find(b"DXBC",cursor)) >= 0:
            size, = struct.unpack_from("<I",segment,cursor+24)
            stored.add(digest(segment[cursor:cursor+size]))
            cursor += size
    index = json.loads((ARCHIVE / "binding-crosscheck-v2.json").read_bytes())["rows"]
    rows = []
    for mat in atlas["materials"]:
        selected = [r for r in index if r["pass_index"] == 0 and r["stage"] == "progFragment"
                    and set(r["keywords"]) == set(mat["renderState"]["m_ValidKeywords"])]
        row, = selected
        assert row["dxbc_sha256"] in stored
        rows.append(dict(material=mat["id"], name=mat["name"], program=row["program"], candidate=row["dxbc_sha256"],
                         textures=row.get("textures"), keywords=row["keywords"]))
    return dict(shaderObjectSHA256=digest(raw), variants=rows,
                scope="序列化本地有效关键词筛选 Forward；未观测的全局关键词可以改变实机 draw 变体。")


def branches(atlas):
    hair_hash=atlas["native"]["hair"]["pixelProgram"]
    eye_hash="8448094066088dd299a3be01704e32d2c6b8d83cb06713707550b7fcc32b95ab"
    outline_hash="34984be31fffccd6786689c93d3333c13a233107df75b253139bba3b3b35eae6"
    for h in (hair_hash,eye_hash,outline_hash):
        assert filehash(ARCHIVE / "programs-v2" / (h+".dxbc"))==h
    hair=[]
    for a,b in ((.25,0.),(.6,.05)):
        lo,hi=np.float32(a)-np.float32(b),np.float32(a)+np.float32(b)
        tests = (np.nextafter(lo,np.float32(-np.inf)),lo,(lo+hi)/2,hi,np.nextafter(hi,np.float32(np.inf)))
        for x in dict.fromkeys(tests):
            with np.errstate(invalid="ignore",divide="ignore"):
                t=np.float32(x-lo)*(np.float32(1)/(hi-lo))
            u=np.fmin(np.float32(1),np.fmax(np.float32(0),t))
            for uv in ((.75,.8),(.8,.75),(.8,.8)):
                weight=0. if min(uv)>.75 else .8*u*u*(3-2*u)
                hair.append(dict(threshold=[a,b],nh4=float(x),uv=uv,mask=.8,weight=float(weight)))
    eyes=[]
    for alpha in (0,.25,.5,1):
        source=np.array([.2,1.4,4.])
        expected=np.clip(source*alpha,1e-5,100)
        eyes.append(dict(alpha=alpha,rgbBeforePremultiply=list(source),storedRGB=list(expected),
                         overGray=list(expected+.3*(1-alpha))))
    for n in range(256):
        value=n/255
        hi=math.floor(value*15.9375+.03125)
        assert hi==n>>4 and abs(value*255.-16.*hi-(n&15))<1e-7
    rimtrack=json.loads((ROOT/"manifest/task003-rim-volume.json").read_bytes())["frames"]
    tests=[]
    for yaw,pitch,roll in [(0,0,0),(30,35,0),(30,-35,0),(30,35,60),(*rimtrack[2375]["rimAngle"],0)]:
        y,p=map(math.radians,(yaw,pitch))
        d=[math.sin(y)*math.cos(p),-math.sin(p),math.cos(y)*math.cos(p)]
        tests.append(dict(yaw=yaw,pitch=pitch,cameraRoll=roll,viewSpaceDirection=d))
    spec = ROOT / "project/Assets/Shaders/GakumasActorDefaultSpec.shader"
    feature = ROOT / "project/Assets/GakumasParaffinRendererFeature.cs"
    hlsl = spec.read_text(encoding="utf8")
    assert hlsl.index("baseColor0 = lerp(baseColor0, highlight, weight)") < hlsl.index("float3 litAlbedo") < hlsl.index("float3 diffuseColor")
    assert hlsl.index("colorScaled *= alpha;") < hlsl.index("clamp(colorScaled, 0.00001, 100.0)")
    assert hlsl.index("baseColor0 += add") < hlsl.index("float3 litAlbedo")
    src = feature.read_text(encoding="utf8")
    assert src.index("Draw(cmd, value.flare0") < src.index("Draw(cmd, value.flare1")
    body = ROOT / "project/Assets/Shaders/GakumasParaffin.shader"
    assert "Blend One One" in body.read_text(encoding="utf8")
    assert [x for x in ("Ellipse", "EllipseInv", "Fill", "Square") if f'Name "{x}"' in body.read_text()] == ["Ellipse","EllipseInv","Fill","Square"]
    source_hashes = {str(p.relative_to(ROOT)):filehash(p) for p in [spec,feature,body,
                      ROOT / "project/Assets/Shaders/GakumasEyeIris.shader",
                      ROOT / "project/Assets/Editor/Modules/M2_ActorMaterialModule.cs"]}
    return dict(sourceHashes=source_hashes, staticOrderAssertions=True, runtimeImplementedGPUValues=None, hairSource=hair_hash, hairWidthAndUV=hair, eyeCandidate=eye_hash, eyePremultiply=eyes,
                outlineCandidate=outline_hash, exhaustiveByteSplits=256, rimCases=tests,
                scope="分支代数和候选原程序身份；场景实际 GPU 中间量、roll 后有效 N 与几何待实测。")


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--rebuild-cubes",action="store_true")
    args=parser.parse_args()
    atlas=json.loads(ATLAS.read_bytes())
    receipt=dict(atlasSHA256=filehash(ATLAS),materials=materials(atlas),actorVariants=actor_variants(atlas),cubemaps=cubemaps(atlas,args.rebuild_cubes),
                 optics=optics(atlas["detail"]["paraffinShader"]),branches=branches(atlas))
    out=SYNC/"TASK004-SHADER-NUMERICS.json"
    out.write_text(json.dumps(receipt,ensure_ascii=False,indent=2,allow_nan=False),encoding="utf8")
    print(out)


if __name__=="__main__":
    main()

