"""求值 all-001 的 17 颗点灯和 3 颗 Gobo，供普通 Forward 角色材质使用。"""
import collections
import gzip
import hashlib
import itertools
import json
import struct
import zlib
from pathlib import Path

import numpy as np
from scipy.spatial.transform import Rotation

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "unity-live"
RECOVERY = ROOT / "live-re/data-recovery"
ARCHIVE = ROOT / "codex-artifacts-archive/TrueLive"
RAW = RECOVERY / "unpacked-timeline-20261205/raw-v2/objects.jsonl.gz"
VENUE = RECOVERY / "venue-direct-light-input-route-001/source-venue-lights.json.gz"
NATIVE = ARCHIVE / "independent-unity-load-01/r04-lights"
P16 = ARCHIVE / "effect-audit-takes/EA-20261203-P16/numeric"
MAIN = "CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b"
CLOCK = np.arange(4660) / 30.
FRAMES = (15,555,2100,2375)


def read(path):
    return json.loads(gzip.decompress(path.read_bytes()) if path.suffix==".gz" else path.read_bytes())


def write(path, data):
    path.write_text(json.dumps(data,indent=2,ensure_ascii=False,allow_nan=False)+"\n",encoding="utf8")


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream,"sha256").hexdigest()


def xyz(values):
    return np.asarray([values[k] for k in "xyz"])


def ref(data, name):
    return data.get(name,{}).get("m_PathID",0)


def ranges(active):
    indices=np.flatnonzero(active)
    spans=np.split(indices,np.flatnonzero(np.diff(indices)>1)+1)
    return [[int(s[0]),int(s[-1])] for s in spans if len(s)]


class Objects:
    def __init__(self):
        self.scene,self.shared,self.types = {},{},{}
        needed={"GameObject","Transform","PlayableDirector","Animator","MonoBehaviour","Light","AnimationClip",
                "PositionConstraint","RotationConstraint","LookAtConstraint","ParentConstraint"}
        with gzip.open(RAW,"rb") as stream:
            for line in stream:
                r=json.loads(line)
                if r["type"] not in needed:
                    continue
                key,kind=r["pathID"],r["type"]
                if r["cab"]==MAIN:
                    self.scene[key],self.types[key]=r["tree"],kind
                elif r["cab"]==MAIN+".sharedAssets":
                    self.shared[key]=r["tree"]
        self.tr_by_go={ref(t,"m_GameObject"):i for i,t in self.scene.items() if self.types[i]=="Transform"}
        self.bindings={}
        for i,d in self.scene.items():
            if self.types[i]!="PlayableDirector":
                continue
            for b in d["m_SceneBindings"]:
                key,val=b["key"],b["value"]
                if key["m_FileID"]==1 and val["m_FileID"]==0 and val["m_PathID"]:
                    self.bindings.setdefault(val["m_PathID"],[]).append((i,key["m_PathID"]))

    def parents(self, tr):
        return ([] if tr==0 else self.parents(ref(self.scene[tr],"m_Father"))+[tr])

    def components(self,tr,kind):
        go=self.scene[ref(self.scene[tr],"m_GameObject")]
        return [ref(c,"component") for c in go["m_Component"] if self.types.get(ref(c,"component"))==kind]

    def tracks(self,track):
        yield track
        for c in self.shared[track].get("m_Children",[]):
            yield from self.tracks(c["m_PathID"])


