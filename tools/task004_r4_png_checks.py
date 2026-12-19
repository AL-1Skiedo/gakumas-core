"""从实际后期线性 RT 独立验收 R4 RGB8 PNG。"""

import hashlib
import io
import json
from pathlib import Path
import struct
import tempfile
import zlib

import numpy as np
from PIL import Image, PngImagePlugin


PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def _png_chunks(data):
    if not data.startswith(PNG_SIGNATURE):
        raise ValueError("invalidPNGSignature")

    chunks = []
    offset = len(PNG_SIGNATURE)
    while offset + 12 <= len(data):
        length, name = struct.unpack_from(">I4s", data, offset)
        chunk_end = offset + 8 + length
        if length > 0x7FFFFFFF or chunk_end + 4 > len(data):
            raise ValueError("invalidPNGChunkLength")
        stored_crc = struct.unpack_from(">I", data, chunk_end)[0]
        if zlib.crc32(data[offset + 4:chunk_end]) != stored_crc:
            raise ValueError("invalidPNGChunkCRC")
        chunks.append((name, data[offset + 8:chunk_end]))
        offset = chunk_end + 4
        if name == b"IEND":
            if length or offset != len(data):
                raise ValueError("invalidPNGEnd")
            return chunks

    raise ValueError("missingPNGEnd")


def _srgb(linear):
    return np.where(linear <= 0.0031308, 12.92 * linear,
                    1.055 * np.power(linear, 1 / 2.4) - 0.055)


def check_display_png(path, linear_rgb_top_down, raw=False):
    """比较 PNG 原始像素码值与顶行在前的 H×W×3 浮点 RT，返回验收记录。"""
    result = {"passed": False, "raw": bool(raw)}
    try:
        linear = np.asarray(linear_rgb_top_down)
    except (TypeError, ValueError):
        return dict(result, reason="invalidRTShape")
    if linear.ndim != 3 or linear.shape[2] != 3 or 0 in linear.shape:
        return dict(result, reason="invalidRTShape")
    if linear.dtype.kind != "f" or linear.dtype.itemsize not in (4, 8):
        return dict(result, reason="invalidRTDtype")
    if not np.isfinite(linear).all():
        return dict(result, reason="nonFiniteRT")

    try:
        data = Path(path).read_bytes()
        chunks = _png_chunks(data)
    except OSError:
        return dict(result, reason="cannotReadPNG")
    except ValueError as error:
        return dict(result, reason=str(error))

    names = [name for name, _ in chunks]
    header = chunks[0][1]
    if names[0] != b"IHDR" or names.count(b"IHDR") != 1 or len(header) != 13:
        return dict(result, reason="invalidPNGIHDR")
    if b"IDAT" not in names:
        return dict(result, reason="missingPNGIDAT")
    width, height, depth, color_type, compression, filters, interlace = struct.unpack(">IIBBBBB", header)
    if (height, width) != linear.shape[:2]:
        return dict(result, reason="pngRTShapeMismatch")
    if (depth, color_type, compression, filters) != (8, 2, 0, 0) or interlace not in (0, 1):
        return dict(result, reason="pngMustBeRGB8")
    if b"tRNS" in names:
        return dict(result, reason="pngHiddenTransparency")
    if any(name in names for name in (b"acTL", b"fcTL", b"fdAT")):
        return dict(result, reason="pngMustBeSingleImage")

    result["srgbTagCount"] = names.count(b"sRGB")
    if not raw:
        if result["srgbTagCount"] != 1:
            return dict(result, reason="invalidSRGBTagCount")
        srgb_index = names.index(b"sRGB")
        if chunks[srgb_index][1] != b"\x00" or not 0 < srgb_index < names.index(b"IDAT"):
            return dict(result, reason="invalidSRGBTag")
    forbidden_color_chunks = (b"gAMA", b"iCCP", b"cHRM")
    if raw:
        forbidden_color_chunks += (b"sRGB",)
    if any(name in names for name in forbidden_color_chunks):
        return dict(result, reason="conflictingPNGColorMetadata")

    try:
        with Image.open(io.BytesIO(data)) as image:
            if image.format != "PNG" or image.mode != "RGB" or "transparency" in image.info:
                return dict(result, reason="pngMustDecodeAsOpaqueRGB")
            actual = np.asarray(image, dtype=np.float64)
    except (OSError, ValueError, SyntaxError, Image.DecompressionBombError):
        return dict(result, reason="cannotDecodePNG")

    linear = np.clip(linear.astype(np.float64, copy=False), 0, 1)
    result["width"] = width
    result["height"] = height
    if raw:
        result["maxAbsCodeError"] = float(np.abs(actual - 255 * linear).max())
        if result["maxAbsCodeError"] > 0.501:
            return dict(result, reason="rawQuantizationMismatch")
    else:
        once = _srgb(linear)
        result["maxAbsCodeError"] = float(np.abs(actual - np.rint(255 * once)).max())
        result["zeroEncodeMaxAbsCodeError"] = float(np.abs(actual - np.rint(255 * linear)).max())
        result["doubleEncodeMaxAbsCodeError"] = float(np.abs(actual - np.rint(255 * _srgb(once))).max())
        if result["maxAbsCodeError"] > 1:
            return dict(result, reason="oneEncodeMismatch")
        if min(result["zeroEncodeMaxAbsCodeError"], result["doubleEncodeMaxAbsCodeError"]) <= 1:
            return dict(result, reason="cannotDistinguishZeroOrDoubleEncode")
    return dict(result, passed=True)


