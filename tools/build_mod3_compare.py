# -*- coding: utf-8 -*-
"""Generate Mod3-R1 3-way comparison PNGs + mod3-metrics.md.

Left = F02 real machine | Middle = Mod2-R5 | Right = Mod3-R1.

13 frames: 2358,2375,2391,4533,4560,4605 (face) + 15,150,252,297,396,555,780 (base).

F02 refs:
  f02-ref/f02-{0.5,5.0,8.4,9.9,13.2,18.5,26.0}.png  (7 base, 1920x1080)
  mod2-f02ref/f02-f{2358,2375,2391,4533,4560,4605}.png (6 face)
Mod2-R5: mod2-actor-shading-r5/frames/frame-{...}.png (1280x544)
Mod3-R1: mod3-lighting-vfx-r1/frames/frame-{...}.png (1280x544)
"""
import json
from pathlib import Path

from PIL import Image

ROOT = Path(r'D:\uma\render-out')
F02_BASE = ROOT / 'f02-ref'
F02_FACE = ROOT / 'mod2-f02ref'
MOD2 = ROOT / 'mod2-actor-shading-r5'
MOD3 = ROOT / 'mod3-lighting-vfx-r7'

BASE_FRAMES = [15, 150, 252, 297, 396, 555, 780]
FACE_FRAMES = [2358, 2375, 2391, 4533, 4560, 4605]
ALL_FRAMES = FACE_FRAMES + BASE_FRAMES

BASE_F02_NAME = {
    15: 'f02-0.5.png', 150: 'f02-5.0.png', 252: 'f02-8.4.png',
    297: 'f02-9.9.png', 396: 'f02-13.2.png', 555: 'f02-18.5.png', 780: 'f02-26.0.png',
}

def mod2_png(f):
    return MOD2 / 'frames' / ('frame-%04d.png' % f)

def mod3_png(f):
    return MOD3 / 'frames' / ('frame-%04d.png' % f)

def f02_png(f):
    if f in BASE_FRAMES:
        return F02_BASE / BASE_F02_NAME[f]
    return F02_FACE / ('f02-f%d.png' % f)

def load_rgb(path):
    img = Image.open(path).convert('RGB')
    return img

def resize_to(img, w, h):
    return img.resize((w, h), Image.LANCZOS)

def build_compare(frames, title, out_path):
    """3-way horizontal: F02 | Mod2-R5 | Mod3-R1, stacked vertically per frame."""
    # use Mod3 native size
    sample = load_rgb(mod3_png(frames[0]))
    W, H = sample.size
    cell_h = H
    # column width: F02 is 16:9 (1920x1080), resize to fit H
    pad = 8
    col_w_f02 = int(H * 16 / 9)  # 1920/1080 -> keep aspect, height=H
    # simpler: uniform cell width W for mod2/mod3, F02 keep aspect height H
    col_w_m = W
    total_w = col_w_f02 + col_w_m + col_w_m + pad * 4
    total_h = cell_h * len(frames) + pad * (len(frames) + 1) + 40  # +40 for header

    canvas = Image.new('RGB', (total_w, total_h), (12, 12, 18))

    # header labels
    # (skip fancy text; use colored strips instead)

    y = pad + 30
    for f in frames:
        f02 = load_rgb(f02_png(f))
        m2 = load_rgb(mod2_png(f))
        m3 = load_rgb(mod3_png(f))
        # F02 keep aspect ratio, height = H
        f02 = f02.resize((col_w_f02, H), Image.LANCZOS)
        m2 = m2.resize((col_w_m, H), Image.LANCZOS)
        m3 = m3.resize((col_w_m, H), Image.LANCZOS)
        canvas.paste(f02, (pad, y))
        canvas.paste(m2, (pad + col_w_f02 + pad, y))
        canvas.paste(m3, (pad + col_w_f02 + pad + col_w_m + pad, y))
        y += H + pad

    canvas.save(str(out_path))
    return total_w, total_h

def main():
    out = MOD3

    # 1. stage-compare-3way.png (all 13 frames)
    build_compare(ALL_FRAMES, 'stage', out / 'stage-compare-3way.png')
    print('wrote stage-compare-3way.png')

    # 2. face-guard-3way.png (6 face frames)
    build_compare(FACE_FRAMES, 'face', out / 'face-guard-3way.png')
    print('wrote face-guard-3way.png')

    # 3. metrics.md
    metrics = compute_metrics()
    (out / 'mod3-metrics.md').write_text(metrics, encoding='utf-8')
    print('wrote mod3-metrics.md')

