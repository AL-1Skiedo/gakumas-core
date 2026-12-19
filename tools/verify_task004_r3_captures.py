"""核验 Task004 R3 保存帧和诊断重放。需要 NumPy 与 Pillow。"""

import argparse
import gzip
import hashlib
import json
from pathlib import Path
import re
import sys
import zlib

import numpy as np
from PIL import Image


ROOT = Path(__file__).resolve().parents[2] / "render-out/task004_actor_r3"
ORDER = (2375, 15, 555, 2100)
CLOSE = {2100, 2375}
SIZE = (1280, 544)
SLOT_IDS = set(range(1, 15))
EYES = {"m_eye", "m_ehl", "m_ebs"}
COMMON = {"id-depth-alpha-facing", "fragment-hdr", "keyword-mask", "scene-depth",
          "mesh-id-depth", "scene-before-paraffin", "scene-before-post", "post-rt",
          "probe-before-post", "actor-cb-numeric"}
LIGHTS = tuple(f"light{i}" for i in range(8))
PARTS = ("main", "SH", "rim", "shade-add")
DETAIL = set("uv0-uv1 biased-sampler-lod base def shade effective-ramp ramp-add layer-color layer-def "
             "weight-effective-metal-index lit-albedo D F0 env-spec direct-spec lights-total "
             "before-scale scale-alpha world normal ramp-inputs SH-irradiance".split())
ABLATIONS = ("without-bloom", "without-dof")
POST = {"gray-before-post", "gray-post-rt"} | set(ABLATIONS) | {f"{name}-before-post" for name in ABLATIONS}
GRAY = np.array([0, .003, .018, .18, .5, 1, 2, 4])
PREMULT = 1 << 3
KEYS = ("_VERTEXCOLOR_ON", "_CULL_OFF", "_ALPHATEST_ON", "_ALPHAPREMULTIPLY_ON", "_ACTOR_SHADOWS_OFF",
        "_LAYERMAP_ON", "_RAMPADD_ON", "_USE_REFLECTION_TEXTURE", "_USE_EYE_REFLECTION_TEXTURE",
        "_USE_REFLECTION_SPHERE", "_DEFMAP_OFF", "_SHADEMAP_OFF", "_ADDITIONAL_ACTOR_LIGHTS", "_SHADOW_ON")
ATOL, RTOL = 3e-5, 3e-5
MIN_ALIGNED = 16
SUFFIX = ".rgba32f.gz"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def blob(path, entry):
    width, height = entry["width"], entry["height"]
    count = width * height * 16
    require(sha(path) == entry["sha256"], f"{path}: SHA-256")
    with gzip.open(path, "rb") as stream:
        data = stream.read(count + 1)
    require(len(data) == count, f"{path}: 应为 {count} bytes，实得 {len(data)}")
    output = np.frombuffer(data, dtype="<f4").reshape(height, width, 4)
    require(np.isfinite(output).all(), f"{path}: 非有限 RGBA32F")
    return output


def rgb_png(path, size):
    with Image.open(path) as img:
        require(img.format == "PNG" and img.size == size, f"{path}: PNG 尺寸或格式")
        return np.asarray(img.convert("RGB"), dtype=np.float32) / 255


def verify_close(actual, expected, label, atol=ATOL, rtol=RTOL):
    atol_relative = atol + rtol * np.maximum(np.abs(actual), np.abs(expected))
    error = np.abs(actual - expected)
    maximum = float(error.max(initial=0))
    require(np.all(error <= atol_relative), f"{label}: max |残差|={maximum}, 失败标量={np.sum(error > atol_relative)}")
    return maximum


def difference(actual, baseline):
    if not len(actual):
        return None
    delta = actual.astype(np.float64) - baseline
    return dict(count=len(delta), signedMean=delta.mean(axis=0).tolist(),
                absP95=np.quantile(abs(delta), .95, axis=0).tolist(),
                maxAbs=float(abs(delta).max()))


def varying(array):
    return np.count_nonzero((array > .025) & (array < .8)) >= MIN_ALIGNED


def srgb(array):
    return np.where(array <= .0031308, 12.92 * array, 1.055 * np.power(array, 1 / 2.4) - .055)


