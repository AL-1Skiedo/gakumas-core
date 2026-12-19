"""R8a只读Stream保全及Editor/GPA相关C路径前后清单。"""
from pathlib import Path
import os,json,hashlib,sys,subprocess,datetime
STREAM=Path('D:/Documents/GPA/gakumas-2026-12-11--04-47-38-53536')
SYNC=Path('D:/uma/render-out/_codex_sync');LIVE=Path('D:/uma/unity-live')
CHUNK=64*1024*1024
def now():return datetime.datetime.now(datetime.timezone.utc).isoformat()
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def span(p,start,length):
    h=hashlib.sha256()
    with p.open('rb') as f:
        f.seek(start)
        while length:
            b=f.read(min(length,1024*1024));assert b;h.update(b);length-=len(b)
    return h.hexdigest()
def stream_inventory():
    rows={}
    for p in sorted(STREAM.rglob('*')):
        if not p.is_file():continue
        st=p.stat();r={'size':st.st_size,'mtime_ns':st.st_mtime_ns}
        if st.st_size<=CHUNK:r['sha256']=sha(p)
        else:r.update(head64MiBSHA256=span(p,0,CHUNK),tail64MiBSHA256=span(p,st.st_size-CHUNK,CHUNK))
        rows[p.relative_to(STREAM).as_posix()]=r
    return rows
def c_inventory():
    profile=Path('C:/Users/dyhz0');local=profile/'AppData/Local';roam=profile/'AppData/Roaming';low=profile/'AppData/LocalLow'
    roots=[local/x for x in ['Unity','UnityHub','Intel','Intel Corporation','GPA','D3DSCache','NVIDIA/DXCache','AMD/DxCache','Temp']]
    roots += [roam/x for x in ['Unity','UnityHub','Intel','Intel Corporation','GPA']]
    roots += [low/x for x in ['Unity','Intel','NVIDIA/PerDriverVersion']]
    roots += [Path('C:/ProgramData')/x for x in ['Unity','UnityHub','Intel','Intel Corporation','GPA']]
    roots += [profile/x for x in ['Documents/GPA','Documents/Intel/GPA','.gpa','.intel']]
    rows={};errors=[]
    for root in roots:
        if not root.exists():continue
        for parent,dirs,files in os.walk(root,followlinks=False,onerror=lambda e:errors.append(str(e))):
            for name in files:
                p=Path(parent)/name
                try:st=p.stat();rows[str(p)]={'size':st.st_size,'mtime_ns':st.st_mtime_ns}
                except OSError as e:errors.append(str(e))
    parents={}
    for root in [profile,local,roam,low,Path('C:/ProgramData')]:
        if root.exists():parents[str(root)]=sorted(p.name for p in root.iterdir())
    return {'utc':now(),'scope':'Related Unity/GPA settings/log/cache/temp and GPU cache paths plus parent child names; not all C volume or registry writes. Concurrent unrelated-process writes require attribution, not automatic tool blame.','roots':[str(p) for p in roots],'files':rows,'parentChildren':parents,'errors':errors}
def classify(path):
    p=path.lower().replace('\\','/')
    if 'gicache' in p:return 'ALLOWED_UNITY_GICACHE'
    if '/unity/' in p and ('licens' in p or p.endswith(('editor.log','editor-prev.log'))):return 'ALLOWED_UNITY_LICENSE_OR_EDITOR_LOG'
    if any(x in p for x in ['/intel/','/gpa/','/intel corporation/','.gpa/','.intel/']):
        if any(x in p for x in ['cache','capture','resource','screen-']):return 'UNAPPROVED_CACHE_OR_EXPORT'
        if any(x in p for x in ['log','setting','config','preference']) or p.endswith(('.ini','.xml','.cfg')):return 'ALLOWED_GPA_NORMAL_CONFIG_LOG_SETTINGS'
    return 'REQUIRES_ATTRIBUTION_OR_STOP'
