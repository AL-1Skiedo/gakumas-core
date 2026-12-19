# -*- coding: utf-8 -*-
"""Probe 21: full spd/offset/scale clip dump for scroll integration semantics."""
import json
from pathlib import Path

raw = open(r'D:\uma\unity-live\tools\_mod4_probe14.out',encoding='utf-8').read()
start = raw.find('{\n"S1"')
end = raw.find('=== VideoImage')
d = json.loads(raw[start:end].rstrip())

for s in ['S1','S2','S3','S4','T1','T2']:
    print(f"\n===== {s} =====")
    for sub in ['img','col','scale','spd','offset']:
        clips = d[s][sub]
        # print compact: start -> const (with attrs)
        line = []
        for c in clips:
            line.append(f"{c['start']:.2f}->{c['const']}({c['attrs']})")
        print(f"  {sub}: " + " | ".join(line))
