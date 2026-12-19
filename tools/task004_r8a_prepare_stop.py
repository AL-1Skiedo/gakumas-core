"""仅封存既有R8a现场；停止后不运行Editor/GPA或修改生产。"""
from pathlib import Path
import json,hashlib,sys,datetime
ROOT=Path('D:/uma');LIVE=ROOT/'unity-live';SYNC=ROOT/'render-out/_codex_sync'
def load(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def main(out):
    start=load(out/'start.json');exception=load(out/'single-source-exception.json');checks=[]
    for rel,expected in start['r5InputHashes'].items():
        p=Path(exception['snapshot']) if rel==exception['path'] else LIVE/rel
        actual=sha(p);checks.append({'kind':'R5-frozen-input-archived-exception' if rel==exception['path'] else 'R5-frozen-input-current','path':str(p),'logicalPath':rel,'expected':expected,'actual':actual,'match':actual==expected})
    for p,row in start['r5OutputHashes'].items():
        actual=sha(Path(p));checks.append({'kind':'R5-frozen-output','path':p,'expected':row['sha256'],'actual':actual,'match':actual==row['sha256']})
    (out/'preservation-at-stop.json').write_text(json.dumps({'comparisons':len(checks),'mismatches':[q for q in checks if not q['match']],'checks':checks,'approvedWorkspaceChange':{'path':exception['path'],'oldSHA256':exception['R5FrozenSHA256'],'currentSHA256':sha(LIVE/exception['path']),'oldOriginalSnapshotSHA256':sha(Path(exception['snapshot']))}},ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    files=set()
    for name in ['R7NativeGrading','R7bNativeGrading']:
        folder=LIVE/'project/Assets'/name;files.update(p for p in folder.rglob('*') if p.is_file());p=folder.with_name(folder.name+'.meta')
        if p.exists():files.add(p)
    for rel in ['project/Assets/Editor/Task004R8aControlledEntry.cs','project/Assets/Editor/Task004R8aControlledEntry.cs.meta',exception['path'],exception['path']+'.meta']:
        p=LIVE/rel
        if p.exists():files.add(p)
    rows=[]
    for p in sorted(files):
        rel=p.relative_to(LIVE);dest=out/'source-snapshot/at-stop'/rel;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(p.read_bytes());rows.append({'path':rel.as_posix(),'sha256':sha(p),'snapshot':str(dest),'bytes':p.stat().st_size})
    snapshot={'schema':'task004-r8a-source-snapshot/1','sourceRoot':str(LIVE),'rows':rows,'approvedSingleFileException':exception,'appliedPatchSHA256':sha(SYNC/'TASK004-R7b-PATCH.diff'),'patchAppliedOnce':True,'featureDefaultOff':True,'whitelist':[15,555,2100,2375],'testEntry':'Task004R8aControlledEntry.Run; dedicated wrapper with same 4-frame order, no production shader edits'}
    (SYNC/'TASK004-R8a-SOURCE-SNAPSHOT.json').write_text(json.dumps(snapshot,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    background=load(out/'c-drive/background-exclusions.json');diffs=[]
    for p in sorted((out/'c-drive').glob('*-diff.json')):
        d=load(p)
        for q in d['changes']:
            if q['path'] in background:q['finalDisposition']=background[q['path']]
            elif q['path'].lower().endswith('corebusinessmetrics.db'):q['finalDisposition']={'classification':'OUTSIDE_LISTED_EXCEPTION_UNITY_TELEMETRY_DB','decision':'Global stop; not relicensed as ordinary log'}
            elif '\\locallow\\unity\\editor\\' in q['path'].lower() and q['path'].lower().endswith('\\config'):q['finalDisposition']={'classification':'OUTSIDE_LISTED_EXCEPTION_UNITY_EDITOR_CONFIGURATION','decision':'Global stop; GPA config permission does not cover Unity config'}
            elif q['path'].lower().endswith(('upm.log','unity.entitlements.audit.log')):q['finalDisposition']={'classification':'NORMAL_EDITOR_OR_LICENSE_LOG','decision':'Not relied on as stop cause'}
            else:q['finalDisposition']={'classification':q['classification'],'decision':'Unresolved or already allowed; no silent expansion of C exception'}
        diffs.append(d)
    cdrive={'schema':'task004-r8a-c-drive-diff/1','status':'STOP_OUTSIDE_LISTED_C_EXCEPTION','monitoredScope':load(out/'c-drive/initial.json')['scope'],'runs':diffs,'idleControl':load(out/'c-drive/idle-control.json'),'fileHandleOwnership':load(out/'c-drive/open-handle-ownership.json'),'stopPaths':['C:/Users/dyhz0/AppData/LocalLow/Unity/CoreBusinessMetrics.db','C:/Users/dyhz0/AppData/LocalLow/Unity/Editor/2080226813/config'],'stopAfter':'editor-off completed; no subsequent GPA/Editor started','limitations':'Path/size/mtime snapshots and idle/handle attribution, not per-process ETW of all C volume or registry. New Unity telemetry/config changes conservatively treated outside authorization.','earlierControlFlowRecord':'Initial PowerShell batch continued two help commands after pending-attribution guard failures. These changes later matched existing ChatGPT handle or Unity Hub idle writes. Subsequent tools were sequential; no repeat after actual editor-off stop.'}
    (SYNC/'TASK004-R8a-C-DRIVE-DIFF.json').write_text(json.dumps(cdrive,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    stream=load(out/'stream-integrity.json');stream['finalStatus']='MATCH_78_FILES_INVENTORY_AND_REQUIRED_HASH_RANGES';(SYNC/'TASK004-R8a-STREAM-INTEGRITY.json').write_text(json.dumps(stream,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    from PIL import Image
    thumbs=[]
    for name in ['screen-1255.png','screen-5012.png']:
        p=Path(stream['source'])/name
        with Image.open(p) as im:size=list(im.size)
        thumbs.append({'file':name,'sha256':sha(p),'dimensions':size,'scope':'Thumbnail pixel dimensions, not target camera CB or RT descriptor'})
    info=load(out/'stream-info.stdout.txt');info['header'].pop('hostName',None)
    truth={'schema':'task004-r8a-gpa-truth-index/1','status':'NOT_EXTRACTED_GLOBAL_STOP_C_BOUNDARY','streamSource':stream['source'],'streamInfo':info,'thumbnailEvidence':thumbs,'identity':{'visualCharacter':'Red-haired actor/costume visually consistent with Saki/F02; APPROX_TEMP','hski-cstm-0000':None,'Hajime/all-001':None,'boundKBuildSHA256':None,'boundUberSHA256':None,'gameVersion':None,'identityGate':'NOT_CLOSED; no proven mismatch asserted'},'cameraClassification':'Initial metadata1080x1920, later thumbnail1920x1080; do not prelabel all target frames portrait. Target camera/RT not extracted.','alignment':{'sparseGenericIndex':str(out/'stream-sparse-index.json'),'headHipsWorldTransforms':None,'skinOrBoneBufferFingerprints':None,'postEventExistence':None,'LiveStartOffset':None,'targetFrames':None,'residuals':None,'contradiction':None,'scope':'8934 Presents and generic 120-frame sparse rows are not pose alignment'},'targetTruth':{str(f):{'minus1':None,'target':None,'plus1':None,'kernel':None,'computeCB448':None,'postDispatchLUT':None,'uberCB':None,'uberSRVs':None,'uberRT':None,'bloomPyramid':None,'fogPath':None,'actorDraws':None,'cameraCB':None,'reason':'Not extracted after C stop, no invented event/resource IDs'} for f in [2100,2375]},'sourceEvidenceType':'EXACT_ORIGINAL metadata/integrity/thumbnail files only; no source same-draw GPU comparison complete'}
    (SYNC/'TASK004-R8a-GPA-TRUTH-INDEX.json').write_text(json.dumps(truth,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    preliminary={'status':'R8a停止_C盘特批范围外变更','out':str(out),'editor':load(out/'editor-gate.json'),'preservation':load(out/'preservation-at-stop.json'),'truthStatus':truth['status'],'attribution':{'A':'NO_CONFIRMED_DECODE_ERROR; limited601 reproduces frozen PNG exactly; unknown source tags and alternatives reported','B':None,'C':None,'D':None,'E':'Target camera branch unknown, mixed thumbnail orientations; no GPU same-time truth to assign residuals'},'scope':'C patch approved/applied default-off; old original archived under human single-file exception. No native-on or fallback tests, GPU frame extraction, stream-to-Timeline pose alignment, or source truth WARP diff. No production repair.'}
    (out/'stop-preliminary.json').write_text(json.dumps(preliminary,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print(json.dumps({'preservationChecks':len(checks),'mismatches':len(preliminary['preservation']['mismatches']),'snapshotFiles':len(rows),'offGate':preliminary['editor']['status'],'streamFiles':len(stream['baseline'])},ensure_ascii=False))
if __name__=='__main__':main(Path(sys.argv[1]))
