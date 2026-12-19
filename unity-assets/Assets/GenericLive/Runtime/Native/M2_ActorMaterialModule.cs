#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using TrueLive.Replay;

// M2 从每个实际 Renderer 槽的序列化材质读取属性。反射探针经全局变量单独绑定。
namespace TrueLive.All001
{
    public sealed class M2_ActorMaterialModule : ILiveModule
    {
        public string Id => "M2";
        public int Order => 40;

        const string SPEC_SHADER = "Gakumas/Actor/DefaultSpec";
        const string EYE_SHADER  = "Gakumas/EyeIris";
        const string R3_ARM_ENV = "GAKUMAS_TASK004_R3_ARM";
        const string LAYER_WEIGHT = "_LayerWeight";
        const string ACTOR_LIGHTS = "_ADDITIONAL_ACTOR_LIGHTS";

        [Serializable] public class MatRec
        {
            public string name;
            public float shaderType;
            public int renderQueue;
            public bool eyeIris;
            public string renderer;
            public int rendererSlot;
            public string sourceMaterialKey, sourceRendererKey;
            public List<string> textureSlots = new List<string>();
            public string[] validKeywords;
            public string[] disabledPasses;
            public string[] loadedSourceKeywords, sourceValidKeywords, sourceInvalidKeywords;
            public string[] targetKeywordSpace, targetEnabledKeywords;
            public string[] targetDisabledPasses;
            public string forwardPass;
            public string[] targetKeywordsBeforeBinding;
            public int forwardPassIndex;
            public int diagnosticSlot;
            public string layerWeightTargetType;
            public bool layerWeightFloatWritten, layerWeightColorWriteAttempted;
            public float layerWeightSourceFloat, layerWeightTargetFloat;
            public Vector4 layerWeightSourceColor;
            public string shader;
            public string baseMap;
            public string shadeMap;
            public string rampAddMap;
            public float baseColorR, baseColorG, baseColorB;
            public float shadeColorR, shadeColorG, shadeColorB;
            public float multiplyColorR, multiplyColorG, multiplyColorB;
            public float srcBlend, dstBlend, zWrite;
        }
        [Serializable] public class MatList
        {
            public string schema = "task004-r3-materials-v1";
            public string arm;
            public bool diagnosticsEnabled;
            public List<MatRec> mats = new List<MatRec>();
        }

        [Serializable] sealed class AtlasTexture { public string texture, name; }
        [Serializable] sealed class AtlasSlots
        {
            public AtlasTexture _AnisotropicMap, _BaseMap, _BumpMap, _DefMap, _EmissionMap, _HighlightMap,
                _LayerMap, _RampAddMap, _RampMap, _ReflectionSphereMap, _ShadeMap;
        }
        [Serializable] sealed class AtlasRenderState
        {
            public string[] m_ValidKeywords, m_InvalidKeywords, disabledShaderPasses;
        }
        [Serializable] sealed class AtlasMaterial
        {
            public string bundle, id, name;
            public AtlasSlots slots;
            public AtlasRenderState renderState;
        }
        [Serializable] sealed class AtlasRenderer { public string renderer, bundle; public string[] slots; }
        [Serializable] sealed class AtlasDetail { public AtlasRenderer[] actorMicRendererSlots; }
        [Serializable] sealed class Atlas { public AtlasMaterial[] materials; public AtlasDetail detail; }
        Atlas atlas;