def transfer_probe(source, observed):
    # 输入与 PNG 已按同一坐标定向，整个 RGB 用于拒绝串色。
    source = source.clip(0, 1)
    midtones = (source > .025) & (source < .8)
    informative_midtones = int(midtones.sum()) >= MIN_ALIGNED
    errors = []
    for i in range(3):
        absolute = abs(source - observed)
        whole_frame = float(np.quantile(absolute, .99))
        middle = float(np.quantile(absolute[midtones], .99)) if informative_midtones else 0.
        errors.append(max(whole_frame, middle))
        source = srgb(source)
    ranked = sorted(range(3), key=errors.__getitem__)
    best, second = ranked[:2]
    informative = informative_midtones or varying(observed)
    if informative:
        require(errors[best] <= 1.5 / 255, f"最终 RT→PNG 无 0/1/2 次 sRGB 匹配 {errors}")
    choice = best if informative and errors[second] - errors[best] > 2 / 255 else None
    return dict(additionalSrgbEncodes=choice, candidateWorstP99AbsErrors=errors)


def edge_map(rgb):
    luma = np.log1p(np.maximum(0, rgb @ np.array([.2126, .7152, .0722], np.float32)) * 8)
    dx = luma[:-1, 1:] - luma[:-1, :-1]
    dy = luma[1:, :-1] - luma[:-1, :-1]
    return np.hypot(dx, dy)


def correlation(left, right):
    left = left - left.mean()
    right = right - right.mean()
    norm = np.linalg.norm(left) * np.linalg.norm(right)
    return float(np.vdot(left, right) / norm) if norm > 1e-12 else 0.


def register_stage(native, bottom_left):
    target = edge_map(bottom_left)
    scores = [(name, correlation(edge_map(rgb), target))
              for name, rgb in (("same-row-order", native), ("flip-y", native[::-1]))]
    (choice, best), (_, second) = sorted(scores, key=lambda item: item[1], reverse=True)
    accepted = choice if best >= .50 and best - second >= .05 else None
    return dict(transform=accepted, edgeCorrelation=dict(scores))


def depth_match(depth_a, depth_b):
    return abs(depth_a - depth_b) <= (1e-3 + 2e-4 * np.maximum(abs(depth_a), abs(depth_b)))


def same_actor(legacy, fixed):
    return (legacy[..., 0] == fixed[..., 0]) & (legacy[..., 0] > 0) & depth_match(legacy[..., 1], fixed[..., 1])


def verify_ablation(before, after, ablated_before, ablated_after):
    exact = np.all(before == ablated_before, axis=2)
    rgb_delta = difference(after.reshape(-1, 3), ablated_after.reshape(-1, 3))
    # Bloom 和 DoF 会读取邻域。局部 HDR 相同无法单独排除邻域输入不同。
    return dict(prePostHdr=dict(exactPixels=int(exact.sum()), differentPixels=int((~exact).sum()),
                                ablationMinusNormal=difference(ablated_before.reshape(-1, 3), before.reshape(-1, 3))),
                normalMinusAblationReplay=rgb_delta,
                effectUnderIdenticalFullFrameHdr=rgb_delta if exact.all() else None)


def slot_identity(slots):
    return {r["id"]: (r["renderer"], r["rendererSlot"], r["material"], r["shader"], r["queue"]) for r in slots}


