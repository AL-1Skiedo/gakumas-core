"""Verify the R4b normal-camera Volume, material and LUT observations."""

import argparse
from copy import deepcopy
import gzip
import hashlib
import json
import math
from pathlib import Path

import numpy as np


PROJECT = Path(__file__).resolve().parents[1]
RENDER = PROJECT.parent / "render-out"
FRAMES = (15, 555, 2100, 2375)
INPUT = "data/mod2_actor_post_4660.json"
SCHEMA = "task004-r4-post-processing/1"
URP = "UnityEngine.Rendering.Universal."
SHADERS = "Hidden/Universal Render Pipeline/"
COMPONENTS = {
    "ColorAdjustments": "postExposure contrast saturation hueShift colorFilter",
    "Tonemapping": "mode",
    "Bloom": "threshold intensity scatter tint highQualityFiltering",
    "DepthOfField": "mode focusDistance focalLength aperture",
    "ColorLookup": "texture contribution",
    "Vignette": "color center intensity smoothness rounded",
    "ColorCurves": "master red green blue hueVsHue hueVsSat satVsSat lumVsSat",
    "ShadowsMidtonesHighlights": "shadows midtones highlights shadowsStart shadowsEnd highlightsStart highlightsEnd",
}
UBER = "_Bloom_Params _Vignette_Params1 _Vignette_Params2 _Distortion_Params1 _Chroma_Params"
BUILDER = ("_ColorBalance _ColorFilter _ChannelMixerRed _ChannelMixerGreen _ChannelMixerBlue "
           "_HueSatCon _Lift _Gamma _Gain _Shadows _Midtones _Highlights _ShaHiLimits _SplitShadows _SplitHighlights")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def number(value):
    return type(value) in (int, float) and math.isfinite(value)


def finite_json(value):
    if isinstance(value, dict):
        return all(finite_json(item) for item in value.values())
    if isinstance(value, list):
        return all(finite_json(item) for item in value)
    return not isinstance(value, float) or math.isfinite(value)


def vector(value, axes="xyzw"):
    require(isinstance(value, dict) and set(value) == set(axes) and all(number(v) for v in value.values()),
            "Invalid material or Volume vector")
    return tuple(value[axis] for axis in axes)


def unique_map(rows, field):
    require(isinstance(rows, list) and all(isinstance(row, dict) and isinstance(row.get(field), str)
                                           and row[field] for row in rows), "Missing " + field)
    result = {row[field]: row for row in rows}
    require(len(result) == len(rows), "Duplicate " + field)
    return result


def volume_values(rows):
    stack = unique_map(rows, "type")
    result = {}
    for kind, component in stack.items():
        require(type(component.get("active")) is bool and component.get("isActive") in
                ("true", "false", "not-implemented"), "Missing Volume active state: " + kind)
        parameters = unique_map(component.get("parameters"), "name")
        result[kind] = {}
        for name, row in parameters.items():
            require(type(row.get("overrideState")) is bool and isinstance(row.get("type"), str)
                    and row["type"] and isinstance(row.get("valueJson"), str), "Missing Volume parameter: " + name)
            serialized = json.loads(row["valueJson"])
            require(isinstance(serialized, dict) and "m_Value" in serialized and finite_json(serialized)
                    and serialized.get("m_OverrideState") is row["overrideState"], "Invalid Volume parameter: " + name)
            result[kind][name] = serialized["m_Value"]
    for kind, keys in COMPONENTS.items():
        require(set(keys.split()) <= result.get(URP + kind, {}).keys(), "Missing Volume parameters: " + kind)
    return result


def material(row, shader, expected_vectors):
    require(isinstance(row, dict) and row.get("shader") == SHADERS + shader, "Missing shader: " + shader)
    keys = row.get("keywords")
    require(isinstance(keys, list) and all(isinstance(k, str) and k for k in keys)
            and len(set(keys)) == len(keys), "Missing or duplicate keywords: " + shader)
    params = vector(row.get("lutParams"))
    vectors = unique_map(row.get("vectors"), "name")
    require(set(expected_vectors.split()) <= vectors.keys(), "Missing material vectors: " + shader)
    for entry in vectors.values():
        vector(entry.get("value"))
    return set(keys), params