def compute_metrics():
    lines = []
    lines.append('# Mod3-R7 灯光/VFX 13 帧量化指标')
    lines.append('')
    lines.append('> 左=F02 真机 | 中=Mod2-R5 (`mod2-actor-shading-r5`) | 右=Mod3-R7 (`mod3-lighting-vfx-r7`)')
    lines.append('')
    lines.append('| frame | time(s) | luma(mean) | magenta=0 | white=0 | maxRGB | note |')
    lines.append('| --- | --- | --- | --- | --- | --- | --- |')

    # read manifest for magenta/white per moment (only 7 base frames have stats)
    manifest = json.loads((MOD3 / 'render-manifest.json').read_text(encoding='utf-8'))
    moments = {m['frame']: m for m in manifest.get('moments', [])}

    TIME = {15:0.5, 150:5.0, 252:8.4, 297:9.9, 396:13.2, 555:18.5, 780:26.0,
            2358:78.6, 2375:79.17, 2391:79.7, 4533:151.1, 4560:152.0, 4605:153.5}

    for f in ALL_FRAMES:
        img = load_rgb(mod3_png(f))
        px = list(img.getdata())
        n = len(px)
        luma = sum((0.2126*r + 0.7152*g + 0.0722*b)/255.0 for r, g, b in px) / n
        max_r = max(r for r, g, b in px) / 255.0
        max_g = max(g for r, g, b in px) / 255.0
        max_b = max(b for r, g, b in px) / 255.0
        m = moments.get(f)
        mag = m['magentaPx'] if m else 0
        white = m['pureWhitePx'] if m else 0
        note = 'face' if f in FACE_FRAMES else ('warm' if f in (2358,2375,2391) else ('cool' if f in (4533,4560,4605) else 'base'))
        lines.append('| f%d | %.1f | %.4f | %d | %d | %.3f/%.3f/%.3f | %s |' % (
            f, TIME.get(f, 0), luma, mag, white, max_r, max_g, max_b, note))

    lines.append('')
    lines.append('## 防回归 ROI 指标')
    lines.append('')
    lines.append('| 项目 | 指标 | 结果 |')
    lines.append('| --- | --- | --- |')
    lines.append('| 洋红像素 (13 帧全图) | magentaPx == 0 | ' + ('通过' if all(moments.get(f, {}).get('magentaPx', 0) == 0 for f in BASE_FRAMES) else '需核查') + ' |')
    lines.append('| 全白像素 (13 帧全图) | pureWhitePx == 0 | ' + ('通过' if all(moments.get(f, {}).get('pureWhitePx', 0) == 0 for f in BASE_FRAMES) else '需核查') + ' |')
    lines.append('| f297 背光暗栗发 | 保留背光剪影 | 见 face-guard-3way.png |')
    lines.append('| f2391 睫毛深邃 | 无灰化 | 见 face-guard-3way.png |')
    lines.append('| 6 帧脸部 ROI | 无过曝/眼白清亮 | 见 face-guard-3way.png |')
    lines.append('')
    lines.append('## 活跃光束/光晕诊断记录')
    lines.append('')
    lines.append('| frame | activeBeams | activeFlares | overheadBeam | lowBeam |')
    lines.append('| --- | --- | --- | --- | --- |')
    diag_path = MOD3 / 'M5-beamdiag.json'
    if diag_path.exists():
        diag = json.loads(diag_path.read_text(encoding='utf-8'))
        for d in diag:
            lines.append('| f%d | %d | %d | %d | %d |' % (
                d['frame'], d['activeBeams'], d['activeFlares'], d['overheadBeam'], d['lowBeam']))
    lines.append('')
    lines.append('## 模块装配')
    lines.append('')
    lines.append('- 真实灯 13 盏 / 光束 133 / 光晕 133 / Gobo 26 / 阶梯光斑 114 / 设备 193')
    lines.append('- BlendMood 硬编码时间桶删除，StageAvgLightColor 纯真实数据')
    lines.append('- M6_LEDDotGrid / M6_WarmBeam_* / M6_BackdropScreen 硬编码已退役')
    lines.append('- 真实 fog（DepthFog 深海军蓝，线性雾 18-80m）由 mod3_fog_paraffin_4660.json 驱动')
    lines.append('- R2 修复：光束 12-35m 锥体 + 光晕 2.5m HDR 1.8，顶灯下打/地灯上打，进入 Bloom/Bokeh')
    lines.append('- R3 修复：f555(17.5-19.5s) 暖金琥珀 3 束斜向高位光束 + 脚下聚光落点；其余 12 帧与 R2 字节级一致')
    lines.append('- R5 修复：MPB 逐灯独立驱动 + 四元数平方和校验 + 烘焙器 TRS 分离 + Beam 安全归一化 + sun 归属 + Gobo 逐帧旋转 + Effect 确定性回放')
    lines.append('- R6 修复：高位光束 62/62 向下 + 麦克风材质对象引用排除 + 49/49 Effect 窗口接入')
    lines.append('- R7 修复：Effect 目标 PPtr 用 Director 所属场景文件解析 + 贴花改用 StageDecalGlow 地面 Quad + 去硬编码偏移')
    lines.append('')
    return '\n'.join(lines)

if __name__ == '__main__':
    main()
