# -*- coding: utf-8 -*-
"""M7 probe v7: crowd texture m_StreamData / external resource refs + all asset names."""
import base64, io, json
import UnityPy
UnityPy.config.FALLBACK_UNITY_VERSION = '2022.3.21f1'

INPUTS = json.load(open(r"D:\uma\unity-live\bundle-inputs.d-drive.json", encoding="utf-8"))
BY_KEY = {b["key"]: b for b in INPUTS["bundles"]}

def restore(rec):
    data = bytearray(open(rec["path"], "rb").read())
    if rec.get("prefix"):
        head = base64.b64decode(rec["prefix"])
        data[:len(head)] = head
    return bytes(data)

env = UnityPy.load(io.BytesIO(restore(BY_KEY["crw_mdl_mix_00-02_00"])))
print("=== ALL objects (type, name, path_id) ===")
for obj in env.objects:
    nm = "?"
    try:
        r = obj.read()
        nm = getattr(r, "m_Name", None) or "?"
    except Exception as e:
        nm = "ERR:" + repr(e)[:40]
    print("  %-14s path_id=%s  name=%s" % (obj.type.name, obj.path_id, nm))

print("\n=== Texture2D stream data ===")
for obj in env.objects:
    if obj.type.name != "Texture2D":
        continue
    try:
        t = obj.read()
        nm = t.m_Name
        sd = getattr(t, "m_StreamData", None)
        has_data = getattr(t, "image data", None) is not None
        sdinfo = "?"
        if sd is not None:
            sdinfo = "path=%s offset=%s size=%s" % (getattr(sd, "path", "?"), getattr(sd, "offset", "?"), getattr(sd, "size", "?"))
        print("  %s  %dx%d  fmt=%s  streamData=%s" % (nm, t.m_Width, t.m_Height, getattr(t, "m_TextureFormat", "?"), sdinfo))
    except Exception as e:
        print("  ERR", obj.path_id, repr(e))
