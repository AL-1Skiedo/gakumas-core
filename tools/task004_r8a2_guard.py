"""R8a2三档边界，所有收据写D；沿用367个冻结对象和Stream抽样哈希。"""
from pathlib import Path
import os,sys,json,subprocess,datetime,hashlib,winreg
import task004_r8a_guard as old
RUN=Path('D:/uma/render-out/task004_actor_r8a2/run-20261211-120130')
PRIOR=Path('D:/uma/render-out/task004_actor_r8a/run-20261211-045857')
def dump(p,d):p.parent.mkdir(parents=True,exist_ok=True);p.write_text(json.dumps(d,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
def load(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def game_inventory():
    rows={}
    for parent,dirs,files in os.walk('D:/uma/gakumas',followlinks=False):
        for n in files:
            p=Path(parent)/n;s=p.stat();rows[str(p)]={'size':s.st_size,'mtime_ns':s.st_mtime_ns}
    return rows
def frozen():
    rows=[]
    for x in load(PRIOR/'preservation-at-stop.json')['checks']:
        actual=old.sha(Path(x['path']));rows.append({'path':x['path'],'expected':x['expected'],'actual':actual,'match':actual==x['expected']})
    assert len(rows)==367
    return {'comparisons':len(rows),'mismatches':[r for r in rows if not r['match']],'checks':rows}
def registry():
    rows={};errors=[]
    def visit(key,path):
        i=0
        while True:
            try:n,v,t=winreg.EnumValue(key,i)
            except OSError:break
            rows[path+'/'+n]={'type':t,'valueSHA256':hashlib.sha256(repr(v).encode()).hexdigest()};i+=1
        i=0
        while True:
            try:n=winreg.EnumKey(key,i)
            except OSError:break
            try:
                with winreg.OpenKey(key,n) as k:visit(k,path+'/'+n)
            except OSError as e:errors.append(str(e))
            i+=1
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER,r'Software\Unity Technologies') as k:visit(k,'HKCU/Software/Unity Technologies')
    except OSError as e:errors.append(str(e))
    return {'values':rows,'errors':errors}
def c_inventory():
    d=old.c_inventory()
    roots=[Path('C:/Windows/Temp'),Path('C:/Users/dyhz0/Desktop'),Path('C:/Users/dyhz0/Downloads'),Path('C:/Users/dyhz0/Documents')]
    for root in roots:
        if not root.exists():continue
        d['roots'].append(str(root))
        for parent,dirs,files in os.walk(root,followlinks=False,onerror=lambda e:d['errors'].append(str(e))):
            dirs[:]=[n for n in dirs if not (Path(parent)/n).is_symlink()]
            for n in files:
                p=Path(parent)/n
                try:s=p.stat();d['files'][str(p)]={'size':s.st_size,'mtime_ns':s.st_mtime_ns}
                except OSError as e:d['errors'].append(str(e))
    d['editorPrefs']=registry();d['scope']='相关Unity/Intel/GPA/Temp/用户常用导出位置及EditorPrefs；非全C或逐进程ETW。仅写D目录的明确命令参数也单独保留。'
    return d
def classify(p):
    s=p.lower().replace('\\','/');name=s.rsplit('/',1)[-1]
    # 普通常规配置JSON和缓存不是任务导出；特定任务名及原始GPU文件才判硬停。
    if any(x in name for x in ['task004','gakumasnativegrading','r8a2','native-grading-manifest']) or name.endswith(('.dxbc','.r11g11b10','.rgba32f','.exr')):
        return 'HARD_STOP_TASK_ARTIFACT_ON_C'
    if any(x in s for x in ['/unity/','/unityhub/','/unity hub/','/intel/','/intel corporation/','/gpa/','/.gpa/','/.intel/']):return 'ALLOWED_TOOL_CONFIG_LOG_CACHE'
    if '/temp/' in s:return 'RECORD_UNATTRIBUTED_OR_TOOL_TEMP'
    return 'RECORD_UNATTRIBUTED_BACKGROUND'
def verify(tag):
    base=load(RUN/'stream-integrity.json');current=old.stream_inventory();bad=sorted(k for k in set(current)|set(base['baseline']) if current.get(k)!=base['baseline'].get(k));base['checks'].append({'tag':tag,'utc':old.now(),'mismatches':bad});dump(RUN/'stream-integrity.json',base)
    f=frozen();dump(RUN/(tag+'-frozen.json'),f)
    game=game_inventory();g=load(RUN/'game-inventory.json');gbad=[k for k in set(game)|set(g) if game.get(k)!=g.get(k)];dump(RUN/(tag+'-game-check.json'),{'changes':gbad})
    assert not bad,'HARD_STOP_STREAM_DRIFT';assert not f['mismatches'],'HARD_STOP_FROZEN_DRIFT';assert not gbad,'HARD_STOP_GAME_CHANGED'
def init():
    (RUN/'tool-work').mkdir();(RUN/'c-drive').mkdir()
    stream=load(PRIOR/'stream-integrity.json');stream['checks']=[];stream['schema']='task004-r8a2-stream-integrity/1';dump(RUN/'stream-integrity.json',stream);dump(RUN/'game-inventory.json',game_inventory());verify('start');dump(RUN/'c-drive/initial.json',c_inventory());print('R8a2 guard ready; 367 preserved',flush=True)
def run(tag,cmd):
    # 2026-12-11人类新规：取消全部C扫描/报告/停机；仅D产物路径和原件/冻结保全。
    verify(tag+'-before')
    env=os.environ.copy();env['TEMP']=env['TMP']='D:/uma/unity-live/.tmp_cache';env['PYTHONDONTWRITEBYTECODE']='1'
    with (RUN/(tag+'.stdout.txt')).open('wb') as so,(RUN/(tag+'.stderr.txt')).open('wb') as se:
        p=subprocess.run(cmd,cwd=RUN/'tool-work',env=env,stdout=so,stderr=se)
    verify(tag+'-after')
    dump(RUN/(tag+'-run.json'),{'command':cmd,'exitCode':p.returncode,'CDriveAudit':'RETIRED_BY_HUMAN_20261211','TEMP':env['TEMP'],'TMP':env['TMP']})
    return p.returncode
if __name__=='__main__':
    if sys.argv[1]=='init':init()
    elif sys.argv[1]=='verify':verify(sys.argv[2])
    elif sys.argv[1]=='run':sys.exit(run(sys.argv[2],sys.argv[3:]))
