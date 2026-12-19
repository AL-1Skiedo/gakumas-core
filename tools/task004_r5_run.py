"""R5 单变量官方队列；冻结后只记录真实四帧和退出码，不覆盖既有目录。"""
import argparse,json,os,re,subprocess
from pathlib import Path
from datetime import datetime,timezone
import task004_r5_compare_frames as c

def stamp():return datetime.now(timezone.utc).isoformat()

def freeze(name):
    c.require(re.fullmatch(r'run-[A-Za-z0-9_-]+',name),'Invalid run name.')
    root=c.ROOT/name;c.require(not root.exists(),'Use a new run directory.')
    implementation=c.base.SYNC/'TASK004-R5B-IMPLEMENTATION-RECEIPT.json'
    oldpath=c.base.SYNC/'TASK004-R4-RUN-RECEIPT.json';old=c.r3.read(oldpath)
    names=set(c.REQUIRED)|set(old['inputSha256'])|set(c.r3.read(implementation)['codeSha256'])
    names.add('tools/task004_r5_face_metrics.py')
    names.add('tools/task004_r5b_face_metrics_verified.py')
    names|={p.relative_to(c.base.LIVE).as_posix() for p in (c.base.LIVE/'bundles').glob('*.unity3d')}
    for name0 in tuple(names):
        if (c.base.LIVE/(name0+'.meta')).is_file():names.add(name0+'.meta')
    external=dict(old['externalInputSha256']);external[str(oldpath)]=c.base.sha256(oldpath)
    if c.RECEIPT.exists():
        folder=c.base.SYNC/('task004-r5-receipts-'+datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S'));folder.mkdir(exist_ok=False)
        (folder/c.RECEIPT.name).write_bytes(c.RECEIPT.read_bytes())
        if c.CHECK.exists():(folder/c.CHECK.name).write_bytes(c.CHECK.read_bytes())
    p=dict(revision='task004-r5',allFramesLitD=True,status='FROZEN_AWAITING_REAL_RUN',frozenUtc=stamp(),outputRoot=str(root),
        inputSha256={name0:c.base.sha256(c.base.LIVE/name0) for name0 in sorted(names)},externalInputSha256=external,
        implementationReceiptPath=str(implementation),implementationReceiptSha256=c.base.sha256(implementation),
        r4ReceiptPath=str(oldpath),r4ReceiptSha256=c.base.sha256(oldpath),renderRun=None,visualSignoff=None)
    c.RECEIPT.write_text(json.dumps(p,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print('FROZEN',len(names),len(external),c.base.sha256(c.RECEIPT))

def run():
    p=c.r3.read(c.RECEIPT);root=Path(p['outputRoot']);out=root/'fixed'
    c.require(root.parent.resolve()==c.ROOT.resolve() and not root.exists(),'New dedicated R5 root required.')
    for key,base in [('inputSha256',c.base.LIVE),('externalInputSha256',Path('D:/'))]:
        for name,sha in p[key].items():
            path=Path(name);c.base.verified_hash(path if path.is_absolute() else base/path,sha)
    out.mkdir(parents=True,exist_ok=False)
    row=dict(revision='task004-r5',arm='fixed',outputDirectory=str(out),queueExecuteMethod=c.METHOD,
        inputSha256=p['inputSha256'],externalInputSha256=p['externalInputSha256'],startedUtc=stamp(),queueExitCode=None)
    queue=root/'queue-fixed.json';queue.write_text(json.dumps(row,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    command="& 'D:/uma/unity-live/tools/unity_queue_run.ps1' -ExecuteMethod "+c.METHOD+" -LogPath '"+str(out/'unity.log')+"' -EnvVars @{M9_OUT_DIR='"+str(out)+"'}"
    env=dict(os.environ,TEMP=str(c.base.LIVE/'.tmp_cache'),TMP=str(c.base.LIVE/'.tmp_cache'))
    try:
        result=subprocess.run(['pwsh','-NoProfile','-ExecutionPolicy','Bypass','-Command',command],cwd=c.base.LIVE,env=env);row['queueExitCode']=result.returncode
    finally:
        row['finishedUtc']=stamp();queue.write_text(json.dumps(row,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    if row['queueExitCode']==0:
        for key,name in [('manifestSha256','render-manifest.json'),('unityLogSha256','unity.log'),('materialReportSha256','m2-material-report.json')]:row[key]=c.base.sha256(out/name)
        row['frameSha256']={str(f):c.base.sha256(out/'frames'/f'frame-{f:04d}.png') for f in c.base.FRAMES}
        row['frameDiagnosticsSha256']={str(f):c.base.sha256(out/'diagnostics'/f'f{f:04d}'/'capture.json') for f in c.base.FRAMES}
    p.update(renderRun=row,status='REAL_RUN_RECORDED_PENDING_VALIDATION')
    c.RECEIPT.write_text(json.dumps(p,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print(json.dumps({k:row[k] for k in ('startedUtc','finishedUtc','queueExitCode')}));return row['queueExitCode']

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('action',choices=('freeze','run'))
    parser.add_argument('--name',default='run-20261211-r5b');args=parser.parse_args()
    if args.action=='freeze':freeze(args.name)
    else:raise SystemExit(run())
