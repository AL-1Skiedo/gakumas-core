"""在输出时钟与 P16 原生时钟分别求值。原帧、段内插值、未观测分别计数。"""
import bisect
import collections
import itertools
import gzip
import hashlib
import json
import math
import re
import struct

import numpy as np
from scipy.spatial.transform import Rotation
from task003_actor_camera_sources import *


def sha(p):
    with p.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def unit(q):
    return q / np.linalg.norm(q, axis=-1, keepdims=True)


def qslerp(a, b, t):
    a, b = unit(a), unit(b)
    dot = np.sum(a*b, axis=-1, keepdims=True)
    b = np.where(dot < 0, -b, b)
    angle = np.arccos(np.minimum(1, np.abs(dot)))
    # sinc 在小角度连续，避免符号反转和零除。
    return unit(a*((1-t)*np.sinc((1-t)*angle/np.pi)) + b*(t*np.sinc(t*angle/np.pi)))


def sample_curve(c, t):
    if not c["times"]:
        return c["value"]
    i = max(0, bisect.bisect_right(c["times"], t)-1)
    u = t - c["times"][i]
    a,b,h,v = c["coefficients"][4*i:4*i+4]
    return float(np.float32(((a*u+b)*u+h)*u+v))


def constant_steps(curves):
    events=[]
    for axis,c in enumerate(curves):
        for j in range(1,len(c["times"])):
            old=c["coefficients"][4*(j-1):4*j]; new=c["coefficients"][4*j+3]
            if old[:3]==[0,0,0] and old[3]!=new and c["times"][j]>0:
                events.append(dict(time=c["times"][j],axis=axis,before=old[3],after=new))
    return events


def camera_matrix(p, q, focal, aspect, near, far):
    v = np.eye(4)
    v[:3,:3] = np.diag([1,1,-1]) @ Rotation.from_quat(q).as_matrix().T
    v[:3,3] = -v[:3,:3] @ p
    proj = np.zeros((4,4))
    proj[0,0],proj[1,1] = focal/(12*aspect),focal/12
    proj[2,2],proj[2,3],proj[3,2] = -(far+near)/(far-near),-2*far*near/(far-near),-1
    return v,proj


def read_p16_face(meta, path):
    raw = gzip.decompress(path.read_bytes())
    magic,n,width,nd,version = struct.unpack_from("<4s4I",raw)
    assert (magic,n,width,nd,version) == (b"SKC1",meta["frames"],meta["columns"],meta["dynamicScalars"],1)
    base = np.frombuffer(raw,dtype="<f4",count=width,offset=20)
    ix = np.frombuffer(raw,dtype="<u4",count=nd,offset=20+width*4)
    series = np.frombuffer(raw,dtype=[("frame","<i4"),("time","<f8"),("v","<f4",nd)],offset=20+(width+nd)*4)
    start = width-len(meta["face"])
    faces=np.tile(base[start:], (n,1))
    use=ix>=start
    faces[:,ix[use]-start]=series["v"][:,use]
    return faces, series["time"], series["frame"]


def metric_row(candidate, reference, names, skipped_positions=None):
    diffs = np.abs(candidate[:,:3]-reference[:,:3])
    for name,axis in skipped_positions or ():
        if name in names:
            diffs[names.index(name),axis]=0
    delta_p = diffs.max(axis=1)
    delta_s = np.abs(candidate[:,7:10]-reference[:,7:10]).max(axis=1)
    cosine = np.abs(np.sum(unit(candidate[:,3:7])*unit(reference[:,3:7]),axis=1)).clip(0,1)
    h,i,k = int(delta_p.argmax()),int(cosine.argmin()),int(delta_s.argmax())
    return dict(position=float(delta_p[h]),posBone=names[h], scale=float(delta_s[k]),scaleBone=names[k],
                oneMinusAbsDot=float(1-cosine[i]),angleDeg=float(2*np.degrees(np.arccos(cosine[i]))),angleBone=names[i],
                inputUnitMax=float(np.max(np.abs(np.linalg.norm(candidate[:,3:7],axis=1)-1))))


def face_max(err, names):
    i=int(np.argmax(err))
    return dict(percentagePoints=float(err[i]), shape=names[i])


