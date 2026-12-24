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

## 离线导出曲包目录规范与 Unity 6 读取方式

> **重要说明**：`gakumas-core` 仅定义**本地离线导出曲包目录**与 **Unity 6 URP 运行时读取合约**，不提供也不依赖任何线上资源接口（且与网页端 WebGL/Three.js 分片格式不通用）。第三方如需基于本仓库制作独立播放器（含移动端），请遵循 **AGPL-3.0** 协议，由用户本地导入或自行从合法获取的明文 `UnityFS` 资产离线转换。

### 1. 曲包根目录结构（`shows/<songId>/`）

Unity 6 播放器默认扫描 `<应用根目录>/shows/`（亦可通过命令行参数 `--songs-dir <目录>` 指定任意路径），每个包含 `song.json` 的子目录会被识别为一首可播放曲目（见 `Assets/GenericLive/Runtime/StudioPlayer.cs`、`StudioLibrary.cs`、`StudioShow.cs`）：

```text
shows/
└── <songId>/                          # 单曲包目录（由 tools/ 离线脚本生成）
    ├── song.json                      # 必需：主演出清单（反序列化为 LiveSongConfig）
    ├── audio.pcm                      # 必需：48000 Hz、16-bit 双声道裸 PCM（4 字节/采样）
    ├── meta.json                      # 可选：曲库展示元信息（title / artist / subtitle / category / accentColor / characters / aliases）
    ├── jacket.png                     # 可选：封面图（支持 jacket.png / .jpg / .jpeg）
    ├── cast/
    │   └── actors-only.json           # 角色阵容与 stage 映射清单（由 song.json 的 castProgram 指定）
    ├── tln_live_<songId>-camera.json  # 镜头与时间轴导演数据（由 directorPath / cameraPath 指定）
    └── ...                            # 其余由 song.json 相对路径引用的舞台、灯光、特效、物理、观众席与二进制网格文件
```

### 2. `song.json` 核心字段合约（`LiveSongConfig`）

`Assets/GenericLive/Runtime/Native/LiveSongConfig.cs` 以 `song.json` 所在目录为基准解析相对路径，关键字段如下：

- **必填基础字段**：`programId`、`venue`、`timeline`、`fps`（`> 0`）、`totalFrames`（`> 0`）、`width`、`height`（可选 `fixedStepRate` 与 `fps` 一致以启用整数积分时钟）
- **角色与镜头**：`castProgram`、`directorPath`、`cameraPath`、`actorRoot`、`faceBindings`、`faceMesh`、`body`、`hair`、`face`、`actorHairPath`、`swingPath`、`actorWindPath`、`propsPath`
- **舞台 / 灯光 / 特效 / 后期**：`atlasPath`、`stageStream`、`performancePath`、`venueFxPath`、`lightingPath`、`probeSHA256`、`materialPath`、`rimPath`、`postPath`、`actorPostPath`、`crowdPath`、`crowdTextures`、`videoSourcePath`

### 3. Unity 6 运行时读取入口

本仓库提供两种零线上依赖的本地加载方式：

1. **曲库 / 播放器模式（`StudioPlayer.cs` + `StudioLibrary.cs` + `StudioShow.cs`）**
   - 启动时通过 `Catalog(directory)` 枚举 `--songs-dir`（默认 `<Application.dataPath>/../shows`）下全部含 `song.json` 的子目录；
   - `SongCard.Read(folder)` 校验 `song.json` 并计算曲长（`totalFrames / fps`）；
   - 选中曲目后由 `StudioPlayer` 读取 `audio.pcm` 与 `LiveSongConfig`，交由 `StudioShow`、`CatalogVenue`、`CatalogPerformance`、`GenericLiveCast` 与 `ILiveModule` 管线装配播放；
   - 常用启动参数：`--songs-dir <曲包根目录>`、`--song <programId>`（直开指定曲目）、`--run-dir <日志目录>`。
2. **环境变量单曲直连模式（`LiveSongConfig.cs`）**
   - 设置环境变量 `GAKUMAS_GENERIC_PIPELINE=1` 与 `GAKUMAS_LIVE_CONFIG=<path/to/song.json>`（可选 `GAKUMAS_GENERIC_RES=1920x816` 覆盖输出分辨率），运行时通过 `LiveSongConfig.Current` 直接加载单曲配置。

## 常见问题、可选原生插件与跨平台（Android）移植说明

