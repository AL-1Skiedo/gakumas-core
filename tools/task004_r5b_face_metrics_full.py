"""用 R4b/R5 实际捕获，核对肤色常量、漫反射与最终 PNG 的近景变化。"""

import json
from pathlib import Path

import numpy as np

import verify_task004_r3_captures as capture
from task004_r4_png_checks import check_display_png


PROJECT = Path(__file__).resolve().parents[1]
OUTPUT = PROJECT.parent / "render-out"
SYNC = OUTPUT / "_codex_sync"
R4 = OUTPUT / "task004_actor_r4/run-20261210-r4b/fixed"
R5 = OUTPUT / "task004_actor_r5/run-20261211-r5b/fixed"
FACE = (7, 10, 13)
SOURCE_LUMA = np.array([.2126729, .7151522, .0721750])
REC709 = np.array([.2126, .7152, .0722])
AUDIT = SYNC / "TASK004-R4-FACE-SOURCE-AUDIT.json"
PARAMETERS = PROJECT / "data/mod2_actor_post_4660.json"
TOLERANCE = 2e-6


def saved(root, frame, version):
    rows = capture.read(root / "m2-material-report.json")["mats"]
    mats = {row["diagnosticSlot"]: row for row in rows}
    for slot in FACE:
        m = mats[slot]
        capture.require(m["name"] == "m_fce" and m["shaderType"] == 9 and
                        m["sourceMaterialKey"].endswith("CAB-3759110409c4ff694b4dc5bd4553a2fe:-8145986760162095434") and
                        m["layerWeightTargetFloat"] == 0 and [m["baseColor" + k] for k in "RGB"] == [1, 1, 1],
                        f"f{frame} 槽 {slot} 与咲季脸部材质身份或参数不符")
    extras = ["post-rt-after-export"]
    if frame in capture.CLOSE:
        extras.append("gray-post-rt-after-export")
    if version == 5:
        extras.append("skin-saturation")
        if frame not in capture.CLOSE:
            extras.extend(("lit-albedo", "D"))
    return capture.SavedFrame(root, "fixed", frame, mats, expected_schema=f"task004-r{version}-saved-frame/1",
                              extra_readbacks=extras)


def maximum(values):
    return float(np.abs(values).max(initial=0))


def stats(values):
    return dict(mean=np.mean(values, axis=0).tolist(), absP95=np.quantile(abs(values), .95, axis=0).tolist(),
                maxAbs=maximum(values))


def predicted_lit(base, shade, ramp, parameters, uniform):
    """PS 163，m_fce、_LayerWeight=0、_BaseColor.rgb=1。"""
    tint = np.array(parameters["shadeColorMultiply"][:3])
    ratio = parameters["shadeApplyRatio"]
    ramp_alpha = ramp[:, 3:4]
    shade_alpha = shade[:, 3:4]
    direct = base + (shade[:, :3] * tint - base) * ramp_alpha * ratio
    ramp_tint = 1 + (ramp[:, :3] + (ramp[:, :3] * tint - ramp[:, :3]) * ramp_alpha - 1) * ratio
    pre = direct + (ramp_tint * base - direct) * shade_alpha
    y = (pre @ SOURCE_LUMA)[:, None]
    return y + (pre - y) * (1 + shade_alpha * (uniform - 1))


def png_in_probe_order(frame, before):
    post = frame.data("post-rt")[..., :3]  # RT ReadPixels 原行序为底行优先
    check = check_display_png(frame.png, post[::-1])
    capture.require(check["passed"], f"{frame.png} 与同帧 RT 的显示传递不符")
    align = capture.register_stage(before, post)
    png = capture.rgb_png(frame.png, capture.SIZE).astype("f8")  # PNG 的第一行是顶行
    order = align["transform"]
    if order is None:
        return None, align
    png = png[::-1] if order == "same-row-order" else png
    linear = np.where(png <= .04045, png / 12.92, ((png + .055) / 1.055) ** 2.4)
    return linear @ REC709, align


