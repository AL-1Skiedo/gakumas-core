"""封存R8a2停止现场；不启动Editor/GPA，不扫描C盘。"""
from pathlib import Path
import hashlib,json,shutil
from task004_r8a2_guard import RUN,load,dump
SYNC=Path('D:/uma/render-out/_codex_sync');LIVE=Path('D:/uma/unity-live')
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def main():
    phase=load(RUN/'F02-phase-corrected.json');post=load(RUN/'post-content-identity.json');gate=load(RUN/'editor-gate.json');frozen=load(RUN/'stop-final-frozen.json')
    assert len(frozen['checks'])==367 and not frozen['mismatches']
    source=[]
    prior=load(SYNC/'TASK004-R8a-SOURCE-SNAPSHOT.json')
    for row in prior['rows']:
        p=LIVE/row['path'];h=sha(p);assert h==row['sha256'];dest=RUN/'source-snapshot'/row['path'];dest.parent.mkdir(parents=True,exist_ok=True);shutil.copyfile(p,dest);source.append({'path':str(p),'snapshot':str(dest),'sha256':h})
    for rel in ['project/Assets/Editor/Task004R8a2ControlledEntry.cs','project/Assets/Editor/Task004R8a2ControlledEntry.cs.meta']:
        p=LIVE/rel;dest=RUN/'source-snapshot'/rel;dest.parent.mkdir(parents=True,exist_ok=True);shutil.copyfile(p,dest);source.append({'path':str(p),'snapshot':str(dest),'sha256':sha(p)})
    dump(RUN/'source-at-stop.json',{'frozenR8aCurrentSourcesCompared':14,'allMatch':True,'rows':source})
    stream=load(RUN/'stream-integrity.json');stream['finalStatus']='MATCH_78_FILES_REQUIRED_HASH_RANGES_NO_SOURCE_ADDITIONS';dump(SYNC/'TASK004-R8a2-STREAM-INTEGRITY.json',stream)
    truth={
        'schema':'task004-r8a2-gpa-truth-index/1','status':'STOP_IDENTITY_NOT_CLOSED_AFTER_TWO_CONVERSION_FAILURES',
        'stream':stream['source'],'identity':post,
        'originalProgramContentIndex':str(RUN/'stream-program-content.json'),
        'knownWindow':{'presentOrdinal1Based':5012,'notAlignedToTimelineTarget':True,'PSSetShaderRecordOffset':2128748566,'PS':post['PS'],'CS':post['CS'],'streamRecordOffsetsAreNotGPAEventIds':True,'actualDrawAndDispatch':None},
        'conversionAttempts':[{'tag':t,'exitCode':load(RUN/f'c-drive/{t}-diff.json')['exitCode'],'outputValidity':'INCOMPLETE_NOT_GPU_TRUTH' if 'nvidia' in t else 'NO_VALID_OUTPUT'} for t in ['identity-subcapture','identity-subcapture-nvidia']],
        'actorVB_IB_TextureHashes':None,'venueMeshTextureHashes':None,'identityPass':False,'identityMismatchProven':False,
        'alignment':{'cameraCuts':None,'headWorldTransform':None,'hipsWorldTransform':None,'ViewAnchor':None,'streamTargets':None,'residualFrames':None},
        'targets':{str(f):{'StreamFrame':None,'minus1':None,'plus1':None,'eventIds':None,'resourceIds':None,'RTSizeOrientation':None,'computeCB448':None,'postDispatchLUT':None,'UberCB':None,'actualExposureGain':None,'Vignette':None,'LogCParams':None,'UberSRVs':None,'UberRT':None,'VLBloom':None,'fog':None,'actorDrawsSlots7_10_13':None,'cameraCB':None,'WARPvsCapture':None} for f in [2100,2375]},
        'scope':'身份a仅局部后期字节/PS setter证据，b未闭合；按卡停止4–7实测，不伪造目标帧/事件/资源ID。'
    }
    dump(SYNC/'TASK004-R8a2-GPA-TRUTH-INDEX.json',truth)
    lines=[
        '# TASK004-R8a2 结果（2026-12-11）',
        '**R8a2 停止：角色内容身份未闭合。** Editor开启态格式闸门失败；GPA两次转换均访问冲突。不是C盘停机，也未证明Stream身份不符。Visual 1:1未签收，Issue #4 OPEN。',
        '模型：gpt-6.2-astra High执行；第8步一次gpt-6.2-sol High独审，结论见TASK004-R8a2-REVIEW.md/json。',
        '现场：D:/uma/render-out/task004_actor_r8a2/run-20261211-120130；下述局部证据不代表整轮通过。',
        '',
        '## 开启态闸门与保护',
        '| 项目 | 实测 |', '|---|---|',
        '| 沿用OFF | R8a四PNG逐字等于R5，本轮未重跑。 |',
        '| ON四帧 | Editor exit3；首个f2375在SetFrame堆栈:85（谓词77/throw78）抛NotSupportedException: Native 3D LUT format，尚无可比PNG；不是sRGB max0或通过。 |',
        '| 触发条件 | SystemInfo.IsFormatSupported(B10G11R11_UFloatPack32, Sample)返回不支持；日志Renderer=NVIDIA RTX4060 Laptop、D3D11。仅证Unity检查失败，未证明硬件物理能力不足。 |',
        '| 导入/内建后期 | 日志未发现Shader error或error CS；未到实际native渲染，不能验无内建后期叠加。 |',
        '| 白名单外两帧 | 按“不过闸则该支线停止”未再启动；ON/OFF回退未验证。若选中native帧为Bloom=0/无DoF诊断态。 |',
        '| 冻结/源码 | 115现行输入+1归档R5源原件+251产物=367次最终SHA全匹配；R8a现行14源码/meta全匹配，另存本轮16项快照；批准补丁默认关闭，不改生产。 |',
        '| Stream/游戏 | 原78文件清单/size/mtime及76小文件全SHA、2大文件首尾各64MiB全部匹配，游戏文件元数据前后零变化；不宣称大文件中段全SHA。 |',
        '| 路径新规 | 人类最新永久零C审计已收口：不再发起扫描/出C-DRIVE-DIFF或据此停机；治理12:12后仍有旧运行尾部记录至12:14:25，不能称该时间点后全无旧扫描产物。项目/渲染/GPA导出/TEMP/TMP仍D。 |',
        '',
        'GiCache使用Unity2022.3文档化-giCustomCacheLocation指本轮D/gi-cache；只改本轮诊断入口和D盘队列副本，未改冻结队列或全局偏好。',
        '',
        '## F02 f2100相位修正（APPROX_TEMP）',
        '单一phaseForROI：select n=2662，PTS1075968，timebase1/15360；选择依据为R7b已选全脸梯度仿射所对应原帧。重新解四口径并重算全部f2100行，limited601原图与R7b选中phase/frame-06逐像素相同。',
        '旧R8a n2663套n2662仿射的四口径和分解行明确“已被替换”，原分析及更正原件不改；新phaseForROI.json/F02-phase-corrected.json为本轮口径。',
        '| 解码 | 槽7 L*/C* | 槽10 L*/C* | 槽13 L*/C* |', '|---|---:|---:|---:|',
    ]
    for mode,slots in phase['modes'].items():lines.append('| '+mode+' | '+' | '.join(f"{slots[str(s)]['medianLab'][0]:.2f}/{slots[str(s)]['medianC']:.2f}" for s in [7,10,13])+' |')
    lines += ['| 槽 | 链 | ΔL* | ΔC* | 有符号ΔH* | ΔE00 P50/P90 |','|---|---|---:|---:|---:|---:|']
    for slot,chains in phase['decomposition'].items():
        for chain,x in chains.items():
            a,b=x['deltaE2000P50P90'];lines.append(f"| {slot} | {'旧' if chain=='old' else '新'} | {x['deltaLstar']:+.2f} | {x['deltaCstar']:+.2f} | {x['deltaHstarSigned']:+.2f} | {a:.2f}/{b:.2f} |")
    lines += [
        '以上旧=R7b CPU ACES/2D-LDR，新=R7b WARP None/3D；非本轮Unity ON输出。符号本地−参考；ΔC*/ΔH*按中位Lab计算，表中色度C*为逐像素C*中位数；两者定义不混同。',
        'f2375沿用已核定n3012/PTS1215744及ROI中位锚点统计，不作弱配准像素对应。F02缺range/matrix/transfer/primaries标签；limited601仅复现冻结约定，无GPU同刻真值故A仍未裁定。',
        '',
        '## 身份与转换实证',
        'EXACT_ORIGINAL：只读扫描原线程562个有效DXBC；安装globalgamemanagers.assets:119的KBuild0（5024B）与Stream e216cc222155…逐字相同。窗口5011/5012/5013存在第二QWORD等于其创建句柄的记录；API owning语义未完全解码，不冒称已验Dispatch。',
        'EXACT_ORIGINAL局部：Present序号5012的PSSetShader记录字节偏移2128748566绑定eb02466c64e9…；直接核当前安装assets:112的对象SHA与program723字节，匹配variant338及_CHROMATIC_ABERRATION/_HDR_GRADING/_3D_GRADING/VL_DOWNSCALE。',
        'R7b历史e3444f4eee61…/variant722、program1107也存在于Stream创建记录，但不是该窗口确认的PS setter；不得将创建当实际消费。所查5012只因已有Live缩略图作身份窗口，不是f2100/f2375时刻映射。',
        '首次子捕获[5011..5013]在OpenSharedHandle未识别日志后以0xC0000005退出，无有效输出；核实设备1=NVIDIA后用--device-override1及请求--enable-cross-gpu再试；override生效，但日志报cross-gpu-patching DLL无法加载，不能称跨GPU层生效。复制API后出现NV12合成不支持告警，再以同码退出。末条告警不能单独证明崩溃根因。',
        '第二次残留D/gpa-subcaptures/identity-nvidia是未完成文件，不作有效capture；FrameAnalyzer插件仅备好未运行。无第三次重放、无新游戏采集。',
        '演员VB/IB/主要贴图内容哈希和场馆内容比对未取得，故至少a+b门槛未过。按卡停止4–7：切镜/Head/Hips/View锚、目标RT尺寸、目标±1 capture与WARP真值比对均未执行。',
        '',
        '## 曝光核对、真值diff与归因',
        '★原目标曝光乘数=null；原Vignette/LogC=null；没有把历史0.5或本地f2100=0.4665164948、f2375=0.5冒充本Stream目标实传值。原脸HDR中位Y=null，本地与源前/后期的ΔL*分摊未能裁定。',
        '目标448B CB/LUT/Uber CB/SRV/RT、VLBloom、雾、演员槽7/10/13全CB/SH/灯/skin、View/Proj和事件/资源ID均缺；GPA-TRUTH-INDEX逐项null。原程序/项目Uber对实际源GPU输出的逐字闸门未运行。',
        'A：F02解码错误未证。B：目标LUT CB/EV/调色字段未得。C：演员前级字段未得。D：仅证未对齐窗口有不同Uber程序/关键词，目标Bloom/雾/Vignette贡献未得。E：身份b、时刻锚、目标RT及所有实际字段缺失，不能裁定亮度主因。',
        '',
        '## R8b建议排序（候选，不实施）',
        '1. 先解决离线GPA转换兼容性或采用经验证的只读解析器以闭合角色内容身份；不再对同一崩溃盲跑第3次，不新采游戏。',
        '2. 独立单变量验证Unity LUT载入兼容：建议将原packed纹素精确展开为float Texture3D并证明数值/采样等价，再验ON/白名单外；属于待批生产修复，不在本轮改。',
        '3. 身份和三锚目标闭合后先取实际EV/Vignette/LogC与脸前HDR中位Y，再按最大分歧选择CB/演员/Bloom单变量；program723是否目标有效分支也须同刻证据，当前不得换分支或补曝光。',
        '完整性复核及本轮一次Sol审阅支持的边界见EVIDENCE/REVIEW；新增诊断入口与工具/快照留D，既有补丁/M2/M6/人物Shader/灯/SH/导出/PackageCache均未修改，无删/push/DSH/新采或二进制上传。',
    ]
    assert len(lines)<=100
    (SYNC/'CODEX-ASTRA-TASK004-R8a2-RESULT.md').write_text('\n'.join(lines)+'\n',encoding='utf-8')
    evidence={'schema':'task004-r8a2-evidence/1','status':'R8a2停止_身份未闭合_转换双次失败','run':str(RUN),'editorGate':gate,'frozen':frozen,'sourceSnapshot':source,'F02Phase':phase,'postPartialIdentity':post,'truthIndex':str(SYNC/'TASK004-R8a2-GPA-TRUTH-INDEX.json'),'actualExposureComparison':{'source':None,'localF2100':0.46651649475097656,'localF2375':0.5,'sourceFaceMedianY':None,'conclusion':None},'CDrivePolicy':'人类最新永久规则：审计取消，不生成新TASK004-R8a2-C-DRIVE-DIFF；旧原始记录仅留现场，不据此停机','unchangedProduction':True,'noFurtherGPUEditorOrGPARuns':True,'independentReviewCount':0,'reportLines':len(lines)}
    dump(SYNC/'TASK004-R8a2-EVIDENCE.json',evidence)
    print(json.dumps({'reportLines':len(lines),'preserved':367,'sourceSnapshots':len(source),'truth':'null target data, identity not closed'},ensure_ascii=False))
if __name__=='__main__':main()
