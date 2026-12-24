# gakumas-core

[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](https://www.gnu.org/licenses/agpl-3.0)

**作者 / Copyright (c) 2026 kiedo**

`gakumas-core` 是一套用于将标准明文 `UnityFS` Live 演出资产（Timeline、角色骨架与物理摆动、舞台灯光、镜头轨道、特效与观众席配置）离线提取并重建为可独立运行的 **Unity 6 URP** 演出工程的通用批量转换管线源码。

> **合规与版权说明**：本仓库**仅包含**自研 Python 提取管线脚本、Unity 6 C# 渲染/重建脚本与着色器，**不包含**任何受版权保护的游戏原始资源、解密密钥、缓存文件或未授权第三方解包器源码。完整的第三方开源许可、前人参考项目致谢与致歉声明请参阅 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 目录结构

- `tools/` — Python 离线提取、合约校验、灯光/物理/特效烘焙与音频对齐脚本（需 Python 3.12 + `UnityPy==1.25.2`、`numpy`、`imagecodecs`、`pillow`）
  - `tools/studio_pipeline/` — 自研无版权纯解析辅助模块：`motion_scalar.py`（Unity 压缩动画曲线与标量轨道解析）与 `web_camera.py`（镜头控制器拓扑与关键帧解析），供 `performance_export.py` 直接调用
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

---

## 资源转换管线、辅助工具用法与工程构建指南

### 1. 明文 UnityFS → 离线曲包转换管线

> **合规边界说明**：本仓库**仅包含**面向标准明文 `UnityFS` 的纯解析与烘焙脚本，不包含任何加密清单解密逻辑、密钥或未授权第三方解包器（如原始工作区中涉及加密清单读取的 `catalog.py` 未纳入本仓库）。所有输入资产须由用户自行合法准备为标准明文 `UnityFS`。

#### 核心产物生成方式
| 产物 | 生成方式与源码对应 |
| --- | --- |
| `stage.stream`（`stageStream`） | 由 `tools/generic_stage.py` 读取明文 `UnityFS` 的 CAB/PPtr 场景网格、顶点流与原始纹理块并输出二进制流。Unity 编辑器模式下（`Assets/Editor/GenericLive/GenericStage.cs`）当 `song.json` 中 `stageStream` 为空时会自动通过 `live_python6.py` 管道拉起 `generic_stage.py`；**Standalone 播放器必须预先固化为离线 `stage.stream`**。 |
| `song.json` | 单曲主清单（反序列化为 `LiveSongConfig`），汇总各子脚本产物相对路径与帧率/总帧数元数据，可按上文 `LiveSongConfig` 合约由脚本拼装生成。 |
| `cast/actors-only.json` | 单曲演员阵容与舞台节点映射清单（body/hair/face 部件与舞台槽位），由上层装配器按曲目生成，运行时由 `StudioLibrary.cs` 按 `cfg.castProgram`（默认 `cast/actors-only.json`）读取。 |
| `FaceMesh.asset` | 从本地明文角色 `mdl_chr_*-base-*_face` `UnityFS` 包中提取并保存为 Unity 序列化 `Mesh` 资产（含表情 BlendShapes），供 `StudioBindings.faceKeys` 与 `M1_RigCameraSyncModule.cs` 绑定。因属于受版权保护的角色网格资产，仓库中不附带该文件。 |

#### 单曲典型转换顺序与命令示例
```powershell
# 0. 准备 Python 3.12 环境
pip install UnityPy==1.25.2 numpy imagecodecs pillow

# 1. 建立场馆 CAB/PPtr 索引与合约（generic_venue.py / build_stage_contract.py）
python -B tools/generic_venue.py <song.json> <installed.json> <catalog.json> <venue_bundle_key>

# 2. 导出舞台二进制流 stage.stream（含几何、纹理块、激光/环境轨）
python -B tools/generic_stage.py <path/to/song.json> > shows/<songId>/stage.stream

# 3. 导出相机控制器、表情轨与材质覆盖（自动调用 tools/studio_pipeline/motion_scalar.py 与 web_camera.py）
python -B tools/performance_export.py --config <path/to/song.json> --out shows/<songId>/performance

# 4. 导出灯光程序、特效、后处理、物理摆动、观众席贴图与大屏视频
python -B tools/generic_light_program.py <path/to/song.json> ...
python -B tools/generic_vfx.py <path/to/song.json> ...
python -B tools/generic_motion_volume.py <path/to/song.json> shows/<songId>/post.json
python -B tools/generic_actor_swing.py <path/to/song.json> ...
python -B tools/generic_crowd_maps.py <path/to/song.json> shows/<songId>/crowd
python -B tools/generic_movie.py <path/to/song.json> ...

# 5. 将音频转为 48000 Hz、16-bit 双声道裸 PCM
ffmpeg -i <source_audio> -f s16le -acodec pcm_s16le -ar 48000 -ac 2 shows/<songId>/audio.pcm
```

#### 附带纯解析小工具（`tools/studio_pipeline/`）
- **`motion_scalar.py`**：纯 Python 标准库实现，提供 `ScalarClip` 类解析 Unity `AnimationClip` 的 `m_MuscleClip` 压缩流与标量/浮点曲线（支持 `crc32` 绑定查询与帧插值），供 `performance_export.py` 解析表情与相机标量轨道，也可单独作为库导入：
  ```python
  from tools.studio_pipeline.motion_scalar import ScalarClip
  clip = ScalarClip(unity_anim_clip_typetree)
  val = clip.sample(curve_key, time_sec)
  ```
- **`web_camera.py`**：基于 `numpy` + 标准库，提供 `_controllers(...)` 解析 Live 镜头控制器层级与关键帧变换，供 `performance_export.py` 导出相机控制器标识与轨道数据。

---

### 2. 资源来源（DMM vs Android）与跨曲复用

1. **DMM 与 Android `UnityFS` 兼容性**：
   - 本管线在 **DMM（Windows）明文 `UnityFS`** 上完成开发与验证；解析层基于标准 `UnityPy==1.25.2`，可直接读取标准明文 **Android `UnityFS`**；
   - **差异点在于纹理压缩格式**：DMM 以 `BC7` / `BC6H` 为主，Android 以 `ASTC` / `ETC2` 为主。直接转换 Android 资产时，需在导出脚本与 Unity 端加载器中同步放开 `ASTC` / `ETC2` 透传或统一解码。
2. **角色、服装、舞台跨曲复用**：
   - 底层数据天然支持按角色/服装/舞台独立存储；当前公开版 `LiveSongConfig` 以单曲目录 `shows/<songId>/` 相对路径加载，移动端播放器可在 `StudioLibrary` / `GenericLiveCast` 中扩展一层公共资源池（如 `shared/actors/`、`shared/venues/`）实现跨曲去重与动态换装。
3. **与网页端中间数据的关系**：
   - 网页端 WebGL/Three.js 转换器是**单向消费**本仓库导出的 `shows/<songId>/` 离线曲包再转码为浏览器静态分片；因此上游离线曲包格式完全同源，但网页端最终产物不能直接回喂 Unity 6。

---

### 3. 从全新克隆到构建 Unity 6 独立播放器

1. **准备工程**：创建或打开 Unity **`6000.0.77f1` URP** 工程，将本仓库 `unity-assets/` 下的 `Assets/`、`Packages/`、`ProjectSettings/` 拷贝至工程根目录。
2. **补齐 `Newtonsoft.Json` 依赖**：
   - 原始工程在 `Assets/GenericLive/Runtime/External/Newtonsoft.Json.dll` 使用的是 **`Newtonsoft.Json 13.0.1`**（MIT License，`FileVersion=13.0.1.25517`）；
   - 请从 NuGet 获取官方 `Newtonsoft.Json 13.0.1`（`netstandard2.0`）放回该路径，或通过 Unity Package Manager 安装官方包 `com.unity.nuget.newtonsoft-json`（使用 UPM 安装时请删除孤立的 `Newtonsoft.Json.dll.meta` 以避免重复定义冲突）。
3. **准备 `FaceMesh.asset`（或改造为运行时加载）**：
   - `Assets/Editor/LiveStudioBuild.cs` 构建时会扫描 `Assets/` 下文件名以 `FaceMesh.asset` 结尾的 `Mesh` 资产写入 `StudioBindings`，若缺失会抛出 `Missing studio bindings`；
   - 桌面测试可从本地明文 `*_face` 包提取并保存至少一个 `Assets/<Name>FaceMesh.asset`；**Android 通用播放器建议移除 `paths.Length == 0` 强校验**，并改造 `StudioBindings.MeshFor` / `M1_RigCameraSyncModule` 从外部曲包动态加载面部网格。
4. **配置构建环境变量并执行 `LiveStudioBuild.Build`**：
   - `GAKUMAS_LIVE_CONFIG`：指向至少一个已准备好的本地 `song.json`（或改设 `GAKUMAS_STUDIO_MATERIALS` 指向材质关键字清单），供 `LiveStudioBuild.Variants()` 收集 Shader Keyword 变体，防止 Release 构建被 Unity 裁剪；
   - `M9_OUT_DIR`：构建日志输出目录（生成 `shaders.txt`、`variant-keywords.txt`、`summary.txt`、`done.txt`）；
   - `GAKUMAS_STUDIO_EXE`：目标可执行文件输出路径（⚠️ `LiveStudioBuild.cs` 第 57 行原含本机路径防误写校验 `D:\uma\render-out\unity_studio_player\`，跨机/移植构建时请先移除该硬编码校验）；
   - `GAKUMAS_STUDIO_IL2CPP=1`（可选）：启用 IL2CPP Release 构建；
   - ⚠️ `LiveStudioBuild.cs` 默认固定 `BuildTarget.StandaloneWindows64`、`Direct3D11` 与 `MeshDeformation.GPU`，构建 Android 请切换为 `BuildTarget.Android` 与 `Vulkan / OpenGLES3`。

---

### 4. 独立摄影场景（非 Live 场景）说明

- 当前 `gakumas-core` 仓库**仅覆盖 Live 演出时间轴播放器**，不包含独立于 Live 时间轴的角色展示、衣帽间、休息室、练习室或教室等非 Live 场景的 Unity 6 运行时加载实现。
- 第三方移动端若需实现独立摄影/换装场景，可在复用本仓库角色着色器（`GenericLive/Actor/*`）、蒙皮与物理摆动模块的基础上自行编写轻量场景控制器。

---

## 免责声明

- 本项目为粉丝自制的**非商业研究与学习工具**，与 Bandai Namco Entertainment、QualiArts 及其他相关版权方无任何关联。
- 本仓库**不包含、也不提供**任何受版权保护的游戏原始资源（模型、贴图、音频、视频、剧本数据）、解密密钥、在线资源接口或未授权第三方解包器源码。
- 使用者应自行确保所有输入资产来源合法，仅在法律法规与相关开源协议（AGPL-3.0 及 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 所列上游许可）允许的范围内使用本源码；因违规使用、传播版权内容或非法解包所产生的一切责任由使用者自行承担。

## 开源协议（GNU AGPL-3.0）

本项目由 **kiedo** 开源，采用 **[GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE)** 许可协议发布：

- 你可以自由查看、使用、学习、修改与再分发本项目源码；
- **署名与保留声明**：任何再分发或衍生作品必须保留原作者版权声明（`Copyright (c) 2026 kiedo`）、本 `LICENSE` 文件与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；
- **相同方式共享（含网络服务条款）**：如果你修改了本项目（包括将修改版部署为网页/网络服务供他人使用），必须以 **AGPL-3.0** 协议公开你修改后的完整对应源代码。

## 致谢与致歉

本项目在研发过程中参考了多位社区前辈的开源与研究工作（包括 `gkmasToolkit`、`HoshimiToolkit`、`Gakuen-idolmaster-ab-decrypt`、`gakuen-idolmaster-global-metadata-decrypt`、`GakuStage`、`GakuActors`、`GakuLoader`、`GakuBurstBridge`、`Warfarin Studio` 等），并在 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 中完整列明了出处、许可证状态与致歉说明。