def verify_contract(doc, frame, source):
    require(doc.get("schema") == SCHEMA and doc.get("frame") == frame
            and doc.get("camera") == "All001_MainCamera" and doc.get("renderer") == URP + "UniversalRenderer"
            and type(doc.get("cameraId")) is int and doc["cameraId"] != 0
            and doc.get("cameraPostProcessing") is True and doc.get("observation"), "Wrong post-processing observation")
    require(doc.get("gradingMode") == "LowDynamicRange" and doc.get("lutSize") == 32,
            "Unexpected R4b URP grading profile")
    stack = volume_values(doc.get("volume"))
    uber, builder = doc.get("uber"), doc.get("builder")
    keywords, grading = material(uber, "UberPost", UBER)
    builder_keywords, build = material(builder, "LutBuilderLdr", BUILDER)
    require({"_TONEMAP_ACES", "_BLOOM_HQ"} <= keywords and not {"_HDR_GRADING", "_TONEMAP_NEUTRAL"} & keywords
            and not {"_TONEMAP_ACES", "_TONEMAP_NEUTRAL"} & builder_keywords, "ACES/LDR keyword routing differs")
    actual = stack[URP + "ColorAdjustments"]
    expected = source["ColorAdjustments"]
    keys = ("postExposure", "contrast", "saturation", "hueShift")
    for key in keys:
        require(number(actual[key]) and math.isclose(actual[key], expected[key], abs_tol=1e-5),
                "M6 ColorAdjustments source mismatch: " + key)
    require(np.allclose(vector(actual["colorFilter"], "rgba"), expected["colorFilter"], rtol=0, atol=1e-6),
            "M6 ColorAdjustments colorFilter mismatch")
    require(grading[:3] == (1 / 1024, 1 / 32, 31) and math.isclose(grading[3], math.exp2(actual["postExposure"]), rel_tol=1e-6)
            and build[:3] == (32, 0.5 / 1024, 0.5 / 32) and math.isclose(build[3], 32 / 31, rel_tol=1e-6),
            "URP LUT sampling or exposure parameters mismatch")
    require(stack[URP + "Tonemapping"]["mode"] == 2, "Unexpected ACES Volume state")
    user = uber["userLut"]
    user_params = vector(uber.get("userLutParams"))
    user_mip = uber.get("userLutMip0")
    require(type(user.get("present")) is bool, "Missing user LUT presence")
    if user["present"]:
        require(user.get("dimension") == "Tex2D" and user.get("id") not in (None, 0)
                and type(user.get("width")) is int and type(user.get("height")) is int
                and (user["width"], user["height"]) == (1024, 32) and isinstance(user_mip, dict) and user_mip.get("file"),
                "Present user LUT has no Tex2D mip")
        contribution = stack[URP + "ColorLookup"]["contribution"]
        require(user_params == (0, 0, 0, 0) or (user_params[:3] == (1 / 1024, 1 / 32, 31)
                and math.isclose(user_params[3], contribution, rel_tol=1e-6) and contribution > 0), "Wrong user LUT parameters")
    else:
        empty_mip = user_mip is None or (isinstance(user_mip, dict)
                    and not any(user_mip.get(k) for k in ("file", "sha256", "rawSha256", "width", "height", "bytes")))
        require(user_params == (0, 0, 0, 0) and user.get("id") == 0 and empty_mip
                and stack[URP + "ColorLookup"]["contribution"] == 0, "Absent user LUT evidence inconsistent")

    lut = doc["lut"]
    owners = [lut[name] for name in ("rendererOwner", "builderOwner", "postProcessOwner")]
    owner = owners[0]
    require(lut.get("ownersAgree") is True and all(view == owner for view in owners)
            and owner.get("present") is True and type(owner.get("id")) is int and owner["id"] != 0
            and (owner.get("width"), owner.get("height"), owner.get("dimension")) == (1024, 32, "Tex2D")
            and (owner.get("format"), owner.get("mipCount"), owner.get("filter"), owner.get("wrap"))
            == ("R8G8B8A8_UNorm", 1, "Bilinear", "Clamp"), "URP LUT owner descriptors differ")
    global_texture = lut["globalInternalLut"]
    observations = {
        "unavailable-after-render": global_texture.get("present") is False and global_texture.get("id") == 0,
        "global-texture-equals-pass-owner": global_texture == owner,
        "global-texture-differs-after-render": global_texture.get("present") is True
        and type(global_texture.get("id")) is int and global_texture["id"] not in (0, owner["id"]),
    }
    require(observations.get(lut.get("globalObservation"), False), "Global LUT label or identity mismatch")
    return dict(componentCount=len(stack), parameterCount=sum(map(len, stack.values())), exposureGain=grading[3],
                contrast=actual["contrast"], saturation=actual["saturation"], uberKeywords=sorted(keywords),
                builderKeywords=sorted(builder_keywords), globalObservation=lut["globalObservation"],
                userLutPresent=user["present"])