class Curves:
    def __init__(self,clip):
        self.clip=clip
        mc=clip["m_MuscleClip"]
        self.start,self.stop=mc["m_StartTime"],mc["m_StopTime"]
        source=mc["m_Clip"]["data"]
        stream=source["m_StreamedClip"]
        assert not source["m_DenseClip"]["m_CurveCount"]
        self.constant=source["m_ConstantClip"]["data"]
        self.n_streamed=stream["curveCount"]
        attrs=clip["m_ClipBindingConstant"]["genericBindings"]
        widths=[{1:3,2:4,3:3,4:3}[a["attribute"]] if a["typeID"]==4 else 1 for a in attrs]
        offsets=np.r_[0,np.cumsum(widths)]
        assert offsets[-1]==self.n_streamed+len(self.constant)
        self.indices={(a["typeID"],a["attribute"]):(int(o),w) for a,o,w in zip(attrs,offsets,widths) if not a["path"]}
        words=np.asarray(stream["data"],dtype=np.uint32)
        floats=words.view(np.float32)
        rows=collections.defaultdict(list)
        i=0
        while i<len(words):
            time,count=float(floats[i]),int(words[i+1])
            i+=2
            for _ in range(count):
                rows[int(words[i])].append([time,*floats[i+1:i+5]])
                i+=5
        self.keys={k:np.asarray(v,dtype=np.float64) for k,v in rows.items()}

    def sample(self,key,times,fallback):
        times=np.clip(times,self.start,self.stop)
        if key not in self.indices:
            return np.broadcast_to(fallback,(len(times),len(fallback))).copy()
        first,width=self.indices[key]
        result=[]
        for c in range(first,first+width):
            if c>=self.n_streamed:
                result.append(np.full(len(times),self.constant[c-self.n_streamed]))
                continue
            keys=self.keys[c]
            chosen=keys[np.maximum(0,np.searchsorted(keys[:,0],times,side="right")-1)]
            dt=np.where(np.abs(chosen[:,0])>1e30,0,times-chosen[:,0])
            a,b,c2,d=chosen[:,1:].T
            result.append(((a*dt+b)*dt+c2)*dt+d)
        return np.asarray(result).T

    def light(self,attr,times,default):
        return self.sample((108,zlib.crc32(attr.encode())),times,[default])[:,0]


def source_points(db, light, track, curves, times):
    tr=light["sourceTransformID"]
    parent=ref(db.scene[tr],"m_Father")
    constraints=db.components(parent,"PositionConstraint")
    for ancestor in db.parents(parent):
        transform=db.scene[ancestor]
        assert np.allclose(xyz(transform["m_LocalScale"]),1) and np.allclose(xyz(transform["m_LocalRotation"]),0)
        if ancestor!=parent or not constraints:
            assert np.allclose(xyz(transform["m_LocalPosition"]),0)
    pos=curves.sample((4,1),times,xyz(db.scene[tr]["m_LocalPosition"]))
    if (4,1) in curves.indices:
        angles=track["m_InfiniteClipOffsetEulerAngles"]
        rot=Rotation.from_euler("YXZ",[angles[c] for c in "yxz"],degrees=True)
        pos=rot.apply(pos)+xyz(track["m_InfiniteClipOffsetPosition"])
    offset=np.zeros(3)
    if constraints:
        constraint,=constraints
        c=db.scene[constraint]
        assert c["m_Sources"]==[{"sourceTransform":{"m_FileID":0,"m_PathID":4629},"weight":1.0}]
        assert c["m_Weight"]==1 and c["m_Active"] and c["m_Enabled"] and all(c["m_AffectTranslation"+v] for v in "XYZ")
        offset=xyz(c["m_TranslationOffset"])+xyz(db.scene[11489]["m_TranslationOffset"])
    orig=light["light"]
    properties=[("m_Color."+ch,orig["m_Color"][ch]) for ch in "rgb"]
    properties.extend([("m_Intensity",orig["m_Intensity"]),("m_Range",orig["m_Range"])])
    values=[curves.light(name,times,default) for name,default in properties]
    return np.column_stack((pos+offset,*values)),pos,constraints


