"""R4 正式导出、同 RT 对照与 R3c 同显示链验证；视觉另行签收。"""
import gzip, hashlib, json, re, zlib
from pathlib import Path
import task004_r3_compare_frames as r3
import verify_task004_r3_captures as numeric
import verify_task004_r3_materials as material
import task004_r4_png_checks as png

base=r3.base
RECEIPT=base.SYNC/'TASK004-R4-RUN-RECEIPT.json'
CHECK=base.SYNC/'TASK004-R4-IMAGE-CHECK.json'
ROOT=base.ROOT/'render-out/task004_actor_r4'
METHOD='Task004R3Diagnostics.RunR4'
VOLUME_METHOD='Task004R3Diagnostics.RunR4Volume'
REQUIRED=r3.REQUIRED|{
    'project/Assets/Editor/Task004DisplayPngExporter.cs',
    'project/Assets/Editor/Task004DisplayPngExporter.cs.meta',
    'tools/task004_r4_compare_frames.py','tools/task004_r4_png_checks.py',
    'tools/task004_r4_run.py',
}

def require(ok,message):base.require(ok,message)

def validate_export(saved,key,mode):
    row=saved.doc[key]
    before=saved.data(mode)
    after=saved.data(mode+'-after-export')
    before_sha=hashlib.sha256(before.tobytes()).hexdigest()
    after_sha=hashlib.sha256(after.tobytes()).hexdigest()
    require(before_sha==row['beforeRtSha256'] and after_sha==row['afterRtSha256']
            and before_sha==after_sha,'Export changed the actual same-frame RT: '+str(saved.capture_path))
    name='post-rt-raw.png' if mode=='post-rt' else 'gray-post-rt-raw.png'
    require(row['rawPngFile']==name,'Unexpected raw PNG path.')
    raw=saved.folder/name
    display=saved.png if mode=='post-rt' else saved.folder/'gray-post-rt.png'
    base.verified_hash(raw,row['rawPngSha256']);base.verified_hash(display,row['displayPngSha256'])
    linear=before[::-1,:,:3]
    raw_check=png.check_display_png(raw,linear,raw=True)
    display_check=png.check_display_png(display,linear)
    require(raw_check['passed'],'Same-RT raw PNG rejected: '+str(raw_check))
    require(display_check['passed'],'Formal display PNG rejected: '+str(display_check))
    return dict(beforeRtUncompressedSHA256=before_sha,afterRtUncompressedSHA256=after_sha,
                raw=raw_check,display=display_check)

def production_linked_delta(old,new):
    require(numeric.slot_identity(old.slots)==numeric.slot_identity(new.slots),'R3/R4 slot identity differs.')
    a,b=old.data('id-depth-alpha-facing'),new.data('id-depth-alpha-facing')
    same=numeric.same_actor(a,b)
    linked=same & old.production_match & new.production_match
    terms=('fragment-hdr',)
    if new.frame in numeric.CLOSE:
        terms+=numeric.PARTS+numeric.LIGHTS+('lights-total','lit-albedo','D','F0','env-spec','direct-spec','before-scale')
    counts={str(slot):int((linked & (b[...,0]==slot)).sum()) for slot in sorted(numeric.SLOT_IDS)}
    output={slot:{} for slot in counts}
    for term in terms:
        left,right=old.data(term),new.data(term)
        for slot,count in counts.items():
            mask=linked & (b[...,0]==int(slot))
            output[slot][term]=numeric.difference(right[mask,:3],left[mask,:3]) if count>=numeric.MIN_ALIGNED else None
    return dict(supportCounts=counts,minimumSupport=numeric.MIN_ALIGNED,terms=output,
                scope='Diagnostic replay deltas restricted to same slot/depth and matching normal/probe HDR in both runs; no inspected production Draw.')

