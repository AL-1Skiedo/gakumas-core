"""R4 官方队列的输入冻结、一次真实运行和产物回填；不覆盖既有输出。"""
import argparse,json,os,subprocess
from datetime import datetime,timezone
from pathlib import Path
import task004_r4_compare_frames as c

def stamp():return datetime.now(timezone.utc).isoformat()

def freeze(run_name,phase):
    import re
    c.require(re.fullmatch(r'run-[A-Za-z0-9_-]+',run_name),'Invalid run name.')
    root=c.ROOT/run_name;c.require(not root.exists(),'Use a new run directory.')
    implementation=c.base.SYNC/('TASK004-R4-IMPLEMENTATION-RECEIPT.json' if phase=='display' else 'TASK004-R4B-IMPLEMENTATION-RECEIPT.json')
    names=set(c.REQUIRED)|set(c.r3.read(implementation)['codeSha256'])
    names|={p.relative_to(c.base.LIVE).as_posix() for p in (c.base.LIVE/'bundles').glob('*.unity3d')}
    for name in tuple(names):
        if (c.base.LIVE/(name+'.meta')).is_file():names.add(name+'.meta')
    for p in (c.base.LIVE/'project/Assets').glob('*GlobalSettings*.asset'):names.add(p.relative_to(c.base.LIVE).as_posix())
    old=c.r3.read(c.base.SYNC/'TASK004-R3-MATERIAL-RECEIPT.json')
    external=dict(old['commonExternalInputSha256'])
    r3_receipt=c.base.SYNC/'TASK004-R3-MATERIAL-RECEIPT.json'
    external[str(r3_receipt)]=c.base.sha256(r3_receipt)
    if c.RECEIPT.exists():
        folder=c.base.SYNC/('task004-r4-receipts-'+datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S'))
        folder.mkdir(exist_ok=False)
        (folder/c.RECEIPT.name).write_bytes(c.RECEIPT.read_bytes())
        if c.CHECK.exists():(folder/c.CHECK.name).write_bytes(c.CHECK.read_bytes())
    payload=dict(revision='task004-r4',phase=phase,queueExecuteMethod=c.METHOD if phase=='display' else c.VOLUME_METHOD,
        status='FROZEN_AWAITING_RUN',frozenUtc=stamp(),outputRoot=str(root),
        inputSha256={name:c.base.sha256(c.base.LIVE/name) for name in sorted(names)},externalInputSha256=external,
        implementationReceiptPath=str(implementation),implementationReceiptSha256=c.base.sha256(implementation),
        r3ReceiptPath=str(r3_receipt),r3ReceiptSha256=c.base.sha256(r3_receipt),renderRun=None,visualSignoff=None)
    c.RECEIPT.write_text(json.dumps(payload,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print('FROZEN',len(names),len(external),c.base.sha256(c.RECEIPT))

def run():
    p=c.r3.read(c.RECEIPT);root=Path(p['outputRoot']);out=root/'fixed'
    c.require(root.parent.resolve()==c.ROOT.resolve() and not root.exists(),'A new dedicated R4 run root required.')
    for key,base in [('inputSha256',c.base.LIVE),('externalInputSha256',Path('D:/'))]:
        for name,expected in p[key].items():
            path=Path(name);c.base.verified_hash(path if path.is_absolute() else base/path,expected)
    out.mkdir(parents=True,exist_ok=False)
    method=p['queueExecuteMethod']
    c.require(method in (c.METHOD,c.VOLUME_METHOD),'Unsupported R4 queue method.')
    row=dict(revision='task004-r4',arm='fixed',outputDirectory=str(out),queueExecuteMethod=method,
        inputSha256=p['inputSha256'],externalInputSha256=p['externalInputSha256'],startedUtc=stamp(),queueExitCode=None)
    queue=root/'queue-fixed.json'
    queue.write_text(json.dumps(row,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    command="& 'D:/uma/unity-live/tools/unity_queue_run.ps1' -ExecuteMethod "+method+" -LogPath '"+str(out/'unity.log')+"' -EnvVars @{M9_OUT_DIR='"+str(out)+"'}"
    env=dict(os.environ,TEMP=str(c.base.LIVE/'.tmp_cache'),TMP=str(c.base.LIVE/'.tmp_cache'))
    try:
        result=subprocess.run(['pwsh','-NoProfile','-ExecutionPolicy','Bypass','-Command',command],cwd=c.base.LIVE,env=env)
        row['queueExitCode']=result.returncode
    finally:
        row['finishedUtc']=stamp();queue.write_text(json.dumps(row,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    if row['queueExitCode']==0:
        for key,name in [('manifestSha256','render-manifest.json'),('unityLogSha256','unity.log'),('materialReportSha256','m2-material-report.json')]:row[key]=c.base.sha256(out/name)
        row['frameSha256']={str(f):c.base.sha256(out/'frames'/f'frame-{f:04d}.png') for f in c.base.FRAMES}
        row['frameDiagnosticsSha256']={str(f):c.base.sha256(out/'diagnostics'/f'f{f:04d}'/'capture.json') for f in c.base.FRAMES}
    p.update(renderRun=row,status='REAL_RUN_RECORDED_PENDING_VALIDATION')
    c.RECEIPT.write_text(json.dumps(p,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print(json.dumps({k:row[k] for k in ('startedUtc','finishedUtc','queueExitCode')}))
    return row['queueExitCode']

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('action',choices=('freeze','run'))
    parser.add_argument('--name',default='run-20261210-r4a')
    parser.add_argument('--phase',choices=('display','volume'),default='display');args=parser.parse_args()
    if args.action=='freeze':freeze(args.name,args.phase)
    else:raise SystemExit(run())
