"""复核 Task002 锁、执行原 Editor/Roslyn 响应文件离线编译，合并 Task003 数值收据。"""
import argparse
from datetime import datetime
import gzip
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT.parent / 'render-out/_codex_sync'
CACHE = ROOT / '.tmp_cache/task003-editor'
PROJECT = ROOT / 'project'
EDITOR = Path('D:/Unity/Editor/2022.3.62f3c1/Editor')
SYNC = 'TASK003-'


def read(path):
    return json.loads(path.read_bytes())


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def write(path, data):
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False, allow_nan=False)+'\n', encoding='utf8')


def check_locks():
    source = read(ROOT / 'manifest/task002-output-locks.json')
    expected = dict(source['sha256'])
    expected['manifest/MASTER-ATLAS-CONTRACT.json'] = source['contractSha256']
    for key,digest in expected.items():
        if sha(ROOT/key) != digest:
            raise ValueError('Task002 lock mismatch '+key)
    return expected


def compile_unity():
    check_locks()
    CACHE.mkdir(exist_ok=True,parents=True)
    dotnet = EDITOR/'Data/NetCoreRuntime/dotnet.exe'
    csc = EDITOR/'Data/DotNetSdkRoslyn/csc.dll'
    env = dict(os.environ,TEMP=str(ROOT/'.tmp_cache'),TMP=str(ROOT/'.tmp_cache'),DOTNET_CLI_HOME=str(CACHE),
               DOTNET_CLI_TELEMETRY_OPTOUT='1',DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',DOTNET_NOLOGO='1')
    log = []
    compiles = []
    log.append('Unity 2022.3.62f3c1 offline Roslyn compiler; unchanged Bee source list, defines, analyzers, references except fresh runtime assembly.\n')
    for name in ('Assembly-CSharp','Assembly-CSharp-Editor'):
        rsp, = (PROJECT/'Library/Bee/artifacts').glob('*/'+name+'.rsp')
        orig = rsp.read_text(encoding='utf-8-sig').splitlines()
        lines = []
        for line in orig:
            if line.startswith('-out:'):
                line = f'-out:"{(CACHE/(name+".dll")).as_posix()}"'
            elif line.startswith('-refout:'):
                line = f'-refout:"{(CACHE/(name+".ref.dll")).as_posix()}"'
            elif name.endswith('Editor') and re.match(r'-r:".*[\\/]Assembly-CSharp\.ref\.dll"', line):
                line = f'-r:"{(CACHE/"Assembly-CSharp.ref.dll").as_posix()}"'
            lines.append(line)
        target = CACHE/(name+'.rsp')
        target.write_text('\n'.join(lines)+'\n',encoding='utf-8-sig')
        cmd = [str(dotnet),str(csc),'@'+str(target)]
        started = time.monotonic()
        res = subprocess.run(cmd,cwd=PROJECT,env=env,stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
        output = res.stdout.decode('utf-8-sig','replace')
        log.extend([subprocess.list2cmdline(cmd),'cwd='+str(PROJECT),output,'exit='+str(res.returncode)])
        sources = [line.strip('"') for line in lines if line.strip('"').endswith('.cs')]
        compiles.append(dict(name=name,command=cmd,cwd=str(PROJECT),sourceRsp=str(rsp),sourceRspSHA256=sha(rsp),
                        effectiveRspSHA256=sha(target),sources={key:sha(PROJECT/key) for key in sources},
                        exitCode=res.returncode,seconds=round(time.monotonic()-started,3),
                        errors=len(re.findall(r'\berror CS\d+',output)),warnings=[s for s in output.splitlines() if 'warning CS' in s],
                        outputSHA256=sha(CACHE/(name+'.dll')) if res.returncode==0 else None))
        (OUT/'TASK003-EDITOR-COMPILE.log').write_text('\n'.join(log)+'\n', encoding='utf8')
        if res.returncode:
            raise RuntimeError(output)
    data = dict(version='2022.3.62f3c1',engineExecutableSHA256=sha(EDITOR/'Unity.exe'),
                dotnetSHA256=sha(dotnet),roslynSHA256=sha(csc),assemblies=compiles,
                editorProcessLaunched=False,logSHA256=sha(OUT/'TASK003-EDITOR-COMPILE.log'))
    write(CACHE/'receipt.json',data)
    print([(a['name'],a['exitCode'],a['warnings']) for a in compiles])


def boundary_data():
    atlas = read(ROOT/'manifest/MASTER-ATLAS-CONTRACT.json')
    track, = [t for t in atlas['trackRows'] if t['timeline']=='all-001_Camera' and t['script']=='CinemachineTrack']
    boundaries = []
    frames = {}
    for clip in track['clips']:
        for kind,val in [('start',clip['m_Start']),('end',clip['m_Start']+clip['m_Duration'])]:
            # 保留 off-grid 原秒；以原编辑 60 Hz 网格标记边界，避免把 155.29999… 误分类。
            tick = round(val*60)
            assert abs(tick/60-val)<1e-10
            # 同时包括双精度秒两侧的相邻格，区分刚好落在 tick 前/后的实际数值。
            neighbors = range(math.floor(val*30)-1,math.ceil(val*30)+2)
            valid=sorted(i for i in neighbors if 0<=i<4660)
            record=dict(shot=clip['index'],kind=kind,sourceTime=val,tick60=tick,outputNeighbors=valid)
            for i in valid:
                frames.setdefault(i,[]).append(len(boundaries))
            boundaries.append(record)
    return track['source_key'],boundaries,frames


def archived_director():
    path=ROOT.parent/'codex-artifacts-archive/TrueLive/effect-audit-takes/EA-20261203-P16/probe/events.jsonl'
    expected=read(ROOT.parent/'live-re/data-recovery/camera-output-P16/receipt.json')['rawEventsSHA256']
    h=hashlib.sha256()
    spans=[]
    sensor_fields=set()
    playing_camera_rows=0
    with path.open('rb') as raw:
        for line in raw:
            h.update(line)
            if b'"phase":"frame_status"' in line[:180]:
                row=json.loads(line)
                if not spans or spans[-1]['state']!=row['masterState']:
                    spans.append(dict(state=row['masterState'],firstFrame=row['frame'],firstTime=row['directorTime'],count=0))
                spans[-1].update(lastFrame=row['frame'],lastTime=row['directorTime'],count=spans[-1]['count']+1)
            elif b'"phase":"camera_stack_after"' in line[:180] and b'"cameraName":"Game3DManager"' in line[:700]:
                row=json.loads(line)
                if row['masterState']=='Playing':
                    playing_camera_rows+=1
                    sensor_fields.update(row['payload']['camera'].keys())
    assert h.hexdigest()==expected and playing_camera_rows==5015
    return dict(source=str(path),sha256=expected,states=spans,playingCameraRows=playing_camera_rows,
                availableCameraFields=sorted(sensor_fields),terminal155_3Reference=None)


def combine():
    compile_data = read(CACHE/'receipt.json')
    for entry in compile_data['assemblies']:
        for key,value in entry['sources'].items():
            if sha(PROJECT/key)!=value:
                raise ValueError('C# changed after compile: '+key)
    locks = check_locks()
    sections = {'actorCamera':'ACTOR-CAMERA','audio':'AUDIO','microphone':'MIC'}
    reports = {name:read(OUT/(SYNC+stem+'.json')) for name,stem in sections.items()}
    archive=read(OUT/'TASK003-ARCHIVED-PROPERTIES.json')
    for k,v in archive['sourceHashes'].items():
        assert sha(Path(k))==v
    reports['microphone']['MIC03']['archivedMaterialAndPropertyBlocks']=archive['MIC03']
    reports['audio']['archivedPresenterAndAudioSource']=archive['RIG05']
    if reports['actorCamera']['frameSHA256']!=sha(OUT/'TASK003-ACTOR-CAMERA-FRAMES.jsonl.gz'):
        raise ValueError('角色相机收据与逐帧文件不匹配')
    if reports['audio']['rows']['sha256']!=sha(OUT/'TASK003-AUDIO-FRAMES.jsonl.gz'):
        raise ValueError('音频收据与逐帧文件不匹配')
    for path,digest in reports['actorCamera']['inputSHA256'].items():
        if sha(Path(path))!=digest:
            raise ValueError('角色相机输入已变化: '+path)
    mic_inputs=ROOT/'manifest/task003-rig-mic-inputs.json'
    assert read(mic_inputs)==reports['microphone']['microphoneSource']
    for name,digest in reports['microphone']['rowHashes'].items():
        assert sha(OUT/name)==digest
    for key,digest in reports['microphone']['sourceHashes'].items():
        assert sha(Path(key))==digest
    managed=read(OUT/'TASK003-MANAGED-CURVES.json')
    assert managed['compiledAssemblySHA256']==compile_data['assemblies'][0]['outputSHA256']
    assert managed['sourceManifestSHA256']==sha(ROOT/'manifest/task003-actor-camera-curves.json')
    shot_key,events,lookup = boundary_data()
    checks = {0,555,2375,4659}
    target = OUT/(SYNC+'RIG-MIC-FRAMES.jsonl.gz')
    from contextlib import ExitStack
    with ExitStack() as stack:
        files={name:stack.enter_context(gzip.open(OUT/(SYNC+stem+'-FRAMES.jsonl.gz'),'rt',encoding='utf8')) for name,stem in sections.items()}
        raw=stack.enter_context(target.open('wb'))
        out=stack.enter_context(gzip.GzipFile(filename='', fileobj=raw,mode='wb',mtime=0))
        for f in range(4660):
            data={k:json.loads(next(v)) for k,v in files.items()}
            assert all(row.get('frame')==f for row in data.values()),f
            row=dict(frame=f,directorTime=f/30,checkpoint=f in checks,shotBoundaryIds=lookup.get(f,[]),**data)
            out.write(json.dumps(row,ensure_ascii=False,allow_nan=False,separators=(',',':')).encode() + b'\n')
        assert all(v.readline()=='' for v in files.values())
    outfiles = {p.name:sha(p) for p in sorted(OUT.glob('TASK003-*')) if p.is_file() and p.suffix in {'.log','.json','.gz'} and p.name != SYNC+'RIG-MIC-RECEIPT.json'}
    code = [p for p in (ROOT/'tools').glob('*task003*.py')] + [p for p in (ROOT/'manifest').glob('task003*.json')]
    code += [ROOT/'tools'/n for n in ('wave4_full_verify_and_mux.py','m9_verify_and_mux.py')]
    code += [PROJECT/'Assets/CandidateRig.cs'] + [next((PROJECT/'Assets/Editor/Modules').glob(n+'_*.cs')) for n in ('M1','M2','M3','M4')]
    receipt=dict(schema='all-001.task003/1',generated=datetime.now().astimezone().isoformat(timespec='seconds'),
                 engineering='PARTIAL',issueClosure='OPEN',visualParity=None,frames=4660,frameRange=[0,4659],fps=30,
                 scope='真实原包及实机 CPU 数值与独立离线消费模型，真实 Roslyn 编译；未运行全长渲染、未做视觉签收。',
                 timelineTrackKey=shot_key,archivedDirectorAndCamera=archived_director(),checkpoints=sorted(checks),shotBoundaryCount=len(events),
                 distinctBoundaryFrames=len(lookup),shotBoundaries=events,compile=compile_data,managedCurveCheck=managed,
                 protectedTask002Locks=locks,implementationHashes={str(p.relative_to(ROOT)):sha(p) for p in code},
                 artifacts=outfiles,sections=reports)
    dest=OUT/(SYNC+'RIG-MIC-RECEIPT.json')
    write(dest,receipt)
    for name,digest in receipt['artifacts'].items():
        if sha(OUT/name)!=digest:
            raise ValueError(name)
    print(f'{target} {sha(target)}; {dest} {sha(dest)}; {len(lookup)} distinct boundary frames')


if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--compile-only',action='store_true')
    args=parser.parse_args()
    compile_unity()
    if not args.compile_only:
        from task003_managed_curves import execute
        execute()
        combine()