def verify_mip(folder, mip, filename="internal-lut-mip0.rgba32f.gz", internal=True):
    expected = 1024 * 32 * 16
    require(mip.get("file") == filename and
            (mip.get("width"), mip.get("height"), mip.get("bytes")) == (1024, 32, expected)
            and mip.get("format") == "little-endian RGBA32F, native AsyncGPUReadback row order", "Wrong LUT mip0 format")
    path = folder / mip["file"]
    require(sha(path) == mip.get("sha256"), "Wrong compressed LUT hash")
    with gzip.open(path, "rb") as stream:
        raw = stream.read(expected + 1)
    require(len(raw) == expected and hashlib.sha256(raw).hexdigest() == mip.get("rawSha256"), "Wrong raw LUT hash or size")
    rgb = np.frombuffer(raw, dtype="<f4").reshape(-1, 4)[:, :3]
    require(np.isfinite(rgb).all(), "Nonfinite LUT values")
    if internal:
        require(rgb.min() >= 0 and rgb.max() <= 1 and rgb.min() < rgb.max(), "Invalid actual internal LUT values")
    return mip["rawSha256"]


def verify_saved_frame(saved, expected_schema="task004-r4-saved-frame/1"):
    """Validate the auxiliary observations for a SavedFrame without rerendering."""
    cap = saved.doc
    frame = saved.frame
    require(cap.get("schema") == expected_schema and cap.get("arm") == "fixed" and cap.get("frame") == frame
            and cap.get("postProcessEvidenceFile") == "post-processing/evidence.json", "Wrong R4 capture identity")
    path = saved.folder / cap["postProcessEvidenceFile"]
    require(sha(path) == cap.get("postProcessEvidenceSha256"), "Wrong post-processing receipt hash")
    doc = read(path)
    source = read(PROJECT / INPUT)["frames"][frame]["params"]
    result = verify_contract(doc, frame, source)
    result.update(evidencePath=str(path), evidenceSha256=sha(path), gradingMode=doc["gradingMode"], lutSize=doc["lutSize"],
                  ownerLutRawSha256=verify_mip(path.parent, doc["lut"]["mip0"]),
                  scope="CPU pass/material/configuration and owner-texture GPU readback; production Draw uninspected.")
    if result["userLutPresent"]:
        result["userLutRawSha256"] = verify_mip(path.parent, doc["uber"]["userLutMip0"], "user-lut-mip0.rgba32f.gz", internal=False)
    return result


def self_test(doc, frame, source):
    verify_contract(doc, frame, source)
    rejected = []
    for key, invalid in (("schema", None), ("builder", {}), ("uber", {}),
                         ("volume", [{"type": "fake", "active": True, "isActive": "true", "parameters": []}]),
                         ("globalObservation", "invalid-label")):
        test = deepcopy(doc)
        target = test["lut"] if key == "globalObservation" else test
        if key == "schema":
            del target[key]
        else:
            target[key] = invalid
        try:
            verify_contract(test, frame, source)
        except ValueError as error:
            rejected.append({"case": key, "reason": str(error)})
        else:
            raise ValueError("Accepted invalid post-processing evidence: " + key)
    return rejected


def main():
    from types import SimpleNamespace

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=RENDER / "task004_actor_r4/run-20261210-r4b")
    parser.add_argument("--out", type=Path, default=RENDER / "_codex_sync/TASK004-R4-POST-CONTRACT-CHECK.json")
    args = parser.parse_args()
    fixed = args.root / "fixed"
    queue_path = args.root / "queue-fixed.json"
    queue = read(queue_path)
    require(queue.get("queueExitCode") == 0 and queue.get("queueExecuteMethod") == "Task004R3Diagnostics.RunR4Volume"
            and Path(queue["outputDirectory"]).resolve() == fixed.resolve(), "Expected the successful R4 Volume queue")
    input_path = PROJECT / INPUT
    require(sha(input_path) == queue["inputSha256"][INPUT], "M6 source file changed from run input")
    source = read(input_path)["frames"]
    receipt = dict(schema="task004-r4-post-contract-check/1", status="POST_CONTRACT_CHECKS_PASSED", frames={},
                   verifierSha256=sha(Path(__file__)), queueSha256=sha(queue_path), sourceSha256=sha(input_path),
                   scope="Unity CPU pass/material/configuration observations and owner-texture GPU readback; individual production Draw and F02 not attested.")
    for frame in FRAMES:
        folder = fixed / "diagnostics" / f"f{frame:04d}"
        cap_path = folder / "capture.json"
        cap = read(cap_path)
        result = verify_saved_frame(SimpleNamespace(folder=folder, frame=frame, doc=cap))
        result["captureSha256"] = sha(cap_path)
        receipt["frames"][str(frame)] = result
    receipt["rejectedSyntheticCases"] = self_test(read(Path(result["evidencePath"])), frame, source[frame]["params"])
    with args.out.open("x", encoding="utf-8") as output:
        json.dump(receipt, output, indent=2, ensure_ascii=False, allow_nan=False)
        output.write("\n")
    print(receipt["status"], args.out)


if __name__ == "__main__":
    main()
