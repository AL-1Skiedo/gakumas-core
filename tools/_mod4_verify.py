# -*- coding: utf-8 -*-
import json
from collections import Counter

# panels
d = json.load(open(r'D:\uma\unity-live\data\mod4\mod4_stage_panels_63.json',encoding='utf-8'))
c = Counter(p['resolvedPrefab'] for p in d['recoveredPanels'])
print("=== panel breakdown ===")
for k, v in sorted(c.items()):
    print(f"  {k}: {v}")
print("skippedUnrecoverable:", d['skippedUnrecoverable'])
print("alreadyPlaced:", d['alreadyPlaced'])

# strips: check key frames against blueprint
s = json.load(open(r'D:\uma\unity-live\data\mod4\mod4_monitor_strips_4660.json',encoding='utf-8'))
print("\n=== strip keyframe check ===")
for f in [15, 150, 252, 780, 2375, 4560]:
    fr = s['frames'][f]
    print(f"  f{f}:")
    for i, st in enumerate(fr['strips']):
        name = s['strips'][i]['name']
        col = st['col']; spd = st['scrollSpeed']
        print(f"    {name}: col={col} spd={spd}")
