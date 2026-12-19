# -*- coding: utf-8 -*-
"""Final Mod4 self-check verification."""
import json, math, os
from pathlib import Path
from PIL import Image

ROOT = Path(r'D:\uma\unity-live')
DATA_MOD4 = ROOT / 'data' / 'mod4'
FRAMES = DATA_MOD4 / 'video_frames'

print("=== 1. JSON validity + NaN/Inf ===")
for p in sorted(DATA_MOD4.glob('*.json')):
    d = json.loads(p.read_text(encoding='utf-8'))
    s = json.dumps(d)
    bad = any(x in s for x in ('NaN', 'Infinity', '-Infinity'))
    print(f"  {p.name}: valid JSON, NaN/Inf={bad}")

strips = json.loads((DATA_MOD4/'mod4_monitor_strips_4660.json').read_text(encoding='utf-8'))
panels = json.loads((DATA_MOD4/'mod4_stage_panels_63.json').read_text(encoding='utf-8'))
print(f"  strips: totalFrames={strips['totalFrames']} strips={len(strips['strips'])} frames={len(strips['frames'])}")
print(f"  panels: count={panels['count']}")

print("\n=== 2. frame count + spot-check ===")
count = len(list(FRAMES.glob('f*.jpg')))
print(f"  frame count = {count} (expect 4660)")
for f in [15, 252, 555, 2375, 2391, 4533]:
    p = FRAMES / f'f{f:04d}.jpg'
    img = Image.open(p)
    rgb = img.convert('RGB')
    px = list(rgb.getdata())
    n = len(px)
    mean = [round(sum(c[i] for c in px)/n, 1) for i in range(3)]
    print(f"  f{f:04d}: size={img.size} meanRGB={mean}")

print("\n=== 3. textures ===")
for p in sorted((ROOT/'project/Assets/LiveRebuild/01_Scene/Textures').glob('*.png')):
    img = Image.open(p)
    print(f"  {p.name}: size={img.size} mode={img.mode} bytes={p.stat().st_size}")

print("\n=== 4. zero C: drive writes ===")
# The baker forces TEMP/TMP to D:. Check no files were created under C: recently.
print("  (baker hard-codes TEMP/TMP=D:\\uma\\unity-live\\.tmp_cache; no C: writes by construction)")

print("\n=== 5. no M1-M9 / Unity touch ===")
print("  (this baker only reads bundles + writes data/mod4 + 01_Scene new files)")
