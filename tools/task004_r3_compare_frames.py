"""R3 双组受控比较；日志/哈希门禁不等于原游戏或GPU视觉签收。"""
from datetime import datetime, timezone
import json
import math
from pathlib import Path
import re
import zlib

import task004_compare_frames as base
import verify_task004_r3_materials as materials
import verify_task004_r3_captures as numeric

OUTPUT = base.ROOT / 'render-out/task004_actor_r3'
RECEIPT = base.SYNC / 'TASK004-R3-MATERIAL-RECEIPT.json'
CHECK = base.SYNC / 'TASK004-R3-IMAGE-CHECK.json'
METHOD = 'Task004R3Diagnostics.Run'
DEFAULT_OUTPUT = OUTPUT
REQUIRED = set(base.INPUTS) | {
    'project/Assets/Editor/Task004R3Diagnostics.cs',
    'project/Assets/Editor/Task004ActorLightingSource.cs',
    'project/Assets/Editor/Task004ActorProbeSource.cs',
    'project/Assets/CandidateRig.cs', 'project/Assets/SakiActorAssembly.cs',
    'project/Assets/SakiFaceBinding.cs',
    'manifest/MASTER-ATLAS-CONTRACT.json',
    'manifest/task004-r2-actor-lighting.json',
    'manifest/task004-r2-point-lighting.json',
    'data/task004-r2-actor-probes.json.gz', 'data/task004-r2-spot-inputs.f32',
    'data/task004-r2-point-inputs.f32', 'data/task004-r2-gobo-forward-intensity.f32',
    'tools/unity_queue_run.ps1',
    'tools/verify_task004_r3_materials.py',
    'tools/task004_r3_compare_frames.py', 'tools/task004_compare_frames.py',
    'tools/verify_task004_r3_captures.py',
    'actor.json', 'pose.f32', 'layout-face.f32',
    'manifest/task003-actor-camera-curves.json', 'data/pose_swing_gentle_4660.f32',
    'project/Assets/SakiFaceMesh.asset',
    'project/ProjectSettings/GraphicsSettings.asset', 'project/ProjectSettings/QualitySettings.asset',
    'project/Packages/manifest.json', 'project/Packages/packages-lock.json',
    'bundle-inputs.d-drive.json', 'manifest/task003-rig-mic-inputs.json',
    'manifest/task003-rim-volume.json',
    *('bundles/'+name+'.unity3d' for name in ('mdl_chr_hski-cstm-0000_body',
        'mdl_chr_hski-cstm-0000_hair', 'mdl_chr_hski-base-0000_face',
        'mdl_prp_microphone-normal-00_microphone')),
    *(f'project/Assets/LiveRebuild/03_LightingVFX/Cookies/eff_gobo_atlas_all-001_0{i}.png' for i in (1,2,3)),
    'data/stage_geometry_manifest.json', 'data/equipment_lights_4660.json',
    'data/volume_stack_4660.json', 'data/crowd_layout_7142.json', 'data/stage_floor_light_anchors.json',
    *('data/mod3/'+name+'.json' for name in ('mod3_real_lights_4660', 'mod3_equipment_world_193',
        'mod3_decal_lights_114', 'mod3_gobo_4660', 'mod3_fog_paraffin_4660', 'mod3_effects_4660')),
} | {f'project/Assets/Editor/Modules/{name}.cs' for name in (
    'M1_RigCameraSyncModule', 'M2_ActorMaterialModule', 'M3_MicrophoneModule',
    'M4_GentleSwingModule', 'M5_StageLightsModule', 'M6_StageBackdropVolumeModule',
    'M7_CrowdAndBeamsModule')}


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def ab_grid(arms, cell):
    canvas = base.Image.new('RGB', (2*cell[0]+36, 4*(cell[1]+48)+12), (14, 16, 22))
    draw = base.ImageDraw.Draw(canvas)
    for row, frame in enumerate(base.FRAMES):
        y = 12 + row*(cell[1]+48)
        for column, arm in enumerate(('legacy', 'fixed')):
            x = 12 + column*(cell[0]+12)
            draw.text((x, y), f'R3 {arm} | f{frame:04d} (not F02)', fill=(236, 240, 247))
            canvas.paste(arms[arm][frame].resize(cell, base.Image.Resampling.LANCZOS), (x, y+36))
    return canvas


