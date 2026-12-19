"""R5 单变量真实 GPU 饱和度、色度和亮度证据核验。"""
import json,re,zlib
from pathlib import Path
import task004_r4_compare_frames as r4
import verify_task004_r4_post as post

base=r4.base;r3=r4.r3;numeric=r4.numeric;material=r4.material
ROOT=base.ROOT/'render-out/task004_actor_r5'
RECEIPT=base.SYNC/'TASK004-R5-RUN-RECEIPT.json'
CHECK=base.SYNC/'TASK004-R5-IMAGE-CHECK.json'
METHOD='Task004R3Diagnostics.RunR5'
REQUIRED=r4.REQUIRED|{'tools/task004_r5_run.py','tools/task004_r5_compare_frames.py','tools/verify_task004_r4_post.py',
    'project/Assets/Editor/Task004R4PostProcessEvidence.cs','project/Assets/Editor/Task004R4PostProcessEvidence.cs.meta'}
require=base.require

def verify(payload):
    require(payload['revision']=='task004-r5','Wrong R5 receipt.')
    root=Path(payload['outputRoot']).resolve();out=root/'fixed'
    require(root.parent==ROOT.resolve() and re.fullmatch(r'run-[A-Za-z0-9_-]+',root.name),'Dedicated new R5 output required.')
    inputs=payload['inputSha256'];external=payload['externalInputSha256']
    require(REQUIRED.issubset(inputs),'R5 input dependencies omitted.')
    require({p.relative_to(base.LIVE).as_posix() for p in (base.LIVE/'bundles').glob('*.unity3d')}.issubset(inputs),'Local Bundles omitted.')
    for name,sha in inputs.items():
        path=Path(name);require(not path.is_absolute() and '..' not in path.parts and '\\' not in name,'Canonical relative input required.')
        base.verified_hash(base.LIVE/path,sha)
    normalized={str(Path(k).resolve()):v for k,v in external.items()}
    spec=r3.read(base.LIVE/'manifest/task003-actor-camera-curves.json')['humanoid']
    require(normalized.get(str((base.LIVE/spec['aliasPath']).resolve()))==spec['aliasSha256'],'Native clip omitted.')
    require({str(Path(x['path']).resolve()) for x in r3.read(base.LIVE/'bundle-inputs.d-drive.json')['bundles']}.issubset(normalized),'Source Bundles omitted.')
    for name,sha in external.items():
        path=Path(name);require(path.is_absolute() and path.drive.upper()=='D:','D-drive external input required.');base.verified_hash(path,sha)
    old_path=Path(payload['r4ReceiptPath']);base.verified_hash(old_path,payload['r4ReceiptSha256']);old_receipt=r3.read(old_path)
    allowed={'project/Assets/Editor/Modules/M2_ActorMaterialModule.cs','project/Assets/Editor/Task004R3Diagnostics.cs',
             'project/Assets/Shaders/GakumasActorDefaultSpec.shader','tools/verify_task004_r4_post.py'}
    differences={k for k,v in old_receipt['inputSha256'].items() if inputs.get(k)!=v}
    require(differences.issubset(allowed),'Unexpected R4 frozen input changes: '+str(differences-allowed))
    run=payload['renderRun'];require(isinstance(run,dict) and run['revision']=='task004-r5' and run['arm']=='fixed','Real R5 run required.')
    require(run['queueExecuteMethod']==METHOD and type(run['queueExitCode']) is int and run['queueExitCode']==0,'Official R5 queue failed.')
    require(run['inputSha256']==inputs and run['externalInputSha256']==external and Path(run['outputDirectory']).resolve()==out,'Run inputs or output differ.')
    lo,hi=r3.run_interval(run)
    for key,name in [('manifestSha256','render-manifest.json'),('unityLogSha256','unity.log'),('materialReportSha256','m2-material-report.json')]:
        path=out/name;base.verified_hash(path,run[key]);require(lo<=path.stat().st_mtime<=hi,'Out-of-run artifact.')
    manifest=r3.read(out/'render-manifest.json')
    require(manifest['module']=='M9_LiveAll001Orchestrator' and Path(manifest['outDir']).resolve()==out
        and (manifest['renderWidth'],manifest['renderHeight'])==base.SIZE and manifest['fps']==30 and manifest['totalFramesRendered']==4
        and manifest['missingFrames']==[] and manifest['logs']==[] and manifest['allModulesInitialized'] and manifest['allModulesCleanedUp'],'R5 manifest failed.')
    require([(w['startFrame'],w['endFrameExclusive'],w['tag']) for w in manifest['windows']]==[(f,f+1,f'mod2v2r4_{f}') for f in base.WINDOWS],'Wrong R5 windows.')
    log=(out/'unity.log').read_text(encoding='utf-8-sig',errors='replace')
    require(METHOD in log and '[M9] DONE totalFrames=4 missing=0' in log and '[M9] FAILED' not in log
        and 'Property _LayerWeight already exists' not in log and not re.search(r'Shader error|error CS\d+',log),'R5 log failed.')
    baseline=material.slot_index(material.read_json(material.R2/material.MATERIAL_REPORT)['mats'])
    slots,_=material.check_contract(material.read_json(material.ATLAS),baseline,
        (material.SHADERS/'GakumasActorDefaultSpec.shader').read_text(encoding='utf-8'),(material.SHADERS/'GakumasEyeIris.shader').read_text(encoding='utf-8'))
    report=r3.read(out/'m2-material-report.json');material.check_runtime_report(report,'fixed',slots,baseline)
    mats={m['diagnosticSlot']:m for m in report['mats']}
    old_run=old_receipt['renderRun'];old_out=Path(old_run['outputDirectory'])
    base.verified_hash(old_out/'m2-material-report.json',old_run['materialReportSha256'])
    old_mats={m['diagnosticSlot']:m for m in r3.read(old_out/'m2-material-report.json')['mats']}
    source=r3.read(base.LIVE/'data/mod2_actor_post_4660.json')['frames']
    frames={};images={};old_images={}
    for f in base.FRAMES:
        cap=out/'diagnostics'/f'f{f:04d}'/'capture.json';image=out/'frames'/f'frame-{f:04d}.png'
        base.verified_hash(cap,run['frameDiagnosticsSha256'][str(f)]);base.verified_hash(image,run['frameSha256'][str(f)])
        require(all(lo<=p.stat().st_mtime<=hi for p in (cap,image)),'Out-of-run frame.')
        doc=r3.read(cap);require(doc['revision']=='task004-r5','Wrong R5 revision.');r3.verify_controls(doc['controls'],f)
        start=log.find(f'[M9] render window mod2v2r4_{f} [{f},{f+1})');require(start>=0,'Missing R5 saved window.')
        block=log[start:];end=re.search(r'\[M9\] (?:render window |total frames rendered|DONE)',block[1:])
        if end:block=block[:end.start()+1]
        require(re.search(r'\[Task004 R5\] arm=fixed frame='+str(f)+r'(?:\s|$)',block),'Missing R5 saved marker.')
        require('[M2] actor lighting f'+str(f)+' '+doc['controls']['actorLights'] in block,'Saved light controls differ.')
        extras=('post-rt-after-export','skin-saturation')+(('gray-post-rt-after-export',) if f in numeric.CLOSE else ())
        if payload.get('allFramesLitD') and f not in numeric.CLOSE:extras+=('lit-albedo','D')
        saved=numeric.SavedFrame(out,'fixed',f,mats,expected_schema='task004-r5-saved-frame/1',extra_readbacks=extras)
        valid=saved.validate();export=dict(production=r4.validate_export(saved,'productionExport','post-rt'))
        if f in numeric.CLOSE:export['gray']=r4.validate_export(saved,'grayExport','gray-post-rt')
        observed=saved.data('skin-saturation');ids=saved.data('id-depth-alpha-facing')[...,0];mask=ids>0
        raw=source[f]['params']['VLActorParameter']['skinSaturation'];expected=base.np.float32(1)+base.np.float32(raw)
        require(mask.any() and base.np.all(observed[mask,0]==expected) and base.np.all(observed[mask,1]==ids[mask]),'GPU skin constant or slot differs.')
        require(base.np.float32(doc['skinSaturationGlobal'])==expected,'CPU/GPU skin saturation differ.')
        keywords=saved.data('keyword-mask');require(base.np.all(observed[mask,2]==keywords[mask,1]),'GPU skin shader type differs.')
        if f in numeric.CLOSE:require(base.np.allclose(observed[mask,3],saved.data('shade')[mask,3],atol=1e-7,rtol=0),'Skin shade alpha differs.')
        actual_post=post.verify_saved_frame(saved,expected_schema='task004-r5-saved-frame/1')
        old_cap=old_out/'diagnostics'/f'f{f:04d}'/'capture.json';base.verified_hash(old_cap,old_run['frameDiagnosticsSha256'][str(f)])
        old_extras=('post-rt-after-export',)+(('gray-post-rt-after-export',) if f in numeric.CLOSE else ())
        old=numeric.SavedFrame(old_out,'fixed',f,old_mats,expected_schema='task004-r4-saved-frame/1',extra_readbacks=old_extras)
        old.validate();require(old.doc['controls']==doc['controls'],'Shared R4/R5 controls drift.')
        old_post=post.verify_saved_frame(old)
        require(old_post['ownerLutRawSha256']==actual_post['ownerLutRawSha256'],'Actual LUT content changed.')
        old_e=r3.read(Path(old_post['evidencePath']));new_e=r3.read(Path(actual_post['evidencePath']))
        require(old_e['volume']==new_e['volume'] and old_e['gradingMode']==new_e['gradingMode']
                and old_e['uber']==new_e['uber'] and old_e['builder']==new_e['builder'],'Actual post-processing parameters changed.')
        frames[str(f)]=dict(capture=valid,displayExport=export,actualPostProcessing=actual_post,
            gpuSkinSaturation=dict(sourceRaw=float(raw),expectedNativeFloat32=float(expected),cpuValue=doc['skinSaturationGlobal'],
                observedValue=float(observed[mask,0][0]),coveredPixels=int(mask.sum())),
            r5MinusR4ProductionLinkedReplay=r4.production_linked_delta(old,saved))
        if payload.get('allFramesLitD'):
            lit,diffuse=saved.data('lit-albedo'),saved.data('D')
            frames[str(f)]['allFrameGpuColor']=dict(coveredPixels=int(mask.sum()),
                litAlbedoMeanRGB=lit[mask,:3].mean(axis=0,dtype='float64').tolist(),
                diffuseMeanRGB=diffuse[mask,:3].mean(axis=0,dtype='float64').tolist(),
                scope='Actual diagnostic GPU litAlbedo/D in all four frames; far R4 has no corresponding archived channels.')
        images[f]=base.read_rgb(image,base.SIZE);old_images[f]=base.read_rgb(old.png,base.SIZE)
    return root,frames,images,old_images,differences