def verify_post_processing(saved):
    require(saved.doc['postProcessEvidenceFile']=='post-processing/evidence.json','Wrong post-processing evidence path.')
    path=saved.folder/saved.doc['postProcessEvidenceFile']
    base.verified_hash(path,saved.doc['postProcessEvidenceSha256'])
    doc=r3.read(path)
    require(doc['schema']=='task004-r4-post-processing/1' and doc['frame']==saved.frame
            and doc['cameraPostProcessing'] is True and doc['camera'] and doc['observation'],'Missing actual post-processing observation.')
    lut=doc['lut'];owners=[lut[k] for k in ('rendererOwner','builderOwner','postProcessOwner')]
    require(lut['ownersAgree'] is True and all(o['present'] for o in owners)
            and len({o['id'] for o in owners})==1,'LUT pass owner identities differ.')
    size=doc['lutSize']
    require(type(size) is int and size>1 and all((o['width'],o['height'])==(size*size,size) for o in owners),'LUT size/owner dimensions differ.')
    if lut['globalObservation']=='global-texture-equals-pass-owner':
        require(lut['globalInternalLut']['present'] and lut['globalInternalLut']['id']==owners[0]['id'],'Global LUT identity assertion differs.')
    require(doc['gradingMode'] in ('LowDynamicRange','HighDynamicRange'),'Unknown actual grading mode.')
    require(isinstance(doc['volume'],list) and bool(doc['volume']) and len({v['type'] for v in doc['volume']})==len(doc['volume']),'Missing or duplicate actual Volume components.')
    for component in doc['volume']:
        require(isinstance(component['parameters'],list) and len({p['name'] for p in component['parameters']})==len(component['parameters']),'Duplicate Volume parameters.')
        for parameter in component['parameters']:
            require(type(parameter['overrideState']) is bool and parameter['type'] and isinstance(parameter['valueJson'],str),'Incomplete Volume parameter observation.')
    mip_checks=[]
    for mip in (lut['mip0'],doc['uber'].get('userLutMip0')):
        if not mip:continue
        name=mip['file'];require(re.fullmatch(r'[A-Za-z0-9-]+\.rgba32f\.gz',name),'Invalid LUT filename.')
        file=path.parent/name;base.verified_hash(file,mip['sha256'])
        expected=mip['width']*mip['height']*16
        require(mip['width']>0 and mip['height']>0 and mip['bytes']==expected,'Invalid LUT float byte count.')
        with gzip.open(file,'rb') as stream:raw=stream.read(expected+1)
        require(len(raw)==expected and hashlib.sha256(raw).hexdigest()==mip['rawSha256'],'LUT float readback hash/size differs.')
        require(base.np.isfinite(base.np.frombuffer(raw,dtype='<f4')).all(),'Nonfinite actual LUT data.')
        mip_checks.append(dict(file=str(file),sha256=mip['sha256'],rawSha256=mip['rawSha256'],width=mip['width'],height=mip['height']))
    require(mip_checks and (mip_checks[0]['width'],mip_checks[0]['height'])==(size*size,size),'Actual internal LUT mip0 missing.')
    return dict(evidencePath=str(path),sha256=saved.doc['postProcessEvidenceSha256'],gradingMode=doc['gradingMode'],
                lutSize=size,globalObservation=lut['globalObservation'],mipChecks=mip_checks,
                scope='Actual pass owners/global observation and GPU readback; individual production Draw remains uninspected.')

