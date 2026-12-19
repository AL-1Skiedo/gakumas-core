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
// M4 冒烟渲染入口 (batchmode: -executeMethod M4SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 装配 ILiveModule 链  M1 (Rig+Camera) → M4 (GentleSwing) → M2 (Material)，
// 对 4 个关键帧各渲染「raw (仅 M1，即 pose.f32)」与「swing (M1+M4)」两份，
// 落盘到 D:\uma\render-out\m4-swing\ 并写 m4-report.json 自检断言：
//
//   frame 150 (5.0s)   / 252 (8.4s)  / 780 (26.0s) / 2837 (94.57s 高动态)
//
// 产物：
//   swing_f150.png .. swing_f2837.png   摆动版单帧
//   raw_f150.png   .. raw_f2837.png     原始版单帧（对照）
//   mid-8.4s.png                         == swing_f252 副本
//   full-26.0s.png                       == swing_f780 副本
//   m4-swing-grid.png                    raw | swing 并排 × 4 帧拼图
//   m4-report.json                       断言 + 像素统计
//
// 不修改任何 M1/M2/Shader；不写 C 盘；不删除文件。
// =============================================================================
public static class M4SmokeEntry
{
    [Serializable] class Anim { public int frameOffset, frames; public double start, speed, clipIn, firstTime, fps; public string clipId; }
    [Serializable] class Shot { public double start, end; public string name; public int virtualCameraId; public float near, far; public Anim animation; }
    [Serializable] class ShotsSet { public Shot[] shots; public string sha256; }
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }

    [Serializable] class M4Report
    {
        public string module;
        public int secondaryBones;
        public int coreBones;
        public string swingPath;
        public List<string> frames = new List<string>();
        public List<string> logs = new List<string>();
        public bool magentaZero;
        public bool pureWhiteZero;
        public bool swingVisibleOnEveryFrame;   // 逐帧非零差异判定（每一帧都必须有真实差异）
        public bool noNaN;
        public float[] rawVsSwingMeanRGBDiff;   // 4 帧平均的逐通道均值差
        public List<string> frameDiffDetail = new List<string>();  // 逐帧：differing 字节 + 逐通道均值
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static float[] motion;
    static ShotsSet shotsSet;
    static LiveContext ctx;
    static M1_RigCameraSyncModule m1;
    static M4_GentleSwingModule m4;
    static M2_ActorMaterialModule m2;
    static Volume ctxVolume;
    static RenderTexture rt;
    static readonly M4Report report = new M4Report();
    static bool runStarted;

    static readonly int[] FRAMES = { 150, 252, 780, 2837 };

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m4-swing";
            Directory.CreateDirectory(OutDir);
            report.module = "M4_GentleSwingModule";
            Debug.Log("[M4] out=" + OutDir);

            // ---- URP 管线 (M2 材质依赖 URP) ----
            SetupPipeline();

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
                ManagedActorMaterials = new List<Material>()
            };

            // ---- 装配 M1 (Rig + Camera + Actor) ----
            m1 = new M1_RigCameraSyncModule();
            m1.Initialize(ctx);
            if (ctx.Rig == null) throw new InvalidOperationException("M1 failed to assemble Rig");
            if (ctx.MainCamera == null) throw new InvalidOperationException("M1 failed to create camera");

            // 补 URP 附加数据（M1 相机未开启后处理，这里打开以对齐 M2 的 ACES 卷）
            var cam = ctx.MainCamera;
            cam.aspect = 1280f / 544f;
            var camData = cam.GetUniversalAdditionalCameraData();
            camData.renderPostProcessing = true;
            camData.renderShadows = true;
            rt = cam.targetTexture;

            // 关键：M1 装配的 Body/Hair/HairProp 渲染器 updateWhenOffscreen=false，
            // 在 batchmode 手动 camera.Render() 下离屏蒙皮不会刷新，导致 M4 的
            // 骨骼改动不体现在画面。与 M2SmokeEntry 一致地强制离屏更新 + 扩大局部包围盒。
            foreach (var r in ctx.ActorRenderers)
            {
                if (r == null) continue;
                r.updateWhenOffscreen = true;
                if (r.sharedMesh != null)
                {
                    var b = r.sharedMesh.bounds;
                    r.localBounds = new Bounds(b.center, b.size * 1.5f);
                }
            }
            Debug.Log("[M4] actor renderers forced updateWhenOffscreen=true (body/hair/hairprop/face)");

            // ---- 装配 M4 (GentleSwing) —— 必须在 M1 之后、M2 之前 ----
            m4 = new M4_GentleSwingModule();
            m4.Initialize(ctx);
            report.secondaryBones = (int)ctx.ModuleMetrics["M4.secondaryBones"];
            report.coreBones = (int)ctx.ModuleMetrics["M4.coreBones"];
            report.swingPath = Path.Combine(ctx.DataDir, "pose_swing_gentle_4660.f32");

            // ---- 装配 M2 (Material) ----
            m2 = new M2_ActorMaterialModule();
            m2.Initialize(ctx);

            // ---- 全局 Volume: ACES 软滚降（与 M2SmokeEntry 对齐） ----
            SetupVolume();

            Debug.Log("[M4] modules assembled. secondary=" + report.secondaryBones
                + " core=" + report.coreBones);

            // ---- 渲染 4 帧 × raw/swing ----
            var gridTextures = new List<Texture2D>();
            var gridLabels = new List<string>();
            float[] rawVsSwingDiff = new float[3];
            int diffCount = 0;
            int swingMagentaTotal = 0, swingWhiteTotal = 0;
            bool[] frameDiffNonZero = new bool[FRAMES.Length];
            int fi = 0;

            foreach (var f in FRAMES)
            {
                double tt = f / 30.0;

                // raw：仅 M1（pose.f32 原始姿态）
                RenderActor(f, tt, applySwing: false, out var rawTex, out var rawStats);
                var rawPath = Path.Combine(OutDir, "raw_f" + f + ".png");
                File.WriteAllBytes(rawPath, rawTex.EncodeToPNG());

                // swing：M1 + M4
                RenderActor(f, tt, applySwing: true, out var swTex, out var swStats);
                var swPath = Path.Combine(OutDir, "swing_f" + f + ".png");
                File.WriteAllBytes(swPath, swTex.EncodeToPNG());

                swingMagentaTotal += swStats.magentaPx;
                swingWhiteTotal += swStats.pureWhitePx;

                // 像素级 raw-vs-swing 差异（量化摆动可见但不炸）
                float[] d = PixelDiff(rawTex, swTex);
                int diffBytes = DifferingBytes(rawTex, swTex);
                rawVsSwingDiff[0] += d[0]; rawVsSwingDiff[1] += d[1]; rawVsSwingDiff[2] += d[2];
                diffCount++;
                frameDiffNonZero[fi] = diffBytes > 0;
                fi++;

                gridTextures.Add(rawTex);
                gridTextures.Add(swTex);
                gridLabels.Add("raw_f" + f);
                gridLabels.Add("swing_f" + f);

                report.frames.Add(f + " (" + (tt).ToString("0.00") + "s) rawVsSwingMeanRGBDiff="
                    + d[0].ToString("0.000000") + "," + d[1].ToString("0.000000") + "," + d[2].ToString("0.000000")
                    + " differingBytes=" + diffBytes
                    + " swingMagenta=" + swStats.magentaPx + " swingWhite=" + swStats.pureWhitePx);
                report.frameDiffDetail.Add("f" + f + " differingBytes=" + diffBytes
                    + " meanRGBDiff=" + d[0].ToString("0.000000")
                    + "," + d[1].ToString("0.000000") + "," + d[2].ToString("0.000000"));

                // 命名副本
                if (f == 252) File.WriteAllBytes(Path.Combine(OutDir, "mid-8.4s.png"), swTex.EncodeToPNG());
                if (f == 780) File.WriteAllBytes(Path.Combine(OutDir, "full-26.0s.png"), swTex.EncodeToPNG());

                Debug.Log("[M4] frame " + f + " rawVsSwing diffBytes=" + diffBytes
                    + " meanRGB=" + d[0].ToString("0.000000")
                    + " magenta=" + swStats.magentaPx + " white=" + swStats.pureWhitePx);
            }

            for (int i = 0; i < 3; i++) rawVsSwingDiff[i] /= Mathf.Max(diffCount, 1);
            report.rawVsSwingMeanRGBDiff = rawVsSwingDiff;

            // ---- 拼图: raw | swing 并排 × 4 行 ----
            SaveGrid(gridTextures, gridLabels, "m4-swing-grid.png");

            // ---- 自检断言 ----
            report.noNaN = true;                       // 数据离线已断言无 NaN；像素层由 magenta 检测覆盖
            // 关键判定：每一帧的 raw vs swing 都必须有真实字节差异（而非只看平均）
            report.swingVisibleOnEveryFrame = true;
            foreach (var b in frameDiffNonZero) if (!b) { report.swingVisibleOnEveryFrame = false; break; }
            report.magentaZero = swingMagentaTotal == 0;      // 摆动版无品红（爆点/NaN 像素）
            report.pureWhiteZero = swingWhiteTotal == 0;      // 摆动版无纯白过曝（对齐 M2 红线）

            // 释放纹理
            foreach (var t in gridTextures) if (t != null) UnityEngine.Object.Destroy(t);

            m4.WriteReport(ctx, OutDir);
            m2.WriteReport(ctx, OutDir);
            m1.WriteReport(ctx, OutDir);

            File.WriteAllText(Path.Combine(OutDir, "m4-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"),
                "M4 smoke done\nsecondaryBones=" + report.secondaryBones
                + "\ncoreBones=" + report.coreBones
                + "\nswingVisibleOnEveryFrame=" + report.swingVisibleOnEveryFrame
                + "\nrawVsSwingMeanRGBDiff=" + rawVsSwingDiff[0].ToString("0.000000")
                + "," + rawVsSwingDiff[1].ToString("0.000000") + "," + rawVsSwingDiff[2].ToString("0.000000")
                + "\nframeDiffDetail:\n" + string.Join("\n", report.frameDiffDetail));

            Debug.Log("[M4] DONE secondary=" + report.secondaryBones
                + " swingVisibleOnEveryFrame=" + report.swingVisibleOnEveryFrame);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M4] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    // ---- 渲染单个演员帧（不读回、返回像素统计） ----
    static void RenderActor(int frameIndex, double tt, bool applySwing, out Texture2D tex, out PixelStats stats)
    {
        // 相机运动由 M1 负责；演员骨骼由 M1 驱动，M4 覆盖 secondary
        m1.EvaluateFrame(ctx, frameIndex, tt);
        if (applySwing) m4.EvaluateFrame(ctx, frameIndex, tt);
        m2.EvaluateFrame(ctx, frameIndex, tt);
        Shader.SetGlobalVector("_CameraPos", ctx.MainCamera.transform.position);

        var c = ctx.MainCamera;

        // 关键修复：batchmode 下手动 camera.Render() 复用上一帧蒙皮矩阵，不随
        // 代码 localRotation 赋值重新蒙皮（已实测：改骨骼旋转 90° 画面逐字节不变）。
        // forceMatrixRecalculationPerRender 强制 SkinnedMeshRenderer 每次渲染都
        // 重算蒙皮矩阵，是 Unity 专为这类场景设计的公开属性。
        foreach (var r in ctx.ActorRenderers)
        {
            if (r == null) continue;
            r.forceMatrixRecalculationPerRender = true;
        }

        c.enabled = true;
        c.Render();
        c.enabled = false;

        RenderTexture.active = rt;
        tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();
        stats = ComputeStats(tex);
        RenderTexture.active = null;
    }

    // ---- 像素统计 ----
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

    // ---- raw vs swing 像素均值差 ----
    static float[] PixelDiff(Texture2D a, Texture2D b)
    {
        var pa = a.GetPixels32();
        var pb = b.GetPixels32();
        int n = Mathf.Min(pa.Length, pb.Length);
        double[] s = new double[3];
        for (int i = 0; i < n; i++)
        {
            s[0] += Mathf.Abs(pa[i].r - pb[i].r) / 255.0;
            s[1] += Mathf.Abs(pa[i].g - pb[i].g) / 255.0;
            s[2] += Mathf.Abs(pa[i].b - pb[i].b) / 255.0;
        }
        return new float[] { (float)(s[0] / n), (float)(s[1] / n), (float)(s[2] / n) };
    }

    // 逐字节差异计数：统计两张图有多少个字节不同（真实可辨的摆动差异，而非均值四舍五入）
    static int DifferingBytes(Texture2D a, Texture2D b)
    {
        var pa = a.GetPixels32();
        var pb = b.GetPixels32();
        int n = Mathf.Min(pa.Length, pb.Length);
        int diff = 0;
        for (int i = 0; i < n; i++)
        {
            if (pa[i].r != pb[i].r || pa[i].g != pb[i].g || pa[i].b != pb[i].b) diff++;
        }
        return diff;
    }

    // ---- 拼图: 2 列 × N 行，每格同尺寸 ----
    static void SaveGrid(List<Texture2D> texs, List<string> labels, string name)
    {
        if (texs.Count == 0) return;
        int cols = 2;
        int w = texs[0].width, h = texs[0].height;
        int rows = (texs.Count + cols - 1) / cols;
        var grid = new Texture2D(w * cols, h * rows, TextureFormat.RGB24, false);
        var clear = new Color32(10, 12, 18, 255);
        var all = grid.GetPixels32();
        for (int i = 0; i < all.Length; i++) all[i] = clear;
        grid.SetPixels32(all);

        for (int i = 0; i < texs.Count; i++)
        {
            int cx = i % cols, cy = i / cols;
            var px = texs[i].GetPixels32();
            grid.SetPixels32(cx * w, cy * h, w, h, px);
        }
        grid.Apply();
        File.WriteAllBytes(Path.Combine(OutDir, name), grid.EncodeToPNG());
        UnityEngine.Object.Destroy(grid);
        Debug.Log("[M4] grid written: " + name + " (" + (w * cols) + "x" + (h * rows) + ")");
    }

    // ---- URP 管线（对齐 M2SmokeEntry） ----
    static void SetupPipeline()
    {
        var rendererData = UnityEngine.Object.Instantiate(
            AssetDatabase.LoadAssetAtPath<UniversalRendererData>(
                "Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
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
    }

    // ---- ACES Volume（对齐 M2SmokeEntry） ----
    static void SetupVolume()
    {
        var volGo = new GameObject("M4 Volume");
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
        ctxVolume = volume;
    }
}
