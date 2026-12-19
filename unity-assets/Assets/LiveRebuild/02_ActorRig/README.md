# 02_ActorRig — 演员 Rig / 动作模块

> 目标：演员（花海咲季 Hajime）body/hair/face 1:1 装配与 `all-001_Actor` 时间线归位。

## 数据源

- 角色 Prefab 层级树：`D:\uma\unity-live\manifest\prefab-hierarchy-tree.json`（`mdl_chr_hski-*` 三个 bundle）
- 轨道目录：`D:\uma\unity-live\manifest\timeline-track-catalog.json`（`all-001_Actor`）

## 已归位（M1–M9 现状）

- M1：`mdl_chr_hski-cstm-0000_body/hair` + `mdl_chr_hski-base-0000_face` 原 bundle 1:1 装配（`SakiActorAssembly`）。
- M2：`actor-shader` 材质（Gakumas/Actor/DefaultSpec + EyeIris）。
- M4：轻微摆动（程序化）。
- `all-001_Actor` 时间线标记为 `MAPPED_EXACT`（2 轨）。

## 待归位（孤儿）

- `all-001_Actor` 的 `MotionDefinePlayerTimelineTrack`（`VL.Animation.Timeline.MotionDefinePlayerTimelineAsset`）
  的动作定义轨尚未由时间线实驱，当前由 `motion.bin` 相机/`pose.f32` 姿态离线回放替代。

## 验收

1. `all-001_Actor` 两轨绑定目标 `full_path` 指向 Actor 节点，无歧义。
2. 动作定义（MotionDefine）与原 Timeline 对齐（模块 3–5 复用校验器）。
