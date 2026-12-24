# gakumas-core（Unity Live 通用批量转换管线）第三方许可、前人致谢与致歉声明

## 一、致歉与合规整改声明

我们谨向以下前人开源/社区项目的作者致以诚挚的歉意：

- **[@kishidanatsumi](https://github.com/kishidanatsumi)**（[gkmasToolkit](https://github.com/kishidanatsumi/gkmasToolkit)）及 **[@MalitsPlus](https://github.com/MalitsPlus)**（[HoshimiToolkit](https://github.com/MalitsPlus/HoshimiToolkit)）
- **[@nijinekoyo](https://github.com/nijinekoyo)**（[Gakuen-idolmaster-ab-decrypt](https://github.com/nijinekoyo/Gakuen-idolmaster-ab-decrypt)）及 **[@chinosk6](https://github.com/chinosk6)**（[gakuen-idolmaster-global-metadata-decrypt](https://github.com/chinosk6/gakuen-idolmaster-global-metadata-decrypt)）
- **[@54yq](https://github.com/54yq)**（[GakuStage](https://github.com/54yq/GakuStage) / [GakuActors](https://github.com/54yq/GakuActors)）

在本工具链的早期本地开发与探索阶段，由于我们在开源许可与著作权合规方面的疏忽，曾在离线脚本中直接调用或参考了上述项目的解包模块（例如早期 `generic_venue.py` 对 `gkmasToolkit/MaskedHeaderStream.py` 的调用、`catalog.py` 对 `Gakuen-idolmaster-ab-decrypt` 路径的引用）以及舞台交互工作流，且未能及时注明完整出处与许可证状态。

现已完成全面审计与合规整改：
1. **移除未授权第三方解包调用**：`tools/generic_venue.py` 已移除对 `gkmasToolkit/MaskedHeaderStream.py` 的直接导入，本打包工具仅处理标准明文 `UnityFS` 资源，**不包含**任何无开源许可证的第三方解包源码，也**不包含**任何游戏原始资产。
2. **完整标注所有前人项目与许可证**：下文完整列出了本管线依赖的所有开源库、离线研究工具及前人参考项目的作者、仓库链接与许可证类型。

感谢各位社区前辈与原作者的开源贡献与指正。

---

## 二、前人解包工具与社区项目致谢（参考出处）

以下项目在早期解包研究、资产格式认知或舞台交互思路上为本项目提供了重要帮助，特此注明出处与许可状态（**本压缩包内均未夹带这些无开源许可或 GPL 项目的源码**）：

| 项目名称 | 作者 / 维护者 | 项目地址 | 许可证状态 | 说明 |
| --- | --- | --- | --- | --- |
| **gkmasToolkit** | [@kishidanatsumi](https://github.com/kishidanatsumi) | https://github.com/kishidanatsumi/gkmasToolkit | 未附开源许可（保留所有权利） | 早期离线资产清单与 AssetBundle 头部结构参考（衍生自 HoshimiToolkit）；本包已移除对其源码的直接调用 |
| **HoshimiToolkit** | [@MalitsPlus](https://github.com/MalitsPlus) | https://github.com/MalitsPlus/HoshimiToolkit | 开源社区项目 | `gkmasToolkit` 的上游项目，致谢其前期研究 |
| **Gakuen-idolmaster-ab-decrypt** | [@nijinekoyo](https://github.com/nijinekoyo) | https://github.com/nijinekoyo/Gakuen-idolmaster-ab-decrypt | 未附开源许可（保留所有权利） | 早期本地 AssetBundle 解密与 Unity 版本补齐思路参考；本包未包含其源码 |
| **gakuen-idolmaster-global-metadata-decrypt** | [@chinosk6](https://github.com/chinosk6) | https://github.com/chinosk6/gakuen-idolmaster-global-metadata-decrypt | 开源社区项目 | 早期元数据与逆向社区研究参考 |
| **GakuStage** | [@54yq](https://github.com/54yq) | https://github.com/54yq/GakuStage | 未附开源许可（保留所有权利） | 早期舞台控制台与镜头交互设计灵感参考；本包未包含其源码 |
| **GakuActors** | [@54yq](https://github.com/54yq) | https://github.com/54yq/GakuActors | MIT（主代码）/ GPL-3.0（相机插件与桌面端） | 早期角色预览与自由视角思路参考；本包未包含其源码 |
| **GakuLoader / GakuBurstBridge** | [@crested-ezios](https://github.com/crested-ezios) | https://github.com/Gaku-Mod-Tools/GakuLoader | 开源社区项目 | 社区插件生态与物理机制研究前辈致谢 |
| **华法琳 Studio (Warfarin Studio)** | Warfarin Studio | https://studio.warfarin.wiki/ | 粉丝非商业项目 | 网页 3D 查看器布局与免责声明范式参考 |

---

## 三、本工具依赖的开源库与外部工具

使用本工具链时，需由用户自行按对应开源协议安装以下开源库 / 命令行工具：

| 组件名称 | 许可证 | 项目地址 | 用途 |
| --- | --- | --- | --- |
| **UnityPy** (`1.25.2`) | MIT License | https://github.com/K0lb3/UnityPy | 解析标准明文 UnityFS AssetBundle 与 Timeline / 网格 / 贴图资产 |
| **Newtonsoft.Json** (`13.0.1`) | MIT License | https://github.com/JamesNK/Newtonsoft.Json | Unity 6 C# 侧 `song.json` 与材质变体清单反序列化（需自行从 NuGet 或 Unity UPM `com.unity.nuget.newtonsoft-json` 安装） |
| **NumPy** | BSD-3-Clause License | https://numpy.org/ | 骨骼矩阵、曲线采样与物理摆动数值计算 |
| **imagecodecs** | BSD-3-Clause License | https://github.com/cgohlke/imagecodecs | BC7 / 压缩纹理编解码 |
| **Pillow (PIL)** | MIT-CMU / HPND License | https://python-pillow.org/ | 贴图导出与图像校验 |
| **vgmstream** | ISC / MIT-like License | https://github.com/vgmstream/vgmstream | 离线音频流（ACB/AWB）解码 |
| **FFmpeg** | LGPL v2.1+ / GPL v2+ | https://ffmpeg.org/ | 离线音视频封装与转码 |

### 研发阶段曾用于离线分析的开源逆向/图形工具（未随本包分发）
- **Il2CppDumper**（[Perfare/Il2CppDumper](https://github.com/Perfare/Il2CppDumper)，MIT）
- **Cpp2IL**（[SamboyCoding/Cpp2IL](https://github.com/SamboyCoding/Cpp2IL)，MIT）
- **AssetRipper**（[AssetRipper/AssetRipper](https://github.com/AssetRipper/AssetRipper)，GPL-3.0）
- **BepInEx 6**（[BepInEx/BepInEx](https://github.com/BepInEx/BepInEx)，LGPL-2.1）
- **Ghidra**（[NationalSecurityAgency/ghidra](https://github.com/NationalSecurityAgency/ghidra)，Apache-2.0）
- **RenderDoc**（[baldurk/renderdoc](https://github.com/baldurk/renderdoc)，MIT）

---

## 四、免责声明

本工具为粉丝自制的非商业研究与学习工具，与 Bandai Namco Entertainment 及 QualiArts 无关。压缩包中不包含任何受版权保护的游戏原始资源、加密密钥或未授权第三方解包源码。使用者需自行合法准备本地明文 `UnityFS` 资产并遵守所有相关法律法规与开源协议。联系邮箱：`contact@umelive.wiki`。
