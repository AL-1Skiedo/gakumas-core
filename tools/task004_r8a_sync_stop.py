"""只回写已授权的 Issue 纯文字停止状态，并核验同步收据。"""
from pathlib import Path
import json, hashlib, subprocess, datetime

ROOT=Path('D:/uma')
SYNC=ROOT/'render-out/_codex_sync'
RUN=ROOT/'render-out/task004_actor_r8a/run-20261211-045857'

def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()

def gh(*args):
    p=subprocess.run(['gh',*args],capture_output=True)
    assert p.returncode==0,p.stderr.decode('utf-8','replace')
    return p.stdout

def normalize(s):return s.replace('\r\n','\n').rstrip()

def main():
    voice=(ROOT/'HUMAN-VOICE.md').read_text(encoding='utf-8-sig')
    assert 'EMERGENCY_STOP: TRUE' not in voice
    names=['CODEX-ASTRA-TASK004-R8a-RESULT.md']+['TASK004-R8a-'+x+'.json' for x in ['EVIDENCE','GPA-TRUTH-INDEX','SOURCE-SNAPSHOT','C-DRIVE-DIFF','STREAM-INTEGRITY','REVIEW']]+['TASK004-R8a-REVIEW.md']
    pins=[{'path':str(SYNC/n),'sha256':sha(SYNC/n),'bytes':(SYNC/n).stat().st_size} for n in names]
    evidence=json.loads((SYNC/'TASK004-R8a-EVIDENCE.json').read_text(encoding='utf-8'))
    for p in evidence['artifactPins']:assert sha(Path(p['path']))==p['sha256'],p['path']
    body='''R8a 停止 + 原因：受控 Editor 关闭态完成后，相关 C 盘前后快照出现超出本轮列明特批的 Unity 遥测/配置路径变化（CoreBusinessMetrics.db、LocalLow/Unity/Editor/2080226813/config），按任务卡停止全部后续 Editor/GPA。尚未完成人物偏暗根因裁决，Visual 1:1未签收，Issue #4保持OPEN。

已执行与实证：
1. 人类明确允许仅 LiveAll001Orchestrator.cs 按批准diff变更并另存冻结原件。apply --check及前置SHA通过后补丁仅合入一次，默认关闭、硬锁四帧，M6未改。115现行冻结输入+1归档原件+251 R5产物共367次SHA零漂移；新增shader/C#/meta等14项显式D盘源码快照。
2. 唯一受控Editor OFF运行exit0，f2375/f15/f555/f2100四PNG全部与R5逐字相同，日志未发现Shader/C#导入错误。ON及白名单外两帧未运行，不拿R7b WARP结果代替Unity实际闸门。
3. Stream78文件清单/大小/mtime和规定哈希复核零漂移（76小文件全SHA，2大文件首尾各64MiB；非整段全量SHA）。元数据D3D11 Continuous、8934帧、40126528调用。实际hski/Hajime/all-001身份、版本和绑定shader哈希未闭合。初始头1080x1920，后段缩略图1920x1080，不能盲称整段竖屏。
4. 只建8934 Present及75行通用稀疏索引；未取得Head/Hips双锚、目标Stream帧号/相位/残差。原GPU的CB/LUT/SRV/RT、演员Draw/灯/SH、Bloom、雾和目标相机均未提取，真值索引逐项null，无虚构事件/资源ID。B/C/D归因未裁定，A未证实解码错误，E目标相机/同刻真值未知。
5. F02四种range/matrix解码已报告；limited x BT.601主帧与两张冻结参考max0码，只证明复现既有规则；原视频缺颜色标签，不证明哪种口径正确。两链ROI分解来自R7b旧CPU/新WARP，标APPROX_TEMP。独审检出f2100实际n2663/PTS1076224却沿用n2662/1075968仿射并误记相位，保留原分析并另存更正，所有该ROI统计降级邻帧近似；f2375只用ROI中位锚点，不作像素配准验收。
6. gpt-6.2-astra High主执行，gpt-6.2-sol High第9步仅一次独审，独立重算上述保全、补丁、关闭态与ROI数值并确认停止。C审计是相关路径快照而非全C盘/逐进程ETW，7项变化未归属、5个Temp子路径访问拒绝，不保证零额外写。首次批处理在待归属报错后仍执行两条help命令的缺陷也已留痕；实际Editor停止后未再启动Editor/GPA。

全部交付在D:/uma/render-out/_codex_sync/：
CODEX-ASTRA-TASK004-R8a-RESULT.md（68行）
TASK004-R8a-EVIDENCE.json
TASK004-R8a-GPA-TRUTH-INDEX.json
TASK004-R8a-SOURCE-SNAPSHOT.json
TASK004-R8a-C-DRIVE-DIFF.json
TASK004-R8a-STREAM-INTEGRITY.json
TASK004-R8a-REVIEW.md/json
TASK004-R8a-SYNC-RECEIPT.json（本评论回读核验后生成）
现场D:/uma/render-out/task004_actor_r8a/run-20261211-045857；4份总台账已追加停止状态。

下一步需人类明确Unity遥测/配置及未归属C写入边界，或另批可验证的D盘重定向方案，再恢复开启态/白名单外闸门与身份/骨骼对齐/原GPU真值取证。当前不再启动，不做生产修复、曝光补偿或擅自回滚。无游戏启动/新采集、DSH、push、删除、二进制或原始GPU字节上传。
'''
    body+='\nEVIDENCE SHA256 '+sha(SYNC/'TASK004-R8a-EVIDENCE.json')+'\nRESULT SHA256 '+sha(SYNC/'CODEX-ASTRA-TASK004-R8a-RESULT.md')+'\n'
    bodyfile=RUN/'issue-final-body.txt'
    bodyfile.write_text(body,encoding='utf-8')
    urlfile=RUN/'issue-final-comment-url.txt'
    assert not urlfile.exists(),'避免重复发帖：已存在最终评论URL'
    url=gh('issue','comment','4','--repo','AL-1Skiedo/gakumas-reverse-core','--body-file',str(bodyfile)).decode('utf-8').strip()
    urlfile.write_text(url+'\n',encoding='utf-8')
    raw=gh('issue','view','4','--repo','AL-1Skiedo/gakumas-reverse-core','--json','state,comments,url')
    (RUN/'issue-final-readback.json').write_bytes(raw)
    observed=json.loads(raw);matches=[c for c in observed['comments'] if c['url']==url]
    assert len(matches)==1 and normalize(matches[0]['body'])==normalize(body)
    assert observed['state']=='OPEN'
    receipt={
        'schema':'task004-r8a-sync-receipt/1','status':'R8a停止_C盘特批范围外变更',
        'completedTask':False,'visualSignoff':False,'UTC':datetime.datetime.now(datetime.timezone.utc).isoformat(),
        'run':str(RUN),'commentURL':url,'issueStateReadback':'OPEN',
        'normalizedBodyReadbackEqual':True,
        'localNormalizedBodySHA256':hashlib.sha256(normalize(body).encode()).hexdigest(),
        'remoteNormalizedBodySHA256':hashlib.sha256(normalize(matches[0]['body']).encode()).hexdigest(),
        'artifacts':pins,'independentReviewCount':1,
        'models':['gpt-6.2-astra High','gpt-6.2-sol High'],
        'preservationComparisons':367,'preservationMismatches':0,'streamInventoryFiles':78,
        'editorOFFFramesByteEqualR5':[2375,15,555,2100],
        'nativeON':None,'outsideWhitelist':None,'poseAlignment':None,'GPUTruthExtraction':None,
        'approvedSingleSourceException':'LiveAll001Orchestrator.cs; R5原件另存且SHA匹配，其他115输入与251产物保持原SHA',
        'postStopExecution':'仅只读CPU检查、文档封存和本Issue纯文字回写；无后续Editor/GPA',
        'F02Caveat':'f2100邻帧相位错配已明示，未重算；f2375仅ROI锚点。',
        'authorizationNeededBeforeResuming':'任务卡C盘停止条件：Unity配置/遥测及未归属写入边界需人类另行明确，或另批可验证D盘重定向。',
    }
    p=SYNC/'TASK004-R8a-SYNC-RECEIPT.json';p.write_text(json.dumps(receipt,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print(json.dumps({'commentURL':url,'readback':True,'state':observed['state'],'receiptSHA256':sha(p)},ensure_ascii=False))

if __name__=='__main__':main()
