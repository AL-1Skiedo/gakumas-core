# -*- coding: utf-8 -*-
"""M7 probe: camera pose at key frames from shots.json + motion.bin."""
import json, struct, math

root = r"D:\uma\unity-live"
shots = json.load(open(root + r"\shots.json", encoding="utf-8"))
motion = struct.unpack("<%df" % (1174560 // 4), open(root + r"\motion.bin", "rb").read())

FRAMES = [15, 252, 297, 396]
for f in FRAMES:
    t = f / 30.0
    s = None
    for shot in shots["shots"]:
        if t >= shot["start"]:
            s = shot
    a = s["animation"]
    cf = max(0, min(a["frames"]-1, ((t - a["start"])*a["speed"] + a["clipIn"] - a["firstTime"])*a["fps"]))
    lo = int(cf); hi = min(lo+1, a["frames"]-1); lerp = cf - lo
    def rd(k):
        return motion[(a["frameOffset"]+lo)*8+k]*(1-lerp) + motion[(a["frameOffset"]+hi)*8+k]*lerp
    px, py, pz = rd(0), rd(1), rd(2)
    qx, qy, qz, qw = rd(3), rd(4), rd(5), rd(6)
    focal = rd(7)
    # forward = q * (0,0,1)
    fx = 2*(qx*qz + qw*qy); fy = 2*(qy*qz - qw*qx); fz = 1 - 2*(qx*qx + qy*qy)
    print("f%-3d t=%.2f shot=%-28s pos=(%7.2f,%6.2f,%7.2f) fwd=(%6.3f,%6.3f,%6.3f) focal=%.1f"
          % (f, t, s["name"], px, py, pz, fx, fy, fz, focal))
