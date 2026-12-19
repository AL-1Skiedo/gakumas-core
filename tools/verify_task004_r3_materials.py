"""核对 Task004 R3 材质契约、R2 基线及可选的 Unity A/B 材质回读。"""

import argparse
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
import re


ROOT = Path(__file__).resolve().parents[1]
ATLAS = ROOT / "manifest/MASTER-ATLAS-CONTRACT.json"
SHADERS = ROOT / "project/Assets/Shaders"
M2 = ROOT / "project/Assets/Editor/Modules/M2_ActorMaterialModule.cs"
R2 = ROOT.parent / "render-out/task004_actor_r2"
MATERIAL_REPORT = "m2-material-report.json"
MATERIAL_SCHEMA = "task004-r3-materials-v1"
ARRAY_FIELDS = ("sourceValidKeywords", "sourceInvalidKeywords", "loadedSourceKeywords",
                "targetKeywordSpace", "validKeywords", "targetEnabledKeywords", "targetDisabledPasses")
HISTORICAL_FIELDS = ("renderer", "name", "shader", "eyeIris", "shaderType", "renderQueue",
                     "textureSlots", "baseMap", "shadeMap", "rampAddMap",
                     "baseColorR", "baseColorG", "baseColorB", "shadeColorR", "shadeColorG", "shadeColorB",
                     "multiplyColorR", "multiplyColorG", "multiplyColorB", "srcBlend", "dstBlend", "zWrite")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def source_key(bundle, cab_path):
    cab, separator, path_id = cab_path.partition(":")
    require(separator == ":" and cab.startswith("CAB-") and re.fullmatch(r"-?\d+", path_id),
            f"Atlas 源键无效 {bundle}/{cab_path}")
    return bundle, cab, path_id


def report_key(key):
    bundle, cab_path = key.split("/", 1)
    return source_key(bundle, cab_path)


def slot_index(rows):
    indexed = {(report_key(row["sourceRendererKey"]), row["rendererSlot"]): row for row in rows}
    require(len(indexed) == len(rows) == 14, "材质报告必须有 14 个不同的源 Renderer 槽")
    return indexed


def type_warning_count(log_path):
    return len(re.findall(r"^Property _LayerWeight already exists .*different type:",
                          log_path.read_text(encoding="utf-8-sig"), re.M))


