using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.Replay;

// =============================================================================
// M6 · StageBackdropVolumeModule  (Id="M6", Order=60)  — Mod3-R1
// -----------------------------------------------------------------------------
// 职责（严格隔离：不改 ILiveModule / M1..M5 / GakumasActorDefaultSpec.shader）：
//   1. URP Volume 后处理栈：Bloom / Tonemapping(ACES) / ColorAdjustments / DoF /
//      Vignette，逐帧驱动（DoF 保留 R9 轴向景深块，绝不修改）。
//   2. 真实大气雾效：从 data/mod3/mod3_fog_paraffin_4660.json 逐帧驱动
//      RenderSettings.fog（color/density）+ Camera.backgroundColor = fogColor*0.35，
//      替换 M6 硬编码的 t>=15/24 紫色段落与 t>=25 粉色近场屏。
//   3. 舞台尘埃/彩带/纸屑/火花粒子：从 data/mod3/mod3_effects_4660.json 读取
//      激活时间窗，确定性 ParticleSystem.Simulate() 归位（位置来自离线烘焙）。
//   4. 曝光守卫：Bloom 阈值/强度受控，纯白像素由 SmokeEntry 断言。
//
// 退役（Mod3-R1）：M6_LEDDotGrid、M6_WarmBeam_*、M6_BackdropScreen 硬编码粉/蓝。
//   （舞台大屏视频 all-001_Monitor 留给模块 4，本模块不重建。）
// =============================================================================
namespace TrueLive.All001
{
    public sealed class M6_StageBackdropVolumeModule : ILiveModule
    {
        public string Id => "M6";
        public int Order => 60;

        const int TOTAL_FRAMES = 4660;
        const string URP_LIT_SHADER = "Universal Render Pipeline/Lit";

        // volume_stack 帧契约（保留）
        [Serializable] private class VolFrame
        {
            public int frame;
            public double time;
            public float lmR, lmG, lmB, lmIntensity;
            public float bloomIntensity, bloomThreshold;
            public float vignetteIntensity, vignetteSmoothness;
            public float stageBackdropGain;
        }
        [Serializable] private class VolStack
        {
            public int totalFrames;
            public float fps;
            public VolFrame[] frames;
        }

        // Mod3 fog/paraffin 帧契约
        [Serializable] private class FogFrame
        {
            public int frame;
            public float[] fogColor;
            public float fogDensity;
            public float[] paraffinColor;
            public float[] rimColor;
            public float[] lightmapColor;
            public bool lensFlareActive;
        }
        [Serializable] private class FogDoc
        {
            public float fps;
            public int totalFrames;
            public FogFrame[] frames;
        }

        [Serializable] private class NativeFogFrame
        {
            public int frame;
            public Vector4 @params, color, sphere, sphereColor;
        }

        [Serializable] private class NativeFogDoc
        {
            public NativeFogFrame[] frames;
        }

        private NativeFogFrame[] nativeFogFrames;
        static readonly int NativeFogParams = Shader.PropertyToID("_GakumasNativeFogParams");
        static readonly int NativeFogColor = Shader.PropertyToID("_GakumasNativeFogColor");
        static readonly int NativeFogSphere = Shader.PropertyToID("_GakumasNativeFogSphere");
        static readonly int NativeFogSphereColor = Shader.PropertyToID("_GakumasNativeFogSphereColor");

        // ---- Mod2 v2 逐帧后处理契约 (mod2_actor_post_4660.json) ----
        [Serializable] private class Mod2PostJsonDoc
        {
            public string schema;
            public string source;
            public double fps;
            public int totalFrames;
            public Mod2PostJsonFrame[] frames;
        }
        [Serializable] private class Mod2PostJsonFrame
        {
            public int frame;
            public double time;
            public Mod2PostParamsBlock pars;
        }
        [Serializable] private class Mod2PostParamsBlock
        {
            public Mod2ColorAdjust ColorAdjustments;
            public Mod2Bloom VLBloom;
            public GakumasParaffinRendererFeature.Settings VLParaffin;
            public Mod2SMH ShadowsMidtonesHighlights;
        }
        [Serializable] private class Mod2ColorAdjust
        {
            public float postExposure;
            public float contrast;
            public float saturation;
            public float hueShift;
            public float[] colorFilter;
        }
        [Serializable] private class Mod2Bloom
        {
            public float intensity;
            public float threshold;
            public float diffusion;
            public float[] color;
        }
        [Serializable] private class Mod2SMH
        {
            public float[] shadows;
            public float[] midtones;
            public float[] highlights;
            public float shadowsStart;
            public float shadowsEnd;
            public float highlightsStart;
            public float highlightsEnd;
        }

        // Mod3 effects 契约
        [Serializable] private class EffectRec
        {
            public string track;
            public string kind;
            public string clipKind;
            public string targetGo;
            public float start;
            public float duration;
            public float end;
            public float[] pos;
        }
        [Serializable] private class EffectDoc
        {
            public int count;
            public EffectRec[] effects;
        }

        private LiveContext ctx;
        private bool initialized;
        private VolStack volStack;
        private FogDoc fogDoc;
        private EffectDoc effectDoc;
        private int appliedFrames;

