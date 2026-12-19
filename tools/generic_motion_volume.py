"""Append VLMotionBlur to an existing volume program. No time resampling.
py -3.12 -B generic_motion_volume.py path/to/song.json path/to/new-post.json
Optional --proof path/to/sources.json saves the profile/clip crosswalk.
No song configuration is modified. Callers must gate the effect on a positive
shutter override at the evaluated time, not on the initial angle alone.
"""
from pathlib import Path
import argparse, hashlib, json, math

from build_stage_contract import Objects,ptr

# VL.Rendering.VLMotionBlur::.ctor. Defaults have overrideState=false.
FIELDS=(("shutterAngle",270.0,0,0,360),("sampleCount",8,2,4,32))
def read(p):
    return json.loads(Path(p).read_bytes())
def write(p,value):
    data=json.dumps(value,ensure_ascii=False,separators=(',',':'),allow_nan=False)
    p.parent.mkdir(parents=True,exist_ok=True)
    p.write_bytes(data.encode("utf8"))
def sha(p):
    return hashlib.sha256(Path(p).read_bytes()).hexdigest()
def merge(program,rows):
    first=len(program["fields"])
    if any(f["name"] in {"motion."+n for n,*_ in FIELDS} for f in program["fields"]):
        raise ValueError("Motion fields already exist; start from the unmodified program")
    for n,default,mode,_,_ in FIELDS:
        program["fields"].append(dict(name="motion."+n,initial=default,known=True,mode=mode))
    for row in rows:
        if not row["active"] or not row["enabled"]:
            continue
        entries=program["volumes"][row["volume"]]["entries"]
        for k,(name,_,mode,lo,hi) in enumerate(FIELDS):
            field=row[name]
            if not field["m_OverrideState"]:
                continue
            value=field["m_Value"]
            if not math.isfinite(value) or (mode==2 and value!=int(value)):
                raise ValueError((name,value))
            value=max(lo,min(hi,value))
            entries.append(dict(field=first+k,value=int(value) if mode==2 else float(value)))
    return first

def export(config,destination,proof=None):
    config=Path(config).resolve()
    destination=Path(destination).resolve()
    cfg=read(config)
    atlas_path=(config.parent/cfg["atlasPath"]).resolve()
    base=(config.parent/cfg["postPath"]).resolve()
    outputs=[destination]+([Path(proof).resolve()]if proof else [])
    if len(set(outputs))!=len(outputs) or any(p in (config,atlas_path,base) for p in outputs):
        raise ValueError("Use a distinct output path for each result")
    program=read(base)
    atlas=read(atlas_path)
    objects=Objects(atlas)
    objects.locators.update({k:v for k,v in atlas["inputLocks"].items() if "prefix" in v})
    def get(ref):
        key=objects.owners[ref.rsplit(":",1)[0]]
        if Path(atlas["inputLocks"][key]["path"]).drive.lower()!="d:":
            raise ValueError("Bundle outside D drive: "+key)
        return objects.get(ref)
    cache={}
    found=[]
    for j,q in enumerate(program["volumes"]):
        if not q.get("profile"):
            continue
        profile=get(q["profile"])
        for ref in profile.read_typetree()["components"]:
            key=ptr(profile,ref)
            if not key:
                continue
            component=get(key)
            t=component.read_typetree()
            script=ptr(component,t["m_Script"])
            if not script:
                continue
            if script not in cache:
                m=get(script).read_typetree()
                cache[script]=(m["m_Namespace"],m["m_ClassName"])
            if cache[script]!=("VL.Rendering","VLMotionBlur"):
                continue
            found.append(dict(volume=j,cabID=q["cabID"],profile=q["profile"],component=key,script=script,
                enabled=bool(t.get("m_Enabled",1)),active=bool(t["active"]),
                shutterAngle=t["shutterAngle"],sampleCount=t["sampleCount"]))
    first=merge(program,found)
    sources={key:atlas["inputLocks"][key]["sha256"] for key in sorted(objects.cache)}
    used={r["volume"] for r in found}
    clips=[dict(trackIndex=i,clipIndex=j,track=tr["track"],**c)
           for i,tr in enumerate(program["tracks"]) for j,c in enumerate(tr["clips"]) if c["volume"] in used]
    statics=[s for s in program["staticLayers"] if s["volume"] in used]
    if "motionSource" in program:
        raise ValueError("Duplicate motionSource")
    summary=dict(component="VL.Rendering.VLMotionBlur",components=len(found),clips=len(clips),
                 staticLayers=len(statics),sources=sources,initialOverride=False,gate="motion.shutterAngle",
                 baseSHA256=sha(base))
    program["motionSource"]=summary
    write(destination,program)
    if proof:
        write(Path(proof),dict(source=summary,outputSHA256=sha(destination),firstField=first,profiles=found,
              clips=clips,staticLayers=statics,atlasSHA256=sha(atlas_path)))
    return summary

if __name__=="__main__":
    arg=argparse.ArgumentParser(description=__doc__)
    arg.add_argument("config",type=Path)
    arg.add_argument("output",type=Path)
    arg.add_argument("--proof",type=Path)
    args=arg.parse_args()
    print(export(args.config,args.output,args.proof))
