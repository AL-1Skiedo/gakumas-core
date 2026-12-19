# gakumas-core

[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](https://www.gnu.org/licenses/agpl-3.0)

**作者 / Copyright (c) 2026 kiedo**

`gakumas-core` 是一套用于将标准明文 `UnityFS` Live 演出资产（Timeline、角色骨架与物理摆动、舞台灯光、镜头轨道、特效与观众席配置）离线提取并重建为可独立运行的 **Unity 6 URP** 演出工程的通用批量转换管线源码。

> **合规与版权说明**：本仓库**仅包含**自研 Python 提取管线脚本、Unity 6 C# 渲染/重建脚本与着色器，**不包含**任何受版权保护的游戏原始资源、解密密钥、缓存文件或未授权第三方解包器源码。完整的第三方开源许可、前人参考项目致谢与致歉声明请参阅 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 目录结构

- `tools/` — Python 离线提取、合约校验、灯光/物理/特效烘焙与音频对齐脚本（需 Python 3.12 + `UnityPy==1.25.2`、`numpy`、`imagecodecs`、`pillow`）
- `unity-assets/` — Unity 6 URP 工程自研脚本与着色器（`Assets/*.cs`、`Assets/*.shader`、`Assets/Editor/`、`Assets/GenericLive/`、`Assets/LiveRebuild/`、`Assets/Shaders/`、`Assets/R7NativeGrading/`、`Assets/R7bNativeGrading/`、`ProjectSettings/`、`Packages/manifest.json`）
- `LICENSE` — GNU Affero General Public License v3.0（AGPL-3.0）完整许可文本
- `THIRD_PARTY_NOTICES.md` — 第三方开源许可、前人参考项目致谢与致歉声明

## 环境要求

- **Unity**：Unity 6 (`6000.0.77f1` URP)
- **Python**：Python 3.12（`pip install UnityPy==1.25.2 numpy imagecodecs pillow`）
- **可选命令行工具**：`ffmpeg`（音视频封装）、`vgmstream-cli`（音频解码）

## 开源协议（GNU AGPL-3.0）

本项目由 **kiedo** 开源，采用 **[GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE)** 许可协议发布：

- 你可以自由查看、使用、学习、修改与再分发本项目源码；
- **署名与保留声明**：任何再分发或衍生作品必须保留原作者版权声明（`Copyright (c) 2026 kiedo`）、本 `LICENSE` 文件与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；
- **相同方式共享（含网络服务条款）**：如果你修改了本项目（包括将修改版部署为网页/网络服务供他人使用），必须以 **AGPL-3.0** 协议公开你修改后的完整对应源代码。

## 致谢与致歉

本项目在研发过程中参考了多位社区前辈的开源与研究工作（包括 `gkmasToolkit`、`HoshimiToolkit`、`Gakuen-idolmaster-ab-decrypt`、`gakuen-idolmaster-global-metadata-decrypt`、`GakuStage`、`GakuActors`、`GakuLoader`、`GakuBurstBridge`、`Warfarin Studio` 等），并在 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 中完整列明了出处、许可证状态与致歉说明。