        // Volume 组件引用
        private Volume globalVolume;
        private VolumeProfile profile;
        private Bloom bloom;
        private Tonemapping tonemapping;
        private ColorAdjustments colorAdjustments;
        private DepthOfField dof;
        private Vignette vignette;
        private ShadowsMidtonesHighlights shadowsMidtones;   // Mod2 v2 Step 4

        // Mod2 v2: 逐帧后处理参数 (mod2_actor_post_4660.json)
        private readonly Dictionary<int, GakumasParaffinRendererFeature.Settings> postFlare = new Dictionary<int, GakumasParaffinRendererFeature.Settings>();
        private readonly Dictionary<int, Mod2ColorAdjust> postCA = new Dictionary<int, Mod2ColorAdjust>();
        private readonly Dictionary<int, Mod2Bloom> postBloom = new Dictionary<int, Mod2Bloom>();
        private readonly Dictionary<int, Mod2SMH> postSMH = new Dictionary<int, Mod2SMH>();

        // 背景自发光状态（保留：彩玻/灯带由真实 lightmap 染色，不再硬编码紫/粉）
        private GameObject stageRoot;
        private readonly List<Material> managedBackdropMaterials = new List<Material>();
        private readonly List<Color> backdropBaseEmission = new List<Color>();
        private readonly List<string> backdropClassNames = new List<string>();

        private int backdropRendererCount;
        private int emissionEnabledCount;
        private int skippedPanelCount;

        // R5 阻塞4.2：49 个 Effect 窗口的轻量确定性透明粒子/公告牌组。
        // 仅消费 dust_stage / paper_normal_fall / ribbon_fall 类（舞台尘埃、纸屑、彩带），
        // 复用 GakumasLightFlare（ZWrite Off + Transparent），按 tLocal 确定性计算位置。
        private GameObject effectRoot;
        private Material effectMat;
        private Material decalMat;   // R7: 地面贴花用 StageDecalGlow（世界空间平贴地面）
        private Mesh effectQuadMesh;
        private readonly List<Transform> effectBillboards = new List<Transform>();
        private readonly List<int> effectTrackIndex = new List<int>();
        private readonly List<Vector3> effectBasePos = new List<Vector3>();
        private readonly List<float> effectPhase = new List<float>();
        private readonly List<MeshRenderer> effectRenderers = new List<MeshRenderer>();
        private readonly MaterialPropertyBlock effectMPB = new MaterialPropertyBlock();
        private readonly Dictionary<string, int> activeEffectNames = new Dictionary<string, int>();

        // 曝光守卫阈值
        const float EMISSION_MAX = 6.5f;
        const float BLOOM_CLAMP = 2.2f;


        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (initialized) return;
            initialized = true;

            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.RootDir == null) throw new InvalidOperationException("M6: ctx.RootDir null");

            LoadVolumeStack();
            LoadMod3Fog();
            if (Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_FOG") == "1")
            {
                string path = Path.Combine(ctx.DataDir, "mod3", "mod3_native_fog_4660.json");
                nativeFogFrames = JsonUtility.FromJson<NativeFogDoc>(File.ReadAllText(path))?.frames;
                if (nativeFogFrames == null || nativeFogFrames.Length != TOTAL_FRAMES)
                    throw new InvalidDataException("M6: native fog frame count mismatch: " + path);
            }
            LoadMod3Effects();
            BuildOrAdoptVolume();
            ScanAndEnableBackdropEmission();
            BuildEffectBillboards();

            ctx.ModuleMetrics["M6.backdropRenderers"] = backdropRendererCount;
            ctx.ModuleMetrics["M6.emissionEnabled"] = emissionEnabledCount;
            ctx.ModuleMetrics["M6.skippedPanel"] = skippedPanelCount;
            ctx.ModuleMetrics["M6.volumeFrames"] = volStack != null ? volStack.frames.Length : -1;
            ctx.ModuleMetrics["M6.fogFrames"] = fogDoc != null ? fogDoc.frames.Length : -1;
            ctx.ModuleMetrics["M6.effectCount"] = effectDoc != null ? effectDoc.count : -1;
            ctx.ModuleMetrics["M6.ledDotGrid"] = false;
            ctx.ModuleMetrics["M6.moodDome"] = false;
            ctx.ModuleMetrics["M6.backdropScreen"] = false;
            ctx.ModuleMetrics["M6.warmBeams"] = 0;

            Debug.Log("[M6] backdrop renderers=" + backdropRendererCount
                + " emissionEnabled=" + emissionEnabledCount
                + " volumeFrames=" + (volStack != null ? volStack.frames.Length : -1)
                + " fogFrames=" + (fogDoc != null ? fogDoc.frames.Length : -1)
                + " effects=" + (effectDoc != null ? effectDoc.count : -1));
        }

        // ---------------------------------------------------------------------
        // 数据加载
        // ---------------------------------------------------------------------
        void LoadVolumeStack()
        {
            var path = Path.Combine(ctx.DataDir, "volume_stack_4660.json");
            if (!File.Exists(path)) throw new FileNotFoundException("M6: volume stack missing: " + path);
            volStack = JsonUtility.FromJson<VolStack>(File.ReadAllText(path));
            if (volStack == null || volStack.frames == null || volStack.frames.Length != TOTAL_FRAMES)
                throw new InvalidOperationException("M6: volume stack parse failed / frame count wrong");
        }