def locked_assets(actor, meta):
    nodes=actor["nodes"]
    names=[n["name"] for n in nodes]
    aliases={"mdl_chr_hski-base-0000_face":"Root_Face","mdl_chr_hski-cstm-0000_hair":"Root_Hair"}
    p16paths=["/".join(re.sub(r"\[\d+\]$","",x) for x in p.split("/")[1:]) for p in meta["bonePaths"]]
    def full(i):
        n=nodes[i]; parent=n["parent"]
        return (full(parent)+"/" if parent >= 0 else "")+aliases.get(n["name"],n["name"])
    prefabs=("mdl_chr_hski-cstm-0000_body","mdl_chr_hski-cstm-0000_hair","mdl_chr_hski-base-0000_face")
    raw={n["name"]:n for b in read(ROOT / "manifest/prefab-hierarchy-tree.json")["bundles"] if b["bundle"] in prefabs for n in b["nodes"]}
    mapping=[]
    for i,name in enumerate(names):
        path=full(i)
        index,=[j for j,p in enumerate(p16paths) if p==path]
        src=raw["mdl_chr_hski-cstm-0000_body" if name=="Root_Body" else name]
        mapping.append(dict(name=name, candidateIndex=i, assembledPath=path, p16Index=index,p16FullPath=meta["bonePaths"][index],
                            sourceTransformKey=src["transform_key"],sourcePrefabPath=src["full_path"]))
    assert len(set(names))==len({r["p16Index"] for r in mapping})==len({tuple(r["sourceTransformKey"]) for r in mapping})==383
    meshes=[]
    for name in prefabs[:2]:
        env=UnityPy.load(str(ROOT/"bundles"/(name+".unity3d")))
        for o in env.objects:
            if o.type.name!="SkinnedMeshRenderer": continue
            t=o.read_typetree()
            mesh=o.assets_file.objects[t["m_Mesh"]["m_PathID"]]
            b=mesh.read_typetree()["m_BindPose"]
            assert len(t["m_Bones"])==len(b)
            bone_keys=[]
            for ptr in t["m_Bones"]:
                tr=o.assets_file.objects[ptr["m_PathID"]]
                go=o.assets_file.objects[tr.read_typetree()["m_GameObject"]["m_PathID"]]
                nm=go.read_typetree()["m_Name"]; assert nm in names
                bone_keys.append([name,tr.assets_file.name,str(tr.path_id)])
            meshes.append(dict(meshKey=[name,mesh.assets_file.name,str(mesh.path_id)],slots=len(b),bones=bone_keys,
                               bindposes=b))
    return mapping,meshes


def check_body_curves(mapping,times,bones,pose):
    original=UnityPy.load(str(ROOT/"bundles"/(MOTION+".unity3d")))
    obj,=[o for o in original.objects if (o.assets_file.name,str(o.path_id))==tuple(BODY[1:])]
    clip=ScalarClip(obj.read_typetree())
    source=np.array([clip.sample(t) for t in times])
    paths={crc(m["assembledPath"]):m for m in mapping}
    rows=[]
    idx=np.rint(times*30).astype(int)
    for b in clip.bindings:
        if b["typeID"]!=4:continue
        m=paths.get(b["path"])
        r=dict(pathHash=b["path"],property=b["attribute"],scalarOffset=b["scalar_offset"],width=b["scalar_width"],
               assembledPath=m["assembledPath"] if m else None,matchedP16Rows=len(times) if m else 0)
        rows.append(r)
        if not m:continue
        prop=b["attribute"];off=b["scalar_offset"];x=source[:,off:off+b["scalar_width"]]
        sl={1:slice(0,3),2:slice(3,7),3:slice(7,10),4:slice(3,7)}[prop]
        target=bones[:,m["p16Index"],sl].astype(float)
        old=pose[idx,m["candidateIndex"],sl].astype(float)
        def err(x):
            if prop not in (2,4):return float(np.max(np.abs(x-target)))
            return float(np.max(2*np.degrees(np.arccos(np.abs((unit(x)*unit(target)).sum(axis=1)).clip(0,1)))))
        if prop==4:
            tests={}
            for axes in itertools.permutations("xyz"):
                order="".join(axes)
                rotation=Rotation.from_euler(order,x[:,["xyz".index(axis) for axis in order]],degrees=True).as_quat()
                tests[order]=err(rotation)
            r["extrinsicEulerOrderMaxDegrees"]=tests
            x=Rotation.from_euler("xyz",x,degrees=True).as_quat()
        r.update(sourceMaxVsP16=err(x),legacyRoundedCacheMaxVsP16=err(old),
                 unit="degrees, extrinsic XYZ with all six orders independently compared" if prop==4 else "degrees" if prop==2 else "local units",
                 consumedSourceBranch=(m["name"],prop) in (("Move",1),("LeftHand1_I",4)))
    return rows