### 1. 在线资源接口与动态加载边界
- **无在线资源接口**：本工程为纯离线本地架构，不包含也不提供任何在线资源获取、索引或热更新接口；
- **支持动态加载新曲目**：无需重新构建 Unity 工程，向 `--songs-dir`（默认 `shows/`）热增删符合上述 `song.json` 合约的子目录即可识别并切换新歌与对应舞台/阵容；
- **跨曲自由换装/换角色**：当前公开版按单曲 `song.json` + `cast/actors-only.json` 整曲装载，运行时跨曲动态替换角色或服装需自行扩展 `GenericLiveCast`。

### 2. 原生库依赖（`StudioShadowFit` & `StudioGpuCost`）
两者均为**可选加速/性能剖析插件，缺失不影响工程编译与正常播放**：
- `StudioShadowFit`（`GenericActorShadowFeature.cs`）：角色阴影包围盒拟合的原生 SIMD 加速，源码内部已自带 `try/catch` 降级至纯 C# 托管实现（`transformUnavailable` / `fitUnavailable`）；
- `StudioGpuCost`（`GpuCost.cs` / `StudioPlayer.cs`）：仅在 Windows DX11 下启用 `--gpu-cost` 性能打点时使用，在 `GpuCost.cs` 中已被 `#if UNITY_STANDALONE_WIN` 隔离（移植非 Windows 平台时给 `StudioPlayer.cs` 的 `DllImport` 补齐同等宏隔离即可）。

### 3. 工程独立编译与 Android 跨平台移植注意事项
在 Windows Unity 6 (`6000.0.77f1` URP) 下准备好本地曲包即可独立编译运行（`Assets/Editor/` 下脚本仅用于开发期校验，不参与 Standalone 运行）。若计划移植至 **Android / 移动端**，除 DX11 基准检查外需重点适配以下 4 项：
1. **纹理格式（`BC7` / `BC6H` → `ASTC` / `ETC2` / `RGBA32`）**：`GenericGpuCrowd.cs`、`GenericGpuCrowdProjection.cs`、`CatalogVenue.cs`、`GenericCastModule.cs`、`LivePerformance.cs` 默认加载桌面压缩格式 `TextureFormat.BC7` / `BC6H`，移动端需改为 ASTC/ETC2 或未压缩 RGBA32；
2. **音频输出（`winmm.dll` → Unity `AudioSource`）**：`Assets/GenericLive/Studio/LiveWaveTransport.cs` 调用了 Windows `winmm.dll`（`waveOut*`），移动端请改用 Unity 原生 `AudioSource`（`StudioPlayer.ReadTrack` 已提供 `AudioClip` 读取实现）；
3. **Windows 诊断 API 与盘符检查**：`StudioPlayer.cs`（`pdh.dll` / `kernel32.dll` / `psapi.dll` 及 `D:\` 日志路径校验）与 `GenericMonitor.cs`（`kernel32.dll`）需用 `#if UNITY_STANDALONE_WIN` 隔离，并将日志路径改为 `Application.persistentDataPath`；
4. **移动端 GPU 渲染预算**：`GenericActorShadowFeature` 默认 4096 阴影图、`GenericDeferredFeature` MRT 与 `GenericFlare.compute` 需按目标机型的 Vulkan / OpenGL ES 3 能力做分辨率与特性降级。

## 开源协议（GNU AGPL-3.0）

本项目由 **kiedo** 开源，采用 **[GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE)** 许可协议发布：

- 你可以自由查看、使用、学习、修改与再分发本项目源码；
- **署名与保留声明**：任何再分发或衍生作品必须保留原作者版权声明（`Copyright (c) 2026 kiedo`）、本 `LICENSE` 文件与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；
- **相同方式共享（含网络服务条款）**：如果你修改了本项目（包括将修改版部署为网页/网络服务供他人使用），必须以 **AGPL-3.0** 协议公开你修改后的完整对应源代码。

## 致谢与致歉

本项目在研发过程中参考了多位社区前辈的开源与研究工作（包括 `gkmasToolkit`、`HoshimiToolkit`、`Gakuen-idolmaster-ab-decrypt`、`gakuen-idolmaster-global-metadata-decrypt`、`GakuStage`、`GakuActors`、`GakuLoader`、`GakuBurstBridge`、`Warfarin Studio` 等），并在 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 中完整列明了出处、许可证状态与致歉说明。