def verify(payload):
    require(payload.get('revision')=='task004-r4','R4 receipt required.')
    root=Path(payload['outputRoot']).resolve()
    require(root.parent==ROOT.resolve() and re.fullmatch(r'run-[A-Za-z0-9_-]+',root.name),'Dedicated R4 run directory required.')
    inputs=payload['inputSha256'];external=payload['externalInputSha256']
    require(REQUIRED.issubset(inputs),'Incomplete R4 input lock.')
    require({p.relative_to(base.LIVE).as_posix() for p in (base.LIVE/'bundles').glob('*.unity3d')}.issubset(inputs),'Local Bundles omitted.')
    for name,expected in inputs.items():
        path=Path(name)
        require(not path.is_absolute() and '..' not in path.parts and '\\' not in name,'Canonical input path required.')
        base.verified_hash(base.LIVE/path,expected)
    normalized={str(Path(k).resolve()):v for k,v in external.items()}
    spec=r3.read(base.LIVE/'manifest/task003-actor-camera-curves.json')['humanoid']
    alias=(base.LIVE/spec['aliasPath']).resolve()
    require(normalized.get(str(alias))==spec['aliasSha256'],'Native Humanoid dependency omitted.')
    catalog=r3.read(base.LIVE/'bundle-inputs.d-drive.json')
    require({str(Path(r['path']).resolve()) for r in catalog['bundles']}.issubset(normalized),'Declared source Bundles omitted.')
    for name,expected in external.items():
        path=Path(name);require(path.is_absolute() and path.drive.upper()=='D:','Explicit D-drive external input required.')
        base.verified_hash(path,expected)
    run=payload['renderRun']
    require(isinstance(run,dict) and run['revision']=='task004-r4' and run['arm']=='fixed','Real R4 fixed run required.')
    require(run['inputSha256']==inputs and run['externalInputSha256']==external,'Run input snapshot differs.')
    method=METHOD if payload.get('phase','display')=='display' else VOLUME_METHOD if payload.get('phase')=='volume' else None
    require(method and run['queueExecuteMethod']==method and type(run['queueExitCode']) is int and run['queueExitCode']==0,'Successful official R4 queue required.')
    out=root/'fixed';require(Path(run['outputDirectory']).resolve()==out,'Wrong output directory.')
    lo,hi=r3.run_interval(run)
    for key,name in [('manifestSha256','render-manifest.json'),('unityLogSha256','unity.log'),('materialReportSha256','m2-material-report.json')]:
        path=out/name;base.verified_hash(path,run[key]);require(lo<=path.stat().st_mtime<=hi,'Out-of-run artifact: '+str(path))
    manifest=r3.read(out/'render-manifest.json')
    require(manifest['module']=='M9_LiveAll001Orchestrator' and Path(manifest['outDir']).resolve()==out
            and (manifest['renderWidth'],manifest['renderHeight'])==base.SIZE and manifest['fps']==30
            and manifest['totalFramesRendered']==4 and manifest['missingFrames']==[] and manifest['logs']==[]
            and manifest['allModulesInitialized'] and manifest['allModulesCleanedUp'],'R4 manifest failed.')
    require([(w['startFrame'],w['endFrameExclusive'],w['tag']) for w in manifest['windows']]
            ==[(f,f+1,f'mod2v2r4_{f}') for f in base.WINDOWS],'R4 four windows differ.')
    log=(out/'unity.log').read_text(encoding='utf-8-sig',errors='replace')
    require(method in log and '[M9] DONE totalFrames=4 missing=0' in log and '[M9] FAILED' not in log
            and 'Property _LayerWeight already exists' not in log and not re.search(r'Shader error|error CS\d+',log),'R4 log failed.')
    baseline=material.slot_index(material.read_json(material.R2/material.MATERIAL_REPORT)['mats'])
    slots,_=material.check_contract(material.read_json(material.ATLAS),baseline,
        (material.SHADERS/'GakumasActorDefaultSpec.shader').read_text(encoding='utf-8'),
        (material.SHADERS/'GakumasEyeIris.shader').read_text(encoding='utf-8'))
    mats=r3.read(out/'m2-material-report.json');material.check_runtime_report(mats,'fixed',slots,baseline)
    by_id={row['diagnosticSlot']:row for row in mats['mats']}
    r3_receipt=Path(payload['r3ReceiptPath']);base.verified_hash(r3_receipt,payload['r3ReceiptSha256'])
    old_run=r3.read(r3_receipt)['renderRuns']['fixed'];old_out=Path(old_run['outputDirectory'])
    base.verified_hash(old_out/'m2-material-report.json',old_run['materialReportSha256'])
    old_mats={row['diagnosticSlot']:row for row in r3.read(old_out/'m2-material-report.json')['mats']}
    frames={};objects={};old_objects={}
    for f in base.FRAMES:
        capture=out/'diagnostics'/f'f{f:04d}'/'capture.json';image=out/'frames'/f'frame-{f:04d}.png'
        base.verified_hash(capture,run['frameDiagnosticsSha256'][str(f)]);base.verified_hash(image,run['frameSha256'][str(f)])
        require(all(lo<=p.stat().st_mtime<=hi for p in (capture,image)),'Out-of-run saved frame.')
        doc=r3.read(capture);require(doc['revision']=='task004-r4','Wrong capture revision.')
        r3.verify_controls(doc['controls'],f)
        start=log.find(f'[M9] render window mod2v2r4_{f} [{f},{f+1})')
        require(start>=0,'Missing saved window.')
        block=log[start:];end=re.search(r'\[M9\] (?:render window |total frames rendered|DONE)',block[1:])
        if end:block=block[:end.start()+1]
        require(re.search(r'\[Task004 R4\] arm=fixed frame='+str(f)+r'(?:\s|$)',block),'R4 saved marker missing.')
        require('[M2] actor lighting f'+str(f)+' '+doc['controls']['actorLights'] in block,'Saved CPU lighting differs.')
        extras=('post-rt-after-export',)+(('gray-post-rt-after-export',) if f in numeric.CLOSE else ())
        saved=numeric.SavedFrame(out,'fixed',f,by_id,expected_schema='task004-r4-saved-frame/1',extra_readbacks=extras)
        validation=saved.validate()
        exported=dict(production=validate_export(saved,'productionExport','post-rt'))
        if f in numeric.CLOSE:exported['gray']=validate_export(saved,'grayExport','gray-post-rt')
        require(validation['post']['finalRtToProductionPng']['additionalSrgbEncodes']==1,'R4 is not one sRGB encode.')
        old_capture=old_out/'diagnostics'/f'f{f:04d}'/'capture.json'
        base.verified_hash(old_capture,old_run['frameDiagnosticsSha256'][str(f)])
        old=numeric.SavedFrame(old_out,'fixed',f,old_mats);old.validate()
        require(old.doc['controls']==doc['controls'],'R3c/R4 shared controls drifted.')
        frames[str(f)]=dict(capture=validation,displayExport=exported,
            r4MinusR3ProductionLinkedReplay=production_linked_delta(old,saved))
        if payload.get('phase')=='volume':frames[str(f)]['actualPostProcessing']=verify_post_processing(saved)
        objects[f]=saved;old_objects[f]=old
    return root,out,frames,objects,old_objects

