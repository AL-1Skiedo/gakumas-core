# -*- coding: utf-8 -*-
"""M7 spatial check: locate colored (penlight/beam) pixels per frame region."""
from PIL import Image

OUT = r"D:\uma\render-out\m7-crowd"
FRAMES = ["f015-0.5s.png", "f252-8.4s.png", "f297-9.9s.png", "f396-13.2s.png"]

def region_analysis(name):
    im = Image.open(OUT + "\\" + name).convert("RGB")
    w, h = im.size
    px = im.load()
    # 3x2 grid regions
    gcols, grows = 3, 2
    cw, ch = w // gcols, h // grows
    rows = []
    for gy in range(grows):
        for gx in range(gcols):
            bright = 0; cyan = 0; blue = 0; magenta = 0
            for y in range(gy*ch, min((gy+1)*ch, h)):
                for x in range(gx*cw, min((gx+1)*cw, w)):
                    r, g, b = px[x, y]
                    if r+g+b > 90: bright += 1
                    if b > 110 and b > r+40 and g > 40: cyan += 1
                    elif b > 90 and r < 60 and 45 < g < 150: blue += 1
                    if r > 200 and b > 200 and g < 40: magenta += 1
            rows.append((gx, gy, bright, cyan, blue, magenta))
    return w, h, rows

for name in FRAMES:
    w, h, rows = region_analysis(name)
    print("=== %s (%dx%d) ===" % (name, w, h))
    for gx, gy, bright, cyan, blue, mag in rows:
        print("  region(%d,%d) bright=%6d cyan=%6d blue=%6d magenta=%d" % (gx, gy, bright, cyan, blue, mag))
    print()