def init(out):
    out.mkdir(parents=True,exist_ok=False)
    baseline={'schema':'task004-r8a-stream-integrity/1','source':str(STREAM),'baselineUTC':now(),'hashRule':'all <=64MiB full SHA256; each larger file first and last64MiB; file inventory/size/mtime_ns also pinned','baseline':stream_inventory(),'checks':[]}
    (out/'stream-integrity.json').write_text(json.dumps(baseline,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    start={'utc':now(),'r5InputHashes':json.loads((SYNC/'TASK004-R6-PROTECTED-INPUTS.json').read_text(encoding='utf-8-sig'))['inputSha256'],'r5OutputHashes':json.loads((SYNC/'TASK004-R5-FINAL-AUDIT.json').read_text(encoding='utf-8-sig'))['outputInventory']}
    assert all(sha(LIVE/k)==v for k,v in start['r5InputHashes'].items())
    (out/'start.json').write_text(json.dumps(start,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    (out/'c-drive').mkdir();(out/'tool-work').mkdir()
    (out/'c-drive/initial.json').write_text(json.dumps(c_inventory(),ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print('Initialized',out,'stream files',len(baseline['baseline']),flush=True)
def verify_stream(out,tag):
    p=out/'stream-integrity.json';d=json.loads(p.read_text(encoding='utf-8'));current=stream_inventory();bad=sorted(k for k in set(current)|set(d['baseline']) if current.get(k)!=d['baseline'].get(k));d['checks'].append({'tag':tag,'utc':now(),'mismatches':bad});p.write_text(json.dumps(d,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');assert not bad,'STOP_STREAM_CHANGED '+str(bad)
def run(out,tag,command):
    verify_stream(out,tag+'-before');before=c_inventory();(out/f'c-drive/{tag}-before.json').write_text(json.dumps(before,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    env=os.environ.copy();env['TEMP']=env['TMP']='D:/uma/unity-live/.tmp_cache';env['PYTHONDONTWRITEBYTECODE']='1'
    with (out/f'{tag}.stdout.txt').open('wb') as stdout,(out/f'{tag}.stderr.txt').open('wb') as stderr:
        try:proc=subprocess.run(command,cwd=out/'tool-work',env=env,stdout=stdout,stderr=stderr,timeout=30 if '--help' in command else None)
        except subprocess.TimeoutExpired:
            proc=subprocess.CompletedProcess(command,124)
    after=c_inventory();(out/f'c-drive/{tag}-after.json').write_text(json.dumps(after,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    attribution=out/'c-drive/background-exclusions.json'
    background=json.loads(attribution.read_text(encoding='utf-8')) if attribution.exists() else {}
    changed=[{'path':p,'before':before['files'].get(p),'after':after['files'].get(p),'classification':background[p]['classification'] if p in background else classify(p)} for p in sorted(set(before['files'])|set(after['files'])) if before['files'].get(p)!=after['files'].get(p)]
    diff={'tag':tag,'commandExecutable':command[0],'exitCode':proc.returncode,'changes':changed,'parentChildChanges':{p:{'added':sorted(set(after['parentChildren'].get(p,[]))-set(before['parentChildren'].get(p,[]))),'removed':sorted(set(before['parentChildren'].get(p,[]))-set(after['parentChildren'].get(p,[])))} for p in after['parentChildren'] if after['parentChildren'].get(p)!=before['parentChildren'].get(p)}}
    (out/f'c-drive/{tag}-diff.json').write_text(json.dumps(diff,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');verify_stream(out,tag+'-after')
    print(json.dumps(diff,ensure_ascii=False),flush=True)
    if any(not q['classification'].startswith(('ALLOWED_','CONCURRENT_BACKGROUND_')) for q in changed):raise RuntimeError('STOP_PENDING_C_WRITE_ATTRIBUTION')
    return proc.returncode
if __name__=='__main__':
    out=Path(sys.argv[2])
    if sys.argv[1]=='init':init(out)
    elif sys.argv[1]=='verify':verify_stream(out,sys.argv[3])
    elif sys.argv[1]=='run':sys.exit(run(out,sys.argv[3],sys.argv[4:]))
