// =============================================================================
// M8 · StageMonitorModule (Stage5b)  (Id="M8", Order=55)  — Wave1-S5B
// -----------------------------------------------------------------------------
// 职责（严格隔离，默认全关 GAKUMAS_STAGE5B_ENABLED!=1 时 Initialize/
//   EvaluateFrame/Cleanup 全部 no-op，保证 OFF 回归字节一致）：
//   1. 5 份环境材质运行时替换为 Gakumas/EnvironmentDefault（绑定 _BaseMap/
//      _BumpMap/_DefMap + AO/粗糙度/金属度 + _EmissionColor 物理衰减 + _Cull），
//      消除无 _DefMap 白板漫反射（按 TASK007-D-STAGE5B-LED-CONTRACT）。
//   2. 3 块 LED 大屏（Geo_dome_02_monitor/_over/_center）绑定
//      Gakumas/CanvasMonitor（_CanvasTex=CanvasRT[0], _LEDMap=MonitorLED）。
//   3. 5 条灯带（Geo_dome_02_*illumination）绑定 Gakumas/CanvasEmission。
//   4. CanvasRT[0]（768×768 DefaultHDR）确定性合成：视频帧（n=min(f,4658)）
//      ×0.8 tint 写入 y=[335,767)；6 条 S1..S4/T1..T2 灯带按
//      mod4_monitor_strips_4660.json 的 APPROX_TEMP 烘焙驱动。
//   5. Step1 静态断言：遍历 M5_StageRoot 下所有激活 Renderer.sharedMaterials，
//      确认 shader==null 或 Hidden/InternalErrorShader 数量严格为 0。
// 零 C 盘、只读冻结资产、不改 M5/M6 源码。
// =============================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using TrueLive.Replay;

namespace TrueLive.All001
{
    public sealed class M8_StageMonitorModule : ILiveModule
    {
        public string Id => "M8";
        public int Order => 55;

        const string SHADER_ENV = "Gakumas/EnvironmentDefault";
        const string SHADER_MONITOR = "Gakumas/CanvasMonitor";
        const string SHADER_EMISSION = "Gakumas/CanvasEmission";
        const string SHADER_REPEAT = "Gakumas/MonitorRepeat";

        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENABLED") == "1";

        LiveContext ctx;
        bool initialized;

        GameObject stageRoot;

        // CanvasRT 合成
        RenderTexture canvasRT;
        Material repeatMat;
        Texture2D atlasTex, ledTex;
        Texture2D videoTex;
        // strips 烘焙数据
        [Serializable] class StripSchema { public string name; public float[] canvasRectPx; public float[] sprite1RectNorm; public float[] sprite2RectNorm; }
        [Serializable] class StripFrame { public float[] col; public float[] uvScale; public float[] scroll; }
        [Serializable] class StripDocFrame { public int frame; public StripFrame[] strips; }
        [Serializable] class StripsDoc { public float fps; public int totalFrames; public float[] videoRectPx; public float[] videoTint; public StripSchema[] strips; public StripDocFrame[] frames; }
        StripsDoc stripsDoc;
        Dictionary<int, StripFrame[]> stripFrameCache = new Dictionary<int, StripFrame[]>();

        // Wave2 Task1.2：全部 24 份标准 Environment/Default 材质清单（外部 JSON 生成）
        [Serializable] class EnvManifestEntry
        {
            public string name;
            public string baseFile, bumpFile, defFile;
            public float[] emission, defValue;
            public float cull, emissionAlbedoScale;
        }
        [Serializable] class EnvManifest { public EnvManifestEntry[] materials; }
        EnvManifest envManifest;
        readonly Dictionary<string, EnvManifestEntry> envManifestByName = new Dictionary<string, EnvManifestEntry>(StringComparer.OrdinalIgnoreCase);

        // 5 环境材质替换
        [Serializable] class EnvReplacement
        {
            public string name;             // 源材质名（人类可读）
            public string sourceMatId;      // 源 CAB:pathID（冒号形式，与合同 sourceMaterial 一致）
            public string matNameId;        // .mat m_Name（下划线形式）
            public string bumpFile, defFile;
            public float[] baseColor, color, defScale, defValue, emissionColor, specColor;
            public float bumpScale, smoothness, metallic, occlusion, emissionAlbedoScale, cutoff, alphaClip, cull;
            public string[] keywords;
        }

