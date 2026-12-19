#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
build_asset_binding_manifest.py  —  all-001 全量 Prefab + Timeline 资产映射管线
================================================================================
可重复运行 · 零静默丢弃 · 只读原 Bundle（磁盘原文件不改动）。

步骤：
  A  解析 Prefab / 场景节点层级树（TRS 世界矩阵精确递归）
  B  解析全部 15 条 Timeline × 768 轨（含嵌套 GroupTrack/子轨）
  C  强关联绑定映射表（轨道 -> 目标节点 + 依赖资产）
  D  孤儿资产审计 + 两份中文 Markdown 说明书

约束：
  * py -3.12, UnityPy 1.25.2
  * UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'
  * $env:TEMP = $env:TMP = D:\\uma\\unity-live\\.tmp_cache（严禁写 C 盘）
  * 全局对象唯一键 = (bundle_name, cab_name, path_id)
  * 前 256 字节 XOR 加密包：内存中 base64 prefix 替换，不落盘、不改原文件
"""
import argparse
import base64
import hashlib
import io
import json
import os
import sys
from collections import Counter, defaultdict
from pathlib import Path

# ---- 环境锁：严禁写 C 盘 / %TEMP% ----
_CACHE = r'D:\uma\unity-live\.tmp_cache'
os.environ['TEMP'] = _CACHE
os.environ['TMP'] = _CACHE
os.makedirs(_CACHE, exist_ok=True)

import numpy as np  # noqa: E402
import UnityPy  # noqa: E402

UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

ROOT = Path(r'D:\uma\unity-live')
MANIFEST_IN = ROOT / 'bundle-inputs.d-drive.json'
OUT_DIR = ROOT / 'manifest'
PLAIN_BUNDLE_DIR = ROOT / 'bundles'

FALLBACK = '2022.3.21f1'


# =============================================================================
# 通用工具
# =============================================================================
def _warn(msg):
    print('[warn] ' + msg, file=sys.stderr)


def sha256_bytes(b):
    return hashlib.sha256(b).hexdigest().lower()


class Bundle:
    """一个 Unity bundle 的加载与 PPtr 解析上下文。"""

    def __init__(self, key, rec):
        self.key = key
        self.rec = rec
        self.origin = 'plain'          # plain | memory-decrypt
        self.plain_path = None
        self.env = None
        self.serial_by_name = {}
        self._script_cache = {}

    # ---- 加载 ----
    def load(self):
        rec = self.rec
        plain = PLAIN_BUNDLE_DIR / (rec['key'] + '.unity3d')
        # 优先 D 盘未加密副本（3 角色 + 麦克风 + actor-shader 等）
        if plain.exists():
            data = plain.read_bytes()
            if rec.get('sha256'):
                if sha256_bytes(data) == rec['sha256'].lower():
                    self.plain_path = str(plain)
                    self.origin = 'plain-d-drive'
                    self.env = UnityPy.load(str(plain))
                    self._build_registry()
                    return self
            # 哈希不匹配则回退到内存解密
        # 内存解密：读原文件 -> sha 校验 -> 前 256 字节 prefix 替换 -> decodedSha 校验
        data = bytearray(Path(rec['path']).read_bytes())
        if rec.get('sha256') and sha256_bytes(bytes(data)) != rec['sha256'].lower():
            raise IOError(f"{rec['key']}: sha256 mismatch on disk")
        if rec.get('prefix'):
            head = base64.b64decode(rec['prefix'])
            data[:len(head)] = head
            if rec.get('decodedSha256') and sha256_bytes(bytes(data)) != rec['decodedSha256'].lower():
                raise IOError(f"{rec['key']}: decodedSha256 mismatch")
            self.origin = 'memory-decrypt'
        else:
            self.origin = 'plain'
        self.env = UnityPy.load(io.BytesIO(bytes(data)))
        self._build_registry()
        return self

    def _build_registry(self):
        self.serial_by_name = {}
        for o in self.env.objects:
            p = getattr(o.assets_file, 'parent', None)
            if p is None:
                continue
            for k, f in p.files.items():
                if type(f).__name__ == 'SerializedFile':
                    self.serial_by_name.setdefault(f.name, f)

    def all_objects(self):
        return self.env.objects

    # ---- PPtr 解析（fid=0 同 CAB；fid>0 走 externals）----
    def resolve(self, owner, ptr):
        if not ptr:
            return None
        pid = ptr.get('m_PathID', 0)
        if not pid:
            return None
        fid = ptr.get('m_FileID', 0) or 0
        if fid == 0:
            return owner.assets_file.objects.get(pid)
        exts = getattr(owner.assets_file, 'externals', None) or []
        idx = fid - 1
        if 0 <= idx < len(exts):
            ap = getattr(exts[idx], 'path', None) or ''
            sf = self.serial_by_name.get(ap.rsplit('/', 1)[-1])
            if sf is not None:
                return sf.objects.get(pid)
        return None

    # ---- MonoScript 类名 ----
    def script_class(self, owner, script_ptr):
        if not script_ptr:
            return None
        pid = script_ptr.get('m_PathID', 0)
        if not pid:
            return None
        key = (id(owner.assets_file), script_ptr.get('m_FileID', 0), pid)
        if key in self._script_cache:
            return self._script_cache[key]
        o = self.resolve(owner, script_ptr)
        cls = None
        if o is not None:
            try:
                t = o.read_typetree()
                ns = t.get('m_Namespace') or ''
                cn = t.get('m_ClassName') or ''
                cls = (ns + '.' + cn) if ns else cn
            except Exception:
                cls = None
        self._script_cache[key] = cls
        return cls

    # ---- 组件类名（MonoBehaviour -> MonoScript 类名；原生 -> type.name）----
    def component_class(self, owner, comp_pid):
        o = owner.assets_file.objects.get(comp_pid)
        if o is None:
            return '?'
        if o.type.name == 'MonoBehaviour':
            try:
                t = o.read_typetree()
                cls = self.script_class(o, t.get('m_Script') or {})
                return cls or 'MonoBehaviour'
            except Exception:
                return 'MonoBehaviour'
        return o.type.name


# =============================================================================
# 矩阵 / TRS
# =============================================================================
def quat_to_mat(x, y, z, w):
    m = np.eye(4, dtype=np.float64)
    x2, y2, z2 = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z
    m[0, 0] = 1 - 2 * (y2 + z2)
    m[0, 1] = 2 * (xy - wz)
    m[0, 2] = 2 * (xz + wy)
    m[1, 0] = 2 * (xy + wz)
    m[1, 1] = 1 - 2 * (x2 + z2)
    m[1, 2] = 2 * (yz - wx)
    m[2, 0] = 2 * (xz - wy)
    m[2, 1] = 2 * (yz + wx)
    m[2, 2] = 1 - 2 * (x2 + y2)
    return m


def local_matrix(pos, rot, scale):
    T = np.eye(4)
    T[0, 3], T[1, 3], T[2, 3] = pos
    R = quat_to_mat(*rot)
    S = np.diag([scale[0], scale[1], scale[2], 1.0])
    return T @ R @ S


from asset_binding_source import SourceIndex, scan_hierarchy, scan_timelines
from asset_binding_usage import attach_consumers, bundle_usage, write_usage_report


TIMELINE_TO_MODULE = {
    'all-001_Master': '04_Timeline',
    'all-001_Actor': '02_ActorRig',
    'all-001_Camera': '04_Timeline',
    'all-001_Light': '03_LightingVFX',
    'all-001_Gobo': '03_LightingVFX',
    'all-001_Effect': '03_LightingVFX',
    'all-001_Equipment': '03_LightingVFX',
    'all-001_Environment': '01_Scene',
    'all-001_Monitor': '01_Scene',
    'all-001_Other': '01_Scene',
    'all-001_Audio': '04_Timeline',
    'all-001_Subtitle': '04_Timeline',
    'all-001_Crowd': '05_Crowd',
    'all-001_AudiencePenlight': '05_Crowd',
    'all-001_Mob': '05_Crowd',
}


def build_binding_map(timeline_catalog):
    """轨道 -> 目标节点 + 依赖资产（具体 asset 引用 + clip 类 + 绑定目标类型）。"""
    bindings = []
    for tl in timeline_catalog['timelines']:
        for tr in tl['tracks']:
            deps = list(tr.get('clip_dependencies') or [])
            if tr['binding_target']:
                deps.append({'kind': 'binding_target', 'name': tr['binding_target']['name'],
                             'id': tr['sceneBinding'], 'object_key': tr['binding_target']['object_key'],
                             'type': tr['binding_target']['type'],
                             'path_id': tr['binding_target']['path_id']})
            bindings.append({
                'track_key': tr['id'],
                'object_key': tr['object_key'],
                'binding_kind': tr['binding_kind'],
                'hasKey': tr['hasKey'],
                'sceneBinding': tr['sceneBinding'],
                'original_ownership': tr['original_ownership'],
                'consumer_audit': tr['consumer_audit'],
                'source_scope': '原始键、导演归属、序列化绑定与依赖，不含下游消费结论',
                'offline_consumption': tr['offline_consumption'],
                'runtime_integration': tr['runtime_integration'],
                'source_status': 'EXACT_ORIGINAL',
                'timeline_name': tr['timeline_name'],
                'track_name': tr['track_name'],
                'track_script': tr['track_script'],
                'binding_type': tr['binding_type'],
                'binding_target': tr['binding_target'],
                'target_module': tr['target_module'],
                'm1_m9_status': tr['m1_m9_status'],
                'dependency_assets': deps,
                'clip_classes': tr.get('clip_classes') or {},
            })
    by_clip_class = defaultdict(int)
    by_dep_kind = defaultdict(int)
    for b in bindings:
        for cls, n in (b.get('clip_classes') or {}).items():
            by_clip_class[cls] += n
        for d in b['dependency_assets']:
            by_dep_kind[d['kind']] += 1
    return {
        'schema_version': 2,
        'summary': {
            'total_bindings': len(bindings),
            'static_bindings': sum(1 for b in bindings if b['binding_type'] == 'STATIC_SCENE_BINDING'),
            'no_scene_key': sum(b['binding_kind'] == 'no_scene_key' for b in bindings),
            'explicit_null': sum(b['binding_kind'] == 'explicit_null' for b in bindings),
        },
        'clip_class_usage': {k: v for k, v in sorted(by_clip_class.items(), key=lambda x: -x[1])},
        'dependency_kind_usage': {k: v for k, v in sorted(by_dep_kind.items(), key=lambda x: -x[1])},
        'bindings': bindings,
    }


# =============================================================================
# 孤儿资产
# =============================================================================
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--manifest', default=str(MANIFEST_IN))
    ap.add_argument('--outdir', default=str(OUT_DIR))
    ap.add_argument('--skip-fbx-hierarchy', action='store_true',
                    help='仅用于快速重跑 B/C/D，跳过 fbx 层级扫描')
    args = ap.parse_args()

    outdir = Path(args.outdir)
    outdir.mkdir(parents=True, exist_ok=True)

    manifest = json.loads(Path(args.manifest).read_text(encoding='utf-8'))
    atlas = json.loads((ROOT / 'manifest/MASTER-ATLAS-CONTRACT.json').read_bytes())
    bundles = manifest['bundles']
    if UnityPy.__version__ != '1.25.2':
        raise ValueError('需要 UnityPy 1.25.2')
    if len(bundles) != len(atlas['inputLocks']) or {r['key'] for r in bundles} != set(atlas['inputLocks']):
        raise ValueError('输入集合与权威锁不一致')
    loaded_envs = {}
    for rec in bundles:
        lock = atlas['inputLocks'][rec['key']]
        for field in ('path', 'sha256', 'decodedSha256'):
            if rec[field] != lock[field]:
                raise ValueError(f"输入 {field} 未与权威锁同步: {rec['key']}")
        if sha256_bytes(Path(rec['path']).read_bytes()) != lock['sha256']:
            raise ValueError('输入哈希错误: ' + rec['key'])
        loaded_envs[rec['key']] = Bundle(rec['key'], rec).load()
    registry = SourceIndex(loaded_envs.values())
    hierarchy_all, hierarchy_by_bundle, per_bundle_counts = [], {}, {}
    for key, bundle in loaded_envs.items():
        if args.skip_fbx_hierarchy and key.startswith('fbx_mdl_env_'):
            continue
        nodes = scan_hierarchy(bundle, registry)
        per_bundle_counts[key] = len(nodes)
        hierarchy_by_bundle[key] = nodes
        hierarchy_all.extend(nodes)

    prefab_tree = {
        'schema_version': 2,
        'summary': {
            'total_bundles': len(loaded_envs),
            'total_nodes': len(hierarchy_all),
            'per_bundle': per_bundle_counts,
        },
        'bundles': [
            {'bundle': k, 'node_count': len(v), 'nodes': v}
            for k, v in hierarchy_by_bundle.items()
        ],
    }
    out_prefab = outdir / 'prefab-hierarchy-tree.json'
    out_prefab.write_text(json.dumps(prefab_tree, ensure_ascii=False, allow_nan=False), encoding='utf-8')
    print(f'  -> {out_prefab} (总节点 {len(hierarchy_all)})')

    print('\n=== 步骤 B：Timeline 解析 ===')
    tl_bundle = loaded_envs['tln_live_all-001']
    timeline_catalog = scan_timelines(tl_bundle, hierarchy_by_bundle[tl_bundle.key], registry)
    timeline_catalog['encoding'] = {'m_PathID': 'signed int64 decimal string',
                                    'nonfinite': ['Infinity', '-Infinity', 'NaN'],
                                    'object_key': '[bundle or null for unlocked external, file, decimal pathID]'}
    attach_consumers(ROOT, timeline_catalog, atlas)
    s = timeline_catalog['summary']
    print(f"  timelines={s['timelines']} tracks={s['tracks']} clips={s['clips']} "
          f"track_markers={s['track_markers']} timeline_markers={s['timeline_markers']} "
          f"markers_total={s['markers_total']}")
    out_tl = outdir / 'timeline-track-catalog.json'
    out_tl.write_text(json.dumps(timeline_catalog, ensure_ascii=False, allow_nan=False), encoding='utf-8')
    print(f'  -> {out_tl}')

    print('\n=== 步骤 C：强关联绑定映射表 ===')
    binding_map = build_binding_map(timeline_catalog)
    out_bm = outdir / 'asset-binding-map.json'
    out_bm.write_text(json.dumps(binding_map, ensure_ascii=False, allow_nan=False), encoding='utf-8')
    bs = binding_map['summary']
    print(f"  bindings={bs['total_bindings']} static={bs['static_bindings']} no_scene_key={bs['no_scene_key']} explicit_null={bs['explicit_null']}")
    print(f'  -> {out_bm}')

    print('\n=== 步骤 D：孤儿资产 + 说明书 ===')
    usage = bundle_usage(ROOT, registry, loaded_envs.values(), timeline_catalog, atlas)
    (outdir / 'bundle-usage-evidence.json').write_text(json.dumps(usage, ensure_ascii=False, allow_nan=False), encoding='utf-8')
    write_timeline_guide(timeline_catalog, outdir / 'TIMELINE-GUIDE.md')
    write_usage_report(outdir / 'ORPHAN-ASSETS-REPORT.md', usage)

    print('\n=== 完成 ===')
    print(json.dumps({
        'bundles_loaded': len(loaded_envs),
        'prefab_nodes': len(hierarchy_all),
        'timelines': s['timelines'],
        'tracks': s['tracks'],
        'clips': s['clips'],
        'markers_total': s['markers_total'],
        'usage_rows': len(usage['bundles']),
    }, ensure_ascii=False, indent=1))
    return 0


# =============================================================================
# Markdown 生成
# =============================================================================
def _fnum(x):
    return round(float(x), 3) if x is not None else None


def write_timeline_guide(catalog, path):
    lines = []
    lines.append('# all-001 Timeline 全量说明书（TIMELINE-GUIDE）')
    lines.append('')
    lines.append('> 数据源：`tln_live_all-001`（未加密，28,869,134 B）')
    lines.append('> 生成方式：`build_asset_binding_manifest.py` 步骤 B 全量实扫，逐轨无遗漏。')
    lines.append('')
    s = catalog['summary']
    lines.append('## 总览')
    lines.append('')
    lines.append('| 指标 | 数值 |')
    lines.append('| --- | --- |')
    lines.append(f"| Timeline 数 | {s['timelines']} |")
    lines.append(f"| 轨道总数（含嵌套 GroupTrack/子轨） | {s['tracks']} |")
    lines.append(f"| 片段总数（Clips） | {s['clips']} |")
    lines.append(f"| 轨道级 Marker | {s['track_markers']} |")
    lines.append(f"| Timeline 级 Cut Marker（m_MarkerTrack） | {s['timeline_markers']} |")
    lines.append(f"| Marker 合计 | {s['markers_total']} |")
    lines.append('')
    lines.append('权威时域以 JSON 原始双精度秒为准。interval 为 [start,end)，混入/混出、外推、clipIn、倍率及所有原始字段保留。')
    lines.append('原始 m_PathID 以十进制字符串无损表示。非有限外推秒数编码为字符串 Infinity、-Infinity 或 NaN。')
    lines.append('source_status 标注序列化来源。模块列是工程归类；offline_consumption、runtime_integration 与 consumer_audit 各自注明证据。')
    lines.append('## 轨道脚本类速查（常见类型）')
    lines.append('')
    lines.append('| 轨道脚本类 | 职责 |')
    lines.append('| --- | --- |')
    lines.append('| `UnityEngine.Timeline.AnimationTrack` | 动画轨，绑定 Animator 播放 AnimationClip |')
    lines.append('| `Campus.Live.Equipment.Timeline.LiveEquipmentLightTrack` | 舞台灯具（摇头/旋转/亮度） |')
    lines.append('| `UnityEngine.Timeline.GroupTrack` | 分组轨（嵌套子轨容器） |')
    lines.append('| `UnityEngine.Timeline.ControlTrack` | 子 Timeline 控制（激活/播放子导演） |')
    lines.append('| `Campus.Timeline.CampusDirectorControlTrack` | 导演控制轨（子时间线调度） |')
    lines.append('| `UnityEngine.Timeline.ActivationTrack` | 激活/关闭 GameObject |')
    lines.append('| `Campus.Timeline.CampusVolumeTimelineTrack` | 后处理 Volume 切换 |')
    lines.append('| `Campus.Timeline.CampusTargetImageTrack` | 目标图/贴图轨 |')
    lines.append('| `Campus.Timeline.CampusBpmMarkerTrack` | BPM 节拍 marker 轨 |')
    lines.append('| `Campus.Timeline.CampusBpmTimelineTrack` | BPM 驱动轨 |')
    lines.append('| `Campus.Crowd.CrowdTimelineTrack` | 观众动画轨 |')
    lines.append('| `VL.Animation.Timeline.MotionDefinePlayerTimelineTrack` | 演员动作定义轨 |')
    lines.append('| `Campus.AudiencePenlight.AudiencePenlightTimelineTrack` | 观众荧光棒灯海轨 |')
    lines.append('| `CinemachineTrack` | 虚拟相机轨 |')
    lines.append('| `Campus.Live.Equipment.Timeline.LiveEquipmentPsylliumTrack` | 舞台纱幕（Psyllium）轨 |')
    lines.append('| `Campus.Live.Equipment.Timeline.LiveEquipmentDirectionalLightTrack` | 平行光轨 |')
    lines.append('| `Campus.Timeline.CampusSubtitleTrack` | 字幕轨 |')
    lines.append('| `Campus.Timeline.CampusVideoPlayerTrack` | 大屏视频轨 |')
    lines.append('| `UnityEngine.Timeline.AudioTrack` | 音频轨 |')
    lines.append('')
    lines.append('## 15 条 Timeline 明细')
    lines.append('')
    for tl in catalog['timelines']:
        lines.append(f"### {tl['name']}")
        lines.append('')
        lines.append(f"- 导演：`{tl['director_gameobject']}`（path_id {tl['director_path_id']}）")
        lines.append(f"- 轨道数：{tl['track_count']}（根轨 {tl['root_track_count']}）· 片段：{tl['clip_count']} · "
                     f"轨级 Marker：{tl['marker_count']} · Timeline 级 Cut：{tl['timeline_marker_count']}")
        # 轨道脚本类分布
        sc = Counter(tr['track_script'] for tr in tl['tracks'])
        lines.append('- 轨道构成：' + '；'.join(f"`{k}` ×{v}" for k, v in sc.most_common()))
        # 归位状态分布
        st = Counter(tr['m1_m9_status'] for tr in tl['tracks'])
        lines.append('- 还原状态：' + '；'.join(f"{k}={v}" for k, v in st.most_common()))
        # 时长
        spans = [tr['time_span'] for tr in tl['tracks'] if tr['time_span'][0] is not None]
        if spans:
            tmin = min(x[0] for x in spans)
            tmax = max((x[1] if x[1] is not None else x[0]) for x in spans)
            lines.append(f'- 时间跨度：{_fnum(tmin)}s ~ {_fnum(tmax)}s')
        lines.append('')
        # 前若干轨道详情表
        lines.append('| 轨道名 | 脚本类 | 绑定类型 | 绑定目标 | 片段 | Marker | 状态 |')
        lines.append('| --- | --- | --- | --- | --- | --- | --- |')
        for tr in tl['tracks'][:60]:
            bt = tr['binding_target']
            if bt:
                btstr = bt.get('full_path') or bt['name'] or f"({bt['type']}#{bt['path_id']})"
                btstr += f" [{bt['type']}#{bt['path_id']}]"
            else:
                btstr = '—'
            lines.append(f"| {tr['track_name'] or '—'} | `{tr['track_script']}` | {tr['binding_type']} | "
                         f"{btstr} | {tr['clip_count']} | {tr['marker_count']} | {tr['m1_m9_status']} |")
        if len(tl['tracks']) > 60:
            lines.append(f"| … | 其余 {len(tl['tracks']) - 60} 轨详见 JSON | | | | | |")
        lines.append('')
    path.write_text('\n'.join(lines), encoding='utf-8')
    print(f'  -> {path}')


if __name__ == '__main__':
    raise SystemExit(main())
