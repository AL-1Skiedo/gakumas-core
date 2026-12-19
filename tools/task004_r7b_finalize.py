"""封存R7b工程闸门、未应用补丁与受限视觉指标。"""
from pathlib import Path
import hashlib,json,datetime,subprocess
ROOT=Path('D:/uma');LIVE=ROOT/'unity-live';SYNC=ROOT/'render-out/_codex_sync';OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b'
def load(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def main():
    start=load(OUT/'start.json');checks=[]
    def check(p,h,group):
        actual=sha(p);checks.append({'path':str(p),'group':group,'expected':h,'actual':actual,'match':actual==h})
    for rel,h in start['protected116'].items():check(LIVE/rel,h,'R5-116-inputs')
    old=load(SYNC/'TASK004-R5-FINAL-AUDIT.json')
    for p,row in old['outputInventory'].items():check(Path(p),row['sha256'],'R5-251-outputs')
    for rel,h in old['reportsSha256'].items():check(SYNC/rel,h,'R5-reports')
    for p,h in start['R7aInventory'].items():check(Path(p),h,'R7a-readonly-scene')
    for rel,h in start['R7Reports'].items():check(SYNC/rel,h,'R7-readonly-report')
    for p,row in load(SYNC/'TASK004-R7-EVIDENCE.json')['artifactInventory'].items():check(Path(p),row['sha256'],'R7-frozen-inventory')
    assert all(q['match'] for q in checks),'STOP_FROZEN_DRIFT'
    review=SYNC/'TASK004-R7b-REVIEW.md';assert review.exists(),'Await one independent review'
    baked=load(OUT/'bake.json');gates=load(OUT/'uber-gates.json');segments=load(OUT/'segments.json');registration=load(OUT/'registration.json');side=load(OUT/'side.json');compile=load(OUT/'patch-compile.json')
    assert len(gates)==4 and all(q['passed'] for q in gates.values())
    assert all(v['repeatIdentical'] for v in baked['frames'].values()) and baked['historicalInitialization']['matchingPackedTexels']==32766
    assert all(q['exit']==0 for q in compile)
    patch=SYNC/'TASK004-R7b-PATCH.diff';dry=subprocess.run(['git','--no-optional-locks','apply','--check',str(patch)],cwd=LIVE,capture_output=True,text=True);assert dry.returncode==0,dry.stderr
    record={'schema':'task004-r7b-evidence/1','status':'R7B_COMPLETE_PENDING_HUMAN_C','closedUTC':datetime.datetime.now(datetime.timezone.utc).isoformat(),'models':['gpt-6.2-astra High','gpt-6.2-sol High (one step6 review)'],'mainPath':baked,'uberGates':gates,'segments':segments,'F02Registration':registration,'sidePath':side,'sideBindings':load(OUT/'side-binding-crosscheck.json'),'phaseDecoderValidation':load(OUT/'phase-decoder-validation.json'),
    'patch':{'path':str(patch),'sha256':sha(patch),'applied':False,'gitApplyCheckExit':dry.returncode,'preconditions':load(OUT/'patch-preconditions.json'),'compile':compile,'scope':'Current-tree candidate only, explicit flag, four-frame hard whitelist, orchestrator RenderFrame/Warmup only, no shared M6/smoke changes. Whole stock post disabled for selected diagnostic frames; Bloom=0 and noDoF. Global texture state not changed.','runtime':'ShaderLab import, Texture3D Unity upload, UV/actual RT/feature scheduling not run; require controlled validation after approval','cleanCheckout':'Assets directory ignored by existing gitignore. Current diff depends on existing validated shader; explicitly include source before any future snapshot. No commit/push performed.'},
    'review':{'path':str(review),'sha256':sha(review),'count':1},'preservation':{'checks':checks,'comparisonCount':len(checks),'mismatches':[]},'authority':{'F02SameDrawBound':None,'givenCB_LUT':'EXACT_ORIGINAL original CS on WARP','CB_and_F02_pairing':'APPROX_TEMP','Bloom':'0 APPROX_TEMP; known R6 face Y uplift about .002-.004 if local bloom reenabled, not compensation','oldChain':'CPU re-evaluation of R5 local vignette/oneEV/ACES/actualLDR2D LUT on same input; noDoF/Bloom. f2100 closure quantified, not all frames actual GPU old path','newRT':'Actual isolated WARP RGBA32F MRT, not formal Unity camera capture','visualSignoff':None},'batchSpec':{'text':str(OUT/'DSH-BATCH-SPEC.md'),'contract':str(OUT/'DSH-BATCH-CB-CONTRACT.json'),'dispatched':False,'all4660Baked':False,'requires':'Float32 evaluator reproduces four CBs byte-exact, confirms mode and frame coverage before mass bake/expanding code whitelist'}}
    paths=set(p for p in OUT.rglob('*') if p.is_file())
    paths.update(p for p in (LIVE/'tools').glob('task004_r7b_*') if p.is_file())
    paths.update(p for p in (LIVE/'project/Assets/R7bNativeGrading').iterdir() if p.is_file())
    paths.update([patch,review])
    record['artifactInventory']={str(p):{'sha256':sha(p),'bytes':p.stat().st_size} for p in sorted(paths)}
    ep=SYNC/'TASK004-R7b-EVIDENCE.json';assert not ep.exists();ep.write_text(json.dumps(record,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    lines=['# TASK004-R7b · 原程序LUT＋原生Uber隔离验证','',
      '**R7b完成，待人类一次性批准C。生产未合入，Visual 1:1未签收。**',
      'LUT=EXACT_ORIGINAL原程序对给定CB的WARP输出；CB/P16映射/F02配准=APPROX_TEMP。不是F02原同帧GPU真值。','',
      '| 闸门 | 实测 | 结论 |','|---|---|---|',
      '| 4个448B CB原KBuild0各跑两次 | 每份32³/DXGI26逐字相同，按CB SHA命名 | PASS |',
      '| f2100与R7参考；历史初始化 | bit-identical；32,766/32,768（调度前内容） | PASS |',
      '| 原Uber vs重建，4帧各2,785,280个RGBA float | 全部逐字相同；一次sRGB全图max0码 | PASS |',
      '| 新分段有限性／EV | 全部有限；EV段=暗角后×gain，max差0 | PASS |',
      f'| 冻结保全 | 116输入/251产物、R7a及旧收据；{len(checks)}次SHA比较零漂移 | PASS |',
      '| 补丁静态验证 | 两程序集Roslyn exit0；当前树apply --check exit0；未应用 | PASS |',
      '| 独审 | Sol High一次；详TASK004-R7b-REVIEW.md，运行边界继续待验 | 工程审查 |','',
      '分段单元为 **Y[x,y色度]**，箭头为旧→新。旧链同HDR CPU重放ACES/实读2D LUT；新链实际WARP MRT。均Bloom=0/无DoF，RT指隔离目标，未跑正式Editor相机。',
      '| 帧/槽/点数 | 后期前 | Vignette后 旧→新 | EV后 旧→新 | LUT/RT 旧→新 |',
      '|---|---|---|---|---|']
    def yc(q):
        if q is None:return '—'
        xy=q['meanXYZ_xy'];return f"{q['meanLinearY']:.4f}[{xy[0]:.3f},{xy[1]:.3f}]" if xy else f"{q['meanLinearY']:.4f}"
    for f,v in segments.items():
        for slot,r in v['slots'].items():
            old,new=r['old'],r['new'];lines.append(f"| {f}/{slot}/{r['pixelCount']} | {yc(new['beforePost'])} | {yc(old['afterVignette'])}→{yc(new['afterVignette'])} | {yc(old['afterEV'])}→{yc(new['afterEV'])} | {yc(old['formalRT'])}→{yc(new['formalRT'])} |")
    lines+=['','LogC为**坐标域，非亮度**。以下逐RGB为P5/P50/P95；索引为floor(clamp(LogC,0,1)×31)的RGB范围。旧链无LogC；其ACES输出直接索引二维LDR表。','| 帧/槽 | RGB P5 / P50 / P95 | 格点min→max；[0,1]外比例 |','|---|---|---|']
    for f,v in segments.items():
        for slot,r in v['slots'].items():
            q=r['LogC'];p=q['P5_P50_P95_perRGB'];idx=q['gridFloorMinMax'];fmt=lambda x:','.join(f'{a:.3f}' for a in x)
            lines.append(f"| {f}/{slot} | {' / '.join(fmt(x) for x in p) if p else '—'} | {idx}; {q['outside01Ratio']} |")
    lines+=['','全脸时间＋空间配准ΔE2000（P50/P90），APPROX_TEMP，同一全脸仿射用于新旧；非Eyes平移或色差最优化。','| 帧/槽 | 旧 | 新 |','|---|---|---|']
    for f,v in registration.items():
        for slot,r in v['slots'].items():lines.append(f"| {f}/{slot} | {r['oldP50P90'][0]:.2f}/{r['oldP50P90'][1]:.2f} | {r['newP50P90'][0]:.2f}/{r['newP50P90'][1]:.2f} |")
    lines += [
      'f2100/f2375相位选择+50/−16.67ms，ECC=.625/.275，面部边缘中位残差=.955/2.865px；f2375对应偏弱，不能作像素签收。新解码主帧与冻结F02逐像素0码差。',
      '远景f15/f555各脸槽只有1–7个点，表值仅诊断，不能据此作视觉结论。各段RGB、xy、LogC格点分位及完整掩码口径见EVIDENCE.json。',
      'Bloom=0为APPROX_TEMP；R6所测本地脸Y增益约+.002～.004，本轮未加回补偿。原VLBloom/雾/DoF位置仍待后续。',
      f"副路径：原/候选均只声明u0，无曲线SRV/sampler；误差图已出。对照公开HDRP17.0.4，仅重写HSV段一次，结果{side.get('equalRatio',0)*100:.4f}%、maxULP={side.get('maxULP')}，未过即关闭，不阻塞主路径。",
      '公开蓝本与文件SHA：新现场public-hdrp17/provenance.json；[Unity Graphics HDRP17.0.x KBuild](https://github.com/Unity-Technologies/Graphics/blob/6000.0/staging/Packages/com.unity.render-pipelines.high-definition/Runtime/PostProcessing/Shaders/LutBuilder3D.compute)。',
      'C补丁未应用：仅新增Feature并接入orchestrator RenderFrame/Warmup；M6与smoke不改。默认关闭、硬锁四帧、按CB SHA读Texture3D、私有材质绑定、不叠URP后期。',
      'C候选选中帧跳过整个内建后期，因此明确Bloom=0/无DoF；不能当仅Tone/LUT替换后已保留全部空间算子。ShaderLab导入、实际UV/RT/调度须批准后受控验证。',
      'diff面向现地，已存在shader依赖SHA见patch-preconditions.json；Assets被既有gitignore忽略，未来快照须显式纳入源码。未提交/push/上传二进制。',
      '全帧只交DSH-BATCH-SPEC.md及CB-CONTRACT.json，未烘焙4660、未派发DSH；先复现四CB与源mode覆盖，另批扩四帧白名单。',
      '报告≤80行；完整机器证据/参数/哈希：TASK004-R7b-EVIDENCE.json；补丁：TASK004-R7b-PATCH.diff；新现场：run-20261211-r7b。',
      '下一步只待人类批准C后受控接入/验证；F02画面仍明显不同，不宣称暗差已全消或Visual 1:1通过。']
    assert len(lines)<=80,len(lines)
    rp=SYNC/'CODEX-ASTRA-TASK004-R7b-RESULT.md';assert not rp.exists();rp.write_text('\n'.join(lines)+'\n',encoding='utf-8')
    print(json.dumps({'status':record['status'],'hashComparisons':len(checks),'mismatches':0,'reportLines':len(lines),'evidenceSHA256':sha(ep),'reportSHA256':sha(rp),'patchSHA256':sha(patch)},ensure_ascii=False))
if __name__=='__main__':main()