        // ---- Mod2 v2 逐帧参数 (mod2_actor_post_4660.json 契约) ----
        [Serializable] public class ActorPostJsonDoc
        {
            public string schema;
            public string source;
            public double fps;
            public int totalFrames;
            public List<ActorPostJsonFrame> frames;
        }
        [Serializable] public class ActorPostJsonFrame
        {
            public int frame;
            public double time;
            public ActorPostParamsBlock pars;   // JSON key "params"
        }
        [Serializable] public class ActorPostParamsBlock
        {
            public ActorPostParams VLActorParameter;
            public ActorPostShadow VLActorShadow;
            public ColorAdjustParams ColorAdjustments;
            public BloomParams VLBloom;
            public VignetteParams Vignette;
        }
        [Serializable] public class ActorPostParams
        {
            public List<float> reflectionColor, eyeReflectionColor;
            public List<float> lightColor;         // [r,g,b,a]
            public float mainLightSpace;
            public List<float> mainLightAngle;     // [yaw, pitch]
            public float matCapOffset;
            public float matCapSmoothScale;
            public List<float> shadeColorMultiply;
            public List<float> shadeColorAdditive;
            public float shadeApplyRatio;
            public List<float> rimAngle;           // [yaw, pitch]
            public float rimBaseColorRatio;
            public float rimPower;
            public List<float> rimColor;
            public float giScale;
            public float skinSaturation;
            public List<float> eyeHighlightColor;
            public float additiveLightScale;
            public float additiveLightSpecularScale;
        }
        [Serializable] public class ActorPostShadow
        {
            public float shadowStrength, facePartsShadowStrength;
            public float useOffset;
            public float directionalType;
            public List<float> lightDirectional;
        }
        [Serializable] public class ColorAdjustParams
        {
            public float postExposure;
            public float contrast;
            public float saturation;
            public float hueShift;
            public List<float> colorFilter;
        }
        [Serializable] public class BloomParams
        {
            public float intensity;
            public float threshold;
            public float diffusion;
            public List<float> color;
        }
        [Serializable] public class VignetteParams
        {
            public float intensity;
            public float smoothness;
            public List<float> color;
        }

        private Cubemap reflCube;
        private Cubemap eyeCube;
        private Light mainLight;
        private readonly Task004ActorLightingSource actorLighting = new Task004ActorLightingSource();
        private Shader specShader;
        private Shader eyeShader;
        private readonly MatList report = new MatList();
        private int eyeIrisCount;
        private bool initialized;

        // Mod2 v2 逐帧烘焙参数
        private ActorPostJsonDoc postDoc;
        [Serializable] private class RimFrame
        {
            public int frame;
            public List<float> rimAngle, rimColor;
            public float rimPower, rimBaseColorRatio;
            public bool hasPower, hasRatio;
        }
        [Serializable] private class RimTrack { public RimFrame[] frames; }
        private RimFrame[] sourceRim;
        private readonly Dictionary<int, ActorPostParamsBlock> postByFrame = new Dictionary<int, ActorPostParamsBlock>();

        // 帧级跨模块只读状态 (由 EvaluateFrame 消费)
        private LiveContext ctx;
        GenericHeadFrame headFrame;

        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (initialized) return;
            initialized = true;
            string arm = Environment.GetEnvironmentVariable(R3_ARM_ENV);
            if (!string.IsNullOrEmpty(arm) && arm != "legacy" && arm != "fixed")
                throw new InvalidDataException("M2: invalid " + R3_ARM_ENV + " " + arm);
            report.diagnosticsEnabled = !string.IsNullOrEmpty(arm);
            report.arm = arm == "legacy" ? "legacy" : "fixed";

            // ---- 定位复刻 shader (必须存在，否则直接失败而非退回白色剪影) ----
            specShader = Shader.Find(LiveSongConfig.Enabled ? "GenericLive/Actor/DefaultSpec" : SPEC_SHADER);
            eyeShader  = Shader.Find(LiveSongConfig.Enabled ? "GenericLive/Actor/EyeIris" : EYE_SHADER);
            if (specShader == null) throw new InvalidOperationException(SPEC_SHADER + " not found");
            if (eyeShader  == null) throw new InvalidOperationException(EYE_SHADER + " not found");

            // ---- 重建反射球 Cubemap (RGB9e5 解码后的 RGBA float32, face-major 6 × mip 7) ----
            reflCube = BuildCube(Path.Combine(ctx.DataDir, "cubemaps", "reflection-decoded.bin"), 64, 7);
            eyeCube  = BuildCube(Path.Combine(ctx.DataDir, "cubemaps", "eye-decoded.bin"), 64, 7);