class SavedFrame:
    def __init__(self, arm_dir, arm, frame, mats, expected_schema="task004-r3-saved-frame/1", extra_readbacks=()):
        self.folder = arm_dir / "diagnostics" / f"f{frame:04d}"
        self.frame, self.arm = frame, arm
        self.capture_path = self.folder / "capture.json"
        self.doc = read(self.capture_path)
        context = f"{arm}/f{frame}"
        require(self.doc["schema"] == expected_schema and self.doc["arm"] == arm
                and self.doc["frame"] == frame and self.doc["saveOrder"] == ORDER.index(frame) + 1,
                f"{context}: 保存身份")
        controls = self.doc["controls"]
        require(controls["frame"] == frame and abs(controls["time"] - frame / 30) < 1e-5
                and re.fullmatch(r"[0-9a-f]{64}", controls["bonesSha256"]) and len(controls["sh"]) == 7,
                f"{context}: 时间轴、骨骼或 SH 收据")
        require("gzip/little-endian/RGBA32F" in self.doc["rawFormat"], f"{context}: RGBA32F 类型")
        self.png = arm_dir / "frames" / f"frame-{frame:04d}.png"
        require(sha(self.png) == self.doc["productionPngSha256"], f"{context}: 生产 PNG SHA-256")
        archive_name = self.doc.get("productionGpuCaptureFile")
        self.archive = dict(status=self.doc.get("productionGpuCaptureStatus"), checkedSHA256=None,
                            drawInspection=None)
        if archive_name:
            require(re.fullmatch(r"normal-production[^/\\]*\.rdc", archive_name)
                    and self.archive["status"] == "archived-pending-draw-inspection", f"{context}: RenderDoc 文件身份")
            archive = self.folder / archive_name
            require(archive.stat().st_size > 0 and sha(archive) == self.doc["productionGpuCaptureSha256"],
                    f"{context}: RenderDoc 归档 SHA-256")
            self.archive["checkedSHA256"] = self.doc["productionGpuCaptureSha256"]
        else:
            require(self.archive["status"] != "archived-pending-draw-inspection", f"{context}: RenderDoc 缺少归档")
        self.entries = {}
        for r in self.doc["files"]:
            name = r["file"]
            size = (33, 1) if name == f"actor-cb-numeric{SUFFIX}" else SIZE
            require(re.fullmatch(r"[A-Za-z0-9-]+\.rgba32f\.gz", name) and name[:-len(SUFFIX)] not in self.entries
                    and (r["width"], r["height"]) == size, f"{context}: blob 名称或尺寸 {name}")
            self.entries[name[:-len(SUFFIX)]] = r
        self.slots = self.doc["slots"]
        require(len(self.slots) == 14 and {r["id"] for r in self.slots} == SLOT_IDS and
                len({(r["renderer"], r["rendererSlot"]) for r in self.slots}) == 14 and
                all(r["pass"] >= 0 and 0 <= r["expectedMask"] < 1 << 14 for r in self.slots),
                f"{context}: 槽身份、Pass 或 mask")
        lights = re.search(r"\bmask=(\d+), visible=(\d+),", controls["actorLights"])
        require(lights and 0 <= int(lights[2]) <= 8 and 0 <= int(lights[1]) < 1 << int(lights[2]),
                f"{context}: 缺少或无效的角色灯 CPU mask")
        self.light_mask = int(lights[1])
        self.visible_lights = int(lights[2])
        for slot in self.slots:
            material = mats[slot["id"]]
            names = set(material["targetEnabledKeywords"])
            require(set(slot["cloneKeywordsAfterCopy"]) == names | {"TASK004_R3_PROBE"}
                    and slot["sourceShadowToggle"] == slot["probeShadowToggle"],
                    f"{context}: 诊断克隆与生产材质 local keyword 或 shadow 属性不同")
            require(set(slot["keywords"]) == names and slot["renderer"] == material["renderer"]
                    and slot["rendererSlot"] == material["rendererSlot"] and slot["material"] == material["name"]
                    and slot["shader"] == material["shader"] and slot["queue"] == material["renderQueue"]
                    and slot["pass"] == material["forwardPassIndex"]
                    and slot["materialWeight"] == material["layerWeightTargetFloat"], f"{context}: 槽与 M2 材质回读不同")
            if self.light_mask:
                names.add("_ADDITIONAL_ACTOR_LIGHTS")
            require(slot["expectedMask"] == sum(1 << i for i, name in enumerate(KEYS) if name in names),
                    f"{context}: 槽 GPU mask 预期值与 M2/灯契约不同")
        attempts = self.doc["productionAttempts"]
        require(type(attempts) is int and 1 <= attempts <= 2, f"{context}: 无效保存尝试次数")
        stages = ("scene-before-post", "scene-before-paraffin")
        for stage in stages:
            require(self.entries[stage]["sha256"] == self.entries[f"attempt-{attempts}-{stage}"]["sha256"],
                    f"{context}: 正式保存阶段未锁定最终尝试")
        expected = COMMON | {f"slot-{n}-mask" for n in SLOT_IDS} | set(extra_readbacks)
        expected |= {f"attempt-{index}-{stage}" for index in range(1, attempts + 1) for stage in stages}
        if frame in CLOSE:
            expected |= DETAIL | POST | set(PARTS) | set(LIGHTS)
            expected |= {f"slot-{r['id']}-{mode}" for r in self.slots if r["material"] in EYES
                         for mode in ("depth-alpha", "fragment")}
            require({r["material"] for r in self.slots if r["material"] in EYES} == EYES, f"{context}: 眼部槽")
        require(set(self.entries) == expected, f"{context}: 缺少 {expected - set(self.entries)}, 额外 {set(self.entries) - expected}")
        require({p.name for p in self.folder.glob(f"*{SUFFIX}")} == {r["file"] for r in self.entries.values()},
                f"{context}: 文件与清单不一致")
        self.checked = set()

    def data(self, name):
        entry = self.entries[name]
        data = blob(self.folder / entry["file"], entry)
        self.checked.add(name)
        return data

    def validate(self):
        id_depth = self.data("id-depth-alpha-facing")
        ids, depths = id_depth[..., 0], id_depth[..., 1]
        actor = ids != 0
        require(actor.any() and set(np.unique(ids)) <= SLOT_IDS | {0} and (depths[actor] > 0).all(),
                f"{self.capture_path}: 无效合并角色 ID 或深度")
        keyword = self.data("keyword-mask")
        require(np.array_equal(keyword[..., 2], ids), f"{self.capture_path}: 合并 ID 与 GPU mask ID 不一致")
        scene_depth = self.data("scene-depth")[..., 0]
        require((scene_depth > 0).all(), f"{self.capture_path}: 相机线性深度异常")
        geometry = self.data("mesh-id-depth")
        geometry_ids = geometry[..., 0]
        known_ids = {row["id"] for row in self.doc["geometry"]}
        require(known_ids == set(range(1, len(self.doc["geometry"]) + 1)) and (geometry_ids > 0).any()
                and set(np.unique(geometry_ids)) <= known_ids | {0}
                and (geometry[..., 1][geometry_ids > 0] > 0).all(), f"{self.capture_path}: 几何 ID/depth")
        fragment = self.data("fragment-hdr")
        verify_close(fragment[actor, 3], id_depth[actor, 2], "合并回放 alpha")
        covered, eyes = [], {}
        for row in self.slots:
            slot = row["id"]
            solo = self.data(f"slot-{slot}-mask")
            support = solo[..., 2] != 0
            current = ids == slot
            require(np.all(solo[support, 2] == slot) and np.all(solo[support, 0] == row["expectedMask"])
                    and np.all(support[current]) and np.all(keyword[current, 0] == row["expectedMask"]),
                    f"{self.capture_path}: 槽 {slot} 的 mask 或合并覆盖")
            count = int(support.sum())
            require(row["gpuMaskObserved"] == (row["expectedMask"] if count else -1),
                    f"{self.capture_path}: 独立 GPU 位与槽收据不一致")
            require(count == row["coveredPixels"] and (count > 0) is row["gpuMaskChecked"],
                    f"{self.capture_path}: 槽 {slot} 的覆盖计数")
            covered.append(dict(id=slot, replayPixels=count, combinedReplayPixels=int(current.sum()),
                                mask=row["expectedMask"] if count else None))
            if self.frame in CLOSE and row["material"] in EYES:
                eyes[str(slot)] = self.eye(row, support, id_depth, current, scene_depth, fragment)

        breakdown = self.breakdown(actor, keyword, id_depth, fragment) if self.frame in CLOSE else None
        post = self.post()
        cb = self.data("actor-cb-numeric")
        cb_hash = hashlib.sha256(cb.tobytes()).hexdigest()
        require(cb_hash == self.doc["controls"]["actorCbNumericSha256"], f"{self.capture_path}: 角色 GPU CB 解压 SHA-256")
        cb_mask = cb[0, 0]
        all_visible = (1 << self.visible_lights) - 1
        require(cb_mask.tolist() == [self.light_mask, 0, 0, all_visible << 24],
                f"{self.capture_path}: GPU CB 掩码与 CPU actor 0/15 契约不同")
        verify_close(cb[0, 1:].reshape(4, 8, 4)[:, self.visible_lights:], 0.,
                     "GPU CB 未分配灯槽", atol=0., rtol=0.)
        for name in self.entries.keys() - self.checked:
            self.data(name)
        return dict(captureSHA256=sha(self.capture_path), checkedFloatReadbacks=len(self.checked), slots=covered,
                    eyeReplay=eyes, componentClosure=breakdown, post=post, productionGpuArchive=self.archive,
                    actorGpuCbNumeric=dict(uncompressedSHA256=cb_hash, maskRegister=cb_mask.tolist(), floatRegisters=33))

    def eye(self, row, support, id_depth, current, scene_depth, fragment):
        slot = row["id"]
        depth = self.data(f"slot-{slot}-depth-alpha")
        rgba = self.data(f"slot-{slot}-fragment")
        pixels = depth[support]
        require(np.array_equal(depth[..., 0] != 0, support) and np.array_equal(rgba.any(axis=2), support)
                and (pixels[:, 0] == slot).all() and (pixels[:, 1] > 0).all(),
                f"{self.capture_path}: 眼槽 {slot} 覆盖、alpha 框或线性深度")
        alpha_error = verify_close(rgba[support, 3], pixels[:, 2], f"眼槽 {slot} 独立 alpha")
        require(depth_match(depth[current, 1], id_depth[current, 1]).all(),
                f"{self.capture_path}: 眼槽 {slot} 合并/独立 replay 深度")
        rgba_error = verify_close(rgba[current], fragment[current], f"眼槽 {slot} 合并/独立片元")
        opaque = scene_depth[support]
        matched = depth_match(pixels[:, 1], opaque)
        front = pixels[:, 1] < opaque
        return dict(material=row["material"], replayPixels=len(pixels), sameCombinedSlotAndDepth=int(current.sum()),
                    relativeToProbeOpaqueSceneDepth=dict(coincident=int(matched.sum()), inFront=int((~matched & front).sum()),
                                                        behind=int((~matched & ~front).sum())),
                    alphaRange=[float(pixels[:, 2].min()), float(pixels[:, 2].max())] if len(pixels) else None,
                    standaloneAlphaMaxError=alpha_error, combinedRGBAmaxError=rgba_error, productionBlendClosure=None)

    def breakdown(self, actor, keyword, id_depth, fragment):
        raw = self.data("before-scale")[actor, :3]
        scale = self.data("scale-alpha")[actor]
        lights = self.data("lights-total")[actor, :3]
        parts = [self.data(name)[actor, :3] for name in PARTS]
        terms = [self.data(name)[actor, :3] for name in LIGHTS]
        for i, rgb in enumerate(terms):
            if not self.light_mask & 1 << i:
                verify_close(rgb, 0., f"关闭的灯槽 {i}")
        weight = self.data("weight-effective-metal-index")
        verify_close(weight[actor, 3], 0., "片元 ActorIndex")
        for row in self.slots:
            slot = id_depth[..., 0] == row["id"]
            verify_close(weight[slot, 0], row["effectiveWeight"], f"槽 {row['id']} layer weight")
        masks = keyword[actor, 0].astype(np.int32)
        premult = (masks & PREMULT) != 0
        return closure(raw, scale, lights, parts, terms, premult, fragment[actor], id_depth[actor, 2])

    def post(self):
        after = self.data("post-rt")[..., :3]
        png = rgb_png(self.png, SIZE)[::-1]
        final_transfer = transfer_probe(after, png)
        before = self.data("scene-before-post")[..., :3]
        probe = self.data("probe-before-post")[..., :3]
        self.production_match = np.all(before == probe, axis=2)
        probe_link = dict(exactHdrPixels=int(self.production_match.sum()), differentHdrPixels=int((~self.production_match).sum()),
                          wholeFrameExact=bool(self.production_match.all()),
                          probeMinusProductionDelta=difference(probe.reshape(-1, 3), before.reshape(-1, 3)),
                          productionLinkedSamePixelSignoff=None)
        paraffin = self.data("scene-before-paraffin")[..., :3]
        registration = register_stage(before, after)
        transform = registration["transform"]
        native = before if transform == "same-row-order" else before[::-1]
        post = dict(finalRtToProductionPng=final_transfer, preToPostRegistration=registration,
                    probeVsProductionPrePostHdr=probe_link,
                    paraffinDelta=difference(before.reshape(-1, 3), paraffin.reshape(-1, 3)),
                    preToPostSameCoordinateDelta=difference(after.reshape(-1, 3), native.reshape(-1, 3)) if transform else None,
                    preToPngSameCoordinateCodeValueDifference=difference(png.reshape(-1, 3), native.reshape(-1, 3)) if transform else None)
        if self.frame in CLOSE:
            before_gray = self.data("gray-before-post")[..., :3]
            after_gray = self.data("gray-post-rt")[..., :3]
            gray_path = self.folder / "gray-post-rt.png"
            gray_sha = sha(gray_path)
            require(gray_sha == self.doc["grayExportSha256"], f"{self.capture_path}: 灰阶 PNG SHA-256")
            gray_png = rgb_png(gray_path, SIZE)[::-1]
            post.update(gray=self.gray_check(before_gray, after_gray, gray_png, final_transfer),
                        grayPngSHA256=gray_sha)
            for name in ABLATIONS:
                ablated_before = self.data(f"{name}-before-post")[..., :3]
                ablated_after = self.data(name)[..., :3]
                post[name] = verify_ablation(before, after, ablated_before, ablated_after)
            post["without-dof"]["ablationDepthClosure"] = None
        return post

    @staticmethod
    def gray_check(before, after, png, final_transfer):
        h, w = before.shape[:2]
        x = ((np.arange(8) + .5) * w / 8).astype(int)
        rows = slice(h // 4, h * 3 // 4)
        sampled = np.median(before[rows, x], axis=0)
        verify_close(sampled, GRAY[:, None], "灰阶输入标定", atol=1e-3, rtol=1e-3)
        gray_transfer = transfer_probe(after, png)
        gray_choice = gray_transfer["additionalSrgbEncodes"]
        production_choice = final_transfer["additionalSrgbEncodes"]
        if gray_choice is not None and production_choice is not None:
            require(gray_choice == production_choice, "灰阶与正式 PNG 的 RT→PNG 传递不一致")
        return dict(beforePostRGB=sampled.tolist(), afterPostRGB=np.median(after[rows, x], axis=0).tolist(),
                    pngRGB=np.median(png[rows, x], axis=0).tolist(), rtToGrayPng=gray_transfer,
                    crossConfirmedAdditionalSrgbEncodes=gray_choice if gray_choice == production_choice else None,
                    preToPostTransferIsolatedFromEffects=None)


def closure(raw, scale, lights, parts, terms, premult, fragment, alpha):
    light_sum = np.sum(terms, axis=0, dtype=np.float64)
    combined = np.sum(parts, axis=0, dtype=np.float64)
    scaled = raw.astype(np.float64) * scale[:, :3]
    scaled[premult] *= scale[premult, 3:4]
    return dict(count=len(raw), eightLightsVsTotalMaxError=verify_close(lights, light_sum, "8 灯 → 灯合计"),
                partsVsBeforeScaleMaxError=verify_close(raw, combined + light_sum, "主光 + SH + Rim + Shade Add + 8 灯"),
                alphaBeforeScaleMaxError=verify_close(scale[:, 3], alpha, "scale-alpha → alpha"),
                scalePremultiplyClampMaxError=verify_close(fragment[:, :3], np.clip(scaled, .00001, 100),
                                                         "scale/premultiply/clamp → fragment"),
                alphaOutputMaxError=verify_close(fragment[:, 3], alpha, "fragment alpha"),
                premultipliedPixels=int(premult.sum()))


def compare(legacy, fixed):
    require(slot_identity(legacy.slots) == slot_identity(fixed.slots), "A/B 槽身份不一致")
    require(all(x["textures"] == y["textures"] for x, y in zip(sorted(legacy.slots, key=lambda r: r["id"]),
                                                               sorted(fixed.slots, key=lambda r: r["id"]))), "A/B 纹理不一致")
    left, right = legacy.doc["controls"], fixed.doc["controls"]
    different = sorted(key for key in left.keys() | right.keys() if left.get(key) != right.get(key))
    a, b = legacy.data("id-depth-alpha-facing"), fixed.data("id-depth-alpha-facing")
    same = same_actor(a, b)
    stats = {str(r["id"]): int((same & (a[..., 0] == r["id"])).sum()) for r in fixed.slots}
    production_match = same & legacy.production_match & fixed.production_match
    report = dict(controlMismatches=different, sameIdAndDepthPixels=stats,
                  withExactProbeVsProductionHdrInBothArms={slot: int((production_match & (a[..., 0] == int(slot))).sum())
                                                           for slot in stats},
                  legacyOnlyPixels=int(((a[..., 0] != 0) & (b[..., 0] == 0)).sum()),
                  fixedOnlyPixels=int(((b[..., 0] != 0) & (a[..., 0] == 0)).sum()),
                  differentSlotOrDepthPixels=int(((a[..., 0] != 0) & (b[..., 0] != 0) & ~same).sum()),
                  fixedMinusLegacyRGB=None)
    if different or same.sum() < MIN_ALIGNED:
        return report
    support = {slot: same & (a[..., 0] == int(slot)) for slot, count in stats.items() if count >= MIN_ALIGNED}
    if not support:
        return report
    group = {slot: {} for slot in stats}
    groups = ("fragment-hdr",)
    if fixed.frame in CLOSE:
        groups += PARTS + LIGHTS + ("lights-total", "lit-albedo", "D", "F0", "env-spec", "direct-spec", "before-scale")
    for name in groups:
        old, new = legacy.data(name), fixed.data(name)
        for slot in group:
            region = support.get(slot)
            group[slot][name] = difference(new[region, :3], old[region, :3]) if region is not None else None
    report["fixedMinusLegacyRGB"] = group
    return report


def self_test():
    test_count = 0

    def reject(call):
        nonlocal test_count
        try:
            call()
        except ValueError:
            test_count += 1
            return
        raise ValueError("测试反例被接受")

    lights = [np.full((2, 3), .001 * i) for i in range(8)]
    portions = [np.array([[.01, .02, .02], [.03, .02, .01]]) * i for i in range(4)]
    total = sum(lights)
    raw = sum(portions) + total
    alpha = np.array([.25, .9])
    premult = np.array([True, False])
    scale = np.array([[1, 2, 0, .25], [3000, .5, 1, .9]])
    frag = np.column_stack((np.clip(raw * scale[:, :3] * [[.25], [1]], .00001, 100), alpha))
    closure(raw, scale, total, portions, lights, premult, frag, alpha)
    reject(lambda: closure(raw[::-1], scale, total, portions, lights, premult, frag, alpha))
    reject(lambda: closure(raw, scale, total, portions, lights, ~premult, frag, alpha))
    reject(lambda: closure(raw, scale, total, portions, lights, premult, frag[:, [1, 0, 2, 3]], alpha))
    verify_close(np.array([0]), np.array([ATOL * .9]), "容差内")
    reject(lambda: verify_close(np.array([0]), np.array([ATOL * 1.1]), "容差外"))
    src = np.linspace(.04, .9, 96).reshape(4, 8, 3)
    src[..., 1] = src[..., 1] ** 2
    src[..., 2] = 1 - src[..., 2]
    encoded = src
    for i in range(3):
        quantized = np.rint(encoded * 255) / 255
        require(transfer_probe(src, quantized)["additionalSrgbEncodes"] == i, f"灰阶 sRGB {i}")
        encoded = srgb(encoded)
    reject(lambda: transfer_probe(src, quantized[..., ::-1]))
    require(transfer_probe(np.zeros_like(src), np.zeros_like(src))["additionalSrgbEncodes"] is None, "灰度无区分度")
    rng = np.random.default_rng(314)
    noise = rng.uniform(size=(24, 32, 3))
    require(register_stage(noise, noise[::-1])["transform"] == "flip-y", "正确坐标匹配")
    require(register_stage(noise, noise[:, rng.permutation(32)])["transform"] is None, "打乱坐标配准")
    ablation = verify_ablation(noise, noise, noise.copy(), noise * .9)
    require(ablation["prePostHdr"]["differentPixels"] == 0 and
            ablation["effectUnderIdenticalFullFrameHdr"]["maxAbs"] > 0, "全帧 HDR 不变允许记录后期差")
    changed_hdr = noise.copy()
    changed_hdr[0, 0, 0] += .001
    ablation = verify_ablation(noise, noise, changed_hdr, noise * .9)
    require(ablation["prePostHdr"]["differentPixels"] == 1 and ablation["effectUnderIdenticalFullFrameHdr"] is None,
            "单个 HDR 输入变化也阻断全帧归因")
    ids = np.array([[[1, 1], [1, 1], [1, 1], [2, 10], [0, 0]]])
    moved = np.array([[[1, 1.0001], [2, 1], [1, 2], [2, 10.01], [0, 0]]])
    require(same_actor(ids, moved).tolist() == [[True, False, False, False, False]], "同槽深度门槛")
    return dict(rejectedCorruptCases=test_count, passed=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT, help="含 legacy/fixed 的 R3 渲染根目录")
    parser.add_argument("--out", type=Path, help="写 JSON 收据")
    parser.add_argument("--self-test", action="store_true", help="仅运行合成数组检验")
    args = parser.parse_args()
    receipt = dict(schema="task004-r3-numeric-capture-verification/1", status="OPEN", arms={}, comparison={},
                   originalF02SameDraw=None, originalF02Registration=None, renderingRoot=str(args.root),
                   verifierSHA256=sha(Path(__file__)),
                   thresholds=dict(minAlignedPixels=MIN_ALIGNED, componentAbsoluteTolerance=ATOL,
                                   componentRelativeTolerance=RTOL, eyeDepthAbsoluteToleranceMeters=.001,
                                   eyeDepthRelativeTolerance=.0002, minimumEdgeCorrelation=.50, minimumEdgeMargin=.05,
                                   maximumPngP99ErrorCodes=1.5, minimumPngCandidateMarginCodes=2))
    code = 0
    try:
        receipt["selfTest"] = self_test()
        if not args.self_test:
            frames = {}
            for arm in ("legacy", "fixed"):
                directory = args.root / arm
                captures = directory / "diagnostics"
                if not (captures.exists() or (directory / "render-manifest.json").exists()
                        or any(directory.glob("frames/frame-*.png"))):
                    continue
                require({path.parent.name for path in captures.glob("*/capture.json")} == {f"f{f:04d}" for f in ORDER},
                        f"{arm}: 已有运行证据但四帧 capture.json 不完整")
                material_path = directory / "m2-material-report.json"
                material_report = read(material_path)
                mats = {row["diagnosticSlot"]: row for row in material_report["mats"]}
                require(material_report["schema"] == "task004-r3-materials-v1" and material_report["arm"] == arm
                        and len(material_report["mats"]) == 14 and mats.keys() == SLOT_IDS,
                        f"{arm}: M2 材质报告身份、槽数或登记序号")
                frames[arm] = {frame: SavedFrame(directory, arm, frame, mats) for frame in ORDER}
                receipt["arms"][arm] = {str(frame): saved.validate() for frame, saved in frames[arm].items()}
                receipt["arms"][arm]["materialReportSHA256"] = sha(material_path)
            if set(frames) == {"legacy", "fixed"}:
                receipt["comparison"] = {str(frame): compare(frames["legacy"][frame], frames["fixed"][frame]) for frame in ORDER}
                receipt["status"] = ("CONTROLLED_CAPTURE_CHECKS_PASSED"
                                     if all(item["fixedMinusLegacyRGB"] is not None for item in receipt["comparison"].values())
                                     else "OPEN")
            receipt["missingArms"] = sorted({"legacy", "fixed"} - frames.keys())
        else:
            receipt["status"] = "SELF_TEST_PASSED"
    except (ValueError, KeyError, IndexError, OSError, EOFError, TypeError, zlib.error) as error:
        receipt.update(status="FAIL", error=str(error))
        code = 2
    output = json.dumps(receipt, indent=2, ensure_ascii=False, allow_nan=False) + "\n"
    if args.out:
        args.out.write_text(output, encoding="utf-8")
    else:
        print(output, end="")
    return code


if __name__ == "__main__":
    sys.exit(main())
