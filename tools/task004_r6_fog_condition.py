"""以归档原生密度变换和 PS 163 雾指令，计算 R5b 视点下的条件变化。"""

import gzip
import hashlib
import json
from pathlib import Path
import struct
import sys

import numpy as np


def densities_from_archive(root):
    # Unicorn 运行归档自带的标量 SSE 分派。只改变模拟器副本的 CPU 能力标志。
    sys.path.insert(0, str(root / ".tmp_cache/task004-r6-emulator"))
    import unicorn as uc
    from unicorn import x86_const as x86

    path = root.parent / "il2cpp_re/GameAssembly_mem.dll"
    image = path.read_bytes()
    assert hashlib.sha256(image).hexdigest() == "07bf3c4372b64aa747bca14dad505fa3a915230878c69516d91632121b68ef22"
    assert struct.unpack_from("<f", image, 0x8364d18)[0] == 4
    em = uc.Uc(uc.UC_ARCH_X86, uc.UC_MODE_64)
    em.mem_map(0, (len(image)+4095)//4096*4096)
    em.mem_write(0, image)
    stack = 0x20000000
    end = stack+0x8000
    em.mem_map(stack, 0x10000)
    em.mem_write(0xb0fb0cc, bytes(4))
    tests = {}
    for value in (0., .125, .2, .25, .9, 1., 2.):
        sp = stack+0x7008
        em.mem_write(sp, struct.pack("<Q",end))
        em.reg_write(x86.UC_X86_REG_RSP,sp)
        arg = struct.pack("<f",value)
        em.reg_write(x86.UC_X86_REG_XMM0,int.from_bytes(arg,"little"))
        em.reg_write(x86.UC_X86_REG_XMM1,int.from_bytes(struct.pack("<f",4),"little"))
        em.emu_start(0x96ad40,end,count=10000)
        result = em.reg_read(x86.UC_X86_REG_XMM0) & 0xffffffff
        assert em.reg_read(x86.UC_X86_REG_RIP) == end and result == int.from_bytes(struct.pack("<f",struct.unpack("<f",arg)[0]**4),"little")
        tests[str(value)] = struct.unpack("<f",result.to_bytes(4,"little"))[0]
    return dict(helperRVA="0x96AD40",caller="0x7A2235C..7A2236E and 0x7A22398..7A223A6",
                binarySHA256=hashlib.sha256(image).hexdigest(),emulator=uc.__version__,targetCPUFlagOriginal=1,targetCPUFlagEmulated=0,
                scope="Archived fallback SSE path, RIP returned normally; archived AVX/FMA path not validated by emulator",
                fourthPowerResultFloat32=tests)


def clip_components(root, frame):
    path=root.parent/"live-re/data-recovery/volume-source/original-volume-program.json.gz"
    prog=json.loads(gzip.decompress(path.read_bytes()))
    components={}
    for clip in prog["clips"]:
        timing=clip["timing"]
        start=timing["m_Start"]
        stop=start+timing["m_Duration"]
        profile=prog["volumes"][clip["volume"]]["profile"]
        if clip["muted"] or not profile or not start <= frame/30 < stop:
            continue
        for component in prog["profiles"][profile]["components"]:
            co=prog["components"].get(component,{})
            kind=co.get("type")
            if kind not in ("DepthFog","SphereFog"):
                continue
            assert kind not in components and co["fields"]["active"]
            assert start + max(0,timing["m_EaseInDuration"],timing["m_BlendInDuration"]) < frame/30
            assert stop - max(0,timing["m_EaseOutDuration"],timing["m_BlendOutDuration"]) > frame/30
            components[kind]=dict(component=component,volume=clip["volume"],track=clip["track"],playable=clip["playable"],
                                  profile=profile,director=clip["director"],start=start,end=stop,fields=co["fields"])
    assert set(components)=={"DepthFog","SphereFog"}
    return components


def summarize(world, eye_depth, camera, source, lit, weights, densities):
    # 原 DXBC 第 750–808 行。反事实仅在 Forward 163 被选择、给定 Fog 全局生效时成立。
    fields=lambda k:source[k]["fields"]
    df,sf=fields("DepthFog"),fields("SphereFog")
    def val(field):
        assert field["m_OverrideState"]
        return field["m_Value"]
    d=val(df["density"])
    s=val(sf["density"])
    pow4=lambda x:densities["fourthPowerResultFloat32"][str(round(x,4))]
    wd=1-np.exp(-pow4(d)*eye_depth)
    center=np.array([val(sf["position"])[k] for k in "xyz"])
    radius=val(sf["radius"])
    ray=world-camera
    length=np.linalg.norm(ray,axis=1)
    ray/=length[:,None]
    oc=(camera-center)/radius
    b=ray@oc
    c=oc@oc-1
    discr=b*b-c
    sqrt=np.sqrt(np.maximum(0,discr))
    lo=np.maximum(-b-sqrt,0)
    hi=np.minimum(-b+sqrt,length/radius)
    def primitive(t):
        return t*(c+t*(b+t/3))
    ws=np.where((discr>=0)&(hi>=lo), .75*(primitive(lo)-primitive(hi))*pow4(s),0)
    def clr(f):
        return np.array([val(f["color"])[k] for k in "rgb"])
    def linear(x):
        # Unity 的 HDR 延长段为 pow(x, 2.2)，保留不转换颜色空间的独立条件。
        return np.where(x<=.04045,x/12.92,np.where(x<1,((x+.055)/1.055)**2.4,x**2.2))
    def effect(dw,sw,colors):
        mix=np.clip(np.minimum(dw,val(df["maxAmount"]))+np.minimum(sw,val(sf["maxAmount"])),0,1)
        fogged=lit + mix[:,None]*(dw[:,None]*colors[0]+sw[:,None]*colors[1]-lit)
        y=(fogged-lit)@weights
        return dict(deltaRGBMean=(fogged-lit).mean(axis=0).tolist(),deltaYMean=float(y.mean()),
                    minDeltaY=float(y.min()),maxDeltaY=float(y.max()),meanMix=float(mix.mean()),
                    positiveDeltaYCount=int((y>0).sum()),negativeDeltaYCount=int((y<0).sum()))
    rgb=(clr(df),clr(sf))
    raw_and_linear={}
    for branch, colors in (("LinearProjectGammaToLinear",tuple(linear(c) for c in rgb)),("rawRGB",rgb)):
        raw_and_linear[branch]=dict(both=effect(wd,ws,colors),onlyDepth=effect(wd,np.zeros_like(ws),colors),
                                    onlySphere=effect(np.zeros_like(wd),ws,colors))
    return dict(eyeDepthRange=[float(eye_depth.min()),float(eye_depth.max())],depthWeightRange=[float(wd.min()),float(wd.max())],
                sphereWeightRange=[float(ws.min()),float(ws.max())],branches=raw_and_linear,
                conditionalOnly="Assume archived Forward163, authored values are active GPU inputs on the modern non-legacy branch, local pose and camera. Not original scene readback or deferred chain.")