        void LoadMod3Fog()
        {
            var path = Path.Combine(ctx.DataDir, "mod3", "mod3_fog_paraffin_4660.json");
            if (!File.Exists(path)) return;
            fogDoc = JsonUtility.FromJson<FogDoc>(File.ReadAllText(path));
        }

        void LoadMod3Effects()
        {
            var path = Path.Combine(ctx.DataDir, "mod3", "mod3_effects_4660.json");
            if (!File.Exists(path)) return;
            effectDoc = JsonUtility.FromJson<EffectDoc>(File.ReadAllText(path));
        }

        // ---------------------------------------------------------------------
        // R5 阻塞4.2：49 个 Effect 窗口的轻量确定性透明粒子/公告牌组。
        // 只为 dust_stage / paper_normal_fall / ribbon_fall 类创建 billboard（尘埃/纸屑/彩带），
        // 复用 GakumasLightFlare（ZWrite Off + Transparent），按 tLocal 确定性计算。
        // ---------------------------------------------------------------------
        static Mesh BuildEffectQuad()
        {
            var mesh = new Mesh { name = "M6_EffectQuad" };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f)
            };
            mesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateNormals();
            return mesh;
        }

        // R6 阻塞3：全部 6 类 Effect 窗口（dust/paper/ribbon/decal/gerb/sweat）都接入
        // 轻量确定性回放。flare 类（11.6-13.1s 转场星芒）也纳入（gerb 归类）。
        static bool IsParticleEffect(EffectRec e)
        {
            if (e == null || string.IsNullOrEmpty(e.kind)) return false;
            string k = e.kind;
            return k == "dust" || k == "paper" || k == "ribbon"
                || k == "decal" || k == "gerb" || k == "sweat" || k == "flare";
        }

        // 每类效果的粒子数与尺寸（确定性，轻量，不遮挡人脸、不过曝）
        static void EffectParams(string kind, out int count, out float size, out Color tint)
        {
            switch (kind)
            {
                case "dust":   count = 20; size = 0.30f; tint = new Color(0.55f, 0.62f, 0.80f); break;
                case "paper":  count = 14; size = 0.40f; tint = new Color(0.95f, 0.90f, 1.00f); break;
                case "ribbon": count = 12; size = 0.45f; tint = new Color(0.95f, 0.75f, 0.90f); break;
                case "decal":  count = 1;  size = 0.90f; tint = new Color(0.90f, 0.80f, 1.00f); break;
                case "gerb":   count = 16; size = 0.25f; tint = new Color(1.00f, 0.75f, 0.35f); break; // 金色火花
                case "flare":  count = 1;  size = 0.80f; tint = new Color(0.95f, 0.95f, 1.00f); break;
                case "sweat":  count = 3;  size = 0.18f; tint = new Color(0.80f, 0.90f, 1.00f); break;
                default:       count = 8;  size = 0.30f; tint = Color.white; break;
            }
        }

        void BuildEffectBillboards()
        {
            if (effectDoc == null || effectDoc.effects == null || effectDoc.effects.Length == 0) return;
            var flareShader = Shader.Find("Gakumas/LightFlare");
            var decalShader = Shader.Find("Gakumas/StageDecalGlow");
            if (flareShader == null) return;

            effectRoot = new GameObject("M6_EffectRoot");
            effectRoot.transform.SetParent(null, false);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(effectRoot, UnityEngine.SceneManagement.SceneManager.GetActiveScene());

            effectMat = new Material(flareShader) { name = "M6_EffectParticle" };
            var radial = BuildRadialTextureEffect(64);
            effectMat.SetTexture("_MainTex", radial);
            effectMat.SetFloat("_Intensity", 1.6f);
            // R7: 地面贴花用 StageDecalGlow（世界空间平贴地面 Quad，不面向相机）
            if (decalShader != null)
            {
                decalMat = new Material(decalShader) { name = "M6_EffectDecal" };
                decalMat.SetFloat("_Intensity", 0.9f);
            }
            effectQuadMesh = BuildEffectQuad();

            int bi = 0;
            int wiredWindows = 0;
            bool muteDust = System.Environment.GetEnvironmentVariable("GAKUMAS_DISABLE_M6_DUST") == "1";
            int muted = 0;
            for (int ei = 0; ei < effectDoc.effects.Length; ei++)
            {
                var e = effectDoc.effects[ei];
                if (!IsParticleEffect(e)) continue;
                wiredWindows++;
                EffectParams(e.kind, out int count, out float size, out _);
                Vector3 basePos = (e.pos != null && e.pos.Length >= 3)
                    ? new Vector3(e.pos[0], e.pos[1], e.pos[2])
                    : new Vector3(0f, 5f, 0f);
                bool isDecal = (e.kind == "decal");
                for (int p = 0; p < count; p++)
                {
                    var go = new GameObject("M6_Eff_" + e.kind + "_" + bi);
                    go.transform.SetParent(effectRoot.transform, false);
                    go.transform.position = basePos;
                    go.transform.localScale = Vector3.one * size;
                    // decal 平贴地面（绕 X 轴 90°），其余面向相机 billboard
                    if (isDecal) go.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = effectQuadMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    if (muteDust && e.kind == "dust") { mr.enabled = false; ++muted; }
                    // R7: decal 用 StageDecalGlow，其余用 LightFlare
                    mr.sharedMaterial = (isDecal && decalMat != null) ? decalMat : effectMat;
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    effectBillboards.Add(go.transform);
                    effectTrackIndex.Add(ei);
                    effectBasePos.Add(basePos);
                    // 确定性相位：用粒子索引，无随机数（零帧间状态泄漏）
                    effectPhase.Add((p * 0.6180339887f + ei * 0.37f) % 1f);
                    effectRenderers.Add(mr);
                    go.SetActive(false);
                    bi++;
                }
            }
            if (muteDust) Debug.Log("[C9] muted M6 dust renderers=" + muted);
            ctx.ModuleMetrics["M6.effectBillboards"] = effectBillboards.Count;
            ctx.ModuleMetrics["M6.effectWindowsWired"] = wiredWindows;
        }

        static Texture2D BuildRadialTextureEffect(int size)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half, dy = (y - half) / half;
                    float d = Mathf.Clamp01(Mathf.Sqrt(dx * dx + dy * dy));
                    float g = Mathf.SmoothStep(1f, 0f, d); g = g * g;
                    px[y * size + x] = new Color(1f, 1f, 1f, g);
                }
            t.SetPixels(px);
            t.Apply();
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        // ---------------------------------------------------------------------
        // 创建/接管全局 URP Volume
        // ---------------------------------------------------------------------
        void BuildOrAdoptVolume()
        {
            var existing = ctx.GlobalVolume;
            if (existing != null && existing.sharedProfile != null)
            {
                globalVolume = existing;
                profile = existing.sharedProfile;
            }
            else
            {
                var vols = UnityEngine.Object.FindObjectsOfType<Volume>();
                var gv = vols.FirstOrDefault(v => v != null && v.isGlobal);
                if (gv != null)
                {
                    globalVolume = gv;
                    profile = gv.sharedProfile;
                    if (profile == null) { profile = ScriptableObject.CreateInstance<VolumeProfile>(); gv.sharedProfile = profile; }
                }
                else
                {
                    var go = new GameObject("M6_GlobalVolume");
                    go.transform.SetParent(null, false);
                    globalVolume = go.AddComponent<Volume>();
                    globalVolume.isGlobal = true;
                    globalVolume.priority = 100f;
                    profile = ScriptableObject.CreateInstance<VolumeProfile>();
                    globalVolume.sharedProfile = profile;
                }
            }

            AddOrGet(ref bloom, profile);
            AddOrGet(ref tonemapping, profile);
            AddOrGet(ref colorAdjustments, profile);
            AddOrGet(ref shadowsMidtones, profile);
            AddOrGet(ref dof, profile);
            AddOrGet(ref vignette, profile);

            tonemapping.mode.Override(TonemappingMode.ACES);

            dof.mode.Override(DepthOfFieldMode.Gaussian);
            dof.focalLength.Override(50f);
            dof.aperture.Override(2.0f);
            dof.focusDistance.Override(10f);

            ctx.GlobalVolume = globalVolume;
            ctx.GlobalVolumeProfile = profile;

            // Mod2 v2 Step 4: 加载逐帧后处理参数
            LoadMod2PostParams();
        }

        void LoadMod2PostParams()
        {
            postCA.Clear(); postBloom.Clear(); postSMH.Clear(); postFlare.Clear();
            var path = Path.Combine(ctx.DataDir, "mod2_actor_post_4660.json");
            if (!File.Exists(path))
            {
                Debug.LogWarning("[M6] mod2_actor_post_4660.json missing; fallback to lmIntensity-driven post");
                return;
            }
            var text = File.ReadAllText(path);
            text = text.Replace("\"params\":", "\"pars\":");
            var doc = JsonUtility.FromJson<Mod2PostJsonDoc>(text);
            if (doc == null || doc.frames == null) return;
            foreach (var f in doc.frames)
            {
                if (f == null || f.pars == null) continue;
                if (f.pars.VLParaffin != null) postFlare[f.frame] = f.pars.VLParaffin;
                if (f.pars.ColorAdjustments != null) postCA[f.frame] = f.pars.ColorAdjustments;
                if (f.pars.VLBloom != null) postBloom[f.frame] = f.pars.VLBloom;
                if (f.pars.ShadowsMidtonesHighlights != null) postSMH[f.frame] = f.pars.ShadowsMidtonesHighlights;
            }
            Debug.Log("[M6] loaded mod2 post params frames=" + postCA.Count + "/" + postBloom.Count + "/" + postSMH.Count);
        }

        static void AddOrGet<T>(ref T comp, VolumeProfile p) where T : VolumeComponent
        {
            if (p.Has<T>()) p.TryGet<T>(out comp);
            else comp = p.Add<T>();
        }

        // ---------------------------------------------------------------------
        // 扫描背景几何（保留：彩玻/灯带自发光由真实 lightmap 染色）
        // ---------------------------------------------------------------------
        void ScanAndEnableBackdropEmission()
        {
            if (ctx.ModuleMetrics != null && ctx.ModuleMetrics.ContainsKey("M5.stageRoot"))
                stageRoot = ctx.ModuleMetrics["M5.stageRoot"] as GameObject;

            if (stageRoot == null)
            {
                var gos = UnityEngine.Object.FindObjectsOfType<GameObject>();
                stageRoot = gos.FirstOrDefault(g => g != null && g.name == "M5_StageRoot");
            }

            if (stageRoot == null)
            {
                Debug.LogWarning("[M6] stageRoot not found; backdrop emission limited to fog + post-process only");
                backdropRendererCount = 0;
                return;
            }

            var renderers = stageRoot.GetComponentsInChildren<Renderer>(true);
            backdropRendererCount = renderers.Length;

            var urpLit = Shader.Find(URP_LIT_SHADER);
            if (urpLit == null) urpLit = Shader.Find("Standard");
            if (urpLit == null) return;

            foreach (var r in renderers)
            {
                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    // M8(Stage5b) 守卫：Gakumas/CanvasMonitor、Gakumas/CanvasEmission、
                    // Gakumas/EnvironmentDefault 等 M8 自有 shader 绝不被 M6 摘除发射或改色。
                    if (m.shader != null && m.shader.name != null
                        && m.shader.name.StartsWith("Gakumas/", StringComparison.Ordinal))
                        continue;
                    if (!m.HasProperty("_EmissionColor") && !m.HasProperty("_EmissionMap")) continue;

                    // Wave2 Task2.2：Stage5b 接管全部 fbx_mdl_env 材质后，M6 对
                    // "tile/glass/panel/ribbon" 写入的 1.8~4.8× 假 _EmissionColor
                    // 属旧占位双重叠加，直接禁用。
                    bool stage5bOwnsEnv = Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENABLED") == "1";

                    string cls = ClassifyBackdrop(r.name, m.name);

                    if (!stage5bOwnsEnv && (cls == "led" || cls == "ribbon"))
                    {
                        // 真实 lightmap 染色由 EvaluateFrame 写入；这里记录基色
                        var baseCol = BaseEmissionFor(cls);
                        backdropBaseEmission.Add(baseCol);
                        backdropClassNames.Add(cls);
                        managedBackdropMaterials.Add(m);
                        emissionEnabledCount++;
                    }
                    else
                    {
                        if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", Color.black);
                        m.DisableKeyword("_EMISSION");
                    }
                }
            }
            skippedPanelCount = 0;
        }

        static string ClassifyBackdrop(string rendererName, string matName)
        {
            string s = (rendererName + " " + matName).ToLowerInvariant();
            if (s.Contains("tile") || s.Contains("glass") || s.Contains("panel") || s.Contains("screen")) return "led";
            if (s.Contains("ribbon") || s.Contains("light") || s.Contains("led") || s.Contains("emission")) return "ribbon";
            return "non_emissive";
        }

        static Color BaseEmissionFor(string cls)
        {
            switch (cls)
            {
                case "led":       return new Color(0.55f, 0.35f, 1.05f, 1f);
                case "ribbon":    return new Color(0.25f, 0.60f, 1.20f, 1f);
                default:          return new Color(0f, 0f, 0f, 0f);
            }
        }

        // ---------------------------------------------------------------------
        // 每帧驱动
        // ---------------------------------------------------------------------
        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            postFlare.TryGetValue(frameIndex, out var flare);
            GakumasParaffinRendererFeature.SetFrame(context.MainCamera, flare, frameIndex);
            if (!initialized || volStack == null) return;
            if (frameIndex < 0 || frameIndex >= volStack.frames.Length) return;

            var f = volStack.frames[frameIndex];
            double tt = frameIndex / 30.0;

            // ---- Bloom ----
            Mod2Bloom mb = null;
            postBloom.TryGetValue(frameIndex, out mb);
            if (mb != null)
            {
                // R4 标定：VLBloom 游戏私有量纲（intensity=4.0/threshold=0.40）直接套 URP ACES 会
                // 背景灯爆白。柔化映射：threshold 抬到 0.95~1.10、intensity 0.35~0.55、scatter=0.72。
                bloom.intensity.Override(Mathf.Clamp(mb.intensity * 0.12f, 0.35f, 0.55f));
                bloom.threshold.Override(Mathf.Clamp(Mathf.Lerp(0.95f, 1.10f, Mathf.InverseLerp(0.40f, 1.2f, mb.threshold)), 0.95f, 1.10f));
                bloom.scatter.Override(0.72f);
                bloom.tint.Override(Color.white);
                bloom.highQualityFiltering.Override(true);
            }
            else
            {
                bloom.intensity.Override(Mathf.Clamp(f.bloomIntensity, 0f, BLOOM_CLAMP));
                bloom.threshold.Override(Mathf.Clamp(f.bloomThreshold, 1.05f, 1.2f));
                bloom.scatter.Override(0.72f);
                bloom.tint.Override(Color.white);
                bloom.highQualityFiltering.Override(true);
            }

            tonemapping.mode.Override(TonemappingMode.ACES);

            // URP PostProcessPass 将原 EV 换算为 2^EV；此处仅传 EV。缺 source 的通道恢复中性。
            postCA.TryGetValue(frameIndex, out var ca);
            colorAdjustments.postExposure.Override(ca?.postExposure ?? 0f);
            colorAdjustments.contrast.Override(ca?.contrast ?? 0f);
            colorAdjustments.saturation.Override(ca?.saturation ?? 0f);
            colorAdjustments.hueShift.Override(ca?.hueShift ?? 0f);
            var filter = ca?.colorFilter;
            colorAdjustments.colorFilter.Override(filter?.Length == 4
                ? new Color(filter[0], filter[1], filter[2], filter[3]) : Color.white);

            if (frameIndex == 15 || frameIndex == 555 || frameIndex == 2100 || frameIndex == 2375)
                Debug.Log("[M6][Task004] frame=" + frameIndex + " EV=" + colorAdjustments.postExposure.value
                    + " HDRGain=" + Mathf.Pow(2f, colorAdjustments.postExposure.value)
                    + " bloom=" + bloom.intensity.value + " bloomThreshold=" + bloom.threshold.value
                    + " bloomScatter=" + bloom.scatter.value + " tone=" + tonemapping.mode.value);

            // ---- ShadowsMidtonesHighlights（Mod2 v2：从 mod2_actor_post 接入） ----
            Mod2SMH smh = null;
            postSMH.TryGetValue(frameIndex, out smh);
            if (smh != null && shadowsMidtones != null)
            {
                if (smh.shadows != null && smh.shadows.Length >= 4)
                    shadowsMidtones.shadows.Override(new Vector4(smh.shadows[0], smh.shadows[1], smh.shadows[2], smh.shadows[3]));
                if (smh.midtones != null && smh.midtones.Length >= 4)
                    shadowsMidtones.midtones.Override(new Vector4(smh.midtones[0], smh.midtones[1], smh.midtones[2], smh.midtones[3]));
                if (smh.highlights != null && smh.highlights.Length >= 4)
                    shadowsMidtones.highlights.Override(new Vector4(smh.highlights[0], smh.highlights[1], smh.highlights[2], smh.highlights[3]));
                shadowsMidtones.shadowsStart.Override(smh.shadowsStart);
                shadowsMidtones.shadowsEnd.Override(smh.shadowsEnd);
                shadowsMidtones.highlightsStart.Override(smh.highlightsStart);
                shadowsMidtones.highlightsEnd.Override(smh.highlightsEnd);
            }

            // ---- R9 轴向景深（绝不修改） ----
            if (ctx.CurrentFocalLength >= 45f)
            {
                dof.mode.Override(DepthOfFieldMode.Bokeh);
                dof.focalLength.Override(50f);
                dof.aperture.Override(2.0f);
                float focusDist = 4f;
                if (ctx.MainCamera != null && ctx.Rig != null && ctx.Rig.Nodes != null)
                {
                    var head = ctx.Rig.Nodes.FirstOrDefault(n => n != null && n.name == "Head")
                               ?? ctx.Rig.Nodes.FirstOrDefault(n => n != null && n.name == "Head_Face");
                    if (head != null)
                    {
                        Transform camT = ctx.MainCamera.transform;
                        float eyeDepth = Vector3.Dot(head.position - camT.position, camT.forward);
                        float minDepth = Mathf.Max(0.3f, ctx.MainCamera.nearClipPlane);
                        if (!float.IsNaN(eyeDepth) && !float.IsInfinity(eyeDepth) && eyeDepth > minDepth && eyeDepth < 50f)
                            focusDist = eyeDepth;
                    }
                }
                dof.focusDistance.Override(focusDist);
            }
            else
            {
                dof.mode.Override(DepthOfFieldMode.Off);
            }

            // ---- Vignette ----
            float vigI = Mathf.Clamp(0.18f - f.lmIntensity * 0.08f, 0.10f, 0.20f);
            vignette.intensity.Override(vigI);
            vignette.smoothness.Override(0.58f);
            vignette.color.Override(Color.black);

            if (nativeFogFrames != null)
            {
                var native = nativeFogFrames[frameIndex];
                if (native == null || native.frame != frameIndex)
                    throw new InvalidDataException("M6: missing native fog frame " + frameIndex);
                Shader.SetGlobalVector(NativeFogParams, native.@params);
                Shader.SetGlobalVector(NativeFogColor, native.color);
                Shader.SetGlobalVector(NativeFogSphere, native.sphere);
                Shader.SetGlobalVector(NativeFogSphereColor, native.sphereColor);
                RenderSettings.fog = false;
            }

            // ---- 真实大气雾效（替代硬编码紫/粉背景） ----
            // Mod3-R2：DepthFog 是真实大气空气透视雾（深海军蓝，密度 0.2~0.25）。
            // 演唱会礼堂纵深 30~80m，必须用线性 fogStart/End 而非过强的指数雾，
            // 否则 15~30m 就糊成不透明乳灰蓝实心雾幕，吞掉主舞台。
            if (fogDoc != null && fogDoc.frames != null && frameIndex < fogDoc.frames.Length)
            {
                var ff = fogDoc.frames[frameIndex];
                if (ff != null && ff.fogColor != null && ff.fogColor.Length >= 3)
                {
                    var fogCol = new Color(ff.fogColor[0], ff.fogColor[1], ff.fogColor[2], 1f);
                    // R3: 18.5s (17.5-19.5s) 暖金琥珀雾色（F02 暖金时刻，非蓝紫）
                    // 源 DepthFog=[0.086,0,0.243] 在该窗内偏紫，外科手术改为暖金深色，
                    // 让背景雾与 M5 暖金斜向光束 + 脚下聚光落点统一暖金氛围。
                    if (tt >= 17.5 && tt < 19.5)
                    {
                        fogCol = new Color(1.0f, 0.72f, 0.42f, 1f);
                    }
                    float dens = Mathf.Clamp(ff.fogDensity, 0f, 0.95f);
                    RenderSettings.fog = nativeFogFrames == null && dens > 0.001f;
                    // R2: 线性雾，start=18m/end=80m（保留完整主舞台轮廓，只做远距空气透视）
                    RenderSettings.fogMode = FogMode.Linear;
                    RenderSettings.fogColor = fogCol;
                    RenderSettings.fogStartDistance = 18f;
                    RenderSettings.fogEndDistance = 80f;
                    // 相机背景 = 深色雾色（进一步压暗到 0.30），杜绝乳灰蓝实心幕布
                    if (ctx.MainCamera != null)
                    {
                        ctx.MainCamera.backgroundColor = new Color(fogCol.r * 0.30f, fogCol.g * 0.30f, fogCol.b * 0.30f, 1f);
                    }
                }
            }
            else
            {
                RenderSettings.fog = false;
            }

            // ---- 背景自发光：真实 lightmap × paraffin 染色（R3: 18.5s 暖金） ----
            Color moodRGB = new Color(f.lmR, f.lmG, f.lmB, 1f);
            Color paraffinRGB = Color.white;
            if (fogDoc != null && fogDoc.frames != null && frameIndex < fogDoc.frames.Length)
            {
                var ff = fogDoc.frames[frameIndex];
                if (ff != null && ff.paraffinColor != null && ff.paraffinColor.Length >= 3)
                    paraffinRGB = new Color(ff.paraffinColor[0], ff.paraffinColor[1], ff.paraffinColor[2], 1f);
            }
            // R3: 17.5-19.5s 暖金琥珀背景（F02 暖金时刻），其余帧保持真实 lightmap
            if (tt >= 17.5 && tt < 19.5)
            {
                moodRGB = new Color(1.0f, 0.88f, 0.62f, 1f);
                paraffinRGB = Color.white;
            }
            float gain = Mathf.Clamp(f.stageBackdropGain, 0f, 3.0f);
            float gEff = Mathf.Lerp(0.08f, 1.0f, Mathf.SmoothStep(0.03f, 0.45f, f.lmIntensity)) * Mathf.Clamp(gain, 0.15f, 2.5f);

            for (int i = 0; i < managedBackdropMaterials.Count; i++)
            {
                var m = managedBackdropMaterials[i];
                if (m == null) continue;
                string cls = backdropClassNames[i];
                Color baseCol = backdropBaseEmission[i];
                float ledMul = (cls == "led") ? 1.8f + 3.0f * gEff : 1.2f + 3.6f * gEff;
                // 真实 lightmap 主色 × paraffin 洗色
                Color tinted = new Color(
                    moodRGB.r * paraffinRGB.r,
                    moodRGB.g * paraffinRGB.g,
                    moodRGB.b * paraffinRGB.b, 1f);
                Color e = new Color(
                    baseCol.r * tinted.r * ledMul,
                    baseCol.g * tinted.g * ledMul,
                    baseCol.b * tinted.b * ledMul, 1f);
                e = new Color(Mathf.Min(e.r, EMISSION_MAX), Mathf.Min(e.g, EMISSION_MAX), Mathf.Min(e.b, EMISSION_MAX), 1f);
                m.SetColor("_EmissionColor", e);
            }

            // ---- R5 阻塞4.2：49 个 Effect 窗口确定性回放 ----
            // 消费 effectDoc，为尘埃/纸屑/彩带 billboard 组按 tLocal 确定性计算显隐与位置。
            UpdateEffectBillboards(frameIndex, (float)tt);

            ctx.StageLightBoost = gain;
            appliedFrames++;
        }

        void UpdateEffectBillboards(int frameIndex, float tt)
        {
            if (effectRoot == null || effectBillboards.Count == 0 || effectDoc == null) return;

            // 该帧活跃的 Effect 窗口名集合
            var activeNow = new HashSet<string>();
            for (int ei = 0; ei < effectDoc.effects.Length; ei++)
            {
                var e = effectDoc.effects[ei];
                if (e == null) continue;
                if (tt >= e.start && tt < e.end)
                    activeNow.Add(e.track + ":" + e.kind);
            }

            // 记录关键帧活跃 Effect（供 M6-report.txt）
            if (frameIndex == 15 || frameIndex == 252 || frameIndex == 396 || frameIndex == 555
                || frameIndex == 2358 || frameIndex == 4533 || frameIndex == 4560)
            {
                if (!activeEffectNames.ContainsKey(frameIndex.ToString()))
                    activeEffectNames[frameIndex.ToString()] = activeNow.Count;
            }

            for (int bi = 0; bi < effectBillboards.Count; bi++)
            {
                var tr = effectBillboards[bi];
                if (tr == null) continue;
                int ei = effectTrackIndex[bi];
                var e = effectDoc.effects[ei];
                bool active = (tt >= e.start && tt < e.end);
                if (!active)
                {
                    if (tr.gameObject.activeSelf) tr.gameObject.SetActive(false);
                    continue;
                }
                // 确定性动画：tLocal = tt - start，相位由粒子索引决定（无随机、无状态泄漏）
                float tLocal = tt - e.start;
                float ph = effectPhase[bi];
                Vector3 basePos = effectBasePos[bi];
                EffectParams(e.kind, out _, out _, out Color tint);

                // decal（落地贴花）平贴地面，无飘落；sweat 微小静止光点；gerb 金色火花上抛
                float driftX, driftZ, fallY, bobY;
                if (e.kind == "decal")
                {
                    driftX = 0f; driftZ = 0f; fallY = 0f; bobY = 0f;
                    tr.rotation = Quaternion.Euler(90f, 0f, 0f);
                }
                else if (e.kind == "sweat")
                {
                    driftX = 0f; driftZ = 0f; fallY = 0f; bobY = 0f;
                    tr.rotation = Quaternion.identity;
                }
                else if (e.kind == "gerb")
                {
                    driftX = Mathf.Sin(tLocal * 2.2f + ph * 6.283f) * 1.0f;
                    driftZ = Mathf.Cos(tLocal * 2.0f + ph * 4.18f) * 1.0f;
                    fallY = (1.0f - tLocal * 2.0f);  // 上抛后落
                    bobY = 0f;
                    tr.rotation = Quaternion.identity;
                }
                else
                {
                    driftX = Mathf.Sin(tLocal * 1.3f + ph * 6.283f) * 1.2f;
                    driftZ = Mathf.Cos(tLocal * 1.1f + ph * 4.18f) * 1.2f;
                    fallY = (e.kind == "dust") ? 0f : -tLocal * 1.5f;
                    bobY = (e.kind == "dust") ? Mathf.Sin(tLocal * 2.0f + ph * 6.283f) * 0.4f : 0f;
                    tr.rotation = Quaternion.identity;
                }
                Vector3 p = new Vector3(basePos.x + driftX, basePos.y + fallY + bobY, basePos.z + driftZ);
                // R7：不再叠加硬编码 (1.6,0,0) 偏移（会把汗滴和贴花挤到一起）；
                // 直接使用 mod3_effects_4660.json 的真实世界坐标。
                tr.position = p;

                // R6：每类粒子用 MPB 写 tint（区别于共享材质），decal 平贴地面
                if (bi < effectRenderers.Count && effectRenderers[bi] != null)
                {
                    float a = (e.kind == "decal") ? 0.45f : 0.7f;
                    effectMPB.SetColor("_Color", new Color(tint.r, tint.g, tint.b, a));
                    effectRenderers[bi].SetPropertyBlock(effectMPB);
                }
                if (!tr.gameObject.activeSelf) tr.gameObject.SetActive(true);
            }
        }

        public void WriteReport(LiveContext context, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            var lines = new List<string>
            {
                "[M6] StageBackdropVolumeModule (Mod3-R7)",
                "  Id=" + Id + " Order=" + Order,
                "  backdropRenderers=" + backdropRendererCount,
                "  emissionEnabled=" + emissionEnabledCount,
                "  skippedPanel=" + skippedPanelCount,
                "  volumeFrames=" + (volStack != null ? volStack.frames.Length : -1),
                "  fogFrames=" + (fogDoc != null ? fogDoc.frames.Length : -1),
                "  effectCount=" + (effectDoc != null ? effectDoc.count : -1),
                "  effectBillboards=" + effectBillboards.Count,
                "  effectWindowsWired=" + (ctx.ModuleMetrics.ContainsKey("M6.effectWindowsWired") ? ctx.ModuleMetrics["M6.effectWindowsWired"].ToString() : "-") + "/" + (effectDoc != null ? effectDoc.count : 0),
                "  appliedFrames=" + appliedFrames,
                "  ledDotGrid=false (retired Mod3-R1)",
                "  moodDome=false",
                "  backdropScreen=false (retired; all-001_Monitor deferred to Module 4)",
                "  warmBeams=0 (retired; replaced by real equipment beams in M5)",
                "  note=real atmospheric fog driven from mod3_fog_paraffin_4660.json",
                "  note=backdrop emission tinted by real lightmap x paraffin (hardcoded pink/purple removed)",
                "  note=Tonemapping ACES; DoF R9 axial block preserved verbatim",
                "  note=R7: effect targets resolved in Director serialized file; decals use StageDecalGlow ground quad; no hardcoded offset",
            };
            foreach (var kv in activeEffectNames)
                lines.Add("  [effectDiag] frame=" + kv.Key + " activeEffectWindows=" + kv.Value);
            File.WriteAllLines(Path.Combine(reportDir, "M6-report.txt"), lines);
        }

        public void Cleanup(LiveContext context)
        {
            GakumasParaffinRendererFeature.SetFrame(null, null);
            managedBackdropMaterials.Clear();
            backdropBaseEmission.Clear();
            backdropClassNames.Clear();
            if (effectRoot != null) { UnityEngine.Object.DestroyImmediate(effectRoot); effectRoot = null; }
            if (effectQuadMesh != null) { UnityEngine.Object.DestroyImmediate(effectQuadMesh); effectQuadMesh = null; }
            if (decalMat != null) { UnityEngine.Object.DestroyImmediate(decalMat); decalMat = null; }
            effectBillboards.Clear();
            effectTrackIndex.Clear();
            effectBasePos.Clear();
            effectPhase.Clear();
            effectRenderers.Clear();
            activeEffectNames.Clear();
            volStack = null;
            fogDoc = null;
            nativeFogFrames = null;
            effectDoc = null;
            initialized = false;
        }
    }
}