        readonly List<EnvReplacement> envReplacements = new List<EnvReplacement>();
        readonly List<Material> replacedEnvMaterials = new List<Material>();
        readonly List<Material> origEnvMaterials = new List<Material>();
        readonly List<Renderer> envRenderers = new List<Renderer>();
        readonly List<int> envRendererSlots = new List<int>();

        readonly List<Renderer> monitorRenderers = new List<Renderer>();
        readonly List<Renderer> stripRenderers = new List<Renderer>();
        readonly List<Material> newMonitorMats = new List<Material>();
        readonly List<Material> newStripMats = new List<Material>();

        int boundMonitorMeshes, boundStripMeshes;
        int brokenShaderCount;

        static string TexDir =>
            Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_TEX_DIR")
            ?? @"D:\uma\render-out\dsh_wave2\run-001\env_textures_all";

        // Step1 生产臂判定：任一 Stage4a/4b/5b 开启即视为生产臂（静态断言必须硬门）。
        static bool ProductionArm =>
            Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_ENABLED") == "1"
            || Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_ENABLED") == "1"
            || Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENABLED") == "1";

        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (initialized) return;
            initialized = true;

            FindStageRoot();
            if (LiveSongConfig.Enabled)
            {
                GenericStage.Canvas.Initialize();
                return;
            }
            RunStaticBrokenShaderAssert();   // 全臂（含 OFF）执行；仅生产臂硬门

            if (!Enabled) return;   // Stage5b 关闭时其余严格 no-op

            BuildEnvReplacementTable();
            LoadEnvManifest();          // Wave2：24 份标准材质清单
            ReplaceEnvMaterials();
            BuildCanvasRT();
            BindLedMeshes();

            ctx.ModuleMetrics["M8.boundMonitorMeshes"] = boundMonitorMeshes;
            ctx.ModuleMetrics["M8.boundStripMeshes"] = boundStripMeshes;
            ctx.ModuleMetrics["M8.replacedEnvMaterials"] = replacedEnvMaterials.Count;
            ctx.ModuleMetrics["M8.brokenShaders"] = brokenShaderCount;
        }

        void FindStageRoot()
        {
            if (ctx.ModuleMetrics != null && ctx.ModuleMetrics.ContainsKey("M5.stageRoot"))
                stageRoot = ctx.ModuleMetrics["M5.stageRoot"] as GameObject;
            if (stageRoot == null)
                stageRoot = UnityEngine.Object.FindObjectsOfType<GameObject>()
                    .FirstOrDefault(g => g != null && g.name == "M5_StageRoot");
            if (stageRoot == null)
                throw new InvalidOperationException("M8: M5_StageRoot not found");
        }