def main():
    receipt=dict(revision='task004-r5',status='BLOCKED_MISSING_REAL_RUN',visualSignoff=None,verifierSHA256=base.sha256(Path(__file__)),outputs={})
    try:
        payload=r3.read(RECEIPT)
        if payload.get('renderRun') is not None:receipt['status']='BLOCKED_INVALID_EVIDENCE'
        root,frames,images,old,differences=verify(payload)
        reference,f02=base.f02_references();receipt.update(frames=frames,r4InputChanges=sorted(differences),f02=f02,receiptSHA256=base.sha256(RECEIPT))
        pictures={f'compare_f{f}_task004_r5.png':base.detail_picture(f,reference[f],images[f]) for f in base.DETAILS}
        canvas=base.Image.new('RGB',(1960,1306),(14,16,22));draw=base.ImageDraw.Draw(canvas)
        draw.text((12,10),'F02 / R4 FORMAL sRGB / R5 FORMAL sRGB - single skin upload change; visual signoff OPEN',fill='white')
        for row,f in enumerate(base.FRAMES):
            for col,(label,img) in enumerate(zip(('F02 verified','R4 formal sRGB','R5 formal sRGB'),(reference[f],old[f],images[f]))):
                x=12+col*650;y=50+row*314;draw.text((x,y),f'f{f:04d} | {label}',fill='white');canvas.paste(img.resize((640,272),base.Image.Resampling.LANCZOS),(x,y+28))
        pictures['grid_f02_r4_r5.png']=canvas
        for name,img in pictures.items():
            path=root/name;img.save(path);receipt['outputs'][name]=dict(path=str(path),sha256=base.sha256(path))
        receipt['metrics']={str(f):base.image_metrics(f,reference[f],images[f]) for f in base.DETAILS}
        receipt['status']='GPU_SKIN_AND_SINGLE_VARIABLE_CHECKS_PASSED_COMPARISONS_WRITTEN'
    except (ValueError,KeyError,TypeError,OSError,EOFError,zlib.error,IndexError) as error:receipt['error']=str(error)
    CHECK.write_text(json.dumps(receipt,ensure_ascii=False,indent=2,allow_nan=False)+'\n',encoding='utf-8');print(receipt['status'],CHECK)
    return 0 if receipt['status'].startswith('GPU_SKIN_AND_') else 2

if __name__=='__main__':raise SystemExit(main())