            // ---- 切换演员材质 ----
            var skin = ctx.ActorRenderers;
            if (skin == null || skin.Length == 0)
                throw new InvalidOperationException("M2: no actor renderers in context");

            atlas = JsonUtility.FromJson<Atlas>(File.ReadAllText(LiveSongConfig.Current.atlasPath));
            foreach (var renderer in skin)
                if (renderer != null && renderer != ctx.MicRenderer) BindRenderer(renderer);
            if (ctx.MicRenderer != null) BindRenderer(ctx.MicRenderer);
            if (LiveSongConfig.Enabled)
                headFrame=new GenericHeadFrame(ctx.Rig.Nodes.Single(n=>n && n.name=="Head"),ctx.ManagedActorMaterials);
            if (report.diagnosticsEnabled && report.mats.Count != 14)
                throw new InvalidDataException("M2: R3 requires 14 actor and microphone material slots");

            // ---- 全局着色变量 ----
            // Mod2 v2：全局量由 mod2_actor_post_4660.json 逐帧驱动（EvaluateFrame）。
            // 这里只设中性兜底，VLActorParameter 的 lightColor/rimColor/shadeColorMultiply 等
            // 每帧覆盖。_ColorScale 中性 (1,1,1)，色彩由 _RampMap(珊瑚红) + ColorAdjustments 驱动。
            Shader.SetGlobalVector("_ColorScale", new Vector4(1.0f, 1.0f, 1.0f, 1f));
            Shader.SetGlobalVector("_ShadeMultiplyColor", new Vector4(1f, 1f, 1f, 1f));
            Shader.SetGlobalVector("_ShadeAdditiveColor", new Vector4(0f, 0f, 0f, 1f));
            Shader.SetGlobalFloat("_SkinSaturation", 1.0f);
            Shader.SetGlobalColor("_EyeHighlightColor", Color.white);
            Shader.SetGlobalVector("_GlobalLightParameter", new Vector4(1f, 0f, 0f, 0f));
            Shader.SetGlobalColor("_VLSpecColor", Color.white);
            Shader.SetGlobalColor("_VLEyeSpecColor", Color.white);
            Shader.SetGlobalVector("_MatCapLightColor", new Vector4(1f, 1f, 1f, 1f));
            Shader.SetGlobalVector("_MatCapParam", new Vector4(0.3f, 1f, 1f, 0f));
            Shader.SetGlobalFloat("_ShadowStrength", 0.42f);

            // 初始光方向仅为兜底值；每帧由 EvaluateFrame 基于 mod2_actor_post 的 mainLightAngle
            // + 相机方向动态重算（见 EvaluateFrame）。
            var mainLightDir = new Vector4(0.4f, 0.8f, 0.3f, 0f).normalized;
            Shader.SetGlobalVector("_MatCapMainLight", new Vector4(mainLightDir.x, mainLightDir.y, mainLightDir.z, 1f));
            Shader.SetGlobalVector("_MatCapRimLight", new Vector4(0f, 0f, 1f, 20f));
            Shader.SetGlobalVector("_MatCapRimColor", new Vector4(1f, 1f, 1f, 0.5f));

            if(!LiveSongConfig.Enabled)
            {
            Shader.SetGlobalVector("_OutlineDistFade", new Vector4(0.035f, 0.084f, 0.5f, 1f));
            Shader.SetGlobalColor("_OutlineBaseColor", new Color(0.36f, 0.20f, 0.18f, 1f));
            Shader.SetGlobalColor("_OutlineColor", new Color(1f, 1f, 1f, 0.6f));

            }
            // ---- 加载 Mod2 v2 逐帧烘焙参数 (mod2_actor_post_4660.json) ----
            if(!LiveSongConfig.Enabled)
            {
                LoadActorPostParams();
                actorLighting.Initialize(ctx);
    
                // ---- 036 修复②: 主方向光软阴影, intensity=0.02 ----
                var mainLightGo = new GameObject("M2 MainLight");
                mainLightGo.transform.SetParent(null, false);
                mainLight = mainLightGo.AddComponent<Light>();
                mainLight.type = LightType.Directional;
                mainLight.shadows = LiveSongConfig.Enabled ? LightShadows.None : LightShadows.Soft;
                mainLight.shadowStrength = 0.42f;
                mainLight.shadowBias = 0.02f;
                mainLight.shadowNormalBias = 0.03f;
                mainLight.color = Color.white;
                mainLight.intensity = 0.02f;
                var dir = new Vector3(24.2f, 10.0f, 0f).normalized;
                mainLightGo.transform.rotation = Quaternion.LookRotation(-dir);
    
                // 回填主光到 context，供 M0/M4 或报告读取
                ctx.MainShadowLight = mainLight;
            }

