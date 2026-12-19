# 04_Timeline — Timeline 归位 / 校验模块

> 目标：15 条 Timeline × 768 轨的归位与唯一路径校验，供模块 3–5 直接复用。

## 数据源

- 轨道目录：`D:\uma\unity-live\manifest\timeline-track-catalog.json`（15 Timeline / 768 轨 / 5196 片段 / 2459 marker）
- 强关联映射：`D:\uma\unity-live\manifest\asset-binding-map.json`
- 说明书：`D:\uma\unity-live\manifest\TIMELINE-GUIDE.md`

## 工具

- `Editor/AssetBindingValidator.cs`：读取 `asset-binding-map.json`，提供
  1. 唯一路径查找校验（拒绝同名歧义）；
  2. 强制局部→世界变换矩阵刷新验证（NaN/Inf/零缩放/错位）。

## 验收

1. `AssetBindingValidator` 可编译、不破坏现有 M1–M9。
2. 768 轨全部有 `track_key`（`cab:path_id`）唯一标识，无遗漏。