        // ---- 5 份环境材质替换表（契约 environmentReplacementList 硬编码） ----
        void BuildEnvReplacementTable()
        {
            envReplacements.Clear();
            envReplacements.Add(new EnvReplacement {
                name = "m_live_equipment_00_std00",
                sourceMatId = "CAB-25f92d84415ccfb441ed578018b8f605:-873238943179955099",
                matNameId = "CAB-25f92d84415ccfb441ed578018b8f605_-873238943179955099",
                bumpFile = "CAB-25f92d84415ccfb441ed578018b8f605_855789933982407590.png",
                defFile  = "CAB-25f92d84415ccfb441ed578018b8f605_-5359568235416913020.png",
                baseColor = new[]{1f,1f,1f,1f}, color = new[]{1f,1f,1f,1f},
                defScale = new[]{1f,1f,1f,1f}, defValue = new[]{1f,1f,1f,1f},
                emissionColor = new[]{0f,0f,0f,1f}, specColor = new[]{0.2f,0.2f,0.2f,1f},
                bumpScale = 1f, smoothness = 1f, metallic = 1f, occlusion = 1f,
                emissionAlbedoScale = 0f, cutoff = 0f, alphaClip = 0f, cull = 2f,
                keywords = new string[0] });
            envReplacements.Add(new EnvReplacement {
                name = "m_auditorium_00_00_stdco01",
                sourceMatId = "CAB-b01f082c3da99874b85cb59226df6f4f:3336839229324755733",
                matNameId = "CAB-b01f082c3da99874b85cb59226df6f4f_3336839229324755733",
                bumpFile = "CAB-b01f082c3da99874b85cb59226df6f4f_6871328892665783584.png",
                defFile  = "CAB-b01f082c3da99874b85cb59226df6f4f_5874608486100875721.png",
                baseColor = new[]{1f,1f,1f,1f}, color = new[]{1f,1f,1f,1f},
                defScale = new[]{1f,1f,1f,1f}, defValue = new[]{1f,1f,1f,1f},
                emissionColor = new[]{0f,0f,0f,1f}, specColor = new[]{0.2f,0.2f,0.2f,1f},
                bumpScale = 1f, smoothness = 1f, metallic = 1f, occlusion = 1f,
                emissionAlbedoScale = 0f, cutoff = 0.5f, alphaClip = 0f, cull = 0f,
                keywords = new[]{ "_ALPHATEST_ON" } });
            envReplacements.Add(new EnvReplacement {
                name = "m_auditorium_00_00_std00",
                sourceMatId = "CAB-b01f082c3da99874b85cb59226df6f4f:5379346797743246470",
                matNameId = "CAB-b01f082c3da99874b85cb59226df6f4f_5379346797743246470",
                bumpFile = "CAB-b01f082c3da99874b85cb59226df6f4f_1304430894228844005.png",
                defFile  = "CAB-b01f082c3da99874b85cb59226df6f4f_8409953745680037714.png",
                baseColor = new[]{1f,1f,1f,1f}, color = new[]{1f,1f,1f,1f},
                defScale = new[]{1f,1f,1f,1f}, defValue = new[]{1f,1f,1f,1f},
                emissionColor = new[]{0f,0f,0f,1f}, specColor = new[]{0.2f,0.2f,0.2f,1f},
                bumpScale = 1f, smoothness = 1f, metallic = 1f, occlusion = 1f,
                emissionAlbedoScale = 0f, cutoff = 0f, alphaClip = 0f, cull = 2f,
                keywords = new string[0] });
            envReplacements.Add(new EnvReplacement {
                name = "m_auditorium_00_00_std01",
                sourceMatId = "CAB-b01f082c3da99874b85cb59226df6f4f:6745480408584369927",
                matNameId = "CAB-b01f082c3da99874b85cb59226df6f4f_6745480408584369927",
                bumpFile = "CAB-b01f082c3da99874b85cb59226df6f4f_6871328892665783584.png",
                defFile  = "CAB-b01f082c3da99874b85cb59226df6f4f_5874608486100875721.png",
                baseColor = new[]{1f,1f,1f,1f}, color = new[]{1f,1f,1f,1f},
                defScale = new[]{1f,1f,1f,1f}, defValue = new[]{1f,1f,1f,1f},
                emissionColor = new[]{0f,0f,0f,1f}, specColor = new[]{0.2f,0.2f,0.2f,1f},
                bumpScale = 1f, smoothness = 1f, metallic = 1f, occlusion = 1f,
                emissionAlbedoScale = 0f, cutoff = 0f, alphaClip = 0f, cull = 2f,
                keywords = new string[0] });
            envReplacements.Add(new EnvReplacement {
                name = "m_live_equipment_01_std00",
                sourceMatId = "CAB-e7441bcce30fd2dc3460406282a9b1fc:7491228825443310347",
                matNameId = "CAB-e7441bcce30fd2dc3460406282a9b1fc_7491228825443310347",
                bumpFile = "CAB-e7441bcce30fd2dc3460406282a9b1fc_-3886869000784001368.png",
                defFile  = "CAB-e7441bcce30fd2dc3460406282a9b1fc_3142172306891471647.png",
                baseColor = new[]{1f,1f,1f,1f}, color = new[]{1f,1f,1f,1f},
                defScale = new[]{1f,1f,1f,1f}, defValue = new[]{1f,1f,1f,1f},
                emissionColor = new[]{8.474189758300781f, 6.56638765335083f, 1.0204521417617798f, 1f},
                specColor = new[]{0.2f,0.2f,0.2f,1f},
                bumpScale = 1f, smoothness = 1f, metallic = 1f, occlusion = 1f,
                emissionAlbedoScale = 1f, cutoff = 0f, alphaClip = 0f, cull = 2f,
                keywords = new string[0] });
        }

