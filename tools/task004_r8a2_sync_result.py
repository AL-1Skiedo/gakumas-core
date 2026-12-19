"""独审后只封存和回写Issue；无C扫描，无GPU运行。"""
from pathlib import Path
import json,hashlib,subprocess,datetime
from task004_r8a2_guard import RUN,load,dump
ROOT=Path('D:/uma');SYNC=ROOT/'render-out/_codex_sync'
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def gh(*args):
    p=subprocess.run(['gh',*args],capture_output=True);assert p.returncode==0,p.stderr.decode('utf-8','replace');return p.stdout
def norm(x):return x.replace('\r\n','\n').rstrip()
def main():
    review=SYNC/'TASK004-R8a2-REVIEW.json';assert review.exists(),'等待本轮唯一Sol独审'
    voice=(ROOT/'HUMAN-VOICE.md').read_text(encoding='utf-8-sig');assert 'EMERGENCY_STOP: TRUE' not in voice
    evidence=load(SYNC/'TASK004-R8a2-EVIDENCE.json');evidence['independentReviewCount']=1;evidence['independentReview']=load(review);evidence['reviewSHA256']=sha(review)
    for q in evidence['inputEvidencePins']:assert sha(Path(q['path']))==q['sha256']
    inventory=[]
    for p in sorted(RUN.rglob('*')):
        if not p.is_file() or 'c-drive' in p.relative_to(RUN).parts:continue
        inventory.append({'path':str(p),'bytes':p.stat().st_size,'sha256':sha(p),'validity':'INCOMPLETE_NOT_GPU_TRUTH' if 'gpa-subcaptures' in p.parts else 'LOCAL_EVIDENCE'})
    dump(RUN/'artifact-inventory.json',{'files':inventory,'scope':'仅本轮D盘产物，不含已取消的C审计旧记录；子捕获残留无效'})
    evidence['artifactInventory']={'path':str(RUN/'artifact-inventory.json'),'sha256':sha(RUN/'artifact-inventory.json')};dump(SYNC/'TASK004-R8a2-EVIDENCE.json',evidence)
    report=SYNC/'CODEX-ASTRA-TASK004-R8a2-RESULT.md';assert len(report.read_text(encoding='utf-8').splitlines())<=100
    note='\n\n### 2026-12-11 · task004-r8a2-stopped\nR8a2停止：ON首f2375在Unity原生LUT格式检查失败，无PNG，Editor支线按卡停；GPA两次离线转换0xC0000005，演员VB/IB/贴图内容身份未闭合，停止4–7，不是C盘停机。F02统一n2662/PTS1075968重算四口径和六组ΔE，旧邻帧值已被替换。原Stream规定范围与367冻结SHA零漂移，批准补丁/14现行源不改，默认关闭。仅未对齐Live窗口发现program723/variant338含Chroma/HDR/3D/VL_DOWNSCALE，不能归给目标帧。Sol High本轮一次独审；原目标曝光/前HDR/灯SH等未得，不裁亮度主因。人类新规取消C扫描/审计报告/停机，只保D盘产物/TEMP路径。无生产修复/新采/DSH/删/push/二进制上传，Visual未签收。[R8a2结果](D:/uma/render-out/_codex_sync/CODEX-ASTRA-TASK004-R8a2-RESULT.md)\n'
    for n in ['DELIVERABLES-INDEX.md','PIPELINE-BOARD.md','PROJECT-CHRONICLE.md','REVERSE-ENGINEERING-COURSE-BUS.md']:
        p=ROOT/n;assert '### 2026-12-11 · task004-r8a2-stopped' not in p.read_text(encoding='utf-8-sig')
        with p.open('a',encoding='utf-8') as f:f.write(note)
    body='''R8a2 停止 + 原因：角色VB/IB和主要贴图内容身份未闭合。两次GPA离线子捕获转换均0xC0000005，无法形成有效GPU真值；按任务卡停止第4步及之后，不是证明角色身份不符。另Editor开启态闸门失败，该支线已停。Visual 1:1未签收，Issue #4保持OPEN。

1. ON首f2375在Feature.SetFrame（堆栈:85，谓词77/throw78）的SystemInfo.IsFormatSupported(B10G11R11_UFloatPack32, Sample)检查失败，NotSupportedException: Native 3D LUT format，Editor exit3、无可比PNG。日志无Shader/C#导入错，未到native渲染，不能验无内建后期。未再启动白名单外两帧，OFF已通过四帧未重跑。只建议R8b另批用原packed纹素精确展开float Texture3D验证格式/采样等价，当前不改生产。
2. f2100已统一回select n2662/PTS1075968，沿用同帧全脸梯度仿射。重新解limited/full x BT.601/BT.709并重算全部f2100 ROI与六行ΔE分解，limited601原图等于R7b选中phase/frame-06。旧R8a误取n2663的行明确已被替换，旧原件保留；F02正确色矩阵仍缺GPU同刻证据。统计为APPROX_TEMP，旧CPU/新WARP取自R7b，非本轮ON验收。
3. EXACT_ORIGINAL局部源证据：原线程扫描562 DXBC，KBuild0 e216cc222155...与当前安装globalgamemanagers.assets:119逐字相同；所查Present ordinal5012的PSSetShader记录字节偏移2128748566绑定eb02466c64e9...，直接匹配当前安装assets:112 program723/variant338（_CHROMATIC_ABERRATION、_HDR_GRADING、_3D_GRADING、VL_DOWNSCALE）。历史e3444f4e.../variant722、program1107也存在于创建记录，不能当该窗口实际程序。CS指针候选尚无完整API owning语义；所查窗口未对齐到f2100/f2375，不能据此换目标分支。
4. 首次SDK转换在OpenSharedHandle未识别日志后访问冲突；核实NVIDIA=Device1并加device-override1/请求enable-cross-gpu重试；override生效，但cross-gpu-patching DLL加载失败，跨GPU层未证实生效。复制API后出现NV12合成不支持告警，再同码崩溃。末条告警不是已证崩溃根因。保留D盘不完整子捕获，不当真值；FrameAnalyzer插件仅备未跑，不做第3次盲重放，不启动游戏/新采。
5. 原Stream78项清单/size/mtime及规定哈希零漂移，367冻结校验零漂移（115现行输入+1归档原件+251产物）；批准补丁和R8a14项现行源码/meta均不变，本轮16项源码/meta快照D盘保存，功能默认关闭。新改仅诊断入口/证据工具及D盘队列副本、报告/台账。
6. 原目标实际曝光乘数、Vignette/LogC、脸前HDR中位Y、CB/LUT/RT、Bloom/雾/演员灯SH/skin和时刻锚均未取得，索引逐项null；不得把本地0.4665164948/0.5当原值。A解码错误未证，B/C未裁定，D仅未对齐窗口程序局部差异，E缺角色身份/同刻/原字段。R8b先解决离线转换/可靠只读解析，再格式兼容单变量；身份和锚点闭合后取EV与前HDR决定亮度分歧，不手调曝光。
7. gpt-6.2-astra High主执行；gpt-6.2-sol High第8步一次独审复核停止与证据边界，详见REVIEW。人类最新永久规则最终已收口：不再发起C扫描/生成交付C-DRIVE-DIFF或因此停机，只保项目/渲染/GPA导出及TEMP/TMP在D盘。治理12:12生效后旧运行尾部扫描记录至12:14:25，不能声称该时点起全无既有扫描产物。该新规覆盖任务卡C审计交付项，故不新增该JSON；已有旧现场记录保留，不再分析/扩张。

交付D:/uma/render-out/_codex_sync/：
CODEX-ASTRA-TASK004-R8a2-RESULT.md（不超过100行）
TASK004-R8a2-EVIDENCE.json
TASK004-R8a2-GPA-TRUTH-INDEX.json
TASK004-R8a2-STREAM-INTEGRITY.json
TASK004-R8a2-REVIEW.md/json
TASK004-R8a2-SYNC-RECEIPT.json（回读后生成）
现场D:/uma/render-out/task004_actor_r8a2/run-20261211-120130；四份总台账已追加。无push/删除/DSH/生产修复/新游戏采集/二进制或原GPU字节上传。
'''
    body+='\nEVIDENCE SHA256 '+sha(SYNC/'TASK004-R8a2-EVIDENCE.json')+'\nRESULT SHA256 '+sha(report)+'\n'
    f=RUN/'issue-final-body.txt';f.write_text(body,encoding='utf-8');urlp=RUN/'issue-final-url.txt';assert not urlp.exists(),'避免重复发帖'
    url=gh('issue','comment','4','--repo','AL-1Skiedo/gakumas-reverse-core','--body-file',str(f)).decode().strip();urlp.write_text(url+'\n',encoding='utf-8')
    raw=gh('issue','view','4','--repo','AL-1Skiedo/gakumas-reverse-core','--json','state,comments,url');(RUN/'issue-final-readback.json').write_bytes(raw);j=json.loads(raw);observed=next(c for c in j['comments'] if c['url']==url);assert norm(observed['body'])==norm(body) and j['state']=='OPEN'
    names=['CODEX-ASTRA-TASK004-R8a2-RESULT.md']+['TASK004-R8a2-'+x+'.json' for x in ['EVIDENCE','GPA-TRUTH-INDEX','STREAM-INTEGRITY','REVIEW']]+['TASK004-R8a2-REVIEW.md']
    receipt={'schema':'task004-r8a2-sync-receipt/1','status':'R8a2停止_身份未闭合','taskComplete':False,'visualSignoff':False,'commentURL':url,'stateReadback':'OPEN','normalizedBodyMatches':True,'bodySHA256':hashlib.sha256(norm(body).encode()).hexdigest(),'artifacts':[{'path':str(SYNC/n),'sha256':sha(SYNC/n)} for n in names],'CDriveAudit':'CANCELLED_BY_LATEST_HUMAN_PERMANENT_RULE','models':['gpt-6.2-astra High','gpt-6.2-sol High'],'independentReviewCount':1,'preservationComparisons':367,'preservationMismatches':0,'sourceStreamFiles':78,'nativeON':'FORMAT_GUARD_FAILURE','outsideWhitelist':None,'identityPass':False,'alignment':None,'actualExposureGain':None,'UTC':datetime.datetime.now(datetime.timezone.utc).isoformat()}
    dump(SYNC/'TASK004-R8a2-SYNC-RECEIPT.json',receipt);print(json.dumps({'commentURL':url,'readback':True,'receiptSHA256':sha(SYNC/'TASK004-R8a2-SYNC-RECEIPT.json')},ensure_ascii=False))
if __name__=='__main__':main()
