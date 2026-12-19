"""从归档原始事件按进程、对象和槽位复验 MIC03 / RIG05。仅写独立收据。"""
import gzip
import hashlib
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
ARCHIVE = ROOT / "codex-artifacts-archive/TrueLive"
TAKES = ARCHIVE / "data-audit-takes"
MIC = "hski | CampusActorController[0][0]/Root_Microphone[3]/Prop_Microphone[0]/Geo_Microphone[0]"
HSKI = "sud_music_live_all-001-hski_true-001"
R01 = TAKES / "LD-20261203-R01"
R02 = TAKES / "LD-20261203-R02"


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def load(path):
    return json.loads(path.read_bytes())


def events(path):
    with path.open("rb") as f:
        for number, line in enumerate(f, 1):
            yield number, json.loads(line)


def stamp(event, line):
    p = event["payload"]
    assert p["phase"] == "camera_stack_after" and event["masterState"] == "Playing"
    return dict(take=event["takeId"],pid=event["pid"],engineFrame=event["frame"],time=event["directorTime"],
                camera=event["cameraName"],event=event["phase"],phase=p["phase"],line=line)


def r01(path):
    shader_names = {}
    mic = []
    audio = []
    for line,e in events(path):
        p = e["payload"]
        if e["phase"] == "renderer_inventory_start" and p.get("rootIdentity"):
            root = p["rootIdentity"]
            for row in root["live3D"].get("rows", []):
                v = row["result"]
                if isinstance(v.get("liveAudio"),dict) and v["liveAudio"].get("name")==HSKI:
                    audio.append(dict(**stamp(e,line),presenter=v["presenter"],presenterPath=v["path"],
                                      field="Live3DPresenter._liveAudio",liveAudio=v["liveAudio"],
                                      sceneName=v["timelineLoader"]["sceneName"],active=v["activeInHierarchy"],
                                      liveOverrideAsset=v["liveOverrideAsset"]))
        if e["phase"] != "renderer_inventory_slice":
            continue
        for sh in p["shaders"]:
            key = (e["pid"],sh["shader"]["id"])
            if sh["shader"]["name"] == "Campus/Actor/Default":
                field, = [d for d in sh["properties"] if d["name"] == "_RimColor"]
                if key in shader_names:
                    assert shader_names[key][0] == field
                shader_names[key] = field,line
        for r in p["rows"]:
            renderer = r.get("state") or {}
            if renderer.get("path") != MIC:
                continue
            s = renderer["state"]
            slot, = s["slots"]
            material, = [m for m in p["materials"] if m["material"]["id"] == slot["sharedMaterial"]["id"]]
            field, definition_line = shader_names[e["pid"],material["shader"]["id"]]
            value, = [v["result"] for v in material["values"] if v["propertyId"] == field["id"]]
            assert material["frame"] == e["frame"] and material["shader"]["name"] == "Campus/Actor/Default"
            mic.append(dict(**stamp(e,line),path=MIC,renderer=renderer["identity"],mesh=s["mesh"],
                            visible=s["isVisible"],slot=slot["slot"],sharedMaterial=slot["sharedMaterial"],
                            materialShader=material["shader"],property=field,shaderDefinitionLine=definition_line,
                            instanceRim=value,materialQpc=[material["qpcStart"],material["qpcEnd"]],
                            blockPresence=s["hasPropertyBlock"],blockQueryStatus=s["blockQueryStatus"],
                            rawRendererBlock=s["globalBlock"],rawSlotBlock=slot["propertyBlock"],
                            provenEffectiveRim=None))
    assert len(mic)==3 and len(audio)==1 and all(r["instanceRim"]==[0,0,0,0] for r in mic)
    return mic,audio


def r02(path):
    schemas = {}
    observed = []
    for line,e in events(path):
        if e["phase"] != "r02_mpb_slice":
            continue
        p=e["payload"]
        for schema in p["shaders"]:
            if schema["shaderName"]=="Campus/Actor/Default":
                key, = [k for k in schema["keys"] if k["name"]=="_RimColor"]
                schemas[e["pid"],schema["shaderId"]] = (line,key)
        for row in p["rows"]:
            r=row.get("state") or {}
            if r.get("path")!=MIC:
                continue
            slot, = r["slots"]
            sl,key=schemas[e["pid"],slot["shaderId"]]
            for block in [r["rendererBlock"],slot["block"]]:
                assert block["status"]=="observed_empty" and block["keysComplete"]
                assert block["knownKeys"]==block["absentKnown"] and block["unlistedKeys"]=="none"
            observed.append(dict(**stamp(e,line),rendererId=r["id"],path=MIC,slot=slot["index"],
                                 materialId=slot["sharedMaterialId"],shaderId=slot["shaderId"],
                                 shaderDefinitionLine=sl,rimPropertyKey=key,rendererBlock=r["rendererBlock"],
                                 slotBlock=slot["block"],instanceRim=None,provenEffectiveRim=None))
    assert len(observed)==3
    return observed