def main():
    report=dict(revision='task004-r4',status='BLOCKED_MISSING_REAL_RUN',visualSignoff=None,
                verifierSHA256=base.sha256(Path(__file__)),outputs={})
    try:
        payload=r3.read(RECEIPT)
        if payload.get('renderRun') is not None:report['status']='BLOCKED_INVALID_EVIDENCE'
        root,out,frames,objects,old=verify(payload)
        report.update(status='EXPORT_NUMERIC_CHECKS_PASSED',frames=frames,receiptSHA256=base.sha256(RECEIPT))
        reference,f02=base.f02_references();report['f02']=f02
        images={f:base.read_rgb(out/'frames'/f'frame-{f:04d}.png',base.SIZE) for f in base.FRAMES}
        pictures={f'compare_f{f}_task004_r4.png':base.detail_picture(f,reference[f],images[f]) for f in base.DETAILS}
        cell=(640,272)
        pictures['grid_4frames.png']=base.pair_rows([(f'f{f:04d} F02 / R4 formal sRGB',reference[f].resize(cell),images[f].resize(cell)) for f in base.FRAMES],cell[0])
        report['metrics']={str(f):base.image_metrics(f,reference[f],images[f]) for f in base.DETAILS}
        for name,picture in pictures.items():
            path=root/name;picture.save(path)
            report['outputs'][name]=dict(path=str(path),sha256=base.sha256(path))
        report['status']='EXPORT_CHECKS_PASSED_COMPARISONS_WRITTEN'
    except (ValueError,KeyError,TypeError,OSError,EOFError,zlib.error,IndexError) as error:report['error']=str(error)
    CHECK.write_text(json.dumps(report,ensure_ascii=False,indent=2,allow_nan=False)+'\n',encoding='utf-8')
    print(report['status'],CHECK)
    return 0 if report['status']=='EXPORT_CHECKS_PASSED_COMPARISONS_WRITTEN' else 2

if __name__=='__main__':raise SystemExit(main())
