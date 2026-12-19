# -*- coding: utf-8 -*-
"""M7 pixel self-check: verify crowd sea + beams are visible in rendered frames."""
import json
from PIL import Image

OUT = r"D:\uma\render-out\m7-crowd"
FRAMES = [("f015-0.5s.png", 0.5), ("f252-8.4s.png", 8.4),
          ("f297-9.9s.png", 9.9), ("f396-13.2s.png", 13.2)]

def stats(name):
    im = Image.open(OUT + "\\" + name).convert("RGB")
    w, h = im.size
    px = im.load()
    magenta = white = 0
    # region stats
    upper_nonblack = 0; upper_total = 0
    cyan = 0; blue = 0
    rsum = gsum = bsum = 0
    for y in range(h):
        for x in range(w):
            r, g, b = px[x, y]
            rsum += r; gsum += g; bsum += b
            if r > 200 and b > 200 and g < 40: magenta += 1
            if r > 250 and g > 250 and b > 250: white += 1
            # 观众区：上半部（y < 0.55h）且排除纯黑
            if y < int(h * 0.55):
                upper_total += 1
                if r + g + b > 24: upper_nonblack += 1
            # 青蓝光束/光晕：b 明显高于 r 且整体亮
            if b > 110 and b > r + 40 and g > 40:
                cyan += 1
            elif b > 90 and r < 60 and g > 45 and g < 150:
                blue += 1
    total = w * h
    return {
        "size": "%dx%d" % (w, h),
        "magenta": magenta,
        "white": white,
        "meanRGB": (round(rsum/total/255, 4), round(gsum/total/255, 4), round(bsum/total/255, 4)),
        "upper_nonblack_frac": round(upper_nonblack / max(upper_total,1), 4),
        "cyan_px": cyan,
        "blue_px": blue,
    }

print("=== M7 rendered frame pixel self-check ===")
for name, t in FRAMES:
    s = stats(name)
    print("%s  t=%.1fs" % (name, t))
    print("   magenta=%d white=%d meanRGB=%s upperNonBlack=%.3f cyan=%d blue=%d"
          % (s["magenta"], s["white"], s["meanRGB"], s["upper_nonblack_frac"], s["cyan_px"], s["blue_px"]))

print("\n=== acceptance ===")
acc = {}
for name, t in FRAMES:
    s = stats(name)
    acc[name] = (s["magenta"] == 0)
all_magenta_zero = all(v for v in acc.values())
print("magentaZero(all frames) =", all_magenta_zero)
print("per-frame magenta:", acc)