def load_native_avatar(times, frames):
    """只取原生 clip、R04 Avatar 的求值。含 P16 髋替换的文件只做哈希核对。"""
    folder=R04/"observed-avatar"
    direct=folder/"source-clip-local-pose-ik-off.bin"
    alias=R04/"clip-alias"/(MOTION+".unity3d")
    paths=[direct,folder/"times.bin",folder/"source-body-recorded-hips.bin",
           R04/"project/Assets/SakiR04ObservedAvatar.asset",alias]
    first=read(ACTOR/"r04-avatar/cross-take-comparison-ik-off.json")["hashes"]
    second=read(ACTOR/"r04-avatar/replay-entry-receipt.json")["hashes"]
    locks={Path(k).name:v for k,v in {**first,**second}.items()}
    for p in paths:assert sha(p)==locks[p.name]
    native=np.fromfile(direct,dtype=[("frame","<i4"),("time","<f8"),("pose","<f4",(54,7))])
    timing=np.fromfile(paths[1],dtype=[("frame","<i4"),("time","<f8")])
    assert np.array_equal(timing["time"],times) and np.array_equal(timing["frame"],frames)
    assert np.array_equal(native["time"],times) and np.array_equal(native["frame"],frames) and np.isfinite(native["pose"]).all()
    def clip_object_hash(path):
        o,=[x for x in UnityPy.load(str(path)).objects if x.path_id==int(BODY[2]) and x.assets_file.name==BODY[1]]
        return hashlib.sha256(o.get_raw_data()).hexdigest()
    original_hash=clip_object_hash(ROOT/"bundles"/(MOTION+".unity3d"))
    assert clip_object_hash(alias)==original_hash
    return native["pose"],dict(verifiedSHA256={str(p):sha(p) for p in paths},bodyObjectRawSHA256=original_hash,
        sourceGraph=read(folder/"editor-results-ik-off.json"), usedIndependentSource=str(direct),
        observedHipsVariantUsed=False,sourceGrid=list(times[[0,-1]]),sourceRows=len(times),
        outputGrid="原档为5015个P16时刻。与30Hz相同仅f0；同段位置线性、旋转SLERP只标估算；间隙/尾外无原生验证。")


