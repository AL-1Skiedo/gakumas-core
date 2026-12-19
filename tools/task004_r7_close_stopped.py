"""封存 R7 数值闸门失败现场；只读已冻结文件，不继续移植或渲染。"""
from pathlib import Path
import json, hashlib, datetime, difflib
import numpy as np

ROOT=Path('D:/uma/unity-live')
SYNC=Path('D:/uma/render-out/_codex_sync')
OUT=Path('D:/uma/render-out/task004_actor_r7/run-20261211-r7a')
SOURCE=SYNC/'R6-post-source'
ASSETS=ROOT/'project/Assets/R7NativeGrading'
def load(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
start=load(OUT/'start.json')
checks=[]
def check(p,h,group):
    actual=sha(p); checks.append({'group':group,'path':str(p),'expected':h,'actual':actual,'match':actual==h})
for rel,h in start['protectedInputSha256'].items():check(ROOT/rel,h,'116-R5-local-inputs')
for rel,h in start['historicalReceiptSHA256'].items():check(SYNC/rel,h,'historical-receipt-at-start')
r5=load(SYNC/'TASK004-R5-FINAL-AUDIT.json')
for rel,h in r5['reportsSha256'].items():check(SYNC/rel,h,'R5-frozen-report')
for path,v in r5['outputInventory'].items():check(Path(path),v['sha256'],'R5-frozen-251-run-files')
assert all(c['match'] for c in checks),'Input drift: preserve and report'
reference=np.fromfile(OUT/'cs-ref-first.r11g11b10',dtype='<u4')
attempts=[]
for name in ['cs-new-first.r11g11b10','cs-new-v2.r11g11b10']:
    candidate=np.fromfile(OUT/name,dtype='<u4');assert reference.size==candidate.size==32768
    channels=[]
    for label,shift,bits,mant in [('R',0,11,6),('G',11,11,6),('B',22,10,5)]:
        a=(reference>>shift)&((1<<bits)-1);b=(candidate>>shift)&((1<<bits)-1)
        delta=abs(a.astype(np.int32)-b.astype(np.int32))
        channels.append({'channel':label,'maxPackedChannelULP':int(delta.max()),'over1ULP':int((delta>1).sum()),'nonfiniteCandidate':int(((b>>mant)==31).sum()),'nonfiniteReference':int(((a>>mant)==31).sum())})
    ratio=float((reference==candidate).mean())
    attempts.append({'file':name,'packedTexelCount':32768,'equalTexelCount':int((reference==candidate).sum()),'bitEqualTexelRatio':ratio,'channels':channels,'gate':ratio>=.999 and all(v['maxPackedChannelULP']<=1 for v in channels)})
assert not attempts[-1]['gate']
paths=[ASSETS/'GakumasNativeGrading.compute',ASSETS/'GakumasNativeGrading.shader',ROOT/'tools/task004_r7_translate.py']
patch='''# TASK004-R7 STOPPED_NUMERIC_GATE_UNEXPLAINED
# 未应用。仅当前失败候选源码供审查，不是可合入的生产接入补丁。
# 无 M6 / 生产相机 / URP 后期入口修改；禁止把本 diff 当 C 阶段已完成。
'''
for p in paths:
    rel=p.relative_to(ROOT).as_posix()
    patch+=''.join(difflib.unified_diff([],p.read_text(encoding='utf-8').splitlines(keepends=True),fromfile='/dev/null',tofile='b/'+rel))
patch_path=SYNC/'TASK004-R7-PATCH.diff';assert not patch_path.exists();patch_path.write_text(patch,encoding='utf-8')
sources=[SOURCE/'KBuild-0-0.dxbc',SOURCE/'KBuild-0-0.asm',SOURCE/'historical-UberPS.dxbc',SOURCE/'historical-UberPS.asm',SOURCE/'conditional-f2100-k0.cb',SOURCE/'replay-packed.exe',SOURCE/'replay-packed.cpp',SYNC/'TASK004-R6-POST-AUDIT.json']
evidence={'schema':'task004-r7-evidence/1','status':'STOPPED_NUMERIC_GATE_UNEXPLAINED','closedUTC':datetime.datetime.now(datetime.timezone.utc).isoformat(),'outputRoot':str(OUT),
 'scope':'Isolated generated HLSL and offline original/rebuilt CS on D3D11 WARP only. No Unity/game, production changes, compensation, binary upload, deletion or push.',
 'A':load(OUT/'A-bounded-search.json'),
 'sourceContract':{'originalSourceStatus':'EXACT_ORIGINAL limited to archived DXBC/resources, not F02 active branch','rebuiltSourceStatus':'APPROX_TEMP_UNVERIFIED_FAILED_GATE','lutKernel':0,'lutFormat':'DXGI_FORMAT_R11G11B10_FLOAT','size':[32,32,32],'groups':[8,8,8],'sourceHashes':{str(p):sha(p) for p in sources}},
 'executed':{'frame':2100,'reference':'Original KBuild0 DXBC on WARP, frozen R5b builder-derived 448B CB. LUT construction does not sample scene HDR.','rebuilt':'FXC compiled exact-token source candidate on WARP; final candidate rebuilt-cs-v2.dxbc','computeAttempts':attempts,'pixelShader':'FXC compiled only; not drawn or compared','referenceHDRConsumedByUber':False},
 'identifiedFirstBug':'DXBC iadd negates the interpreted integer register; first translator negated float then reinterpreted bits. Repaired in v2. This is not sufficient to pass.',
 'remainingCause':'NOT_ESTABLISHED. No further translation/parameter adjustments after failed v2 preflight. Candidate must not be used for lighting/color conclusions.',
 'gates':{'packedEqualFractionRequired':.999,'remainingChannelULPMaxRequired':1,'LUT':'FAIL','finalSRGBMaxCodeError':None,'finalSRGBGate':'NOT_RUN_STOPPED','nanInfFinalPackedLut':'PASS_FINITE_ONLY; this does not validate shader intermediates or Uber','duplicateExposure':'NOT_EXECUTED_NOT_VERIFIED','highlights':'NOT_EXECUTED_NOT_VERIFIED','inputPreservation':'PASS','productionIntegration':'NOT_GENERATED_BLOCKED'},
 'segmentedFaces':{str(f):{str(slot):{stage:None for stage in ['beforePost_Y_chroma','afterVignette_Y_chroma','afterEV_Y_chroma','LogC_coordinates','LUT_Y_chroma','formalRT_Y_chroma']} for slot in [7,10,13]} for f in [2100,2375,15,555]},
 'F02DeltaE':{str(f):{'phase':None,'wholeFaceRegistration':None,'slot7_P50_P90':None,'slot10_P50_P90':None,'slot13_P50_P90':None,'reason':'Stopped at first LUT gate before candidate Uber/F02 alignment; no fabricated metrics.'} for f in [2100,2375]},
 'bloom':'APPROX_TEMP placeholder planned, not executed; R5b capture has no separately saved Bloom input texture. Exact original VLBloom remains R8.',
 'C':{'patch':str(patch_path),'patchSHA256':sha(patch_path),'applied':False,'containsProductionIntegration':False,'purpose':'Review failed isolated candidate only; production one-click integration withheld under explicit stop condition'},
 'review':{'modelRequested':'gpt-6.2-sol High at step6 once','invoked':False,'reason':'Stopped at step3 initial LUT gate; did not reach step6. No substitute success signoff.'},
 'protectedInputs':{'localInputCount':116,'R5RunFileCount':251,'hashComparisons':len(checks),'mismatches':[v for v in checks if not v['match']],'checks':checks},
 'modelsActuallyUsed':['gpt-6.2-astra High'], 'visualSignoff':None,'next':'Escalate failed reference/rebuilt pair and exact-token translator to architecture advisor. No production or parameter compensation.'}
inventory=set(p for p in OUT.iterdir() if p.is_file())|set(paths)|{Path(__file__)}
evidence['artifactInventory']={str(p):{'sha256':sha(p),'bytes':p.stat().st_size} for p in sorted(inventory)}
ep=SYNC/'TASK004-R7-EVIDENCE.json';assert not ep.exists();ep.write_text(json.dumps(evidence,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
report='''# TASK004-R7 · 停止回执

**状态：STOPPED_NUMERIC_GATE_UNEXPLAINED。首个LUT闸门失败，按任务卡停止；不能写“R7隔离验证完成”。**
模型实际为gpt-6.2-astra High。未抵达第6步，未调用gpt-6.2-sol独审。

1. A已限界查既有索引：F02 f2100/f2375的kernel/PS、448B CB、Uber CB、调度后LUT和HDR仍缺；未新采游戏。
2. 新建项目自有compute/shader，原DXBC立即数按原token读取，保留汇编行对应关系。只做FXC离线编译和D3D11 WARP；未启动Editor。
3. 先在f2100原448B参数上比原KBuild0与重建，32³、原R11G11B10格式；尚未将HDR输入交给Uber执行。

| 闸门 | 要求 | 修正后实测 | 状态 |
|---|---|---|---|
| packed texel bit-equal | ≥99.9% | 4,517/32,768 = 13.7848% | FAIL |
| 其余通道编码步 | ≤1 ULP | R/G/B最大1,598/1,576/797 | FAIL |
| 最终LUT NaN/Inf | 0 | 两候选与参考均0；不涵盖中间寄存器 | 有限性通过 |
| Uber一次sRGB对参考 | max≤1码 | 未执行 | STOPPED |
| 116份R5冻结输入/历史收据 | SHA不变 | 全部匹配 | PASS |
| R5正式251个产物 | SHA不变 | 全部匹配 | PASS |

首次预检一致率0。已定位DXBC `iadd -r1` 的整数取负语义被误译成浮点取负，修正后仍有大幅误差。
剩余原因尚未建立一手证据；没有继续第三轮推断、调曝光/参数或放宽门槛。失败版本、原参考和第二候选全部保留。

| 槽7/10/13分段表 | 旧ACES/2D LDR | 新原生候选 |
|---|---|---|
| 后期前→Vignette→EV→LogC→LUT→正式RT的Y/色度 | 本轮未重算；旧R5不改 | 未执行，全部null |

LogC是查表坐标域，后续应报告其坐标统计并区别线性Y，不能当物理亮度。
f2100/f2375全脸相位+空间配准及各槽ΔE2000 P50/P90均null：闸门前停止，不用Eyes平移或旧结果代填。
f2375/f15/f555亦未进入运行，不能宣称四帧回归通过。

Bloom占位尚未执行；冻结R5b未单存Bloom纹理，后续须明确其本地输入来源，标APPROX_TEMP。
`EXACT_ORIGINAL`只限原CS/PS和归档合同；当前新源码为APPROX_TEMP且数值失败，不得用于生产或视觉归因。

`TASK004-R7-PATCH.diff`未应用，只含失败候选compute/shader和生成器的可审查源码差异；**不含M6/实际入口接入，不能一键合入生产**。
第6步的生产整合补丁与Sol独审均未进行，原因是第3步明确停止条件触发，不伪装成已完成C准备。
M6/生产相机保持R5；M2、烘焙、人物Shader、灯/SH、R4导出及PackageCache未改。无删除/push/二进制提交或上传。

现场：D:/uma/render-out/task004_actor_r7/run-20261211-r7a。
证据：TASK004-R7-EVIDENCE.json；生产状态：未修改；Visual 1:1：未签收。
下一步：请架构顾问基于保存的原CS/448B CB/重建DXBC/逐token映射裁决；本轮不继续猜测式移植或补偿。
'''
rp=SYNC/'CODEX-ASTRA-TASK004-R7-RESULT.md';assert not rp.exists();assert len(report.splitlines())<=120
rp.write_text(report,encoding='utf-8')
print(json.dumps({'status':evidence['status'],'comparisons':len(checks),'mismatches':len(evidence['protectedInputs']['mismatches']),'resultLines':len(report.splitlines()),'evidenceSHA256':sha(ep),'patchSHA256':sha(patch_path),'reportSHA256':sha(rp)},ensure_ascii=False))

if __name__=='__main__': pass