def check_contract(atlas, r2_rows, main_shader, eye_shader):
    by_key = {source_key(row["bundle"], row["id"]): row for row in atlas["materials"]}
    require(len(by_key) == len(atlas["materials"]) == 9, "Atlas 必须有 9 个不同的材质三元键")
    slots = {}
    for renderer in atlas["detail"]["actorMicRendererSlots"]:
        key = source_key(renderer["bundle"], renderer["renderer"])
        for index, reference in enumerate(renderer["slots"]):
            material_key = source_key(renderer["bundle"], reference)
            require((key, index) not in slots, f"Atlas Renderer 槽重复 {key}/{index}")
            slots[key, index] = material_key, by_key[material_key]
    require(len(slots) == 14 and set(slots) == set(r2_rows), "Atlas 与 R2 的 14 个槽不一致")

    main_pass = main_shader.split('Name "MainRender"', 1)[1].split("ENDHLSL", 1)[0]
    pragma_lines = re.findall(r"^\s*#pragma\s+(?:shader_feature|multi_compile)\w*\s+(.+)$", main_pass, re.M)
    keyword_space = {word for line in pragma_lines for word in line.split("//", 1)[0].split()} - {"_"}
    require('_ADDITIONAL_ACTOR_LIGHTS' in keyword_space, "MainRender 缺少逐帧灯关键字")
    require('UsePass "Gakumas/Actor/DefaultSpec/MAINRENDER"' in eye_shader, "EyeIris 缺少 MainRender UsePass")

    evidence = []
    for slot, (key, source) in slots.items():
        old = r2_rows[slot]
        state = source["renderState"]
        valid = state["m_ValidKeywords"]
        invalid = state["m_InvalidKeywords"]
        require(report_key(old["sourceMaterialKey"]) == key and old["name"] == source["name"],
                f"R2 材质源键或名称不一致 {slot}")
        require(old["validKeywords"] == [] and valid and set(valid) <= keyword_space
                and not set(valid) & set(invalid) and "_ADDITIONAL_ACTOR_LIGHTS" not in valid,
                f"R2 或 Atlas 关键字异常 {slot}")
        require(old["disabledPasses"] == state["disabledShaderPasses"], f"R2 禁用 Pass 不一致 {slot}")

        source_type = source["properties"]["m_Floats"]["_ShaderType"]
        iris = source_type == 4
        shader_name = "Gakumas/EyeIris" if iris else "Gakumas/Actor/DefaultSpec"
        require(old["shader"] == shader_name and old["eyeIris"] is iris and old["shaderType"] == source_type,
                f"目标 Shader 或 _ShaderType 不一致 {slot}")
        shader = (eye_shader if iris else main_shader).split("SubShader", 1)[0]
        types = dict(re.findall(r'(_\w+)\s*\(\s*"[^"]+"\s*,\s*(\w+)', shader))
        floats = source["properties"]["m_Floats"]
        colors = source["properties"]["m_Colors"]
        float_conflicts = {name for name in floats if name in types and types[name] not in ("Float", "Range")}
        color_conflicts = {name for name in colors if name in types and types[name] not in ("Color", "Vector")}
        require(not float_conflicts and color_conflicts == {"_LayerWeight"} and types["_LayerWeight"] == "Float"
                and "_LayerWeight" in floats, f"源类型冲突范围改变 {slot}")
        evidence.append(dict(sourceMaterialKey=list(key), sourceRendererKey=list(slot[0]), renderer=old["renderer"],
                             rendererSlot=slot[1], validKeywords=valid, invalidKeywords=invalid,
                             disabledPasses=state["disabledShaderPasses"], shader=shader_name,
                             layerWeightSourceFloat=floats["_LayerWeight"], layerWeightSourceColor=colors["_LayerWeight"]))
    return slots, evidence


def check_runtime_report(payload, arm, slots, r2_rows):
    require(payload["schema"] == MATERIAL_SCHEMA and payload["arm"] == arm
            and payload["diagnosticsEnabled"] is True, f"{arm} 材质报告版本、分支或诊断开关不匹配")
    runtime = slot_index(payload["mats"])
    require(set(runtime) == set(slots), f"{arm} Renderer 槽与 Atlas 不一致")
    require([row["diagnosticSlot"] for row in payload["mats"]] == list(range(1, 15)),
            f"{arm} 诊断绘制 ID 缺失或重复")
    for slot, (key, source) in slots.items():
        row, old = runtime[slot], r2_rows[slot]
        context = f"{arm}/{row['renderer']}/{slot[1]}"
        require(report_key(row["sourceMaterialKey"]) == key and all(row[f] == old[f] for f in HISTORICAL_FIELDS),
                f"槽身份或历史材质字段不一致 {context}")
        for field in ARRAY_FIELDS:
            value = row[field]
            require(isinstance(value, list) and len(set(value)) == len(value),
                    f"{field} 必须是去重数组 {context}")
        state = source["renderState"]
        valid = set(state["m_ValidKeywords"])
        invalid = set(state["m_InvalidKeywords"])
        loaded = set(old["validKeywords"])
        require(set(row["sourceValidKeywords"]) == valid and set(row["sourceInvalidKeywords"]) == invalid
                and set(row["loadedSourceKeywords"]) == loaded, f"源关键字回读异常 {context}")
        space = set(row["targetKeywordSpace"])
        enabled = set(row["targetEnabledKeywords"])
        applied = loaded if arm == "legacy" else valid
        require(valid | {"_ADDITIONAL_ACTOR_LIGHTS"} <= space, f"目标 keywordSpace 缺少声明 {context}")
        require(set(row["validKeywords"]) == applied and enabled == applied and not enabled & invalid,
                f"实际材质启用词与分支契约不符 {context}")
        require(row["forwardPass"].casefold() == "mainrender" and row["forwardPassIndex"] >= 0,
                f"目标 MainRender 或 EyeIris UsePass 回读不符 {context}")
        passes = {name.casefold() for name in state["disabledShaderPasses"]}
        require({name.casefold() for name in row["disabledPasses"]} == passes, f"源禁用 Pass 不符 {context}")
        if "universalforwardoutline" in passes:
            passes.add("srpdefaultunlit")
        require({name.casefold() for name in row["targetDisabledPasses"]} == passes, f"目标禁用 Pass 回读不符 {context}")

        source_float = source["properties"]["m_Floats"]["_LayerWeight"]
        source_color = source["properties"]["m_Colors"]["_LayerWeight"]
        target_float = row["layerWeightTargetFloat"]
        require(row["layerWeightTargetType"] == "Float" and row["layerWeightFloatWritten"] is True
                and row["layerWeightColorWriteAttempted"] is (arm == "legacy")
                and row["layerWeightSourceFloat"] == source_float
                and row["layerWeightSourceColor"] == dict(zip("xyzw", (source_color[k] for k in "rgba")))
                and type(target_float) in (int, float) and math.isfinite(target_float)
                and (arm == "legacy" or target_float == source_float), f"_LayerWeight 回读不符 {context}")
    return runtime


