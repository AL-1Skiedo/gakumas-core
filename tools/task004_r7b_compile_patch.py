"""对暂存补丁离线Roslyn编译；不应用补丁、不启动Editor。"""
from pathlib import Path
import re,subprocess,json,hashlib
ROOT=Path('D:/uma/unity-live');PROJECT=ROOT/'project';OUT=Path('D:/uma/render-out/task004_actor_r7/run-20261211-r7b');STAGE=OUT/'patch-staging';WORK=OUT/'roslyn-v4';WORK.mkdir()
DATA=Path('D:/Unity/Editor/2022.3.62f3c1/Editor/Data');BEE=PROJECT/'Library/Bee/artifacts/1900b0aE.dag'
results=[]
for name,extras in [('Assembly-CSharp',['Assets/GakumasParaffinRendererFeature.cs',str(STAGE/'project/Assets/R7bNativeGrading/GakumasBakedGradingRendererFeature.cs')]),('Assembly-CSharp-Editor',['Assets/Editor/Task004ActorLightingSource.cs','Assets/Editor/Task004ActorProbeSource.cs','Assets/Editor/Task004R3Diagnostics.cs','Assets/Editor/Task004DisplayPngExporter.cs','Assets/Editor/Task004R4PostProcessEvidence.cs'])]:
    lines=(BEE/(name+'.rsp')).read_text(encoding='utf-8-sig').splitlines();changed=[]
    for line in lines:
        if line.startswith('-out:'):line=f'-out:"{WORK/(name+".dll")}"'
        elif line.startswith('-refout:'):line=f'-refout:"{WORK/(name+".ref.dll")}"'
        elif re.fullmatch(r'-r:".*/Assembly-CSharp\.ref\.dll"',line):line=f'-r:"{WORK/"Assembly-CSharp.ref.dll"}"'
        else:
            p=line.strip('"');candidate=STAGE/'project'/p
            if p.startswith('Assets/') and candidate.is_file():line='"'+str(candidate)+'"'
        changed.append(line)
    for p in extras:
        if '"'+p+'"' not in changed:changed.append('"'+p+'"')
    rsp=WORK/(name+'.rsp');rsp.write_text('\n'.join(changed)+'\n',encoding='utf-8')
    p=subprocess.run([str(DATA/'NetCoreRuntime/dotnet.exe'),str(DATA/'DotNetSdkRoslyn/csc.dll'),'@'+str(rsp)],cwd=PROJECT,capture_output=True,text=True)
    log=WORK/(name+'.log');log.write_text(p.stdout+p.stderr,encoding='utf-8');results.append({'assembly':name,'exit':p.returncode,'responseSHA256':hashlib.sha256(rsp.read_bytes()).hexdigest(),'log':str(log)})
    print(name,p.returncode,p.stdout[-2500:],p.stderr[-500:],flush=True)
    if p.returncode:break
(OUT/'patch-compile.json').write_text(json.dumps(results,indent=2)+'\n')
raise SystemExit(max(p['exit'] for p in results))