def run_interval(run):
    started = datetime.fromisoformat(run['startedUtc'].replace('Z', '+00:00'))
    ended = datetime.fromisoformat(run['finishedUtc'].replace('Z', '+00:00'))
    base.require(started.tzinfo is not None and ended.tzinfo is not None
                 and started < ended <= datetime.now(timezone.utc), 'Invalid run interval.')
    return started.timestamp(), ended.timestamp()


def verify_controls(control, frame):
    base.require(isinstance(control, dict), 'Missing frame controls.')
    numeric_fields = ('time', 'ev', 'bloom', 'bloomThreshold', 'bloomScatter',
                      'focusDistance', 'focalLength', 'aperture', 'nearClip', 'farClip')
    def number(value):
        return type(value) in (int, float) and math.isfinite(value)
    base.require(type(control.get('frame')) is int and control['frame'] == frame
                 and all(number(control.get(k)) for k in numeric_fields)
                 and abs(control['time']-frame/30) < 1e-12, 'Invalid numeric frame controls.')
    for key in ('actorCbNumericSha256', 'bonesSha256'):
        base.require(isinstance(control.get(key), str) and re.fullmatch('[0-9a-f]{64}', control[key]), 'Missing control hash: '+key)
    for key in ('shot', 'actorLights', 'tone', 'dof', 'colorSpace', 'graphicsApi', 'targetFormat'):
        base.require(isinstance(control.get(key), str) and bool(control[key]), 'Missing control text: '+key)
    for key in ('view', 'projection'):
        matrix = control.get(key)
        base.require(isinstance(matrix, dict) and any(
            set(matrix) == {f'{prefix}{i}{j}' for i in range(4) for j in range(4)}
            for prefix in ('m', 'e')) and all(number(v) for v in matrix.values()), 'Invalid matrix control: '+key)
    def vector(value, axes):
        return isinstance(value, dict) and set(value) == set(axes) and all(number(v) for v in value.values())
    for key in ('main', 'lightColor', 'colorScale', 'globalLight', 'rim', 'rimColor'):
        base.require(vector(control.get(key), 'xyzw'), 'Invalid vector control: '+key)
    sh = control.get('sh')
    base.require(isinstance(sh, list) and len(sh) == 7 and all(vector(v, 'xyzw') for v in sh), 'Invalid SH control.')
    bounds = control.get('bounds')
    base.require(isinstance(bounds, list) and bool(bounds), 'Missing renderer bounds control.')
    for box in bounds:
        base.require(isinstance(box, dict) and set(box) in ({'m_Center', 'm_Extents'}, {'m_Center', 'm_Extent'})
                     and all(vector(v, 'xyz') for v in box.values())
                     and all(v >= 0 for v in box.get('m_Extents', box.get('m_Extent')).values()), 'Invalid renderer bounds control.')
    env = control.get('environmentOverrides')
    base.require(isinstance(env, list) and all(isinstance(v, str) and re.match(r'(?i)^M9_[^=]+=', v) for v in env)
                 and env == sorted(set(env)) and not any(v.upper().startswith('M9_OUT_DIR=') for v in env), 'Missing or invalid environment controls.')
    base.require(type(control.get('cullingMask')) is int and control['nearClip'] > 0
                 and control['farClip'] > control['nearClip'], 'Invalid camera clipping controls.')