def gobo_track(db,track,times):
    # 三条轨的进出曲线都是两端斜率为零的标准三次曲线。
    source=db.shared[track]
    bright=np.zeros(len(times))
    coverage=np.zeros(len(times))
    ticks=(times/1e-12+.5).astype(np.int64)  # Timeline DiscreteTime.DoubleToDiscreteTime
    for c in source["m_Clips"]:
        start,length=c["m_Start"],c["m_Duration"]
        assert c["m_PreExtrapolationTime"]==0 and c["m_PostExtrapolationTime"] in (0,{"$float":"inf"})
        terminal=c["m_PostExtrapolationTime"]=={"$float":"inf"}
        assert not terminal or c["m_PostExtrapolationMode"]==1
        on=(ticks>=int(start/1e-12+.5))
        if not terminal:
            on&=ticks<int((start+length)/1e-12+.5)
        if not np.any(on):
            continue
        asset=db.shared[ref(c,"m_Asset")]
        curve=Curves(db.shared[ref(asset,"m_Clip")])
        assert set(curve.indices)=={(108,zlib.crc32(b"m_Intensity"))} and len(curve.clip["m_ClipBindingConstant"]["genericBindings"])==1
        t=np.clip(times[on],start,start+length)
        local=(t-start)*c["m_TimeScale"]+c["m_ClipIn"]
        duration=curve.stop-curve.start
        if duration and (asset["m_Loop"]==1 or asset["m_Loop"]==0 and curve.clip["m_MuscleClip"]["m_LoopTime"]):
            local%=duration
        intensity=curve.light("m_Intensity",local,0)
        inc=c["m_BlendInDuration"] if c["m_BlendInDuration"]>0 else c["m_EaseInDuration"]
        out=c["m_BlendOutDuration"] if c["m_BlendOutDuration"]>0 else c["m_EaseOutDuration"]
        weight=np.ones(len(t))
        for field in ("m_MixInCurve","m_MixOutCurve"):
            keys=c[field]["m_Curve"]
            assert len(keys)==2 and [x["time"] for x in keys]==[0.,1.]
            assert all(x["weightedMode"]==0 and x["inSlope"]==0 and x["outSlope"]==0 for x in keys)
            blend=inc if field=="m_MixInCurve" else out
            if blend>0:
                phase=np.clip((t-start)/blend if field=="m_MixInCurve" else (t-start-length+blend)/blend,0,1)
                hermite=phase*phase*(3-2*phase)
                weight*=keys[0]["value"]+(keys[1]["value"]-keys[0]["value"])*hermite
        idx=np.flatnonzero(on)
        bright[idx]+=weight*intensity
        coverage[idx]+=1
    return bright,coverage


def cone_visible(vp,pos,forward,extent,angle):
    planes=[vp[3]+sign*vp[i] for i in range(3) for sign in (-1,1)]
    end=pos+extent*forward
    radius=extent*np.tan(np.deg2rad(angle*.5))
    for px in planes:
        p=px/np.linalg.norm(px[:3])
        radial=radius*np.sqrt(max(0,1-(p[:3]@forward)**2))
        if max(p[:3]@pos+p[3],p[:3]@end+p[3]+radial)<0:
            return False
    return True


def camera_vp(row):
    cam,=[c for c in row["cameras"] if c["enabled"] and c["active"] and c["depth"]==-10 and c["targetTexture"]]
    return np.reshape(cam["P"],(4,4),order="F")@np.reshape(cam["V"],(4,4),order="F")