        static Texture2D LoadPNG(string file)
        {
            var p = Path.Combine(TexDir, file);
            if (!File.Exists(p)) throw new FileNotFoundException("M8 env texture missing: " + p);
            var bytes = File.ReadAllBytes(p);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(bytes)) { UnityEngine.Object.DestroyImmediate(tex); throw new IOException("M8 load PNG: " + p); }
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.name = Path.GetFileNameWithoutExtension(file);
            return tex;
        }

        static Texture2D LoadAnyPNG(string absolutePath, string texName)
        {
            if (!File.Exists(absolutePath)) throw new FileNotFoundException("M8 texture missing: " + absolutePath);
            var bytes = File.ReadAllBytes(absolutePath);
            // M8's arch maps had no mip chain, so thin lead lines aliased into hot specular pixels.
            bool arch = FinalStageVfx.Enabled && texName.StartsWith("CAB-9f5f631c58a3053e6aa41bd15b110195_", StringComparison.Ordinal);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, arch, false);
            if (!tex.LoadImage(bytes)) { UnityEngine.Object.DestroyImmediate(tex); throw new IOException("M8 load PNG: " + absolutePath); }
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.name = texName;
            return tex;
        }

        // Wave2 Task1.2：加载 24 份标准环境材质清单（env_material_manifest.json）
        void LoadEnvManifest()
        {
            envManifestByName.Clear();
            var manifestPath = Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENV_MANIFEST");
            if (string.IsNullOrEmpty(manifestPath))
                manifestPath = Path.Combine(TexDir, "..", "env_material_manifest.json");
            manifestPath = Path.GetFullPath(manifestPath);
            if (!File.Exists(manifestPath)) return;   // 无清单则不展开，仍走原 5 表
            envManifest = JsonUtility.FromJson<EnvManifest>(File.ReadAllText(manifestPath));
            if (envManifest != null && envManifest.materials != null)
                foreach (var e in envManifest.materials)
                    if (e != null && !string.IsNullOrEmpty(e.name))
                        envManifestByName[e.name] = e;
        }

        void ReplaceEnvMaterials()
        {
            var envShader = Shader.Find(SHADER_ENV);
            if (envShader == null) throw new InvalidOperationException("M8: " + SHADER_ENV + " shader missing");

            var renderers = stageRoot.GetComponentsInChildren<Renderer>(true);
            foreach (var r in renderers)
            {
                if (r == null) continue;
                var mats = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    var env = MatchEnv(m);
                    if (env == null) continue;

                    var nm = new Material(envShader) { name = "M8_" + env.name };
                    var baseTex = m.HasProperty("_BaseMap") ? m.GetTexture("_BaseMap") : null;
                    if (baseTex == null && m.HasProperty("_MainTex")) baseTex = m.GetTexture("_MainTex");

                    // Wave2：优先用 24 份标准清单（含 _BaseMap/_BumpMap/_DefMap 文件名 + 零发射），
                    // 5 份 HDR 发射材质（equipment_01_std00 等）仍走硬编码表。
                    EnvManifestEntry man = null;
                    envManifestByName.TryGetValue(env.name, out man);
                    if (man != null && !string.IsNullOrEmpty(man.baseFile))
                    {
                        if (baseTex == null)
                            baseTex = LoadAnyPNG(Path.Combine(TexDir, man.baseFile), man.baseFile);
                        nm.SetTexture("_BaseMap", baseTex);
                        nm.SetTexture("_BumpMap", LoadAnyPNG(Path.Combine(TexDir, man.bumpFile ?? man.baseFile), man.bumpFile ?? man.baseFile));
                        nm.SetTexture("_DefMap", LoadAnyPNG(Path.Combine(TexDir, man.defFile ?? man.baseFile), man.defFile ?? man.baseFile));
                        nm.SetColor("_BaseColor", Color.white);
                        nm.SetColor("_Color", Color.white);
                        nm.SetColor("_DefScale", Color.white);
                        nm.SetColor("_DefValue", V4(man.defValue ?? new[]{1f,1f,1f,1f}));
                        nm.SetColor("_EmissionColor", V4(man.emission ?? new[]{0f,0f,0f,1f}));
                        nm.SetColor("_SpecColor", new Color(0.2f, 0.2f, 0.2f, 1f));
                        nm.SetFloat("_BumpScale", 1f);
                        nm.SetFloat("_Smoothness", 1f);
                        nm.SetFloat("_Metallic", 1f);
                        nm.SetFloat("_OcclusionStrength", 1f);
                        nm.SetFloat("_EmissionAlbedoScale", man.emissionAlbedoScale);
                        nm.SetFloat("_Cutoff", 0f);
                        nm.SetFloat("_AlphaClip", 0f);
                        nm.SetFloat("_Cull", man.cull);
                    }
                    else
                    {
                        if (baseTex != null) nm.SetTexture("_BaseMap", baseTex);
                        nm.SetTexture("_BumpMap", LoadPNG(env.bumpFile));
                        nm.SetTexture("_DefMap", LoadPNG(env.defFile));
                        nm.SetColor("_BaseColor", V4(env.baseColor));
                        nm.SetColor("_Color", V4(env.color));
                        nm.SetColor("_DefScale", V4(env.defScale));
                        nm.SetColor("_DefValue", V4(env.defValue));
                        nm.SetColor("_EmissionColor", V4(env.emissionColor));
                        nm.SetColor("_SpecColor", V4(env.specColor));
                        nm.SetFloat("_BumpScale", env.bumpScale);
                        nm.SetFloat("_Smoothness", env.smoothness);
                        nm.SetFloat("_Metallic", env.metallic);
                        nm.SetFloat("_OcclusionStrength", env.occlusion);
                        nm.SetFloat("_EmissionAlbedoScale", env.emissionAlbedoScale);
                        nm.SetFloat("_Cutoff", env.cutoff);
                        nm.SetFloat("_AlphaClip", env.alphaClip);
                        nm.SetFloat("_Cull", env.cull);
                        foreach (var k in env.keywords) nm.EnableKeyword(k);
                    }

                    mats[i] = nm;
                    replacedEnvMaterials.Add(nm);
                    origEnvMaterials.Add(m);
                    envRenderers.Add(r);
                    envRendererSlots.Add(i);
                    changed = true;
                }
                if (changed) r.sharedMaterials = mats;
            }
        }

        static Vector4 V4(float[] a) => new Vector4(a[0], a[1], a[2], a[3]);

        EnvReplacement MatchEnv(Material m)
        {
            string n = (m.name ?? "");
            foreach (var env in envReplacements)
            {
                // 源材质人类名（可能带 _M5urp 后缀）或 S2 .mat m_Name（下划线 id 形式）
                if (n.IndexOf(env.name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return env;
                if (n.IndexOf(env.matNameId, StringComparison.OrdinalIgnoreCase) >= 0)
                    return env;
            }
            // Wave2：清单内 24 份标准材质（按名字匹配）
            if (envManifestByName.Count > 0)
            {
                foreach (var man in envManifestByName.Values)
                {
                    if (n.IndexOf(man.name, StringComparison.OrdinalIgnoreCase) >= 0)
                        return new EnvReplacement { name = man.name };
                }
            }
            return null;
        }

        // ---- CanvasRT + 灯带烘焙 ----
        void BuildCanvasRT()
        {
            canvasRT = new RenderTexture(768, 768, 0, RenderTextureFormat.DefaultHDR);
            canvasRT.name = "M8_CanvasRT0";
            canvasRT.filterMode = FilterMode.Bilinear;
            canvasRT.wrapMode = TextureWrapMode.Clamp;
            canvasRT.Create();

            var repeatShader = Shader.Find(SHADER_REPEAT);
            if (repeatShader != null)
            {
                repeatMat = new Material(repeatShader) { name = "M8_StripRepeat" };
                // 灯带图集在项目 Assets 内（Mod4 已烘焙），非 env_textures
                var atlasPath = Path.Combine(ctx.RootDir, "project", "Assets", "LiveRebuild", "01_Scene", "Textures", "eff_cav_uv_atlas_all-001.png");
                atlasTex = LoadAnyPNG(atlasPath, "eff_cav_uv_atlas_all-001");
                repeatMat.SetTexture("_Atlas", atlasTex);
            }

            var ledPath = Path.Combine(ctx.RootDir, "project", "Assets", "LiveRebuild", "01_Scene", "Textures", "MonitorLED.png");
            if (File.Exists(ledPath))
            {
                var bytes = File.ReadAllBytes(ledPath);
                ledTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                ledTex.LoadImage(bytes);
                ledTex.wrapMode = TextureWrapMode.Repeat;
                ledTex.name = "MonitorLED";
            }

            // strips 烘焙数据
            var stripsPath = Path.Combine(ctx.DataDir, "mod4", "mod4_monitor_strips_4660.json");
            if (File.Exists(stripsPath))
                stripsDoc = JsonUtility.FromJson<StripsDoc>(File.ReadAllText(stripsPath));
        }

        // ---- 8 块 LED 网格绑定 ----
        void BindLedMeshes()
        {
            var monitorShader = Shader.Find(SHADER_MONITOR);
            var emissionShader = Shader.Find(SHADER_EMISSION);

            var renderers = stageRoot.GetComponentsInChildren<Renderer>(true);
            foreach (var r in renderers)
            {
                if (r == null) continue;
                string rn = r.name;
                bool isMonitor = rn == "Geo_dome_02_monitor" || rn == "Geo_dome_02_monitor_over" || rn == "Geo_dome_02_monitor_center";
                bool isStrip = rn == "Geo_dome_02_frontillumination" || rn == "Geo_dome_02_illumination"
                    || rn == "Geo_dome_02_stairillumination" || rn == "Geo_dome_02_staircillumination"
                    || rn == "Geo_dome_02_overillumination";

                if (isMonitor && monitorShader != null)
                {
                    var m = new Material(monitorShader) { name = "M8_Monitor_" + rn };
                    m.SetTexture("_CanvasTex", canvasRT);
                    if (ledTex != null) m.SetTexture("_LEDMap", ledTex);
                    m.SetFloat("_LEDScale", 0.065f);
                    r.sharedMaterial = m;
                    monitorRenderers.Add(r);
                    newMonitorMats.Add(m);
                    boundMonitorMeshes++;
                }
                else if (isStrip && emissionShader != null)
                {
                    var orig = r.sharedMaterial;
                    var m = new Material(emissionShader) { name = "M8_Strip_" + rn };
                    if (orig != null && orig.HasProperty("_BaseMap"))
                        m.SetTexture("_BaseMap", orig.GetTexture("_BaseMap"));
                    m.SetTexture("_CanvasTex", canvasRT);
                    r.sharedMaterial = m;
                    stripRenderers.Add(r);
                    newStripMats.Add(m);
                    boundStripMeshes++;
                }
            }
        }

        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            if (!initialized) return;   // no-op
            if (LiveSongConfig.Enabled)
            {
                GenericStage.Canvas.Sample(timeSec);
                return;
            }
            if (!Enabled) return;       // Stage5b 关闭：无合成、无断言重复
            SetVLLightmapColor(frameIndex);
            CompositeCanvas(frameIndex);
        }

        // ---- Wave2 Task1：按帧从 volume_stack_4660.json 求值 _VLLightmapColor ----
        // 对应原作 cb0[139].xyz = VLLightmapVolume color*intensity（约 0.05~0.25）。
        [Serializable] class VolFrame { public int frame; public float lmR, lmG, lmB, lmIntensity; }
        [Serializable] class VolStack { public VolFrame[] frames; }
        VolStack volStack;
        void SetVLLightmapColor(int frameIndex)
        {
            if (volStack == null)
            {
                var path = Path.Combine(ctx.DataDir, "volume_stack_4660.json");
                if (!File.Exists(path)) { Shader.SetGlobalVector("_VLLightmapColor", new Vector4(0.15f, 0.15f, 0.15f, 1f)); return; }
                volStack = JsonUtility.FromJson<VolStack>(File.ReadAllText(path));
            }
            if (volStack != null && volStack.frames != null && frameIndex < volStack.frames.Length)
            {
                var f = volStack.frames[frameIndex];
                if (f != null)
                {
                    Vector3 c = new Vector3(f.lmR, f.lmG, f.lmB) * f.lmIntensity;
                    Shader.SetGlobalVector("_VLLightmapColor", new Vector4(c.x, c.y, c.z, 1f));
                    return;
                }
            }
            Shader.SetGlobalVector("_VLLightmapColor", new Vector4(0.15f, 0.15f, 0.15f, 1f));
        }

        // ---- Step1 静态断言：M5_StageRoot 激活 Renderer 无断链 shader ----
        void RunStaticBrokenShaderAssert()
        {
            if (stageRoot == null) return;
            brokenShaderCount = 0;
            foreach (var r in stageRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || !r.gameObject.activeInHierarchy || !r.enabled) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                foreach (var m in mats)
                {
                    if (m == null) continue;
                    if (m.shader == null || m.shader.name == "Hidden/InternalErrorShader")
                        brokenShaderCount++;
                }
            }
            // 仅生产臂硬门；OFF 回归只记录不抛出（保证字节一致基线可复现）。
            if (brokenShaderCount != 0 && ProductionArm)
                throw new InvalidOperationException("M8: broken shader count = " + brokenShaderCount + " (expected 0)");
        }

        // ---- CanvasRT[0] 合成 ----
        void CompositeCanvas(int frameIndex)
        {
            if (canvasRT == null) return;
            int n = Mathf.Min(frameIndex, 4658);

            var prev = RenderTexture.active;
            RenderTexture.active = canvasRT;
            GL.Clear(true, true, Color.black);

            // 1) 视频帧（768×432，×0.8 tint）写入 y=[335,767)
            if (FinalStageVfx.Enabled && videoTex != null) UnityEngine.Object.DestroyImmediate(videoTex);
            videoTex = LoadVideoFrame(n);
            if (FinalStageVfx.Enabled) FinalStageVfx.Video = videoTex;
            if (videoTex != null)
            {
                var videoRect = stripsDoc != null && stripsDoc.videoRectPx != null && stripsDoc.videoRectPx.Length == 4
                    ? new Rect(stripsDoc.videoRectPx[0], stripsDoc.videoRectPx[1], stripsDoc.videoRectPx[2], stripsDoc.videoRectPx[3])
                    : new Rect(0, 335, 768, 432);
                var tint = stripsDoc != null && stripsDoc.videoTint != null && stripsDoc.videoTint.Length == 4
                    ? new Color(stripsDoc.videoTint[0], stripsDoc.videoTint[1], stripsDoc.videoTint[2], stripsDoc.videoTint[3])
                    : new Color(0.8f, 0.8f, 0.8f, 1f);
                GL.PushMatrix();
                GL.LoadPixelMatrix(0, 768, 0, 768);
                // Unity 顶点坐标原点在左下；纹理 LoadImage 后采样需翻转。用 DrawTexture 的 flipY 语义。
                Graphics.DrawTexture(videoRect, videoTex, new Rect(0, 0, 1, 1), 0, 0, 0, 0, tint);
                GL.PopMatrix();
            }

            // 2) 6 条灯带（S1..S4/T1..T2）
            if (repeatMat != null && stripsDoc != null)
            {
                StripFrame[] sf;
                if (!stripFrameCache.TryGetValue(frameIndex, out sf))
                {
                    var row = stripsDoc.frames != null && frameIndex < stripsDoc.frames.Length ? stripsDoc.frames[frameIndex] : null;
                    sf = row != null ? row.strips : null;
                    stripFrameCache[frameIndex] = sf;
                }
                if (sf != null && stripsDoc.strips != null)
                {
                    for (int i = 0; i < stripsDoc.strips.Length && i < sf.Length; i++)
                    {
                        var schema = stripsDoc.strips[i];
                        var f = sf[i];
                        if (schema == null || f == null || schema.canvasRectPx == null || schema.canvasRectPx.Length != 4) continue;
                        float colA = f.col != null && f.col.Length == 4 ? f.col[3] : 0f;
                        if (colA <= 0.001f) continue;
                        var rect = new Rect(schema.canvasRectPx[0], schema.canvasRectPx[1], schema.canvasRectPx[2], schema.canvasRectPx[3]);
                        var tint = f.col != null && f.col.Length == 4
                            ? new Color(f.col[0], f.col[1], f.col[2], f.col[3]) : Color.white;
                        repeatMat.SetVector("_Sprite1Rect", schema.sprite1RectNorm != null && schema.sprite1RectNorm.Length == 4
                            ? new Vector4(schema.sprite1RectNorm[0], schema.sprite1RectNorm[1], schema.sprite1RectNorm[2], schema.sprite1RectNorm[3]) : Vector4.zero);
                        repeatMat.SetVector("_Sprite2Rect", schema.sprite2RectNorm != null && schema.sprite2RectNorm.Length == 4
                            ? new Vector4(schema.sprite2RectNorm[0], schema.sprite2RectNorm[1], schema.sprite2RectNorm[2], schema.sprite2RectNorm[3]) : Vector4.zero);
                        repeatMat.SetColor("_Tint", tint);
                        repeatMat.SetFloat("_Blend", f.col != null && f.col.Length == 4 ? f.col[3] : 0f);
                        repeatMat.SetVector("_UvScale", f.uvScale != null && f.uvScale.Length >= 2 ? new Vector4(f.uvScale[0], f.uvScale[1], 0, 0) : Vector4.zero);
                        repeatMat.SetVector("_ScrollOffset", f.scroll != null && f.scroll.Length >= 2 ? new Vector4(f.scroll[0], f.scroll[1], 0, 0) : Vector4.zero);
                        GL.PushMatrix();
                        GL.LoadPixelMatrix(0, 768, 0, 768);
                        repeatMat.SetPass(0);
                        GL.Begin(GL.QUADS);
                        GL.TexCoord2(0, 0); GL.Vertex3(rect.x, rect.y, 0);
                        GL.TexCoord2(1, 0); GL.Vertex3(rect.x + rect.width, rect.y, 0);
                        GL.TexCoord2(1, 1); GL.Vertex3(rect.x + rect.width, rect.y + rect.height, 0);
                        GL.TexCoord2(0, 1); GL.Vertex3(rect.x, rect.y + rect.height, 0);
                        GL.End();
                        GL.PopMatrix();
                    }
                }
            }

            RenderTexture.active = prev;
        }

        Texture2D LoadVideoFrame(int n)
        {
            var dir = Path.Combine(ctx.DataDir, "mod4", "video_frames");
            var p = Path.Combine(dir, "f" + n.ToString("D4") + ".jpg");
            if (!File.Exists(p)) return null;
            var bytes = File.ReadAllBytes(p);
            var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
            if (!tex.LoadImage(bytes)) { UnityEngine.Object.DestroyImmediate(tex); return null; }
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.name = "M8_video_" + n;
            return tex;
        }

        public void WriteReport(LiveContext context, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            if (LiveSongConfig.Enabled)
            {
                File.WriteAllText(Path.Combine(reportDir,"M8-report.txt"),"Generic canvas, Director clock, source bands=" + GenericStage.Canvas.spriteBands.Length);
                return;
            }
            var lines = new[]
            {
                "[M8] StageMonitorModule (Stage5b)",
                "  Id=" + Id + " Order=" + Order,
                "  enabled=" + Enabled,
                "  boundMonitorMeshes=" + boundMonitorMeshes,
                "  boundStripMeshes=" + boundStripMeshes,
                "  replacedEnvMaterials=" + replacedEnvMaterials.Count,
                "  brokenShaders=" + brokenShaderCount,
                "  note=video n=min(f,4658) decoded deterministically from data/mod4/video_frames/*.jpg",
                "  note=strips driven by mod4_monitor_strips_4660.json (APPROX_TEMP)",
                "  note=env materials bound _BaseMap/_BumpMap/_DefMap + AO/rough/metallic + _EmissionColor",
            };
            File.WriteAllLines(Path.Combine(reportDir, "M8-report.txt"), lines);
        }

        public void Cleanup(LiveContext context)
        {
            if (!initialized) return;

            if (LiveSongConfig.Enabled) { GenericStage.Canvas?.Dispose(); initialized=false; return; }
            // 还原环境材质（防御性，进程即将退出但保持清洁）
            for (int i = 0; i < envRenderers.Count; i++)
            {
                var r = envRenderers[i];
                if (r == null) continue;
                var mats = r.sharedMaterials;
                int slot = envRendererSlots[i];
                if (slot < mats.Length && origEnvMaterials[i] != null) mats[slot] = origEnvMaterials[i];
                r.sharedMaterials = mats;
            }

            foreach (var m in replacedEnvMaterials) if (m != null) UnityEngine.Object.DestroyImmediate(m);
            foreach (var m in newMonitorMats) if (m != null) UnityEngine.Object.DestroyImmediate(m);
            foreach (var m in newStripMats) if (m != null) UnityEngine.Object.DestroyImmediate(m);
            if (repeatMat != null) UnityEngine.Object.DestroyImmediate(repeatMat);
            if (canvasRT != null) { canvasRT.Release(); UnityEngine.Object.DestroyImmediate(canvasRT); }
            if (videoTex != null) UnityEngine.Object.DestroyImmediate(videoTex);
            if (atlasTex != null) UnityEngine.Object.DestroyImmediate(atlasTex);
            if (ledTex != null) UnityEngine.Object.DestroyImmediate(ledTex);

            replacedEnvMaterials.Clear();
            origEnvMaterials.Clear();
            envRenderers.Clear();
            envRendererSlots.Clear();
            monitorRenderers.Clear();
            stripRenderers.Clear();
            newMonitorMats.Clear();
            newStripMats.Clear();
            stripFrameCache.Clear();
            stripsDoc = null;
            volStack = null;
            envManifest = null;
            envManifestByName.Clear();
            Shader.SetGlobalVector("_VLLightmapColor", new Vector4(0.15f, 0.15f, 0.15f, 1f));
            initialized = false;
        }
    }
}
