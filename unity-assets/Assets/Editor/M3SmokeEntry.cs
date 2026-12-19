using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.Replay;
using TrueLive.All001;

// =============================================================================
// M3 冒烟渲染入口 (batchmode: -executeMethod M3SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 按顺序装配 M1(Rig+Camera) → M3(Microphone) → M2(Material)，渲染权威时刻：
//   frame 252 (8.4s)   → mid-8.4s.png (中景 1280×544) + closeup-8.4s.png (麦克风特写)
//   frame 780 (26.0s)  → full-26.0s.png (全景 1280×544)
// 输出 D:\uma\render-out\m3-mic\ 并写 m3-report.json 断言。
//
// 验收门槛: 8.4s 麦克风清晰可见、位于双手胸前握持位置(无飞麦/穿手腕)、
//           magentaPx==0、NaN==0。
// =============================================================================
public static class M3SmokeEntry
{
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }
    [Serializable] class M3Report
    {
        public bool magentaPxZero;
        public int micPoseNaN;
        public bool micRendererBound;
        public bool micNodeBound;
        public float distLeftFrame252, distRightFrame252;
        public float distLeftFrame780, distRightFrame780;
        public bool frame252BothUnder018, frame780BothUnder018;
        public PixelStats midPixels, closeupPixels, fullPixels;
        public List<string> logs = new List<string>();
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static LiveContext ctx;
    static M1_RigCameraSyncModule m1;
    static M3_MicrophoneModule m3;
    static M2_ActorMaterialModule m2;
    static Camera closeupCam;
    static readonly M3Report report = new M3Report();
    static bool runStarted;

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m3-mic";
            Directory.CreateDirectory(OutDir);
            Debug.Log("[M3] out=" + OutDir);

            // ---- URP 管线 (Gakumas spec shader 依赖 URP; 无管线则退回粉/白) ----
            var rendererData = UnityEngine.Object.Instantiate(
                AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
            var rp = UniversalRenderPipelineAsset.Create(rendererData);
            var so = new SerializedObject(rp);
            so.FindProperty("m_MainLightShadowsSupported").boolValue = true;
            so.FindProperty("m_MainLightShadowmapResolution").intValue = 2048;
            so.FindProperty("m_ShadowDistance").floatValue = 25f;
            so.ApplyModifiedPropertiesWithoutUndo();
            QualitySettings.shadowDistance = 25f;
            GraphicsSettings.defaultRenderPipeline = rp;
            QualitySettings.renderPipeline = rp;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.35f, 0.38f, 0.5f);
            Debug.Log("[M3] URP pipeline created");

            // ---- 全局 Volume: ACES 软滚降 (根治纯白过曝) ----
            var volGo = new GameObject("M3 Volume");
            volGo.transform.SetParent(null, false);
            var volume = volGo.AddComponent<Volume>();
            volume.isGlobal = true;
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = profile.Add<Tonemapping>();
            tm.mode.Override(TonemappingMode.ACES);
            var ca = profile.Add<ColorAdjustments>();
            ca.postExposure.Override(0f);
            ca.contrast.Override(0f);
            ca.saturation.Override(0f);
            ca.colorFilter.Override(Color.white);
            var smh = profile.Add<ShadowsMidtonesHighlights>();
            smh.shadows.Override(new Vector4(1f, 1f, 1f, 0f));
            smh.midtones.Override(new Vector4(1f, 1f, 1f, 0f));
            smh.highlights.Override(new Vector4(1f, 1f, 1f, 0f));
            volume.sharedProfile = profile;
            Debug.Log("[M3] ACES volume created");

            // ---- actor-shader bundle (与 M2SmokeEntry 一致, 满足加载要求) ----
            var ashPath = Path.Combine(Root, "bundles", "actor-shader.unity3d");
            if (!File.Exists(ashPath)) throw new IOException("missing actor-shader bundle");
            var actorShaderBundle = AssetBundle.LoadFromFile(ashPath);
            if (actorShaderBundle == null) throw new IOException("actor-shader LoadFromFile failed");
            Debug.Log("[M3] actor-shader assets=" + string.Join(",", actorShaderBundle.GetAllAssetNames()));

            // ---- LiveContext ----
            ctx = new LiveContext
            {
                RootDir = Root,
                DataDir = Path.Combine(Root, "data"),
                OutDir = OutDir,
                RenderWidth = 1280,
                RenderHeight = 544,
                Fps = 30.0,
                TotalFrames = 4660,
                Bundles = new Dictionary<string, AssetBundle>(),
                ManagedActorMaterials = new List<Material>(),
                ModuleMetrics = new Dictionary<string, object>()
            };

            // ---- 按顺序装配 M1 → M3 → M2 ----
            m1 = new M1_RigCameraSyncModule();
            m1.Initialize(ctx);                 // Rig + Actor + 主相机
            Debug.Log("[M3] M1 initialized");

            m3 = new M3_MicrophoneModule();
            m3.Initialize(ctx);                 // 麦克风实体 + mic_pose 读取
            Debug.Log("[M3] M3 initialized");

            m2 = new M2_ActorMaterialModule();
            m2.Initialize(ctx);                 // 材质切换 (含麦克风材质)
            Debug.Log("[M3] M2 initialized");

            report.micRendererBound = ctx.MicRenderer != null;
            report.micNodeBound = ctx.MicNode != null;
            report.micPoseNaN = ctx.ModuleMetrics.ContainsKey("M3.micNaN") ? (int)ctx.ModuleMetrics["M3.micNaN"] : -1;

            // ---- 主相机: 手动渲染控制 (关闭自动渲染, 与 M2SmokeEntry 一致) ----
            var mainCam = ctx.MainCamera;
            mainCam.enabled = false;
            mainCam.targetTexture = new RenderTexture(ctx.RenderWidth, ctx.RenderHeight, 24);
            mainCam.targetTexture.Create();

            // ---- closeup 相机 (聚焦麦克风网罩端) ----
            var closeupObj = new GameObject("M3 Closeup");
            closeupCam = closeupObj.AddComponent<Camera>();
            closeupCam.enabled = false;
            closeupCam.clearFlags = CameraClearFlags.SolidColor;
            closeupCam.backgroundColor = new Color(0.10f, 0.10f, 0.14f);
            closeupCam.usePhysicalProperties = true;
            closeupCam.sensorSize = new Vector2(36, 24);
            closeupCam.gateFit = Camera.GateFitMode.Vertical;
            closeupCam.aspect = 1f;
            closeupCam.focalLength = 85f;
            closeupCam.nearClipPlane = 0.02f;
            closeupCam.farClipPlane = 50f;
            var crt = new RenderTexture(512, 512, 24);
            crt.Create();
            closeupCam.targetTexture = crt;
            var closeupData = closeupCam.GetUniversalAdditionalCameraData();
            closeupData.renderPostProcessing = true;
            closeupData.renderShadows = true;

            // ---- 渲染 frame 252 (8.4s): 中景 + 麦克风特写 ----
            RenderActorFrame(252, "mid-8.4s.png", "closeup-8.4s.png", out PixelStats midStats, out PixelStats closeStats);
            report.midPixels = midStats;
            report.closeupPixels = closeStats;
            report.distLeftFrame252 = GetMetricFloat("M3.distLeft");
            report.distRightFrame252 = GetMetricFloat("M3.distRight");
            report.frame252BothUnder018 = report.distLeftFrame252 < 0.18f && report.distRightFrame252 < 0.18f;
            report.logs.Add("frame252 distLeft=" + report.distLeftFrame252 + " distRight=" + report.distRightFrame252
                + " both<0.18=" + report.frame252BothUnder018);

            // ---- 渲染 frame 780 (26.0s): 全景 ----
            RenderActorFrame(780, "full-26.0s.png", null, out PixelStats fullStats, out _);
            report.fullPixels = fullStats;
            report.distLeftFrame780 = GetMetricFloat("M3.distLeft");
            report.distRightFrame780 = GetMetricFloat("M3.distRight");
            report.frame780BothUnder018 = report.distLeftFrame780 < 0.18f && report.distRightFrame780 < 0.18f;
            report.logs.Add("frame780 distLeft=" + report.distLeftFrame780 + " distRight=" + report.distRightFrame780
                + " both<0.18=" + report.frame780BothUnder018);

            // ---- 模块报告 ----
            m3.WriteReport(ctx, OutDir);
            m2.WriteReport(ctx, OutDir);
            m1.WriteReport(ctx, OutDir);

            // ---- 断言 ----
            report.magentaPxZero = midStats.magentaPx == 0 && closeStats.magentaPx == 0 && fullStats.magentaPx == 0;
            report.logs.Add("magenta mid=" + midStats.magentaPx + " closeup=" + closeStats.magentaPx + " full=" + fullStats.magentaPx);
            report.logs.Add("micPoseNaN=" + report.micPoseNaN);

            File.WriteAllText(Path.Combine(OutDir, "m3-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"),
                "M3 smoke done\nmagentaPxZero=" + report.magentaPxZero
                + "\nmicPoseNaN=" + report.micPoseNaN
                + "\nframe252BothUnder018=" + report.frame252BothUnder018
                + "\nframe780BothUnder018=" + report.frame780BothUnder018);
            Debug.Log("[M3] DONE magentaZero=" + report.magentaPxZero + " nan=" + report.micPoseNaN
                + " f252=" + report.frame252BothUnder018 + " f780=" + report.frame780BothUnder018);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M3] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    static float GetMetricFloat(string key)
    {
        if (ctx != null && ctx.ModuleMetrics != null && ctx.ModuleMetrics.TryGetValue(key, out var v))
        {
            if (v is float f) return f;
        }
        return float.NaN;
    }

    static void RenderActorFrame(int frameIndex, string fullName, string closeupName, out PixelStats fullStats, out PixelStats closeStats)
    {
        double tt = frameIndex / 30.0;

        // M1 驱动相机 + rig
        m1.EvaluateFrame(ctx, frameIndex, tt);
        // M3 驱动麦克风 TRS + 距离
        m3.EvaluateFrame(ctx, frameIndex, tt);
        // M2 回填 _CameraPos
        m2.EvaluateFrame(ctx, frameIndex, tt);

        // 主相机渲染
        RenderAndSave(ctx.MainCamera, fullName, out fullStats);

        // closeup 相机: 定位到麦克风网罩端
        closeStats = null;
        if (closeupName != null && ctx.MicNode != null)
        {
            Vector3 micPos = ctx.MicNode.position;
            Vector3 up = ctx.MicNode.rotation * Vector3.up;
            Vector3 capTop = micPos + up * 0.0900801f;
            Vector3 camDir = (ctx.MainCamera.transform.position - capTop).normalized;
            closeupCam.transform.position = capTop + camDir * 0.40f;
            closeupCam.transform.LookAt(capTop);
            Shader.SetGlobalVector("_CameraPos", closeupCam.transform.position);
            RenderAndSave(closeupCam, closeupName, out closeStats);
        }
        Debug.Log("[M3] rendered frame " + frameIndex + " (" + tt + "s)");
    }

    static void RenderAndSave(Camera c, string name, out PixelStats stats)
    {
        c.enabled = true;
        c.Render();
        c.enabled = false;
        var path = Path.Combine(OutDir, name);
        var rt = c.targetTexture;
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();
        File.WriteAllBytes(path, tex.EncodeToPNG());
        stats = ComputeStats(tex);
        UnityEngine.Object.Destroy(tex);
        RenderTexture.active = null;
    }

    static PixelStats ComputeStats(Texture2D tex)
    {
        var ps = new PixelStats { totalPx = tex.width * tex.height };
        var px = tex.GetPixels32();
        float[] sums = new float[3];
        float[] mx = new float[] { -1, -1, -1 };
        foreach (var c in px)
        {
            sums[0] += c.r / 255f; sums[1] += c.g / 255f; sums[2] += c.b / 255f;
            mx[0] = Mathf.Max(mx[0], c.r / 255f); mx[1] = Mathf.Max(mx[1], c.g / 255f); mx[2] = Mathf.Max(mx[2], c.b / 255f);
            if (c.r > 200 && c.b > 200 && c.g < 40) ps.magentaPx++;
            if (c.r < 8 && c.g < 8 && c.b < 8) ps.blackPx++;
            if (c.r > 250 && c.g > 250 && c.b > 250) ps.pureWhitePx++;
            if (c.r + c.g + c.b > 0) ps.nonzeroPx++;
        }
        ps.meanRGB = new float[] { sums[0] / ps.totalPx, sums[1] / ps.totalPx, sums[2] / ps.totalPx };
        ps.maxRGB = mx;
        return ps;
    }
}