def gobo_pose(db,parents,light):
    constrained=next(i for i in parents if db.components(i,"PositionConstraint")==[11513])
    ci=db.scene[11513]
    assert ci["m_Sources"]==[{"sourceTransform":{"m_FileID":0,"m_PathID":5687},"weight":1.0}]
    assert ci["m_Enabled"] and ci["m_Active"] and ci["m_Weight"]==1 and all(ci["m_AffectTranslation"+v] for v in "XYZ")
    assert any(b["name"]=="Hips-PosXZ" and ref(b,"transform")==5687 for b in db.scene[11520]["_binds"])
    # PositionConstraint replaces the world translation of Actor_Gobo. Its parents keep source rotation and scale.
    pos=np.zeros(3)
    world_rot=Rotation.identity()
    scale=np.ones(3)
    rotations=[]
    for i in parents:
        t=db.scene[i]
        if i==constrained:
            pos=xyz(ci["m_TranslationOffset"])
        else:
            pos+=world_rot.apply(scale*xyz(t["m_LocalPosition"]))
        q=t["m_LocalRotation"]
        rotations.append([q[c] for c in "xyzw"])
        world_rot=world_rot*Rotation.from_quat(rotations[-1])
        assert np.allclose(xyz(t["m_LocalScale"]),1,rtol=0,atol=1e-7)
        scale*=xyz(t["m_LocalScale"])
    observed=Rotation.from_quat(light["openingR04"]["rotation"])
    angle=float((observed.inv()*world_rot).magnitude()*180/np.pi)
    forward=world_rot.apply([0,0,1])
    fw_error=float(np.max(abs(forward-observed.apply([0,0,1]))))
    assert angle<1e-4 and fw_error<1e-6
    receipt=dict(parentTransformIDs=parents,sourceLocalRotations=rotations,sourceScaleIdentity=True,
                 worldQuaternion=world_rot.as_quat().tolist(),R04WorldQuaternion=light["openingR04"]["rotation"],
                 R04QuaternionErrorDegrees=angle,R04ForwardMaxAbs=fw_error)
    return pos,forward,receipt


def take_samples(times):
    best=[None]*len(times)
    with (P16/"samples.jsonl").open("rb") as stream:
        for raw in stream:
            row=json.loads(raw)
            if row["directorTime"]>max(times)+.2:
                break
            if row["masterState"]!="Playing" or row["invalid"]:
                continue
            for i,t in enumerate(times):
                diff=abs(row["directorTime"]-t)
                if not best[i] or diff<best[i][0]:
                    best[i]=diff,row
    return [r for diff,r in best]


def combined_frames(fixture):
    primary=read(PROJECT/"manifest/task004-r2-actor-lighting.json")
    rows=[]
    f=np.float32
    for extra,spot in zip(fixture,primary["targetFrames"]):
        source=spot["P16Reconstruction"]
        assert spot["frame"]==extra["frame"] and source["engineFrame"]==extra["p16Frame"]
        ids=list(source["selectedSourceIDs"])
        arrays={key:[list(reg) for reg in arr] for key,arr in source["slotArrays"].items()}
        for light in extra["lights"]:
            if light["sourceIntensity"]<=0 or not light.get("sphereMayIntersectCamera",light.get("coneMayIntersectCamera")):
                continue
            # The Head lies inside each active lamp's range sphere at these four times.
            assert light["headDistance"]<=light["range"]
            if light["type"]=="Gobo":
                squared=f(light["range"])**f(2)
                outer=f(np.cos(f(np.pi/180)*f(light["halfOuterDeg"])))
                inner=f(np.cos(f(np.pi/180)*f(light["halfInnerDeg"])))
                scale=f(1)/max(f(.001),f(inner-outer))
                position=[*light["world"],1.]
                color=[*light["linearColor"],-1.]
                atten=[f(1)/squared,-squared/(f(.8)*f(.8)*squared-squared),scale,-outer*scale]
                direction=[*(-np.asarray(light["forward"])),1.]
            else:
                position,color,atten,direction=[light[k] for k in ("position","color","attenuation","direction")]
            for key,values in zip(("_LightPositions","_LightColors","_LightAttenuations","_LightDirections"),(position,color,atten,direction)):
                arrays[key][len(ids)]=[float(f(v)) for v in values]
            ids.append(light["id"])
        mask=(1<<len(ids))-1
        rows.append(dict(frame=spot["frame"],take=source["take"],engineFrame=source["engineFrame"],
                         directorTime=source["directorTime"],sampleLineSHA256=source["sampleLineSHA256"],
                         actorIndex=0,maskWords=[mask,0,0,mask<<24],selectedSourceIDs=ids,slotArrays=arrays,F02Draw=None))
    return rows


