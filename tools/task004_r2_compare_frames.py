"""R2 比较入口：复用 R1 构图，仅接受 R2 本轮受控运行证据。"""
from datetime import datetime, timezone
import json
from pathlib import Path
import re

import task004_compare_frames as base


OUTPUT = base.ROOT / 'render-out/task004_actor_r2'
RECEIPT = base.SYNC / 'TASK004-R2-ACTOR-LIGHTING-RECEIPT.json'
CHECK = base.SYNC / 'TASK004-R2-IMAGE-CHECK.json'
R1_REFERENCES = base.ROOT / 'render-out/task004_actor_r1'
ORIGINAL_VERIFY = base.verify_run
ORIGINAL_REFERENCES = base.f02_references
BASE_INPUTS = base.INPUTS


def references():
    # 原片参照可以复用；逐张仍核原片/PNG哈希，绝不复用R1渲染。
    previous = base.OUTPUT
    try:
        base.OUTPUT = R1_REFERENCES
        return ORIGINAL_REFERENCES()
    finally:
        base.OUTPUT = previous


def verify_run(output, receipt, render_paths):
    base.require(output.resolve() == OUTPUT.resolve(), 'R2 output root required.')
    payload = json.loads(receipt.read_text(encoding='utf-8-sig'))
    base.require(payload.get('revision') == 'task004-r2', 'R2 receipt revision required.')
    run = payload.get('renderRun')
    base.require(isinstance(run, dict), 'R2 receipt has no completed renderRun.')
    base.require(run.get('revision') == 'task004-r2', 'R1 run cannot attest R2.')
    base.require(Path(run.get('outputDirectory', '')).resolve() == OUTPUT.resolve(),
                 'Run outputDirectory must be task004_actor_r2.')
    inputs = payload.get('lightingInputs')
    base.require(isinstance(inputs, dict) and bool(inputs), 'Frozen R2 lightingInputs required.')
    required = {'project/Assets/Editor/Modules/M5_StageLightsModule.cs',
                'project/Assets/Editor/Task004ActorLightingSource.cs',
                'manifest/task004-r2-actor-lighting.json',
                'project/Assets/Editor/Task004ActorProbeSource.cs',
                'data/task004-r2-actor-probes.json.gz',
                'data/task004-r2-spot-inputs.f32',
                'manifest/task004-r2-point-lighting.json',
                'data/task004-r2-point-inputs.f32',
                'data/task004-r2-gobo-forward-intensity.f32'}
    base.require(required.issubset(inputs), 'R2 lighting inputs omit required source adapter, manifest or M5.')
    base.require(any(p.startswith('manifest/') and p.endswith('.json') for p in inputs),
                 'R2 source lighting manifest required.')
    for name, expected in inputs.items():
        path = Path(name)
        base.require(not path.is_absolute() and '..' not in path.parts and '\\' not in name,
                     'lightingInputs require project-relative canonical paths.')
        base.verified_hash(base.LIVE / path, expected)
        base.require(run.get('inputSha256', {}).get(name) == expected,
                     'Run lighting source differs from frozen receipt: ' + name)
    started = datetime.fromisoformat(run['startedUtc'].replace('Z', '+00:00'))
    finished = datetime.fromisoformat(run['finishedUtc'].replace('Z', '+00:00'))
    base.require(started.tzinfo is not None and finished.tzinfo is not None
                 and started < finished <= datetime.now(timezone.utc), 'Invalid R2 run interval.')
    try:
        base.INPUTS = tuple(dict.fromkeys((*BASE_INPUTS, *inputs)))
        result = ORIGINAL_VERIFY(output, receipt, render_paths)
    finally:
        base.INPUTS = BASE_INPUTS
    for path in (output / 'render-manifest.json', output / 'unity.log', *render_paths.values()):
        base.require(path.stat().st_mtime <= finished.timestamp(), 'Artifact postdates R2 completion.')
    log = (output / 'unity.log').read_text(encoding='utf-8-sig', errors='replace')
    base.require(base.METHOD in log, 'Unity log does not attest the required executeMethod.')
    for frame in base.FRAMES:
        marker = f'[M9] render window mod2v2r4_{frame} [{frame},{frame+1})'
        start = log.find(marker)
        base.require(start >= 0, 'Missing saved R2 window: ' + str(frame))
        block = log[start + len(marker):]
        end = re.search(r'\[M9\] (?:render window |total frames rendered|DONE)', block)
        if end:
            block = block[:end.start()]
        base.require(re.search(r'\[M2\] actor lighting f' + str(frame)
                               + r'\s[^\r\n]*mask=\d+[^\r\n]*selected source IDs=', block),
                     'Missing R2 per-frame actor light upload: ' + str(frame))
        base.require(re.search(r'\[Task004 SH\] frame=' + str(frame)
                               + r'\s[^\r\n]*cell=\d+[^\r\n]*weights=[^\r\n]*SH=', block),
                     'Missing R2 per-frame source SH upload: ' + str(frame))
    r1_paths = {frame: R1_REFERENCES / 'frames' / f'frame-{frame:04d}.png' for frame in base.FRAMES}
    if all(path.is_file() for path in r1_paths.values()):
        base.require(any(base.sha256(render_paths[f]) != base.sha256(r1_paths[f]) for f in base.FRAMES),
                     'All four R2 images duplicate the R1 render.')
    result.update(revision='task004-r2', finishedUtc=finished.isoformat(), lightingInputs=inputs)
    return result


def main():
    base.OUTPUT = OUTPUT
    base.RECEIPT = RECEIPT
    base.CHECK = CHECK
    base.f02_references = references
    base.verify_run = verify_run
    status = base.main()
    # 基础构图共享代码，收据必须标明真正调用的R2入口与两个脚本哈希。
    report = json.loads(CHECK.read_text(encoding='utf-8'))
    report.update(revision='task004-r2', command='py -3.12 -B tools/task004_r2_compare_frames.py',
                  entrySHA256=base.sha256(Path(__file__)),
                  sharedCodeSHA256=base.sha256(Path(base.__file__)))
    CHECK.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    return status


if __name__ == '__main__':
    raise SystemExit(main())