def frame_metrics(old, new, parameters):
    capture.require(capture.slot_identity(old.slots) == capture.slot_identity(new.slots), "材质槽身份变化")
    capture.require(old.doc["controls"] == new.doc["controls"], f"f{new.frame} 两侧控制量有变化")
    a, b = old.data("id-depth-alpha-facing"), new.data("id-depth-alpha-facing")
    same = capture.same_actor(a, b)
    before = [f.data("scene-before-post")[..., :3] for f in (old, new)]
    linked = same.copy()
    for f, image in zip((old, new), before):
        linked &= (image == f.data("probe-before-post")[..., :3]).all(axis=2)
    actor = b[..., 0] > 0
    uniform = new.data("skin-saturation")
    raw_volume = parameters["skinSaturation"]
    expected = float(np.float32(1) + np.float32(raw_volume))
    capture.require(new.doc["skinSaturationGlobal"] == expected, "CPU 字段或上传值不符")
    capture.require(np.array_equal(uniform[..., 1], b[..., 0]) and
                    np.array_equal(uniform[..., 2], new.data("keyword-mask")[..., 1]) and
                    (uniform[..., 0][actor] == expected).all() and actor.any(), "实际 GPU 常量、槽或材质类型不符")
    result = dict(captureSHA256=[capture.sha(old.capture_path), capture.sha(new.capture_path)],
                  pngSHA256=[old.doc["productionPngSha256"], new.doc["productionPngSha256"]],
                  mode38SHA256=new.entries["skin-saturation"]["sha256"], actorPixels=int(actor.sum()),
                  volumeField=raw_volume, r5GPUValues=np.unique(uniform[..., 0][actor]).tolist(), slots={})
    masks = {}
    for slot in FACE:
        m = linked & (b[..., 0] == slot)
        count = int(m.sum())
        result["slots"][slot] = dict(sameSlotDepth=int(np.count_nonzero(same & (b[..., 0] == slot))),
                                     productionLinked=count, measurements=None)
        if count >= capture.MIN_ALIGNED:
            masks[slot] = m
    if new.frame not in capture.CLOSE:
        return result
    png, aligned = zip(*(png_in_probe_order(f, im) for f, im in zip((old, new), before)))
    result["pngRegistration"] = list(aligned)
    terms = ("base", "shade", "effective-ramp", "lit-albedo", "D", "F0", "weight-effective-metal-index")
    for slot, m in masks.items():
        data = [{term: f.data(term)[m].astype("f8") for term in terms} for f in (old, new)]
        x, z = data
        gpu = uniform[m].astype("f8")
        capture.require(np.array_equal(gpu[:, 3], z["shade"][:, 3]) and (gpu[:, 2] == 9).all(),
                        f"槽 {slot} mode38 的 Shade α 或类型与实际采样不符")
        errors = []
        for idx, (arm, mapped) in enumerate(zip(data, (raw_volume, gpu[:, :1]))):
            capture.require(not arm["weight-effective-metal-index"].any(), "脸层权重、金属度或演员索引非零")
            predicted = predicted_lit(arm["base"][:, :3], arm["shade"], arm["effective-ramp"], parameters, mapped)
            local_err = dict(lit=maximum(arm["lit-albedo"][:, :3] - predicted),
                             D=maximum(arm["D"][:, :3] - .96 * predicted),
                             F0=maximum(arm["F0"][:, :3] - .04))
            capture.require(max(local_err.values()) <= TOLERANCE, f"f{new.frame} 槽{slot} 侧{idx} 着色残差 {local_err}")
            errors.append(local_err)
        old_d, new_d = x["D"][:, :3], z["D"][:, :3]
        delta = new_d - old_d
        delta_y = delta @ SOURCE_LUMA
        # 原 Shader 的亮度权重有 1e-7 的舍入余数，保留其本来的定义。
        chroma = delta - delta_y[:, None]
        final_y = None
        if all(v is not None for v in png):
            old_y, new_y = (v[m] for v in png)
            final_y = dict(r4Mean=float(old_y.mean()), r5Mean=float(new_y.mean()), delta=stats(new_y - old_y))
        result["slots"][slot]["measurements"] = dict(
            shaderErrors=dict(r4ExpectedDirectUpload=errors[0], r5ExpectedArchivedUpload=errors[1]),
            maxInputChanges={term: maximum(x[term] - z[term]) for term in ("base", "shade", "effective-ramp")},
            r4LitMean=x["lit-albedo"][:, :3].mean(axis=0).tolist(), r5LitMean=z["lit-albedo"][:, :3].mean(axis=0).tolist(),
            r4DMean=old_d.mean(axis=0).tolist(), r5DMean=new_d.mean(axis=0).tolist(), deltaD=stats(delta),
            deltaLinearDChroma=stats(chroma), deltaLinearDLuma=stats(delta_y),
            changedDOverPoint001=int(np.count_nonzero(np.max(abs(delta), axis=1) > .001)),
            shadeAlphaMean=float(gpu[:, 3].mean()), finalPngDisplayLinearLuma=final_y)
    return result