            // 绑定反射球: _VLSpecCube(服饰金属反射) + _VLEyeSpecCube(眼睛虹膜反射)
            Shader.SetGlobalTexture("_VLSpecCube", reflCube);
            Shader.SetGlobalColor("_VLSpecColor", Color.white);
            Shader.SetGlobalTexture("_VLEyeSpecCube", eyeCube);
            Shader.SetGlobalColor("_VLEyeSpecColor", Color.white);

            // P0-1: 打印 m_bdy 关键贴图/颜色绑定状态 (供 Neon 复核)
            LogBodyBinding();

            Debug.Log("[M2] material switch done. eyeIris=" + eyeIrisCount
                + " mats=" + report.mats.Count
                + " legacyLight=" + (mainLight!=null));
        }

        void LogBodyBinding()
        {
            foreach (var r in ctx.ActorRenderers)
            {
                if (r == null) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null || m.name != "m_bdy") continue;
                    Debug.Log("[M2][m_bdy] _ShadeMap=" + texName(m, "_ShadeMap")
                        + " _RampAddMap=" + texName(m, "_RampAddMap")
                        + " _BaseColor=" + (m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : Color.white)
                        + " _ShadeColor=" + (m.HasProperty("_ShadeColor") ? m.GetColor("_ShadeColor") : Color.gray));
                }
            }
        }

        static string texName(Material m, string prop)
        {
            if (m == null) return "<null>";
            // G8 修复：原实现先判 src.HasProperty（源 shader 缺失恒 false）导致假性 <null>。
            // 这里直接从已切换的 dst 材质读贴图，如实记录已绑定贴图名。
            var t = m.GetTexture(prop);
            return t == null ? "<null>" : t.name;
        }

        // M2 精修 R3：固定常量兜底（阻塞1 要求无效输入时确定性输出，零历史状态泄漏）。
        static readonly Vector3 DEFAULT_CAMERA_POS = Vector3.zero;
        static readonly Vector3 DEFAULT_LIGHT_DIR   = new Vector3(0.4f, 0.8f, 0.3f).normalized;

        static bool IsFinite(Vector3 v)
        {
            return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
        }

        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            // GenericPostBridge owns all actor volume globals. GenericLightRig owns
            // the forward light buffer, also for a rig containing a single actor.
            if (LiveSongConfig.Enabled) { headFrame.Apply(); return; }
            // ---- Mod2 v2：接入 mod2_actor_post_4660.json 逐帧 VLActorParameter ----
            // 阻塞1 要求：无论输入有效性，每帧都【显式写入】确定性全局量，绝不早退留脏状态。
            Vector3 camPos = DEFAULT_CAMERA_POS;
            if (context != null && context.MainCamera != null && context.MainCamera.transform != null)
            {
                var cp = context.MainCamera.transform.position;
                if (IsFinite(cp)) camPos = cp;
            }
            Shader.SetGlobalVector("_CameraPos", camPos);

            // 角色头部世界位置/朝向
            Vector3 headPos = Vector3.zero;
            Vector3 headForward = Vector3.forward;
            if (context != null && context.Rig != null && context.Rig.Nodes != null)
            {
                var head = context.Rig.Nodes.FirstOrDefault(n => n != null && n.name == "Head");
                if (head != null)
                {
                    if (IsFinite(head.position)) headPos = head.position;
                    if (IsFinite(head.forward)) headForward = head.forward;
                }
            }

            // ---- 逐帧 VLActorParameter（mod2_actor_post_4660.json）----
            ActorPostParams p = null;
            ActorPostParamsBlock block = null;
            if (postByFrame != null && postByFrame.TryGetValue(frameIndex, out block) && block != null)
                p = block.VLActorParameter;

            // 主光方向：优先用烘焙 mainLightAngle (yaw,pitch) → 方向向量；
            // 缺失则回退动态「相机方向 + Head 朝向」混合（保持 R3 正脸补光/背光逻辑）。
            Vector3 lightDir;
            float mainLightSpace = 1f;
            if (p != null && p.mainLightAngle != null && p.mainLightAngle.Count >= 2)
            {
                // PC 归档 CalcLightVector。全局分支变换轴顺序，局部分支先转角再消去相机 roll。
                var angle = p.mainLightAngle;
                bool global = p.mainLightSpace == 1f;
                float roll = context?.MainCamera != null ? context.MainCamera.transform.eulerAngles.z : 0f;
                var rotation = global
                    ? Quaternion.Euler(-angle[0], angle[1] + 180f, 0f)
                    : Quaternion.AngleAxis(-roll, Vector3.forward) * Quaternion.Euler(-angle[1], angle[0], 0f);
                lightDir = rotation * Vector3.forward;
                mainLightSpace = global ? 1f : 0f;
            }
            else
            {
                // 回退：相机方向 + Head 朝向混合（R3 逻辑）
                Vector3 camDir = camPos - headPos; camDir.y = 0f;
                Vector3 toCamHoriz = (camDir.sqrMagnitude > 1e-6f && IsFinite(camDir)) ? camDir.normalized : Vector3.forward;
                Vector3 headFwd = headForward; headFwd.y = 0f;
                if (headFwd.sqrMagnitude < 1e-6f || !IsFinite(headFwd)) headFwd = Vector3.forward; else headFwd.Normalize();
                float faceCam = Vector3.Dot(headFwd, toCamHoriz);
                Vector3 lightHoriz = (faceCam >= 0f)
                    ? (toCamHoriz * 0.70f + headFwd * 0.30f)
                    : Vector3.Lerp((toCamHoriz * 0.70f + headFwd * 0.30f), headFwd, Mathf.Clamp01(-faceCam));
                if (lightHoriz.sqrMagnitude < 1e-8f || !IsFinite(lightHoriz)) lightHoriz = headFwd;
                lightHoriz.Normalize();
                lightDir = new Vector3(lightHoriz.x, 0.55f, lightHoriz.z);
                if (lightDir.sqrMagnitude < 1e-8f || !IsFinite(lightDir)) lightDir = DEFAULT_LIGHT_DIR;
                lightDir.Normalize();
            }

            // 写入 _MatCapMainLight（.w = mainLightSpace：0=相机空间, 1=世界空间）
            Shader.SetGlobalVector("_MatCapMainLight", new Vector4(lightDir.x, lightDir.y, lightDir.z, mainLightSpace));

            // 同步驱动真实方向光（世界空间朝向，供阴影一致）
            Vector3 worldLight=lightDir;
            if (mainLight != null)
                mainLight.transform.rotation = Quaternion.LookRotation(-worldLight);

            // ---- Rim：VLActorParameter rimAngle/rimPower/rimColor/rimBaseColorRatio ----
            var rim = sourceRim != null && frameIndex >= 0 && frameIndex < sourceRim.Length ? sourceRim[frameIndex] : null;
            var color = rim?.rimColor?.Count == 4 ? rim.rimColor : p?.rimColor;
            var angles = rim?.rimAngle?.Count == 2 ? rim.rimAngle : p?.rimAngle;
            if (color != null && color.Count >= 3)
            {
                float rimBase = rim != null && rim.hasRatio ? rim.rimBaseColorRatio : (p?.rimBaseColorRatio ?? 0.5f);
                float rimPower = rim != null && rim.hasPower ? rim.rimPower : (p != null && p.rimPower > 0f ? p.rimPower : 20f);
                // rimAngle (yaw,pitch) → 视角空间方向
                Vector3 rimDir = Vector3.forward;
                if (angles != null && angles.Count >= 2)
                {
                    // 原生 Rim setter：Quaternion.Euler(pitch, yaw, 0) * forward。
                    rimDir = Quaternion.Euler(angles[1], angles[0], 0f) * Vector3.forward;
                }
                Shader.SetGlobalVector("_MatCapRimLight", new Vector4(rimDir.x, rimDir.y, rimDir.z, rimPower));
                Shader.SetGlobalVector("_MatCapRimColor", new Vector4(color[0], color[1], color[2], rimBase));
            }
            else
            {
                Shader.SetGlobalVector("_MatCapRimLight", new Vector4(0f, 0f, 1f, 20f));
                Shader.SetGlobalVector("_MatCapRimColor", new Vector4(1f, 1f, 1f, 0.5f));
            }

            Shader.SetGlobalColor("_VLSpecColor", SourceColor(p?.reflectionColor, Color.white));
            Shader.SetGlobalColor("_VLEyeSpecColor", SourceColor(p?.eyeReflectionColor, Color.white));

            // ---- 其他 VLActorParameter 全局量 ----
            if (p != null)
            {
                if (p.lightColor?.Count == 4)
                    Shader.SetGlobalColor("_MatCapLightColor", new Color(p.lightColor[0], p.lightColor[1], p.lightColor[2], p.lightColor[3]));
                else
                    Shader.SetGlobalColor("_MatCapLightColor", Color.white);

                if (p.shadeColorMultiply != null && p.shadeColorMultiply.Count >= 3)
                    Shader.SetGlobalVector("_ShadeMultiplyColor", new Vector4(p.shadeColorMultiply[0], p.shadeColorMultiply[1], p.shadeColorMultiply[2], 1f));
                else
                    Shader.SetGlobalVector("_ShadeMultiplyColor", new Vector4(1f, 1f, 1f, 1f));

                if (p.shadeColorAdditive != null && p.shadeColorAdditive.Count >= 3)
                    Shader.SetGlobalVector("_ShadeAdditiveColor", new Vector4(p.shadeColorAdditive[0], p.shadeColorAdditive[1], p.shadeColorAdditive[2], 1f));
                else
                    Shader.SetGlobalVector("_ShadeAdditiveColor", new Vector4(0f, 0f, 0f, 1f));

                // 原 UpdateActorCommand 给 Volume 增量加 1，再上传片元饱和度。
                Shader.SetGlobalFloat("_SkinSaturation", 1f + p.skinSaturation);
                Shader.SetGlobalVector("_MatCapParam", new Vector4(
                    p.matCapOffset, p.matCapSmoothScale, p.shadeApplyRatio, 0f));
                Shader.SetGlobalVector("_GlobalLightParameter", new Vector4(
                    p.giScale, p.additiveLightScale, p.additiveLightSpecularScale, 0f));

                if (p.eyeHighlightColor != null && p.eyeHighlightColor.Count >= 3)
                    Shader.SetGlobalVector("_EyeHighlightColor", new Vector4(p.eyeHighlightColor[0], p.eyeHighlightColor[1], p.eyeHighlightColor[2], 1f));
                else
                    Shader.SetGlobalVector("_EyeHighlightColor", new Vector4(1f, 1f, 1f, 1f));
            }
            else
            {
                Shader.SetGlobalVector("_MatCapLightColor", new Vector4(1f, 1f, 1f, 1f));
                Shader.SetGlobalVector("_ShadeMultiplyColor", new Vector4(1f, 1f, 1f, 1f));
                Shader.SetGlobalVector("_ShadeAdditiveColor", new Vector4(0f, 0f, 0f, 1f));
                Shader.SetGlobalFloat("_SkinSaturation", 1.0f);
                Shader.SetGlobalVector("_MatCapParam", new Vector4(0.3f, 1f, 1f, 0f));
                Shader.SetGlobalVector("_GlobalLightParameter", new Vector4(1f, 0f, 0f, 0f));
                Shader.SetGlobalVector("_EyeHighlightColor", new Vector4(1f, 1f, 1f, 1f));
            }
            actorLighting.ApplyFrame(frameIndex, ctx.ManagedActorMaterials);
        }

        static Color SourceColor(List<float> rgba, Color fallback)
        {
            return rgba?.Count == 4 ? new Color(rgba[0], rgba[1], rgba[2], rgba[3]) : fallback;
        }

        // ---- 加载 mod2_actor_post_4660.json 逐帧烘焙参数 ----
        void LoadActorPostParams()
        {
            var rimPath = Path.Combine(ctx.RootDir, "manifest", "task003-rim-volume.json");
            var rim = JsonUtility.FromJson<RimTrack>(File.ReadAllText(rimPath));
            if (rim == null || rim.frames == null || rim.frames.Length != 4660)
                throw new InvalidDataException("M2: source Rim track frame count differs");
            for (int i = 0; i < rim.frames.Length; i++)
                if (rim.frames[i] == null || rim.frames[i].frame != i)
                    throw new InvalidDataException("M2: source Rim clock differs at " + i);
            sourceRim = rim.frames;
            postByFrame.Clear();
            postDoc = null;
            var path = Path.Combine(ctx.DataDir, "mod2_actor_post_4660.json");
            if (!File.Exists(path))
            {
                Debug.LogWarning("[M2] mod2_actor_post_4660.json missing, fallback to dynamic light: " + path);
                return;
            }
            var text = File.ReadAllText(path);
            // 烘焙脚本 JSON 帧字段名为 "params"，C# 契约用 "pars"（params 是保留字）。
            // 精确替换顶层 "params" key 为 "pars"。
            text = text.Replace("\"params\":", "\"pars\":");
            postDoc = JsonUtility.FromJson<ActorPostJsonDoc>(text);
            if (postDoc == null || postDoc.frames == null)
            {
                Debug.LogWarning("[M2] mod2_actor_post_4660.json parse failed (frames null)");
                return;
            }
            foreach (var f in postDoc.frames)
            {
                if (f == null || f.pars == null) continue;
                postByFrame[f.frame] = f.pars;
            }
            Debug.Log("[M2] loaded mod2_actor_post_4660.json frames=" + postByFrame.Count);
        }

        public void WriteReport(LiveContext context, string reportDir)
        {
            // 断言 (由 SmokeEntry 汇总进 shader-report.json):
            //   magentaPx == 0 / pureWhitePx == 0 / 全部 m_eye 使用 Gakumas/EyeIris
            int eyeTotal = 0;
            int eyeOnIris = 0;
            int irisTotal = 0;
            foreach (var r in context.ActorRenderers)
            {
                if (r == null) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null) continue;
                    bool isIris = m.shader != null && m.shader == eyeShader;
                    if (isIris) irisTotal++;
                    // 材质名为 m_eye 的眼球子网格必须走 EyeIris
                    if (m.name == "m_eye")
                    {
                        eyeTotal++;
                        if (isIris) eyeOnIris++;
                    }
                }
            }
            bool allEyesUseIris = eyeTotal > 0 && eyeOnIris == eyeTotal;
            var payload = new Dictionary<string, object>
            {
                { "eyeIrisMaterialCount", irisTotal },
                { "mEyeTotal", eyeTotal },
                { "mEyeOnIris", eyeOnIris },
                { "allEyesUseEyeIris", allEyesUseIris },
                { "mainLightIntensity", mainLight != null ? mainLight.intensity : -1f },
            };
            foreach (var kv in payload) context.ModuleMetrics[kv.Key] = kv.Value;
            File.WriteAllText(Path.Combine(reportDir, "m2-material-report.json"),
                JsonUtility.ToJson(report, true));
        }

        public void Cleanup(LiveContext context)
        {
            headFrame=null;
            if(!LiveSongConfig.Enabled) actorLighting.Cleanup();
            if(LiveSongConfig.Enabled)
            {
                // 均为本模块运行时创建的实例。编辑器预览不能延迟到 PlayMode 销毁。
                UnityEngine.Rendering.CoreUtils.Destroy(reflCube);
                UnityEngine.Rendering.CoreUtils.Destroy(eyeCube);
                if(mainLight) UnityEngine.Rendering.CoreUtils.Destroy(mainLight.gameObject);
                reflCube=null; eyeCube=null; mainLight=null;
                foreach(var material in context.ManagedActorMaterials)
                    if(material) UnityEngine.Rendering.CoreUtils.Destroy(material);
                context.ManagedActorMaterials.Clear();
                return;
            }
            if (reflCube != null) UnityEngine.Object.Destroy(reflCube);
            if (eyeCube != null) UnityEngine.Object.Destroy(eyeCube);
            reflCube = null; eyeCube = null;
            if (mainLight != null) UnityEngine.Object.Destroy(mainLight.gameObject);
            mainLight = null;
        }

        // Atlas 引用为 bundle + CAB + PathID，PathID 保持原始字符串精度。
        static (string bundle, string cab, string pathId) MaterialKey(string bundle, string id)
        {
            int colon = id.IndexOf(':');
            if (colon <= 0 || colon == id.Length - 1)
                throw new InvalidDataException("M2: invalid Atlas ID " + id);
            return (bundle, id.Substring(0, colon), id.Substring(colon + 1));
        }

        StudioSurface.Table surfaces;
        void BindRenderer(Renderer renderer)
        {
            if(surfaces==null)surfaces=JsonUtility.FromJson<StudioSurface.Table>(File.ReadAllText(LiveSongConfig.Current.materialPath));
            var materials=renderer.sharedMaterials;
            var sources=atlas.materials.ToDictionary(m=>MaterialKey(m.bundle,m.id));
            var binding=atlas.detail.actorMicRendererSlots.Single(r=>r.slots.Length==materials.Length &&
                (r.bundle.StartsWith("mdl_prp_",StringComparison.Ordinal)==(renderer==ctx.MicRenderer)) &&
                r.slots.Select(k=>sources[MaterialKey(r.bundle,k)].name).SequenceEqual(materials.Select(m=>m?m.name:null)));
            for(int i=0;i<materials.Length;i++){
                var item=surfaces.items.Single(m=>m.bundle==binding.bundle&&m.id==binding.slots[i]);
                materials[i]=item.Make(materials[i],specShader,eyeShader);
                if(materials[i].shader==eyeShader)eyeIrisCount++;
                ctx.ManagedActorMaterials.Add(materials[i]);
            }
            renderer.sharedMaterials=materials;
        }
        // RGB9e5 已解码 RGBA float32 字节流重建 Cubemap。
        // 布局 face-major(6) × mip-major(每面 7 mip)，每 mip 尺寸 = w>>mip。
        static Cubemap BuildCube(string decodedFile, int width, int mips)
        {
            var bytes = File.ReadAllBytes(decodedFile);
            // 两个原 Cubemap 的 m_TextureSettings 均为三线性、Clamp、Aniso 1、MipBias 0。
            if (bytes.Length != 6 * Enumerable.Range(0, mips).Sum(m => (width >> m) * (width >> m)) * 16)
                throw new InvalidDataException("M2: cubemap payload length differs: " + decodedFile);
            var cube = new Cubemap(width, TextureFormat.RGBAFloat, true)
            {
                filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, anisoLevel = 1, mipMapBias = 0f
            };
            int off = 0;
            for (int f = 0; f < 6; f++)
            {
                for (int m = 0; m < mips; m++)
                {
                    int s = width >> m;
                    int n = s * s;
                    var facePixels = new Color[n];
                    for (int i = 0; i < n; i++)
                    {
                        int b = off + i * 16;
                        facePixels[i] = new Color(
                            BitConverter.ToSingle(bytes, b),
                            BitConverter.ToSingle(bytes, b + 4),
                            BitConverter.ToSingle(bytes, b + 8),
                            BitConverter.ToSingle(bytes, b + 12));
                    }
                    cube.SetPixelData(facePixels, m, (CubemapFace)f);
                    off += n * 16;
                }
            }
            cube.Apply(false, false);
            return cube;
        }
    }
}
#endif
