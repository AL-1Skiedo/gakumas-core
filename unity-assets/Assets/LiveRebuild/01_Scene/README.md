# 01_Scene — 舞台场景 / 大屏 / 监视器模块

> 目标：把 `env_3d_live_all001-00-noon`（舞台场景层级）与 `all-001_Monitor` / `all-001_Environment` /
> `all-001_Other` 时间线 1:1 归位，补齐 M5 跳过的共享 CAB 舞台 Prefab（panel/decal/electronics/screen/monitor）。

## 数据源

- 场景层级树：`D:\uma\unity-live\manifest\prefab-hierarchy-tree.json`
- 轨道目录：`D:\uma\unity-live\manifest\timeline-track-catalog.json`
- 强关联映射：`D:\uma\unity-live\manifest\asset-binding-map.json`

## 已归位（M1–M9 现状）

- 舞台几何：M5 从全部 `fbx_mdl_env_*` 原 bundle 实例化（非编辑态 fbx prefab）。
- 场景基准：`env_3d_live_all001-00-noon` 为映射基准（未直接运行时加载）。

## 待归位（孤儿）

- `all-001_Monitor`（44 轨 · 353 片段，含 `CampusVideoPlayerTrack` 大屏视频）
- `all-001_Environment`（5 轨，Environment 动画器未驱动）
- `all-001_Other`（17 轨）
- 共享 CAB 舞台 Prefab（`panel`/`decal`/`electronics`/`screen`/`monitor`/`led`）
- `env_3d_live_all001-00-noon` 中未挂载的舞台节点（见 ORPHAN-ASSETS-REPORT.md 第四节）

## 验收

1. 每台大屏绑定目标 `full_path` 唯一、无同名歧义。
2. 舞台 Prefab 世界变换经 `AssetBindingValidator` 校验（无 NaN/Inf/零缩放/错位）。