def add_prior_takes(records):
    by_path={r["path"]:r for r in records}
    source_hash={}
    for take in ("LD-20261203-R02","LD-20261203-R03V2","LD-20261203-R04"):
        path=ARCHIVE/"data-audit-takes"/take/"probe/events.jsonl"
        source_hash[str(path.relative_to(ROOT))]=sha(path)
        seen=set()
        for line in path.open("rb"):
            if b'"lane":"light"' not in line:
                continue
            event=json.loads(line)
            for row in event["payload"]["rows"]:
                r=by_path.get(row["path"])
                if r is None:
                    continue
                assert r["id"] not in seen
                seen.add(r["id"])
                observed=dict(frame=event["frame"],directorTime=event["directorTime"])
                if take.endswith("R02"):
                    observed.update({k:row[k] for k in ("enabled","activeInHierarchy","range","spotAngle","intensity")})
                    assert observed["enabled"] and observed["activeInHierarchy"]
                    observed["colorStatus"]=row["color"]["status"]
                else:
                    observed.update({k:row[k] for k in ("position","rotation","color","cookie")})
                r.setdefault("originalOpeningRows",{})[take]=observed
        assert len(seen)==20
    return source_hash


def build():
    db=Objects()
    all_source=read(VENUE)["lights"]
    lamps=[l for l in all_source if l["additional"]["m_RenderingLayers"]&4 and l["sourceLightID"] not in (10893,10895,10911)]
    assert len(lamps)==20
    native_paths=(NATIVE/"paths.txt").read_text(encoding="utf-8-sig").splitlines()
    dtype=np.dtype([("frame","<i4"),("time","<f8"),("values","<f4",(len(native_paths),18))])
    native=np.fromfile(NATIVE/"native-lights.bin",dtype=dtype)
    mask23={l["sourceLightID"] for l in lamps}
    observed59={l["lightPathID"] for l in read(RECOVERY/"light-source/equipment-fullsong-source-receipt.json")["fixtures"]}
    assert len(native)==47 and not mask23 & observed59
    p16times=[f/30 for f in FRAMES]+[l["openingTime"] for l in lamps]
    samples=take_samples(p16times)
    catalog=read(P16/"catalog.json")
    head,=[i for i,b in enumerate(catalog["bonePaths"]) if b.rsplit("/",1)[-1]=="Head[0]"]
    hips,=[i for i,b in enumerate(catalog["bonePaths"]) if b.rsplit("/",1)[-1]=="Hips[1]"]
    fixture=[]
    for frame,row in zip(FRAMES,samples):
        fixture.append(dict(frame=frame,p16Frame=row["frame"],p16Time=row["directorTime"],F02Draw=None,lights=[]))
    point_series,descriptions,records=[],[],[]
    gobo_series,gobo_descriptions=[],[]
    for j,light in enumerate(lamps):
        tr=light["sourceTransformID"]; path=light["path"]; pid=light["sourceLightID"]
        animator,=db.components(tr,"Animator")
        (director,binding),=db.bindings[animator]
        parents=db.parents(tr)
        ancestors=[dict(name=db.scene[ref(db.scene[a],"m_GameObject")]["m_Name"],go=ref(db.scene[a],"m_GameObject"),transform=a,
                        activeSelf=db.scene[ref(db.scene[a],"m_GameObject")]["m_IsActive"]) for a in parents]
        ori=light["light"]
        rec=dict(id=pid,path=path,additionalLightID=light["additionalLightID"],baseIntensity=ori["m_Intensity"],range=ori["m_Range"],
                 enabled=ori["m_Enabled"],renderingLayers=light["additional"]["m_RenderingLayers"],customLightingType=light["additional"]["m_CustomLightingType"],
                 cookie=ori["m_Cookie"],hierarchy=ancestors,animator=animator,animatorController=db.scene[animator]["m_Controller"],
                 director=director,rootTrack=binding,R04OpeningTime=light["openingTime"],R04OpeningWorld=light["openingR04"]["position"])
        assert all(g["activeSelf"] for g in ancestors) and ori["m_Enabled"]==1
        measured=native["values"][:,native_paths.index(path),:]
        if ori["m_Type"]==2:
            track=db.shared[binding];clip=ref(track,"m_InfiniteClip");curve=Curves(db.shared[clip])
            assert track["m_Muted"]==0 and not track["m_Clips"] and track["m_InfiniteClipTimeOffset"]==0
            assert rec["customLightingType"]==0 and not ref(ori,"m_Cookie")
            data,local,con=source_points(db,light,track,curve,native["time"])
            errs=np.max(np.abs(np.column_stack((local,data[:,3:]))-measured[:,[4,5,6,0,1,2,14,15]]),axis=0)
            assert max(errs)<1e-5,(path,errs)
            values,_,_=source_points(db,light,track,curve,CLOCK)
            assert np.isfinite(values).all() and min(values[:,7])>0
            nonzero=values[:,6]>0
            desc=dict(sourceLightID=pid,path=path,headRelative=bool(con),constraint=con[0] if con else None,track=binding,clip=clip)
            point_series.append(values);descriptions.append(desc)
            rec.update(infiniteClip=clip,componentsCompared=["local x","local y","local z","r","g","b","intensity","range"],
                       nativeOpeningMaxAbs=errs.tolist(),headRelative=bool(con),sourcePositionConstraint=con)
            opening=source_points(db,light,track,curve,np.array([light["openingTime"]]))[0][0,:3]
            if con:
                opening+=samples[4+j]["bones"][head]["p"]
            rec["R04WorldVsSourceNearestP16MaxAbs"]=float(max(abs(opening-light["openingR04"]["position"])))
            for fi,(f,row) in enumerate(zip(FRAMES,samples)):
                vals=values[f];pos=vals[:3].copy()
                if con:
                    pos+=row["bones"][head]["p"]
                if vals[6]>0:
                    rgb=np.where(vals[3:6]<=.04045, vals[3:6]/12.92, ((vals[3:6]+.055)/1.055)**2.4)*vals[6]
                    dist=float(np.linalg.norm(pos-row["bones"][head]["p"]))
                    sq=np.float32(vals[7])**np.float32(2)
                    attenuation=[float(np.float32(1)/sq),float(-sq/(np.float32(.8)*np.float32(.8)*sq-sq)),0.,1.]
                    vp=camera_vp(row)
                    planes=[vp[3]+sign*vp[axis] for axis in range(3) for sign in (-1,1)]
                    visible=all((p[:3]@pos+p[3])/np.linalg.norm(p[:3])>=-vals[7] for p in planes)
                    fixture[fi]["lights"].append(dict(id=pid,type="Point",world=pos.tolist(),sphereMayIntersectCamera=bool(visible),headDistance=dist,range=float(vals[7]),
                            headInsideRange=bool(dist<=vals[7]),sourceIntensity=float(vals[6]),position=[*pos.tolist(),1.],
                            color=[*rgb.tolist(),-1.],attenuation=attenuation,direction=[0.,0.,1.,0.],F02Selected=None))
            intensities=values[:,6]
        else:
            cand=[q for q in db.tracks(binding) if db.shared[q].get("m_Clips")];track,=cand
            assert db.shared[track]["m_Muted"]==0 and db.shared[binding]["m_Muted"]==0
            intensities,counts=gobo_track(db,track,CLOCK)
            assert all(counts[f]==1 for f in FRAMES) and intensities[-2]==0
            nonzero=intensities>0
            rec.update(intensityTrack=track,finiteClips=len(db.shared[track]["m_Clips"]),sourcePositionConstraint=11513,
                       constraintTarget="VirtualActor_00/Hips-PosXZ",sourceGoboCookie="sharedAssets:1218")
            coords,fw,rec["poseValidation"]=gobo_pose(db,parents,light)
            err=np.max(np.abs(gobo_track(db,track,native["time"])[0]-measured[:,14]))
            assert err<1e-5
            rec["nativeOpeningIntensityMaxAbs"]=float(err)
            srgb=np.array([ori["m_Color"][c] for c in "rgb"])
            assert max(abs(srgb-np.array(light["openingR04"]["color"][:3])))<1e-5
            gobo_series.append(intensities)
            gobo_descriptions.append(dict(sourceLightID=pid,path=path,track=track,sourceCookieID=ori["m_Cookie"]["m_PathID"],
                relativeToHipsXZ=coords.tolist(),forward=fw.tolist(),srgb=srgb.tolist(),range=ori["m_Range"],
                spotAngle=ori["m_SpotAngle"],innerSpotAngle=ori["m_InnerSpotAngle"],customLightingType=rec["customLightingType"]))
            ref_pos=np.array(samples[4+j]["bones"][hips]["p"])*[1,0,1]+coords
            rec["R04WorldVsSourceNearestP16MaxAbs"]=float(max(abs(ref_pos-light["openingR04"]["position"])))
            for fi,(f,row) in enumerate(zip(FRAMES,samples)):
                pos=np.array(row["bones"][hips]["p"])*[1,0,1]+coords
                delta=np.array(row["bones"][head]["p"])-pos
                distance=float(np.linalg.norm(delta))
                angle=float(np.rad2deg(np.arccos(np.clip((delta/distance)@fw,-1,1))))
                outer=np.cos(np.deg2rad(ori["m_SpotAngle"]*.5))
                inner=np.cos(np.deg2rad(ori["m_InnerSpotAngle"]*.5))
                cone=float(np.clip(((delta/distance)@fw-outer)/max(.001,inner-outer),0,1)**2)
                linear=np.where(srgb<=.04045,srgb/12.92,((srgb+.055)/1.055)**2.4)*intensities[f]
                vp=camera_vp(row)
                fixture[fi]["lights"].append(dict(id=pid,type="Gobo",world=pos.tolist(),forward=fw.tolist(),headDistance=distance,
                    worldQuaternion=rec["poseValidation"]["worldQuaternion"],
                    range=ori["m_Range"],headAngleDeg=angle,halfOuterDeg=ori["m_SpotAngle"]*.5,halfInnerDeg=ori["m_InnerSpotAngle"]*.5,
                    headInsideOuter=angle<=ori["m_SpotAngle"]*.5 and distance<=ori["m_Range"],
                    coneMayIntersectCamera=cone_visible(vp,pos,fw,ori["m_Range"],ori["m_SpotAngle"]),
                    sourceIntensity=float(intensities[f]),srgb=srgb.tolist(),linearColor=linear.tolist(),headConeSquared=cone,
                    F02Selected=None,originalCookieIndex=None,originalCookieMatrix=None))
        rec["positiveTickIntervalsInclusive"]=ranges(nonzero)
        rec["targetFrameIntensity"]={str(f):float(intensities[f]) for f in FRAMES}
        records.append(rec)
    data=np.stack(point_series,axis=1).astype("<f4")
    path=PROJECT/"data/task004-r2-point-inputs.f32"
    path.write_bytes(data.tobytes())
    stream=dict(file="data/"+path.name,sha256=sha(path),frames=4660,slotCount=len(descriptions),floatsPerSlot=8,
                fields=["position X","position Y","position Z","r_sRGB","g_sRGB","b_sRGB","intensity","range"])
    gobo_file=PROJECT/"data/task004-r2-gobo-forward-intensity.f32"
    gobo_file.write_bytes(np.stack(gobo_series,axis=1).astype("<f4").tobytes())
    gobo_stream=dict(file="data/"+gobo_file.name,sha256=sha(gobo_file),frames=4660,slotCount=len(gobo_descriptions),floatsPerSlot=1)
    manifest=dict(schema="task004-r2-point-lighting/1",inputs=stream,lights=descriptions,sourceCAB=MAIN,
                  goboInputs=gobo_stream,goboLights=gobo_descriptions,
                  sampledPositiveMaxSimultaneous=int(np.max(np.sum(data[:,:,6]>0,axis=1))),P16Fixture=fixture)
    primary=read(PROJECT/"manifest/task004-r2-actor-lighting.json")["partialSource"]["inputs"]
    spot_samples=np.fromfile(PROJECT/primary["file"],dtype="<f4").reshape(4660,3,7)
    total=(spot_samples[:,:,6]>0).sum(axis=1)+(data[:,:,6]>0).sum(axis=1)+(np.array(gobo_series)>0).sum(axis=0)
    manifest["all23PositiveBeforeCullingMax"]=int(max(total))
    assert max(total)<=8
    manifest["allForwardFrames"]=combined_frames(fixture)
    manifest["selectionScope"]="Order in this reconstruction: main spot archive order, then point source order, then Gobo source order. The Head inside each selected radius witnesses an intersection. P16 and the original F02 draw/frame are distinct. The original per-camera CullingResults order remains unavailable."
    write(PROJECT/"manifest/task004-r2-point-lighting.json",manifest)
    evidence=dict(schema="task004-r2-other-lights/1",frames=FRAMES,sourceCAB=MAIN,lights=records,P16Fixture=fixture,
                  inputs={str(p.relative_to(ROOT)):sha(p) for p in (RAW,VENUE,NATIVE/"native-lights.bin",NATIVE/"paths.txt",P16/"catalog.json")},
                  sourceClock="30 Hz Timeline seconds. Finite Gobo clips include clipIn, timeScale, loop mode and evaluated source Hermite mix curves.",
                  historicalCoverage=dict(nativeOpeningSamples=len(native),nativeOpeningTimeRange=[float(min(native['time'])),float(max(native['time']))],
                      R04="one point per light, opening: colour/transform/cookie; no intensity or active bit in light lane",
                      equipment012="all 59 fixture IDs are disjoint from these 20",P16="LateUpdate actor bones/cameras only; position inputs for reconstruction",
                      F02OriginalDraw=None),
                  cookieEvidence=dict(texture="live-re/data-recovery/venue-direct-light-input-route-001/cookie-source-receipt.json",
                      historicAtlasAndMatrices="live-re/data-recovery/venue-direct-light-input-route-001/emission-cookie-windows.json",
                      scope="Historical deferred lighting draws use the original BC7 source texture. No actor draw, original F02 target-time atlas tile, UV rect or worldToLight for these three Gobo lights is paired."),
                  productionPointData=stream,fullSourceVisibleLights=None,originalTargetCameraCullingOrder=None)
    evidence["productionGoboData"]=gobo_stream
    evidence["selectionScope"]=manifest["selectionScope"]
    evidence["all23PositiveBeforeCullingMax"]=manifest["all23PositiveBeforeCullingMax"]
    evidence["allForwardFrames"]=manifest["allForwardFrames"]
    evidence["inputs"].update(add_prior_takes(records))
    evidence["historicalCoverage"]["R02"]="Exactly one original event for each of 20 scenes lights at 0.742–1.997 s; enabled/activeInHierarchy/intensity/range/spotAngle readable, color returned field_error."
    evidence["historicalCoverage"]["R03V2"]="Exactly one original opening color/transform/cookie event per lamp, 0.593–1.138 s."
    write(ROOT/"render-out/_codex_sync/TASK004-R2-OTHER-LIGHTS.json",evidence)
    print(len(descriptions),"point lights",len(records),"investigated",manifest["sampledPositiveMaxSimultaneous"],"maximum simultaneous positive points")


if __name__=="__main__":
    build()