def verify_arm(directory, arm, slots, baseline):
    report = directory / MATERIAL_REPORT
    log = directory / "unity.log"
    runtime = check_runtime_report(read_json(report), arm, slots, baseline)
    warnings = type_warning_count(log)
    require(warnings == (14 if arm == "legacy" else 0), f"{arm} 的 _LayerWeight 类型告警数异常 {warnings}")
    return runtime, dict(reportSHA256=sha256(report), logSHA256=sha256(log), layerWeightTypeWarnings=warnings)


def negative_checks(slots, baseline):
    # 验证校验器拒绝的单项篡改。此历史基线派生的测试数据没有运行时证据资格。
    fixture = dict(schema=MATERIAL_SCHEMA, arm="fixed", diagnosticsEnabled=True, mats=[])
    for slot, (_, source) in slots.items():
        state = source["renderState"]
        values = source["properties"]
        passes = state["disabledShaderPasses"]
        legacy = baseline[slot]
        valid = state["m_ValidKeywords"]
        fixture["mats"].append(dict(legacy, diagnosticSlot=len(fixture["mats"]) + 1, forwardPass="MAINRENDER",
            forwardPassIndex=0, sourceValidKeywords=valid, sourceInvalidKeywords=state["m_InvalidKeywords"],
            loadedSourceKeywords=legacy["validKeywords"], targetKeywordSpace=valid + ["_ADDITIONAL_ACTOR_LIGHTS"],
            validKeywords=valid, targetEnabledKeywords=valid,
            targetDisabledPasses=passes + (["SRPDefaultUnlit"] if "UniversalForwardOutline" in passes else []),
            layerWeightFloatWritten=True, layerWeightColorWriteAttempted=False,
            layerWeightSourceFloat=values["m_Floats"]["_LayerWeight"], layerWeightTargetType="Float",
            layerWeightTargetFloat=values["m_Floats"]["_LayerWeight"],
            layerWeightSourceColor=dict(zip("xyzw", (values["m_Colors"]["_LayerWeight"][k] for k in "rgba")))))
    check_runtime_report(fixture, "fixed", slots, baseline)
    with_invalid = next(i for i, row in enumerate(fixture["mats"]) if row["sourceInvalidKeywords"])
    with_outline = next(i for i, row in enumerate(fixture["mats"]) if "SRPDefaultUnlit" in row["targetDisabledPasses"])
    negatives = (
        ("arm", 0, "arm", "legacy"),
        ("missing_slot", 0, "diagnosticSlot", 2),
        ("wrong_bundle", 0, "sourceMaterialKey", "other-bundle/CAB-fake:123"),
        ("absent_keyword", 0, "targetKeywordSpace", ["_ADDITIONAL_ACTOR_LIGHTS"]),
        ("lost_keyword", 0, "targetEnabledKeywords", []),
        ("invalid_keyword", with_invalid, "targetEnabledKeywords",
         fixture["mats"][with_invalid]["targetEnabledKeywords"] + fixture["mats"][with_invalid]["sourceInvalidKeywords"]),
        ("missing_usepass", next(i for i, row in enumerate(fixture["mats"]) if row["eyeIris"]), "forwardPassIndex", -1),
        ("enabled_disabled_pass", with_outline, "targetDisabledPasses",
         [name for name in fixture["mats"][with_outline]["targetDisabledPasses"] if name != "SRPDefaultUnlit"]),
        ("color_over_float", 0, "layerWeightColorWriteAttempted", True),
        ("changed_float", 0, "layerWeightTargetFloat", 0.5),
    )
    for label, index, field, value in negatives:
        corrupt = deepcopy(fixture)
        target = corrupt if field == "arm" else corrupt["mats"][index]
        target[field] = value
        try:
            check_runtime_report(corrupt, "fixed", slots, baseline)
        except ValueError:
            continue
        raise ValueError(f"校验器接受了反例 {label}")
    return [label for label, *_ in negatives]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--legacy-dir", type=Path, help="R3 legacy 实跑目录，含 m2-material-report.json 与 unity.log")
    parser.add_argument("--fixed-dir", type=Path, help="R3 fixed 实跑目录，含 m2-material-report.json 与 unity.log")
    parser.add_argument("--out", type=Path, help="另存 JSON 收据")
    args = parser.parse_args()

    historical = R2 / MATERIAL_REPORT
    historical_log = R2 / "unity.log"
    baseline = slot_index(read_json(historical)["mats"])
    main_shader, eye_shader = (SHADERS / name for name in ("GakumasActorDefaultSpec.shader", "GakumasEyeIris.shader"))
    slots, evidence = check_contract(read_json(ATLAS), baseline,
                                     main_shader.read_text(encoding="utf-8-sig"), eye_shader.read_text(encoding="utf-8-sig"))
    warnings = type_warning_count(historical_log)
    require(warnings == 14, f"R2 的 _LayerWeight 类型告警数异常 {warnings}")
    receipt = dict(schema="task004-r3-material-verification-v1", atlasSHA256=sha256(ATLAS), m2SHA256=sha256(M2),
                   mainShaderSHA256=sha256(main_shader), eyeShaderSHA256=sha256(eye_shader),
                   r2Historical=dict(reportSHA256=sha256(historical), logSHA256=sha256(historical_log),
                                     slotsWithMissingKeywords=14, layerWeightTypeWarnings=warnings),
                   sourceContract=evidence, rejectedSyntheticNegatives=negative_checks(slots, baseline), unityMaterialReadback={})
    verified = {}
    for arm, directory in (("legacy", args.legacy_dir), ("fixed", args.fixed_dir)):
        if directory is not None:
            verified[arm], receipt["unityMaterialReadback"][arm] = verify_arm(directory, arm, slots, baseline)
    if len(verified) == 2:
        require(all(verified["legacy"][slot]["diagnosticSlot"] == verified["fixed"][slot]["diagnosticSlot"] for slot in slots),
                "A/B 的诊断绘制 ID 与槽映射不同")
    receipt["status"] = "CPU_MATERIAL_READBACK_VERIFIED" if len(verified) == 2 else "PARTIAL" if verified else "CONTRACT_ONLY"
    receipt["gpuDrawVerified"] = None
    result = json.dumps(receipt, ensure_ascii=False, indent=2) + "\n"
    if args.out is not None:
        args.out.write_text(result, encoding="utf-8")
    else:
        print(result, end="")


if __name__ == "__main__":
    main()