def write_markdown(report):
    measurements = [row["measurements"] for frame in (2100, 2375)
                    for row in report["frames"][frame]["slots"].values() if row["measurements"] is not None]
    support = sum(row["productionLinked"] for frame in (2100, 2375) for row in report["frames"][frame]["slots"].values()
                  if row["measurements"] is not None)
    observed = sum(v["changedDOverPoint001"] for v in measurements)
    max_lit = max((v["shaderErrors"]["r5ExpectedArchivedUpload"]["lit"] for v in measurements), default=None)
    max_d = max((v["shaderErrors"]["r5ExpectedArchivedUpload"]["D"] for v in measurements), default=None)
    result = (f"六个近景槽位共有 {support:,} 个支持像素，其中 {observed:,} 个像素至少一个 D 通道实际变化超过 0.001。"
              f"R5 的 litAlbedo 和 D 与原公式重算的最大绝对误差分别是 {max_lit:.3g}、{max_d:.3g}。"
              if len(measurements) == 6 else f"六个近景槽位中有 {len(measurements)} 个达到支持像素门槛。")
    lines = ["# R5 脸部 GPU 常量、色度与亮度", "",
             "四帧的角色诊断片元读到的肤色饱和度均等于各自 Volume 原值加 1。f15 的原值约 0.2，GPU 读回 1.2000000477；f555、f2100 和 f2375 的原值为 0，GPU 读回 1。两个近景用实际 GPU 的 Base、Shade、Ramp、Shade α 和常量重复计算 litAlbedo 与 D。" + result, "",
             "下表为 R5 减 R4b。前三个色度通道定义为线性 D 的 RGB 各自减去 Shader 加权亮度 Y。最终 PNG 的 Y 来自最终 RGB8 按 sRGB 解码后的显示线性相对亮度，取同一屏幕位置，包含后期和周围像素影响。", "",
             "| 帧 / 槽 | 支持像素 | ΔD 色度 RGB 均值 | ΔD 亮度绝对最大 | 最终 PNG ΔY 均值 / 绝对 P95 |",
             "|---|---:|---|---:|---|"]
    for fr in (2375, 2100):
        for slot, row in report["frames"][fr]["slots"].items():
            val = row["measurements"]
            if val is None:
                lines.append(f"| {fr} / {slot} | {row['productionLinked']} | — | — | — |")
                continue
            rgb = " / ".join(f"{n:+.5f}" for n in val["deltaLinearDChroma"]["mean"])
            final = val["finalPngDisplayLinearLuma"]
            label = f"{final['delta']['mean']:+.5f} / {final['delta']['absP95']:.5f}" if final else "配准未通过"
            lines.append(f"| {fr} / {slot} | {row['productionLinked']:,} | {rgb} | {val['deltaLinearDLuma']['maxAbs']:.3g} | {label} |")
    lines += ["", "支持像素要求 R4b 与 R5 槽位相同、深度相符，且各自正常与探针的后期前 HDR 完全同值，每槽至少 16 像素。全部本地实际读回归为 `APPROX_TEMP`。历史 PC 上传规则和原 PS 163 的已验证指令归为 `EXACT_ORIGINAL`，版本范围见 R4 审计。",
              "", "F02 同帧咲季原 Draw、常量缓冲和可配准皮肤区域仍缺。该对照仅量化本地两版的变化，F02 肤色像素差、亮度倍率以及视觉签收继续留空。",
              "", "[逐槽结果](TASK004-R5-FACE-METRICS.json) · [原生上传与反汇编证据](TASK004-R4-FACE-SOURCE-AUDIT.md)"]
    return "\n".join(lines) + "\n"


def main():
    audit = capture.read(AUDIT)
    capture.require(capture.sha(AUDIT) == "5380c87d5947b93817a13c007b04f9c8d419a2f5cdae217ac67980909f18e1ce"
                    and capture.sha(PARAMETERS) == audit["sha256"][str(PARAMETERS)], "R4 原始审计或 Volume 数据变化")
    frames = capture.read(PARAMETERS)["frames"]
    report = dict(schema="task004-r5-face-metrics/1", status="OBSERVED_LOCAL_GPU",
                  sourceAuditSHA256=capture.sha(AUDIT), verifierSHA256=capture.sha(Path(__file__)),
                  originalEvidence=audit["firstIdentifiedMismatch"]["archiveUniform"], localScope="APPROX_TEMP",
                  inputs=[str(R4), str(R5)], frames={}, f02SkinPixelResidual=None, f02SkinLuminanceRatio=None,
                  definitions=dict(chroma="linear D.rgb minus shader luma Y in each channel; report R5 minus R4b",
                                   shaderLumaWeights=SOURCE_LUMA.tolist(), pngDisplayLinearYWeights=REC709.tolist(),
                                   finalPNG="same coordinate; final sRGB PNG inverse EOTF then Rec.709 linear Y; post includes spatial mixing",
                                   support="same slot, original depth_match tolerance, exact normal/probe pre-post RGB in both arms, >=16",
                                   formulaMaxAbsTolerance=TOLERANCE))
    for frame in capture.ORDER:
        report["frames"][frame] = frame_metrics(saved(R4, frame, 4), saved(R5, frame, 5),
                                                frames[frame]["params"]["VLActorParameter"])
    output = SYNC / "TASK004-R5-FACE-METRICS.json"
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False, allow_nan=False) + "\n", encoding="utf-8")
    output.with_suffix(".md").write_text(write_markdown(report), encoding="utf-8")
    print(output)


if __name__ == "__main__":
    main()
