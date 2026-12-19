# 03_LightingVFX — 灯光 / VFX 模块

> 目标：舞台灯具、Gobo 图案灯、粒子特效、纱幕、平行光 1:1 归位。

## 数据源

- 轨道目录：`D:\uma\unity-live\manifest\timeline-track-catalog.json`
- 强关联映射：`D:\uma\unity-live\manifest\asset-binding-map.json`
- 孤儿审计：`D:\uma\unity-live\manifest\ORPHAN-ASSETS-REPORT.md`

## 已归位（M1–M9 现状）

- M5：舞台几何 + 程序化灯光（近似替代，非 Timeline 实驱）。
- `all-001_Light` / `all-001_Gobo` / `all-001_Equipment` 标记为 `PARTIAL_APPROX`。

## 待归位（孤儿）

- `all-001_Gobo`（80 轨 · 125 片段）—— Gobo 图案灯
- `all-001_Effect`（43 轨 · 49 片段）—— 粒子特效
- `eff_cav_mov_all-001`（10.6 MB，VideoClip 特效）
- `all-001_Equipment` 内 `LiveEquipmentPsylliumTrack`（纱幕）/ `LiveEquipmentDirectionalLightTrack`（平行光）
- `all-001_Light` 内 293 个 `LiveEquipmentLightClip`（逐灯调度）

## 验收

1. 每盏灯的绑定目标 `full_path`（如 `RealLight/Spot Light_L`）唯一。
2. 灯具 Transform 经校验器强制局部→世界矩阵刷新，无 NaN/Inf/零缩放/错位。