def run():
    data, direct, fclip, foffsets=build_sources()
    shotlist=data["shots"]; starts=[s["start"] for s in shotlist]
    cam_obs=read(TAKE/"camera-ParticleReader_after_Game3D.json")
    origrows=cam_obs["rows"]
    obs=read(TAKE/"runtime/all-bone-observations.json")
    bp=TAKE/"runtime"/obs["file"]; tp=TAKE/"runtime"/obs["timing"]["file"]
    bones=np.memmap(bp,dtype="<f4",mode="r").reshape(obs["observedRows"],obs["boneCount"],17)
    clock=np.fromfile(tp,"<f8").reshape(-1,4); times=clock[:,0]; ef=clock[:,3].astype(int)
    face_meta=read(ACTOR/"assembly/P16-secondary-layout.json")
    face_file=ACTOR/"assembly/P16-secondary-and-face.bin.gz"
    weights,face_times,face_frames=read_p16_face(face_meta,face_file)
    r04,r04_evidence=load_native_avatar(times,ef)
    assert np.array_equal(times,face_times) and np.array_equal(ef,face_frames)
    assert len(origrows)==len(times) and all(r["takeId"]==obs["takeId"]==face_meta["take"] and
        r["pid"]==obs["pid"]==face_meta["pid"] and r["frame"]==e and r["directorTime"]==tt and
        r["phase"]=="particle_mesh_after_game3d" and r["cameraId"]==origrows[0]["cameraId"]
        for r,tt,e in zip(origrows,times,ef))
    assert sha(bp)==bp.stem and sha(tp)==tp.stem and sha(face_file)==face_meta["payloadSHA256"]
    assert [s["frameInterval"] for s in cam_obs["coverageSegments"]]==[
        [int(ef[s["firstSample"]]),int(ef[s["lastSample"]])] for s in obs["segments"]]
    actor=read(ROOT/"actor.json"); mapping,mesh=locked_assets(actor,obs)
    names=[n["name"] for n in mapping]; pi=[n["p16Index"] for n in mapping]; shapes=data["face"]["names"]
    faceix=[face_meta["face"].index(n) for n in shapes]
    mesh_names=re.findall(r"^\s*- name: (.+)$",(ROOT/"project/Assets/SakiFaceMesh.asset").read_text().replace("\r",""),re.M)
    assert len(mesh_names)==108 and all(mesh_names[i]==n and t["index"]==i for i,n,t in zip(faceix,shapes,actor["targets"]))
    pose=np.memmap(ROOT/"pose.f32","<f4","r").reshape(4660,383,10)
    swing=np.memmap(ROOT/"data/pose_swing_gentle_4660.f32","<f4","r").reshape(pose.shape)
    face_cache=np.memmap(ROOT/"layout-face.f32","<f4","r").reshape(4660,87)
    mask=np.any(swing[:,:,3:7]!=pose[:,:,3:7],axis=(0,2))
    assert np.array_equal(pose[:,:,:3],swing[:,:,:3]) and np.array_equal(pose[:,:,7:],swing[:,:,7:])
    secnames=list(np.array(names)[mask]); human=np.array([n in face_meta["human"] for n in names])
    native_ix=np.array([names.index(b["boneName"]) for b in data["humanoid"]["humanBones"]])
    assert len(native_ix)==54 and set(native_ix)==set(np.flatnonzero(human)) and not np.any(mask[native_ix])
    assert human.sum()==54
    vactual=np.array([r["V"] for r in origrows]).reshape(-1,4,4).transpose(0,2,1)
    pactual=np.array([r["P"] for r in origrows]).reshape(-1,4,4).transpose(0,2,1)
    axes=np.diag([1,1,-1])
    corient=Rotation.from_matrix(np.swapaxes(axes@vactual[:,:3,:3],1,2)).as_quat()
    cpos=-(np.swapaxes(vactual[:,:3,:3],1,2)@vactual[:,:3,3,None])[:,:,0]
    seg=np.empty(len(times),int)
    for si,s in enumerate(obs["segments"]):seg[s["firstSample"]:s["lastSample"]+1]=si
    native=[[] for _ in range(4660)]; counts=collections.Counter(); worst={}; maxface={}
    fingerprints=collections.defaultdict(hashlib.sha256)
    move_steps=constant_steps(data["move"]["curves"])
    face_steps=constant_steps(data["face"]["curves"])
    camera_steps=[constant_steps(s["curves"]) for s in shotlist]
    shot_stats=[dict(p16Frames=0, maxV=0., maxP=0., minDerivedSensorHeightMm=None,maxDerivedSensorHeightMm=None) for _ in shotlist]
    move_idx=names.index(data["move"]["node"])
    hips_idx=names.index("Hips")
    hand_idx=names.index(data["hand"]["node"])
    hip_xz=bones[:,pi[hips_idx],:3:2]; move_xz=bones[:,pi[move_idx],:3:2]
    assert np.array_equal(hip_xz.view("<u4"),move_xz.view("<u4"))
    mbound={}
    for i,s in enumerate(shotlist):
        for k in ("start","end"):
            at=s[k]*30; lo,hi=math.floor(at), math.ceil(at)
            for f in range(max(0,lo-1),min(4660,hi+2)):
                mbound.setdefault(f,[]).append(dict(shot=i,edge=k,sourceSec=s[k]))
    def record(group,field,value,row,name=None):
        key=group+"/"+field
        if key not in worst or value>worst[key]["value"]:worst[key]=dict(value=value,gridIndex=row,name=name)
    def compare(t,frame,engine=None):
        idx = min(frame,4659)
        k=max(0,bisect.bisect_right(starts,t)-1); s=shotlist[k]; sc,inds=direct[k]
        local=max(0,min(s["stop"],(t-s["animStart"])*s["speed"]+s["clipIn"]))
        packed=np.array([sample_curve(c,local) for c in s["curves"]])
        src=np.array(sc.sample(local))[inds]
        # 原片已核该组 Dutch 和 LensShift 始终为零，若资产变化必须扩展矩阵求值。
        assert s["dutch"]==s["shiftX"]==s["shiftY"]==0
        v,p=camera_matrix(packed[:3],packed[3:7],packed[7],data["aspect"],s["near"],s["far"])
        ftime=min(t,fclip.stop)
        face_out=np.array([sample_curve(c,ftime) for c in data["face"]["curves"]]) if idx<4659 else np.array(face_cache[idx,3:])
        face_src=np.array(fclip.sample(ftime))[foffsets]
        fsrc=face_max(np.abs(face_src-face_out),shapes) if t<=fclip.stop else None
        grid="P16" if engine is not None else "30Hz"
        fingerprints[(grid,"camera8")].update(packed.astype("<f4").tobytes())
        fingerprints[(grid,"face84")].update(face_out.astype("<f4").tobytes())
        move_time=min(t,data["move"]["stop"])
        move_out=np.array([sample_curve(c,move_time) for c in data["move"]["curves"]]) if idx<4659 else pose[idx,move_idx,:3]
        hand_euler=[sample_curve(c,move_time) for c in data["hand"]["curves"]]
        hand_rot=(Rotation.from_euler("xyz",hand_euler,degrees=True).as_quat().astype("<f4") if idx<4659
                  else pose[idx,hand_idx,3:7])
        hips_out=np.array([move_out[0],pose[idx,hips_idx,1],move_out[2]])
        if idx==4659:hips_out=pose[idx,hips_idx,:3]
        fingerprints[(grid,"move3")].update(move_out.astype("<f4").tobytes())
        fingerprints[(grid,"hand4")].update(hand_rot.astype("<f4").tobytes())
        rid=int(ef[engine]) if engine is not None else frame
        row=dict(shot=k, sourceKeys=dict(camera=s["cameraKey"],animation=s["animationKey"],shot=s["shotKey"]),
                 time=t, cacheFrame=idx, bodyCacheTime=idx/30,moveClipTime=move_time,faceClipTime=ftime,cameraClipTime=local, liveCameraSourceFocalMm=float(packed[7]),
                 handRotation=hand_rot.tolist(),hipsPosition=hips_out.tolist() if idx==4659 else None,
                 cameraQuatNormError=abs(float(np.linalg.norm(packed[3:7]))-1), sourceScalarVsConsumedMax=float(np.max(abs(src-packed))),
                 faceSourceVsConsumed=fsrc,nearestRoundedCacheMinusDirectorSec=idx/30-t, finalUnityReadback=None)
        record(grid,"cameraCurveFloatError",row["sourceScalarVsConsumedMax"],rid,s["name"])
        if fsrc:record(grid,"faceSourceFloatError",fsrc["percentagePoints"],rid,fsrc["shape"])
        if engine is None:
            hi=int(np.searchsorted(times,t))
            if hi<len(times) and times[hi]==t:lo=hi; alpha=0.; status="direct"
            elif hi==len(times) or hi==0:status="out_of_range"
            elif seg[hi]!=seg[hi-1]:status="capture_gap"
            else:
                lo=hi-1; alpha=(t-times[lo])/(times[hi]-times[lo]);status="interpolated"
        else:lo=hi=engine;alpha=0.;status="direct"
        row["reference"]=status; counts[grid+"."+status]+=1
        if status in ("out_of_range","capture_gap"):
            row.update(bracket=None,rig=None,cameraVP=None,face=None,humanoidSource="terminal_cache" if idx==4659 else "no_native_archive_value")
            return row
        row["bracket"]=dict(frames=[int(ef[lo]),int(ef[hi])],times=[times[lo],times[hi]],fraction=alpha)
        left=bones[lo,pi,:10].astype(float); ref=left
        refw=weights[lo].astype(float)
        if lo!=hi:
            right=bones[hi,pi,:10].astype(float)
            ref=left*(1-alpha)+right*alpha
            ref[:,3:7]=qslerp(left[:,3:7],right[:,3:7],alpha)
            refw=refw*(1-alpha)+weights[hi]*alpha
        before=pose[idx].astype(float);after=swing[idx].astype(float)
        step_crossings=[s for s in move_steps if times[lo]<s["time"]<=times[hi]] if lo!=hi else []
        skip_axes={s["axis"] for s in step_crossings}
        skip_pos=[(n,ax) for ax in skip_axes for n in (["Move","Hips"] if ax in (0,2) else ["Move"])]
        if step_crossings:
            counts[grid+".source_translation_step_bracket"]+=1
            row["translationStepDiagnostic"]=dict(crossings=step_crossings,omittedPositionComponents=skip_pos,
                outputMinusLinearMeasuredMoveXYZ=(move_out-ref[move_idx,:3]).tolist(),
                scope="跨不连续源键的端点线性估算，仅为反例；对应分量不进入位置最大误差。")
        raw_human=metric_row(after[human],ref[human],list(np.array(names)[human]),skip_pos)
        row["legacyHuman"]=raw_human
        for field,bn in (("angleDeg","angleBone"),("position","posBone"),("scale","scaleBone")):
            record(grid+"."+status+".legacyHuman",field,raw_human[field],rid,raw_human[bn])
        native_pose=r04[lo].astype(float)
        if lo!=hi:
            hi_pose=r04[hi].astype(float)
            native_pose[:,:3]=native_pose[:,:3]*(1-alpha)+hi_pose[:,:3]*alpha
            native_pose[:,3:7]=qslerp(native_pose[:,3:7],hi_pose[:,3:7],alpha)
        before[native_ix,:7]=native_pose
        after[native_ix,:7]=native_pose
        hips_out[1]=before[hips_idx,1]
        row["hipsPosition"]=hips_out.tolist()
        row["humanoidSource"]="native_ik_off_source_direct" if lo==hi else "native_ik_off_source_interpolated"
        valid_axes=[a for a in range(3) if a not in skip_axes]
        row["moveSource"] = dict(legacyVsP16=float(np.max(abs(before[move_idx,valid_axes]-ref[move_idx,valid_axes]))) if valid_axes else None,
                                 curvesVsP16=float(np.max(abs(move_out[valid_axes]-ref[move_idx,valid_axes]))) if valid_axes else None)
        for field,val in row["moveSource"].items():
            if val is not None:record(grid+"."+status,field,val,rid,"Move")
        before[move_idx,:3]=move_out
        after[move_idx,:3]=move_out
        before[hips_idx,:3]=hips_out
        after[hips_idx,:3]=hips_out
        before[hand_idx,3:7]=hand_rot
        after[hand_idx,3:7]=hand_rot
        def hand_angle(q):
            return float(2*np.degrees(np.arccos(np.abs(np.dot(unit(q),unit(ref[hand_idx,3:7]))).clip(0,1))))
        row["handDegrees"]=dict(sourceVsP16=hand_angle(hand_rot.astype(float)),legacyVsP16=hand_angle(pose[idx,hand_idx,3:7].astype(float)))
        for field,val in row["handDegrees"].items():record(grid+"."+status+".handDegrees",field,val,rid,"LeftHand1_I")
        hips_errors=np.abs(hips_out-ref[hips_idx,:3])
        row["hipsErrorXYZ"]=[None if ("Hips",a) in skip_pos else float(v) for a,v in enumerate(hips_errors)]
        for axis,val in zip("xyz",row["hipsErrorXYZ"]):
            if val is not None:record(grid+"."+status+".Hips",axis,val,rid,"Hips")
        row["rig"]=dict(before=metric_row(before,ref,names,skip_pos), after=metric_row(after,ref,names,skip_pos),
                        secondary=metric_row(after[mask],ref[mask],secnames,skip_pos),
                        human=metric_row(after[human],ref[human],list(np.array(names)[human]),skip_pos))
        for stage,mt in row["rig"].items():
            for field,bn in (("angleDeg","angleBone"),("position","posBone"),("scale","scaleBone")):
                record(grid+"."+status+"."+stage,field,mt[field],rid,mt[bn])
        err=np.abs(face_out-refw[faceix])
        face_crossings=[s for s in face_steps if times[lo]<s["time"]<=times[hi]] if lo!=hi else []
        if face_crossings:
            counts[grid+".source_face_step_bracket"]+=1
            row["faceStepDiagnostic"]=[dict(name=shapes[e["axis"]],linearResidual=err[e["axis"]],**e) for e in face_crossings]
            for e in face_crossings:err[e["axis"]]=np.nan
        valid=np.flatnonzero(np.isfinite(err))
        row["face"]=face_max(err[valid],[shapes[i] for i in valid]) if valid.size else None
        key=grid+"."+status
        maxface[key]=np.fmax(maxface.get(key,np.full(84,np.nan)),err)
        if row["face"]:record(key,"faceRuntimeError",row["face"]["percentagePoints"],rid,row["face"]["shape"])
        if lo==hi:
            vr,pr=vactual[lo],pactual[lo]
        elif bisect.bisect_right(starts,times[lo])!=bisect.bisect_right(starts,times[hi]):
            row.update(cameraVP=None,cameraReference="cut_between_samples")
            counts[grid+".camera_cut_between_samples"]+=1;return row
        else:
            qr=qslerp(corient[lo],corient[hi],alpha)
            vr,_=camera_matrix(cpos[lo]*(1-alpha)+cpos[hi]*alpha,qr,1,1,.1,1000)
            pr=pactual[lo]*(1-alpha)+pactual[hi]*alpha
        row["cameraReference"]=status
        row["cameraVP"]=dict(V=float(np.max(np.abs(v-vr))),P=float(np.max(np.abs(p-pr))))
        cam_crossings=[e for e in camera_steps[k] if times[lo] < s["animStart"]+(e["time"]-s["clipIn"])/s["speed"] <= times[hi]] if lo!=hi else []
        if cam_crossings:
            counts[grid+".source_camera_step_bracket"]+=1
            row["cameraStepDiagnostic"]=dict(events=cam_crossings,linearResidual=row["cameraVP"].copy())
            for e in cam_crossings:row["cameraVP"]["P" if e["axis"]==7 else "V"]=None
        row["cameraLens"]=dict(near=s["near"],far=s["far"],aspect=data["aspect"],baseFov=s["lens"]["FieldOfView"],
            sourceVerticalFovDeg=math.degrees(2*math.atan(12/packed[7])),referenceEffectiveFovDeg=math.degrees(2*math.atan(1/pr[1,1])),
            effectiveSensorHeightFromFocalAndP=2*packed[7]/pr[1,1],physicalSensorSizeDirect=None,physicalGateFitDirect=None)
        if engine is not None:
            a=shot_stats[k]; a["p16Frames"]+=1
            a["maxV"]=max(a["maxV"],row["cameraVP"]["V"]);a["maxP"]=max(a["maxP"],row["cameraVP"]["P"])
            height=row["cameraLens"]["effectiveSensorHeightFromFocalAndP"]
            a["minDerivedSensorHeightMm"]=height if a["minDerivedSensorHeightMm"] is None else min(height,a["minDerivedSensorHeightMm"])
            a["maxDerivedSensorHeightMm"]=height if a["maxDerivedSensorHeightMm"] is None else max(height,a["maxDerivedSensorHeightMm"])
        for field,val in row["cameraVP"].items():
            if val is not None:record(key,"maxElement"+field,val,rid,s["name"])
        return row
    for j,t in enumerate(times):
        frame=int(round(t*30)); row=compare(float(t),frame,j);row["engineFrame"]=int(ef[j]);native[frame].append(row)
    path=OUTPUT/"TASK003-ACTOR-CAMERA-FRAMES.jsonl.gz"
    with gzip.GzipFile(str(path),"wb",mtime=0) as stream:
        for f in range(4660):
            row=compare(f/30,f);row.update(frame=f,cutBoundaries=mbound.get(f,[]),nativeP16=native[f])
            stream.write((json.dumps(row,ensure_ascii=False,separators=(",",":"),allow_nan=False)+"\n").encode())
    receipt=report_inputs(actor,mapping,mesh,data,obs,face_meta,mask,secnames)
    receipt["r04NativeRetarget"]=r04_evidence
    receipt["sourceTranslationSteps"]=dict(axisEvents=move_steps,outputCrossings=int(counts["30Hz.source_translation_step_bracket"]),
        policy="源流式键之前的三项系数均为零且新值不同。两端原始观测夹住阶跃时，输出表保留线性估值残差作为诊断，独立门禁剔除 Move 的对应轴与 Hips.x/z 对应轴。P16 原时刻直接比较不受此规则影响。")
    receipt["sourceFaceAndCameraSteps"]=dict(faceEventCount=len(face_steps),cameraEventCount=sum(map(len,camera_steps)),
        faceOutputCrossings=counts["30Hz.source_face_step_bracket"],cameraOutputCrossings=counts["30Hz.source_camera_step_bracket"],
        fieldsTested=dict(face=84,camera=8*len(shotlist)),policy="相同零系数阶跃检测。跨不连续脸键只剔除本形状；镜内位姿不连续剔除V、焦距不连续剔除P。镜间仍使用切镜两侧门禁。")
    receipt["bodyDirectTransformBindings"]=check_body_curves(mapping,times,bones,pose)
    receipt["p16ExtraFaceRanges"]={name:dict(min=float(weights[:,j].min()),max=float(weights[:,j].max()),nonzero=int(np.count_nonzero(weights[:,j])))
                                  for j,name in enumerate(face_meta["face"]) if name not in shapes}
    receipt["hipsComposition"]=dict(p16Rows=len(times),float32XZBitEqual=int(np.equal(hip_xz.view("<u4"),move_xz.view("<u4")).sum()),
        expectedFloat32XZ=len(times)*2,refLocalPositionAbsMax=float(np.abs(bones[:,pi[names.index("Reference")],:3]).max()),
        yDifferenceExtent=float(np.ptp(bones[:,pi[hips_idx],1]-bones[:,pi[move_idx],1])),
        current="f0..4658 的 Hips.x/z 取原 Move 曲线，Y 从原生 R04 Humanoid Playable 取；f4659 维持既有缓存。",
        originalEngineSetter=None,hipRootYSource="R04 Avatar + original Humanoid clip",roles="Move 与 Reference 同属 Root_Body，两者非祖孙。P16 对应关系未覆盖最后12输出帧。")
    receipt.update(gridCounts=counts, worst=worst, maxRuntimeErrorByShape={g:{n:float(x) if np.isfinite(x) else None for n,x in zip(shapes,v)} for g,v in maxface.items()},
                   scalarFingerprints={"/".join(k):v.hexdigest() for k,v in fingerprints.items()},
                   cameraSummary=[dict(cameraKey=s["cameraKey"],near=s["near"],far=s["far"],**stat) for s,stat in zip(shotlist,shot_stats)],
                   nearFarSourceMatches=sum(s["near"]==float(np.float32(.1)) and s["far"]==1000. for s in shotlist),
                   frameFile=str(path),frameSHA256=sha(path),cutBoundaryOutputFrames=sorted(mbound),
                   cutStartTickTest=dict(total=len(starts)-1,allOn30Hz=all(abs(x*30-round(x*30))<1e-10 for x in starts),
                       delayedFrameCount=sum(bisect.bisect_right(starts,round(x*30)/30)-1!=i for i,x in enumerate(starts))))
    (OUTPUT/"TASK003-ACTOR-CAMERA.json").write_text(json.dumps(receipt,ensure_ascii=False,indent=2,allow_nan=False),encoding="utf8")
    print("frames",4660,"P16",len(times),"mapped",len(mapping),"secondary",int(mask.sum()),dict(counts))


