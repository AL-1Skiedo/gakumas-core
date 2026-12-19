"""封存 R8a 停止结果；不再调用 Editor/GPA，不修改生产代码。"""
from pathlib import Path
import json, hashlib, datetime

ROOT = Path('D:/uma')
SYNC = ROOT / 'render-out/_codex_sync'
RUN = ROOT / 'render-out/task004_actor_r8a/run-20261211-045857'

def read(p):
    return json.loads(p.read_text(encoding='utf-8-sig'))

def sha(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()

def write(p, d):
    p.write_text(json.dumps(d, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')

def main():
    review = SYNC / 'TASK004-R8a-REVIEW.json'
    assert review.exists(), '先等待本轮唯一 Sol 独审完成'
    f02 = read(RUN / 'F02-analysis.json')
    correction = {
        'originalAnalysis': str(RUN / 'F02-analysis.json'),
        'originalSHA256': sha(RUN / 'F02-analysis.json'),
        'discoveredBy': '本轮唯一 gpt-6.2-sol High 独审',
        'f2100': {
            'actualDecodedSelectN': 2663, 'actualPTS': 1076224,
            'inheritedAffineSelectN': 2662, 'inheritedAffinePTS': 1075968,
            'originalIncorrectPhaseForROI': f02['baselineVerification']['2100']['phaseForROI'],
            'correctedLabel': 'APPROX_TEMP_NEIGHBOR_PHASE_NOT_REVALIDATED',
            'effect': 'f2100 四种 ROI 解码统计及两链分解均使用邻帧和继承仿射；不得报告同相位配准通过。数值保留，未重算或重解码。',
        },
        'f2375': {'actualDecodedSelectN': 3012, 'actualPTS': 1215744,
                  'scope': '仅 ROI 像素到参考 ROI 中位锚点的分布差异，无逐像素配准证明'},
        'baselinePrimaryVerification': '两帧主参考独立核验 max0码，不受邻相位ROI错配影响；不能证明原视频正确matrix/range。',
        'supersedesMetadataOnly': True,
    }
    write(RUN / 'F02-analysis-correction.json', correction)
    lines = [
        '# TASK004-R8a 停止结果（2026-12-11）',
        '状态：**R8a 停止：Editor 关闭态运行后发现 C 盘特批范围外配置/遥测路径变化**；未完成 GPU 真值归因，Visual 1:1 未签收，Issue #4 保持 OPEN。',
        '实际分工：gpt-6.2-astra High 主执行；gpt-6.2-sol High 第9步一次独审（含停止现场，非完整任务通过）。',
        '现场：D:/uma/render-out/task004_actor_r8a/run-20261211-045857；以下“通过”仅限单项。',
        '',
        '## 保全、合入与闸门',
        '| 项目 | 实证结果 |', '|---|---|',
        '| 原 Stream | 78 文件清单/size/mtime及规定哈希范围复核零漂移；76小文件全SHA，2大文件首尾各64MiB；并非整段全量SHA。无新增索引。 |',
        '| Stream 元数据 | EXACT_ORIGINAL：D3D11 Continuous，8,934帧，40,126,528调用，gakumas.exe；RTX4060 Laptop，驱动32.0.15.6626，GPA2025.1.3.1269。 |',
        '| 身份/版本闸门 | 未闭合：红发服装仅视觉 APPROX_TEMP；hski-cstm-0000/Hajime/all-001资源名、游戏版本及实际绑定CS/PS哈希均未取得，不宣称不符或已通过。 |',
        '| 相机 | 初始头1080×1920；screen-1255为1081×1921，screen-5012为1920×1080；缩略图不能替代目标相机CB/RT，禁止整段标竖屏。 |',
        '| 批准补丁 | apply --check及前置SHA通过后仅合入一次；补丁SHA54dd909bd336267ca01913d26c228d5fd6e09096869405dcd87b7fa8dfaca202。默认关闭，硬锁15/555/2100/2375。 |',
        '| 冻结保护 | 按人类单文件特批，LiveAll001Orchestrator.cs允许批准diff变更；115现行输入+1归档R5原件+251产物=367次SHA全部匹配。14项源码/meta显式快照；M6未改。 |',
        '| Editor OFF | exit0；f2375/f15/f555/f2100四张正式PNG均与R5逐字相同；日志未发现Shader error/error CS。 |',
        '| Editor ON / 白名单外2帧 | 未运行：C盘全局停止；不能用R7b WARP闸门替代Unity验证。选中开启态若测试是Bloom=0/无DoF诊断态。 |',
        '| C盘边界 | CoreBusinessMetrics.db与LocalLow/Unity/Editor/2080226813/config的mtime变化超出列明豁免，停止全部后续Editor/GPA；未扩大为普通日志。 |',
        '| C盘审计限度 | 路径/size/mtime快照非全盘/注册表/逐进程ETW；同期5个Temp子路径访问拒绝，另有7项未归属变化，不能保证零额外写入。 |',
        '',
        '原始R5源SHA8ef6405ef5fb7fdb7e8547ec9103b39aef9433880bde064b0203c27423e6354c；现行批准源SHA6c89adf10cb7ffed7355ed4afbd225f743af17aa2cd7daa4de50db1c4b78c936。原件在source-snapshot/R5-original，未改冻结清单。',
        'C盘变化是前后快照相关证据，存在旧Editor/Hub并发，未声称逐进程写入归属已证；已用空闲对照/句柄排除精确匹配的旧ChatGPT临时文件与Hub Sentry背景变化。',
        '执行缺陷如实保留：最初PowerShell批次在待归属守卫报错后仍顺序执行两条help命令；其变化后来匹配并发背景。改为逐次执行；Editor实际停止后未再启动Editor/GPA。',
        '',
        '## 对齐、真值与字段比对',
        '只读Present扫描得到8,934个单调tick、75个每120帧通用指纹行、166.419474s跨度；这不是骨骼/蒙皮CB指纹，更不是Head/Hips世界变换匹配。',
        'Live起点偏移、f2100/f2375的Stream帧号/亚帧相位、两锚点残差均为null；没有伪造事件ID或资源ID。身份闸门未闭合，且C盘条件停止，未执行第3–5步真值提取。',
        '448B CB、调度后LUT、Uber CB/SRV/RT、VLBloom金字塔、雾路径、演员槽7/10/13 Draw/SH/灯/skin、相机CB全部未取得；WARP对原Stream真值与字段diff均未运行。',
        'TASK004-R8a-GPA-TRUTH-INDEX.json逐项列null及原因。R7b原程序输出不冒名新Stream或F02原帧。',
        '',
        '## F02 解码核查（APPROX_TEMP，冻结基线未改）',
        'ffprobe：H.264 / yuv420p / 1920×1080；r_frame_rate=60/1，avg_frame_rate=118860/3097，时长154.869s；range/matrix/transfer/primaries标签未提供，不能断言正确编码口径。',
        '当前基线按既有R1规则limited×BT.601；本轮显式该口径主帧与两张冻结F02 PNG逐像素max0码，仅证复现。下表为各槽参考ROI中位L*/像素C*中位数（槽顺序7/10/13）。',
        '| 帧 | 解码 | 槽7 L/C | 槽10 L/C | 槽13 L/C |', '|---|---|---:|---:|---:|',
    ]
    for frame, modes in f02['modes'].items():
        for mode, slots in modes.items():
            values = [f"{slots[str(s)]['medianLab'][0]:.2f}/{slots[str(s)]['medianC']:.2f}" for s in [7,10,13]]
            lines.append(f'| {frame} | {mode} | ' + ' | '.join(values) + ' |')
    lines += [
        '独审发现并保留更正：f2100 ROI实际取select n=2663/PTS1076224，却套用R7b n=2662/PTS1075968仿射；原phaseForROI元数据错配。上表及下表f2100均降级为邻帧近似，未重算，不是同相位验证。详见F02-analysis-correction.json。',
        '横屏压缩显示视频与GPU线性RT只能在同一时刻成立后比较镜头无关色调特征；当前缺GPU同刻真值，未进行跨相机逐像素比较。',
        '',
        '## ΔE分解（APPROX_TEMP；R7b旧CPU ACES/2D-LDR与新WARP None/3D，不是R8a开启态）',
        '符号=本地−参考；ΔL*/ΔC*由ROI各通道中位Lab计算，ΔH*=2√(C本地C参考)sin(最短色相角差/2)。f2100是上述邻帧近似对应；f2375只报ROI像素到参考ROI中位锚点的分布，不作配准通过。',
        '| 帧/槽 | 链 | ΔL* | ΔC* | 有符号ΔH* | ΔE00 P50/P90 |', '|---|---|---:|---:|---:|---:|',
    ]
    for frame, slots in f02['decomposition'].items():
        for slot, chains in slots.items():
            for chain, d in chains.items():
                p50,p90=d['deltaE2000P50P90']
                lines.append(f"| {frame}/{slot} | {'旧' if chain=='old' else '新'} | {d['deltaLstar']:+.2f} | {d['deltaCstar']:+.2f} | {d['deltaHstarSigned']:+.2f} | {p50:.2f}/{p90:.2f} |")
    lines += [
        '',
        '## 归因 A–E、独审与下一步',
        'A：未证实解码错误；缺原标签，四口径敏感性已列，不更正冻结基线。B：CB/EV/调色偏差未裁定。C：演员灯/SH/skin偏差未裁定。D：Bloom/雾/Vignette/相机分支未裁定。E：目标实际相机及同刻真值未知，须先闭合身份和骨骼对齐再抽取，不能拿竖屏假设解释F02。',
        '本轮唯一Sol High独审复算保全、补丁及OFF闸门；确认停止有据，并检出f2100相位元数据错误。参见TASK004-R8a-REVIEW.md/json；其结论不构成完整R8a通过或Visual签收。',
        '改动清单：批准的Orchestrator/RendererFeature及meta；专用Task004R8aControlledEntry及meta；tools/task004_r8a_*证据工具；治理/交付索引与本轮D盘报告。未改人物Shader/灯/SH/M2/M6/R4导出/PackageCache。',
        '后续建议：先由人类明确Unity配置/遥测及未归属C写入边界，或另批可证明的D盘重定向方案；未经解除停止不再启动。恢复后先完成开启态/白名单外闸门，再按身份→Head/Hips双锚→原GPU真值的顺序继续R8a；生产修复仍留R8b单变量另批。',
        '无删除、push、游戏启动、新采集、DSH派发或二进制/原始GPU字节上传；本轮只回写纯文字。保留现行补丁默认关闭，不擅自回滚或补偿曝光。',
    ]
    assert len(lines)<=100, len(lines)
    report=SYNC/'CODEX-ASTRA-TASK004-R8a-RESULT.md'
    report.write_text('\n'.join(lines)+'\n', encoding='utf-8')
    # 固定仅本轮目录的产物，不扫描临时目录、C盘或原Stream。
    artifact_paths = sorted(p for p in RUN.rglob('*') if p.is_file())
    inventory=[{'path':str(p),'bytes':p.stat().st_size,'sha256':sha(p)} for p in artifact_paths]
    write(RUN/'final-artifact-inventory.json', {'scope':'本轮D盘现场文件（本清单生成前），非源码原件/全C盘审计', 'files':inventory})
    pins=[]
    for p in [report, review, SYNC/'TASK004-R8a-REVIEW.md', *[SYNC/('TASK004-R8a-'+x+'.json') for x in ['SOURCE-SNAPSHOT','C-DRIVE-DIFF','STREAM-INTEGRITY','GPA-TRUTH-INDEX']], RUN/'final-artifact-inventory.json',RUN/'F02-analysis-correction.json']:
        pins.append({'path':str(p),'sha256':sha(p),'bytes':p.stat().st_size})
    evidence={
        'schema':'task004-r8a-evidence/1','status':'R8a停止_C盘特批范围外变更',
        'date':'2026-12-11','run':str(RUN),'reportLines':len(lines),
        'models':{'primary':'gpt-6.2-astra High','independentReview':'gpt-6.2-sol High','reviewCount':1},
        'singleFileAuthorization':read(RUN/'single-source-exception.json'),
        'editorGate':read(RUN/'editor-gate.json'),
        'protection':read(RUN/'preservation-at-stop.json'),
        'truthIndex':str(SYNC/'TASK004-R8a-GPA-TRUTH-INDEX.json'),
        'CDriveDiff':str(SYNC/'TASK004-R8a-C-DRIVE-DIFF.json'),
        'F02Original':f02,'F02Correction':correction,
        'independentReview':read(review),'artifactPins':pins,
        'notExecuted':['native-on Unity四帧','白名单外两帧','Head/Hips时刻双锚','目标±1单帧capture','实际GPU真值/字段diff','新Stream的原程序WARP比较','生产修复'],
        'attribution':{'A':'未确认编码错误','B':None,'C':None,'D':None,'E':'目标相机/同刻GPU真值未知'},
        'interpretation':'EXACT_ORIGINAL仅原件元数据、规定保全哈希及字节对照事实；所有视觉/邻帧ROI均APPROX_TEMP。不得把本次停止写为工程全项或视觉通过。',
    }
    write(SYNC/'TASK004-R8a-EVIDENCE.json',evidence)
    note='\n\n### 2026-12-11 · task004-r8a-stopped\nR8a停止：Editor OFF完成后C盘Unity遥测数据库/Editor配置出现特批范围外变化，后续Editor/GPA全部停。批准diff已一次合入且默认关闭；人类单文件特批原件已另存，115现行输入+1归档原件+251产物共367次SHA零漂移，Stream78项规定保全复核零漂移。关闭态四PNG逐字等于R5；开启态/白名单外未运行，身份、骨骼对齐与实际GPU真值未闭合，不能认定偏暗根因。Sol High一次独审并检出f2100邻帧相位元数据错配，已明示降级APPROX_TEMP；不修改冻结基线、不作Visual签收。无游戏/新采/DSH/删/push/二进制上传。[停止报告](D:/uma/render-out/_codex_sync/CODEX-ASTRA-TASK004-R8a-RESULT.md)\n'
    for name in ['DELIVERABLES-INDEX.md','PIPELINE-BOARD.md','PROJECT-CHRONICLE.md','REVERSE-ENGINEERING-COURSE-BUS.md']:
        p=ROOT/name
        assert '### 2026-12-11 · task004-r8a-stopped' not in p.read_text(encoding='utf-8-sig')
        with p.open('a', encoding='utf-8') as f:f.write(note)
    print(json.dumps({'reportLines':len(lines),'artifactCount':len(inventory),'evidenceSHA256':sha(SYNC/'TASK004-R8a-EVIDENCE.json')},ensure_ascii=False))

if __name__=='__main__':
    main()