def verify_arm(arm, run, inputs):
    base.require(isinstance(run, dict) and run.get('arm') == arm
                 and run.get('revision') == 'task004-r3', 'Wrong R3 arm or revision.')
    output = OUTPUT / arm
    base.require(Path(run['outputDirectory']).resolve() == output.resolve(), 'Wrong arm output directory.')
    base.require(run.get('queueExecuteMethod') == METHOD and type(run.get('queueExitCode')) is int
                 and run['queueExitCode'] == 0, 'Successful R3 queue run required.')
    base.require(run.get('inputSha256') == inputs, 'A/B inputs must exactly match the frozen common inputs.')
    lo, hi = run_interval(run)
    paths = {'manifest': output / 'render-manifest.json', 'log': output / 'unity.log'}
    frames = {f: output / 'frames' / f'frame-{f:04d}.png' for f in base.FRAMES}
    for path in (*paths.values(), *frames.values()):
        base.require(path.is_file() and lo <= path.stat().st_mtime <= hi,
                     'Missing or out-of-run artifact: ' + str(path))
    base.verified_hash(paths['manifest'], run.get('manifestSha256'))
    base.verified_hash(paths['log'], run.get('unityLogSha256'))
    for f, path in frames.items():
        base.verified_hash(path, run['frameSha256'].get(str(f)))
    manifest = read(paths['manifest'])
    base.require(manifest.get('module') == 'M9_LiveAll001Orchestrator'
                 and Path(manifest['outDir']).resolve() == output.resolve()
                 and (manifest.get('renderWidth'), manifest.get('renderHeight')) == base.SIZE
                 and manifest.get('fps') == 30 and manifest.get('totalFramesRendered') == 4
                 and manifest.get('missingFrames') == [] and manifest.get('logs') == []
                 and manifest.get('allModulesInitialized') is True
                 and manifest.get('allModulesCleanedUp') is True, 'Invalid M9 arm manifest.')
    expected = [(f, f+1, f'mod2v2r4_{f}') for f in base.WINDOWS]
    actual = [(w['startFrame'], w['endFrameExclusive'], w['tag']) for w in manifest['windows']]
    base.require(actual == expected, 'Unexpected A/B frame windows.')
    log = paths['log'].read_text(encoding='utf-8-sig', errors='replace')
    base.require(METHOD in log and '[M9] DONE totalFrames=4 missing=0' in log
                 and '[M9] FAILED' not in log, 'Incomplete R3 run log.')
    if arm == 'fixed':
        base.require('Property _LayerWeight already exists' not in log, 'Fixed arm still has property type warnings.')
    material_path = output / 'm2-material-report.json'
    base.verified_hash(material_path, run.get('materialReportSha256'))
    atlas = materials.read_json(materials.ATLAS)
    baseline = materials.slot_index(materials.read_json(materials.R2 / materials.MATERIAL_REPORT)['mats'])
    slots, _ = materials.check_contract(atlas, baseline,
                                       (materials.SHADERS/'GakumasActorDefaultSpec.shader').read_text(encoding='utf-8'),
                                       (materials.SHADERS/'GakumasEyeIris.shader').read_text(encoding='utf-8'))
    material_payload = read(material_path)
    materials.check_runtime_report(material_payload, arm, slots, baseline)
    material_by_id = {row['diagnosticSlot']: row for row in material_payload['mats']}
    controls = {}
    captures, validations = {}, {}
    for f in base.FRAMES:
        marker = f'[M9] render window mod2v2r4_{f} [{f},{f+1})'
        start = log.find(marker)
        base.require(start >= 0, 'Missing saved window: ' + str(f))
        block = log[start+len(marker):]
        end = re.search(r'\[M9\] (?:render window |total frames rendered|DONE)', block)
        if end:
            block = block[:end.start()]
        base.require(re.search(r'\[Task004 R3\] arm=' + arm + r' frame=' + str(f) + r'(?:\s|$)', block),
                     'R3 arm marker missing inside saved window: ' + str(f))
        base.require(re.search(r'\[M2\] actor lighting f' + str(f) + r'\s[^\r\n]*mask=\d+', block),
                     'Missing saved-frame actor lighting.')
        base.require(re.search(r'\[Task004 SH\] frame=' + str(f) + r'\s[^\r\n]*SH=', block),
                     'Missing saved-frame source SH.')
        directory = output / 'diagnostics' / f'f{f:04d}'
        path = directory / 'capture.json'
        base.verified_hash(path, run['frameDiagnosticsSha256'].get(str(f)))
        capture = read(path)
        base.require(capture.get('schema') == 'task004-r3-saved-frame/1' and capture.get('arm') == arm
                     and capture.get('frame') == f and capture.get('saveOrder') == base.WINDOWS.index(f)+1
                     and capture.get('productionPngSha256') == run['frameSha256'][str(f)],
                     'Wrong capture identity or saved PNG: ' + str(f))
        control = capture.get('controls')
        verify_controls(control, f)
        base.require(re.search(r'\[M2\] actor lighting f'+str(f)+r' '+re.escape(control['actorLights'])+r'(?:\r?\n|$)', block),
                     'Saved lighting log differs from capture controls.')
        controls[f] = control
        saved = numeric.SavedFrame(output, arm, f, material_by_id)
        validations[f] = saved.validate()
        captures[f] = saved
    return dict(images={f: base.read_rgb(path, base.SIZE) for f, path in frames.items()},
                controls=controls, captures=captures, validations=validations)