def report_inputs(actor,mapping,meshes,data,obs,face,mask,secnames):
    dyn={}
    for nm in ("mdl_chr_hski-cstm-0000_body","mdl_chr_hski-cstm-0000_hair"):
        o=read(ACTOR/(nm+".json"))
        dyn[nm]=[dict(key=[nm,o["cab"],e["pathID"]],type=e["script"],fields=e["fields"]) for e in o["objects"]
                 if "Swing" in e["script"] or "Collider" in e["script"]]
    files=[ROOT/"pose.f32",ROOT/"layout-face.f32",ROOT/"data/pose_swing_gentle_4660.f32",ROOT/"actor.json",MANIFEST,
           ROOT/"bundles"/(MOTION+".unity3d"),ROOT/"manifest/prefab-hierarchy-tree.json",ROOT/"manifest/timeline-track-catalog.json",
           ACTOR/"r04-avatar/human-description.json",ACTOR/"r04-avatar/cross-take-comparison-ik-off.json",
           ACTOR/"assembly/P16-secondary-layout.json",ACTOR/"assembly/P16-secondary-and-face.bin.gz",TAKE/"runtime/all-bone-observations.json",
           TAKE/"runtime"/obs["file"],TAKE/"runtime"/obs["timing"]["file"],TAKE/"camera-ParticleReader_after_Game3D.json",
           ROOT/"project/Assets/SakiFaceMesh.asset",ACTOR/"view-angle-check.json",
           UMA/"live-re/data-recovery/unpacked-timeline-20261205/unity-source-main-first/project/Assets/SakiR04ObservedAvatar.asset"]
    r04=read(ACTOR/"r04-avatar/cross-take-comparison-ik-off.json")
    observed_rotation_stream=next(p for p in r04["hashes"] if p.endswith("source-clip-local-pose-ik-off.bin"))
    inherited_view=read(ACTOR/"view-angle-check.json")
    return dict(take=obs["takeId"],pid=obs["pid"],status=dict(RIG01="UNMAPPED_TODO",RIG02="EXACT_ORIGINAL",RIG03="UNMAPPED_TODO",RIG04="APPROX_TEMP"),
        validation="离线重算 M1/M4 消费。54个人形节点的新原生图用历史 ik-off 原生输出验证：5015原时刻直接；输出网格仅在同段取源插值。Move、左手、脸及相机按原曲线求值。当前 M1/M4 的完整 Unity 同路径读回与视觉签收未执行。",
        sourceLimits="当前54人形骨使用原生R04图，独立源输出和实机P16分别读取。其余节点来自已发布基础姿势、直接原曲线或 M4 缓存。已解出原次骨参数，但未验证关节求解顺序、初态、步长、碰撞及 reset/seek。未用 P16 观测值驱动消费端。",
        matrixConvention="P16 列主序，列向量。V=diag(1,1,-1)R^T 与 -Rp，P 为 Unity CPU/OpenGL 透视，Y=2*focal/24。未套 GPU 反转深度。effective aspect 为 P16 读数。传感器宽与 GateFit、物理传感器选择没有单独直接观测。",
        cameraPhase="particle_mesh_after_game3d / camera_stack_after",dimensions=dict(source=[3840,1634],output=[1280,544]),aspect=data["aspect"],
        comparability="只有直接时刻相等算 direct；仅同一捕获段内插值。位移/尺度/脸及投影元素线性，旋转最短弧 SLERP；切镜两侧的观测之间不插值相机。源通道同值判断使用三元键、类型、哈希精确一致。浮点记录差值，未签等价阈值。",
        terminal=dict(frame=4659,t=4659/30,serializedShotEnd=data["shots"][-1]["end"],directorWrapMode=data["directorWrapMode"],
            shotPostExtrapolation=data["shots"][-1]["shotFields"]["m_PostExtrapolationMode"],
            animationPostExtrapolation=data["shots"][-1]["animFields"]["m_PostExtrapolationMode"],
            endOfFaceClip=data["face"]["stop"],endOfBodyClip=data["body"]["stop"],p16End=face["endTime"],
            consumer="相机保持末镜 clip stop，脸/骨取第 4659 缓存帧；游戏终帧独立观测为空", independentTerminal=None),
        segments=obs["segments"],nodeIdentity=mapping,sourceSkinning=meshes,sourceSwingComponents=dyn,
        secondaryConsumerNames=secnames,expected=dict(outputFrames=4660,nativeP16=5015,nodes=383,targets=84,observedNodes=387,observedFace=108),
        p16ExtraPaths=[p for i,p in enumerate(obs["bonePaths"]) if i not in {m["p16Index"] for m in mapping}],
        p16ExtraFace=[n for n in face["face"] if n not in data["face"]["names"]],
        r04IndependentPrior=read(ACTOR/"r04-avatar/cross-take-comparison-ik-off.json")["rotationDegrees54"],
        r04Availability=dict(avatarHashMatchesPrior=sha(files[-1])==next(v for k,v in r04["hashes"].items() if k.endswith("SakiR04ObservedAvatar.asset")),
                              priorRotationStream=observed_rotation_stream,presentAtOriginalPath=Path(observed_rotation_stream).is_file(),
                              archivedRotationStream=str(R04/"observed-avatar/source-clip-local-pose-ik-off.bin"),
                              currentAssemblyUnityReadback=None),
        extraCameraDependentShapes=dict(anchor=inherited_view["anchor"],originalComponentKey=["mdl_chr_hski-base-0000_face",inherited_view["cab"],inherited_view["pathID"]],
            priorPhase=inherited_view["phase"],priorMaxPercentPoints={r["channel"]:r["maxAbs"] for r in inherited_view["channels"]},
            currentRuntimeSetter=None),
        sourceKeys=dict(body=BODY,face=FACE), inputSHA256={str(p):sha(p) for p in files})


if __name__=="__main__":
    run()