def self_test():
    """通过独立的合成 PNG 验证门槛和拒绝分支，并保留合成报告。"""
    project = Path(__file__).resolve().parents[1]
    samples = Path(tempfile.mkdtemp(prefix="task004-r4-png-synthetic-", dir=project / ".tmp_cache"))
    values = np.array([0, 0.0019, 0.0031307, 0.0031309, 0.018, 0.18, 0.5, 1], dtype=np.float32)
    # 固定参考码独立于验收函数，包含分段阈值附近与线性量化易丢失的暗部。
    reference = np.array([0, 6, 10, 10, 36, 118, 188, 255], dtype=np.uint8)
    def patch_rgb(codes):
        row = np.stack([codes, codes[::-1], codes], axis=-1)
        return np.stack([row, row[::-1]])

    linear = patch_rgb(values)
    once = patch_rgb(reference)
    raw_codes = np.rint(255 * linear.astype(np.float64)).astype(np.uint8)
    results = {}

    def save(name, codes, *, tag=True, extras=()):
        path = samples / f"{name}.png"
        metadata = PngImagePlugin.PngInfo()
        if tag:
            metadata.add(b"sRGB", b"\x00")
        for chunk, payload in extras:
            metadata.add(chunk, payload)
        Image.fromarray(codes).save(path, pnginfo=metadata)
        return path

    def run(name, path, rt, expected=None, raw=False):
        observed = check_display_png(path, rt, raw=raw)
        results[name] = dict(observed, expectedReason=expected, matched=(
            observed["passed"] == (expected is None) and observed.get("reason") == expected))

    good = save("once-srgb", once)
    run("onceSrgb", good, linear)
    run("clampedRT64", good, np.where(linear == 0, -0.1, np.where(linear == 1, 4, linear)).astype(np.float64))
    run("wrongRowOrder", good, linear[::-1], "oneEncodeMismatch")
    for delta, expected in ((1, None), (2, "oneEncodeMismatch")):
        changed = once.copy()
        changed[0, 5, 2] += delta
        run(f"codeError{delta}", save(f"code-error-{delta}", changed), linear, expected)

    # 0.0019 先量化会从期望码 6 变为 0，分段阈值附近两点会从 10 变为 13。
    early = patch_rgb(np.array([0, 0, 13, 13, 38, 118, 188, 255], dtype=np.uint8))
    run("earlyDarkQuantization", save("early-dark-quantization", early), linear, "oneEncodeMismatch")
    run("zeroEncode", save("zero-encode", raw_codes), linear, "oneEncodeMismatch")
    double = patch_rgb(np.array([0, 43, 57, 57, 106, 181, 223, 255], dtype=np.uint8))
    run("doubleEncode", save("double-encode", double), linear, "oneEncodeMismatch")
    raw = save("raw-without-srgb", raw_codes, tag=False)
    run("legacyRaw", raw, linear, raw=True)
    run("rawWithSrgb", save("raw-with-srgb", raw_codes), linear, "conflictingPNGColorMetadata", raw=True)
    once_untagged = save("once-without-srgb", once, tag=False)
    run("rawMismatch", once_untagged, linear, "rawQuantizationMismatch", raw=True)
    run("missingSrgb", once_untagged, linear, "invalidSRGBTagCount")
    run("wrongSrgbIntent", save("wrong-srgb-intent", once, tag=False, extras=((b"sRGB", b"\x01"),)),
        linear, "invalidSRGBTag")
    run("conflictingGamma", save("conflicting-gamma", once, extras=((b"gAMA", struct.pack(">I", 100000)),)),
        linear, "conflictingPNGColorMetadata")
    chromaticities = struct.pack(">8I", 34567, 35850, 64000, 33000, 30000, 60000, 15000, 6000)
    run("conflictingChromaticities", save("conflicting-chromaticities", once, extras=((b"cHRM", chromaticities),)),
        linear, "conflictingPNGColorMetadata")

    good_bytes = good.read_bytes()
    srgb_start = good_bytes.index(b"sRGB") - 4
    srgb_end = srgb_start + 13
    srgb_chunk = good_bytes[srgb_start:srgb_end]
    duplicate = samples / "duplicate-srgb.png"
    duplicate.write_bytes(good_bytes[:srgb_start] + srgb_chunk + good_bytes[srgb_start:])
    run("duplicateSrgb", duplicate, linear, "invalidSRGBTagCount")
    late = samples / "late-srgb.png"
    late.write_bytes(good_bytes[:srgb_start] + good_bytes[srgb_end:-12] + srgb_chunk + good_bytes[-12:])
    run("lateSrgb", late, linear, "invalidSRGBTag")
    crc_offset = good_bytes.index(b"sRGB") + 5
    bad_crc = samples / "bad-crc.png"
    bad_crc.write_bytes(good_bytes[:crc_offset] + bytes([good_bytes[crc_offset] ^ 1]) + good_bytes[crc_offset + 1:])
    run("badCrc", bad_crc, linear, "invalidPNGChunkCRC")
    run("badCrcRaw", bad_crc, linear, "invalidPNGChunkCRC", raw=True)
    trailing = samples / "trailing-data.png"
    trailing.write_bytes(good_bytes + b"x")
    run("trailingData", trailing, linear, "invalidPNGEnd")

    rgba = np.concatenate([once, np.full_like(once[:, :, :1], 255)], axis=2)
    run("alphaChannel", save("rgba", rgba), linear, "pngMustBeRGB8")
    transparency = samples / "hidden-transparency.png"
    Image.fromarray(once).save(transparency, transparency=(0, 0, 0))
    run("hiddenTransparency", transparency, linear, "pngHiddenTransparency")
    for name, value in (("nan", np.nan), ("inf", np.inf)):
        invalid = linear.copy()
        invalid[0, 0, 0] = value
        run(name, good, invalid, "nonFiniteRT")
    run("invalidRTShape", good, linear[:, :, :2], "invalidRTShape")
    run("pngRTShapeMismatch", good, linear[:, :2, :], "pngRTShapeMismatch")
    run("invalidRTDtype", good, once, "invalidRTDtype")
    binary = linear[:, [0, 7], :]
    run("blackWhiteAmbiguous", save("black-white", (255 * binary).astype(np.uint8)), binary,
        "cannotDistinguishZeroOrDoubleEncode")

    passed = all(case["matched"] for case in results.values())
    report = {"schema": "task004-r4-png-selftest/1", "evidence": "SYNTHETIC_ONLY", "passed": passed,
              "implementationSHA256": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
              "sampleDirectory": str(samples), "cases": results}
    output = project.parent / "render-out" / "_codex_sync" / "TASK004-R4-PNG-SELFTEST.json"
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    return report


if __name__ == "__main__":
    test = self_test()
    print(f"PNG self-test: {sum(item['matched'] for item in test['cases'].values())}/{len(test['cases'])}")
    raise SystemExit(0 if test["passed"] else 1)