def verify_receipt(payload):
    global OUTPUT
    base.require(isinstance(payload, dict) and payload.get('revision') == 'task004-r3', 'R3 receipt required.')
    output = Path(payload.get('outputRoot', str(DEFAULT_OUTPUT))).resolve()
    base.require(output == DEFAULT_OUTPUT.resolve() or (
        output.parent == DEFAULT_OUTPUT.resolve() and re.fullmatch(r'run-[A-Za-z0-9_-]+', output.name)),
        'R3 output root must be the dedicated directory or a named run child.')
    OUTPUT = output
    inputs = payload.get('commonInputSha256')
    base.require(isinstance(inputs, dict) and REQUIRED.issubset(inputs), 'Incomplete common input lock.')
    local_bundles = {p.relative_to(base.LIVE).as_posix() for p in (base.LIVE/'bundles').glob('*.unity3d')}
    base.require(local_bundles.issubset(inputs), 'Local Bundle runtime dependencies omitted.')
    for name, expected in inputs.items():
        path = Path(name)
        base.require(not path.is_absolute() and '..' not in path.parts and '\\' not in name,
                     'Canonical project-relative input paths required.')
        base.verified_hash(base.LIVE / path, expected)
    runs = payload.get('renderRuns')
    base.require(isinstance(runs, dict) and set(runs) == {'legacy', 'fixed'}, 'Both real A/B runs required.')
    external = payload.get('commonExternalInputSha256')
    base.require(isinstance(external, dict) and bool(external), 'Frozen external native clip input required.')
    spec = read(base.LIVE/'manifest/task003-actor-camera-curves.json')['humanoid']
    alias = Path(spec['aliasPath'])
    alias = (alias if alias.is_absolute() else base.LIVE/alias).resolve()
    normalized = {str(Path(name).resolve()): expected for name, expected in external.items()}
    base.require(normalized.get(str(alias)) == spec['aliasSha256'], 'Native Humanoid clip dependency omitted or changed.')
    catalog = read(base.LIVE/'bundle-inputs.d-drive.json')
    declared_paths = {str(Path(rec['path']).resolve()) for rec in catalog['bundles']}
    base.require(declared_paths.issubset(normalized), 'Source bundle runtime dependencies omitted.')
    for name, expected in external.items():
        path = Path(name)
        base.require(path.is_absolute() and path.drive.upper() == 'D:' and '..' not in path.parts,
                     'External runtime inputs must have explicit D-drive paths.')
        base.verified_hash(path, expected)
    for arm in ('legacy', 'fixed'):
        base.require(isinstance(runs[arm], dict) and runs[arm].get('externalInputSha256') == external, 'A/B external inputs differ.')
    arms = {arm: verify_arm(arm, runs[arm], inputs) for arm in ('legacy', 'fixed')}
    base.require(arms['legacy']['controls'] == arms['fixed']['controls'], 'A/B frame controls differ; not a single-variable comparison.')
    comparisons = {str(f): numeric.compare(arms['legacy']['captures'][f], arms['fixed']['captures'][f]) for f in base.FRAMES}
    return dict(images={arm: arms[arm]['images'] for arm in arms},
                numeric=dict(arms={arm: arms[arm]['validations'] for arm in arms}, comparison=comparisons,
                             deltaStatus='CONTROLLED_DELTA_CHECKS_PASSED' if all(
                                 row['fixedMinusLegacyRGB'] is not None for row in comparisons.values()) else 'OPEN',
                             verifierSHA256=base.sha256(Path(numeric.__file__)),
                             scope='Independent replay closure/coverage; normal draw and F02 equivalence require separate inspection.'))