def signal_inventory():
    # 仅核查明确的事件载体和字面字段。未出现字面字段无法排除未解析的其他载体或方法。
    terms=[HSKI,"AudioSource.clip",'"audioSource"',"_MatCapRimColor","_MatCapRimLight","_RimColor"]
    results=[]
    for family in ["data-audit-takes","effect-audit-takes"]:
        for path in sorted((ARCHIVE/family).glob("*/probe/events.jsonl*")):
            counts=dict.fromkeys(terms,0)
            complete=True
            count=0
            opener=gzip.open if path.suffix==".gz" else open
            encoded=[(term,term.encode()) for term in terms]
            try:
                with opener(path,"rb") as src:
                    for row in src:
                        count+=1
                        for name,token in encoded:
                            if token in row: counts[name]+=1
            except (EOFError,gzip.BadGzipFile):
                complete=False
            results.append(dict(path=str(path),bytes=path.stat().st_size,complete=complete,lines=count,
                                literalHitLines={k:v for k,v in counts.items() if v}))
    return results


def main():
    ep1=R01/"probe/events.jsonl"
    ep2=R02/"probe/events.jsonl"
    mic,audio=r01(ep1)
    mpb=r02(ep2)
    source=ARCHIVE/"timeline-completeness-20261205-source-experiment/run-001/audio-evidence.json"
    clip,=[c for c in load(source)["clips"] if c["name"]==HSKI]
    material_source=ROOT/"unity-live/manifest/task003-rig-mic-inputs.json"
    asset=load(material_source)
    for v in mic:
        assert v["instanceRim"]==asset["savedRim"] and v["mesh"]["vertexCount"]==asset["vertexCount"]
    sources=[ep1,ep2,source,material_source,R01/"build/RootIdentity.cs",R01/"build/RendererReader.cs",
             R02/"build/R02PropertyBlocks.cs",Path(__file__)]
    result=dict(schema="task003/archived-properties/1",sourceHashes={str(p):sha(p) for p in sources},
                MIC03=dict(originalMaterialKey=asset["materialKey"],originalSavedRim=asset["savedRim"],
                           defaultAndInstanceRimAgreeInR01=True,r01=mic,r02=mpb,
                           sourceStatus=dict(r01InstanceAtThreeCpuTimes="EXACT_ORIGINAL",r02BlockPresenceAtThreeCpuTimes="EXACT_ORIGINAL",
                                             finalShaderBinding="UNMAPPED_TODO"),
                           cpuSampleJoin="同一 take、pid、renderer、slot、material 及 shader 的 property id 配对。独立进程的 property id 分别解析。",
                           finalPerDrawGpuRim=None,globalSetterSameDraw=None,
                           scope="R01 三个 CPU 材质实例读数；R01 两级 MPB 未知。R02 另一次演出在两个层级均实测空块。两个 take 无共享 draw 身份。"),
                RIG05=dict(r01PresenterAudio=audio,sourceClipSemanticMatch=[clip["bundle"],clip["cab"],str(clip["pathID"])],
                           sourceClipRawSHA256=clip["rawSha256"],sameNameAndType=True,directAudioSourceClip=None,
                           runtimeSerializedFileAndPathId=None,f02PresenterAudioIdentity=None,
                           scope="R01 的 presenter 已选择咲季 AudioClip。序列化对象与运行时实例的对应只按名、类型匹配；未取得 AudioSource.clip、F02 对象或输出设备绑定。"),
                search=dict(scope="两类归档中 */probe/events.jsonl*，逐行字面扫描，不含二进制、间接 property id 或其他路径。",
                            streams=signal_inventory()))
    target=ROOT/"render-out/_codex_sync/TASK003-ARCHIVED-PROPERTIES.json"
    target.write_text(json.dumps(result,ensure_ascii=False,indent=2)+"\n",encoding="utf8")
    print(target,[(r["engineFrame"],r["time"]) for r in mpb],len(result["search"]["streams"]))


if __name__=="__main__":
    main()