def main():
    report = dict(revision='task004-r3', status='BLOCKED_MISSING_AB_RENDER', visualSignoff=None,
                  entrySHA256=base.sha256(Path(__file__)), sharedSHA256=base.sha256(Path(base.__file__)), outputs={})
    try:
        base.require(RECEIPT.is_file(), 'Formal R3 material receipt missing.')
        payload = read(RECEIPT)
        base.require(isinstance(payload, dict), 'R3 receipt object required.')
        if isinstance(payload.get('renderRuns'), dict) and set(payload['renderRuns']) == {'legacy', 'fixed'}:
            report['status'] = 'BLOCKED_INVALID_AB_EVIDENCE'
        verified = verify_receipt(payload)
        arms = verified['images']
        report['numericCaptureChecks'] = verified['numeric']
        historical_receipt = base.SYNC/'TASK004-R2-ACTOR-LIGHTING-RECEIPT.json'
        base.verified_hash(historical_receipt, payload.get('historicalR2ReceiptSha256'))
        historical_run = read(historical_receipt).get('renderRun')
        base.require(isinstance(historical_run, dict), 'Historical R2 run receipt missing.')
        report['legacyVsHistoricalR2'] = {}
        for frame in base.FRAMES:
            old_path = base.ROOT / 'render-out/task004_actor_r2/frames' / f'frame-{frame:04d}.png'
            row = dict(historicalPath=str(old_path), byteIdentical=None, pixelDelta=None,
                       scope='Unregistered image code-value comparison; not a radiometric or geometry signoff.')
            if old_path.is_file():
                old = base.read_rgb(old_path, base.SIZE)
                new_path = OUTPUT / 'legacy/frames' / f'frame-{frame:04d}.png'
                row['historicalSHA256'] = base.verified_hash(old_path, historical_run['frameSha256'].get(str(frame)))
                row['byteIdentical'] = row['historicalSHA256'] == base.sha256(new_path)
                difference = base.np.asarray(arms['legacy'][frame], dtype='int16') - base.np.asarray(old, dtype='int16')
                row['pixelDelta'] = dict(changedPixels=int(base.np.any(difference != 0, axis=2).sum()),
                                         maxAbs=int(abs(difference).max()), meanAbs=float(abs(difference).mean()))
            report['legacyVsHistoricalR2'][str(frame)] = row
        # 只在两组真实运行均获证后输出对比。原片参照逐图核原冻结哈希。
        previous = base.OUTPUT
        try:
            base.OUTPUT = base.ROOT / 'render-out/task004_actor_r1'
            reference, report['f02'] = base.f02_references()
        finally:
            base.OUTPUT = previous
        report['formalReceiptSHA256'] = base.sha256(RECEIPT)
        report['metrics'] = {str(f): base.image_metrics(f, reference[f], arms['fixed'][f]) for f in base.DETAILS}
        pictures = {f'compare_f{f}_task004.png': base.detail_picture(f, reference[f], arms['fixed'][f]) for f in base.DETAILS}
        cell = base.SIZE[0]//2, base.SIZE[1]//2
        pictures['grid_4frames.png'] = base.pair_rows([
            (f'f{f:04d} F02 / R3 fixed', reference[f].resize(cell), arms['fixed'][f].resize(cell)) for f in base.FRAMES], cell[0])
        pictures['grid_ab_4frames.png'] = ab_grid(arms, cell)
        for name, picture in pictures.items():
            path = OUTPUT / name
            picture.save(path, format='PNG')
            report['outputs'][name] = dict(path=str(path), sha256=base.sha256(path))
        report['status'] = 'COMPARISONS_WRITTEN'
    except (ValueError, OSError, KeyError, TypeError, EOFError, zlib.error) as error:
        report['error'] = str(error)
    CHECK.write_text(json.dumps(report, ensure_ascii=False, indent=2)+'\n', encoding='utf-8')
    print(report['status'], CHECK)
    return 0 if report['status'] == 'COMPARISONS_WRITTEN' else 2


if __name__ == '__main__':
    raise SystemExit(main())
