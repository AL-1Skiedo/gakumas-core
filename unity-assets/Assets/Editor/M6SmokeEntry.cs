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
// M6 冒烟渲染入口 (batchmode: -executeMethod M6SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 装配 ILiveModule 链  M1 (Rig+Camera) → M2 (Material) → M5 (Stage+Lights)
//                      → M6 (Backdrop+Volume)，
// 编辑态直接执行（兼容 -quit），渲染 4 个关键帧（f15=0.5s / f252=8.4s /
// f555=18.5s / f780=26.0s），输出 D:\uma\render-out\m6-volume\：
//   m6-volume-grid.png  f015-0.5s.png  f252-8.4s.png  f555-18.5s.png  f780-26.0s.png
//   m6-report.json
//
// 严格隔离：不改 M1/M2/M5/Shader/ILiveModule；不写 C 盘；不删除文件。
// 说明：本入口不再调用 M5 冒烟里的 SetupVolume（避免与 M6 自建 Volume 叠加），
//       后处理 Volume 由 M6_StageBackdropVolumeModule 创建/接管。
// =============================================================================
public static class M6SmokeEntry
{
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }

    [Serializable] class M6Report
    {
        public string module;
        public int backdropRenderers;
        public int emissionEnabled;
        public int skippedPanel;
        public int volumeFrames;
        public bool ledDotGrid;
        public List<string> framesDetail = new List<string>();
        public List<string> logs = new List<string>();
        public bool magentaZero;
        public bool pureWhiteControlled;
        public bool backdropEmissive;
        public bool volumeDriven;
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static LiveContext ctx;
    static M1_RigCameraSyncModule m1;
    static M2_ActorMaterialModule m2;
    static M5_StageLightsModule m5;
    static M6_StageBackdropVolumeModule m6;
    static RenderTexture rt;
    static readonly M6Report report = new M6Report();
    static bool runStarted;

    static readonly int[] FRAMES = { 15, 252, 555, 780 };

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m6-volume";
            Directory.CreateDirectory(OutDir);
            report.module = "M6_StageBackdropVolumeModule";
            Debug.Log("[M6] out=" + OutDir);

            SetupPipeline();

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

            // ---- M1：Rig + Camera + Actor ----
            m1 = new M1_RigCameraSyncModule();
            m1.Initialize(ctx);
            if (ctx.Rig == null) throw new InvalidOperationException("M1 failed to assemble Rig");
            if (ctx.MainCamera == null) throw new InvalidOperationException("M1 failed to create camera");

            var cam = ctx.MainCamera;
            cam.aspect = 1280f / 544f;
            var camData = cam.GetUniversalAdditionalCameraData();
            camData.renderPostProcessing = true;
            camData.renderShadows = true;
            rt = cam.targetTexture;

            // ---- M2：演员材质 ----
            m2 = new M2_ActorMaterialModule();
            m2.Initialize(ctx);

            // ---- M5：舞台 + 灯光（不设 Volume） ----
            m5 = new M5_StageLightsModule();
            m5.Initialize(ctx);

            // ---- M6：背景自发光 + URP Volume（接管/创建全局 Volume） ----
            m6 = new M6_StageBackdropVolumeModule();
            m6.Initialize(ctx);
            report.backdropRenderers = ctx.ModuleMetrics.ContainsKey("M6.backdropRenderers") ? (int)ctx.ModuleMetrics["M6.backdropRenderers"] : -1;
            report.emissionEnabled = ctx.ModuleMetrics.ContainsKey("M6.emissionEnabled") ? (int)ctx.ModuleMetrics["M6.emissionEnabled"] : -1;
            report.skippedPanel = ctx.ModuleMetrics.ContainsKey("M6.skippedPanel") ? (int)ctx.ModuleMetrics["M6.skippedPanel"] : -1;
            report.volumeFrames = ctx.ModuleMetrics.ContainsKey("M6.volumeFrames") ? (int)ctx.ModuleMetrics["M6.volumeFrames"] : -1;
            report.ledDotGrid = ctx.ModuleMetrics.ContainsKey("M6.ledDotGrid") && (bool)ctx.ModuleMetrics["M6.ledDotGrid"];

            Debug.Log("[M6] modules assembled. backdropRenderers=" + report.backdropRenderers
                + " emissionEnabled=" + report.emissionEnabled
                + " volumeFrames=" + report.volumeFrames
                + " ledDotGrid=" + report.ledDotGrid);

            // ---- 渲染 4 帧 ----
            var gridTextures = new List<Texture2D>();
            var gridLabels = new List<string>();
            int magentaTotal = 0, whiteTotal = 0, blackTotal = 0;

            foreach (var f in FRAMES)
            {
                double tt = f / 30.0;
                RenderFrame(f, tt, out var tex, out var stats);
                string name = "f" + f.ToString("D3") + "-" + tt.ToString("0.0") + "s.png";
                File.WriteAllBytes(Path.Combine(OutDir, name), tex.EncodeToPNG());
                gridTextures.Add(tex);
                gridLabels.Add(name);

                magentaTotal += stats.magentaPx;
                whiteTotal += stats.pureWhitePx;
                blackTotal += stats.blackPx;
                report.framesDetail.Add(f + " (" + tt.ToString("0.00") + "s) magenta=" + stats.magentaPx
                    + " white=" + stats.pureWhitePx
                    + " black=" + stats.blackPx
                    + " meanRGB=" + stats.meanRGB[0].ToString("0.000") + "," + stats.meanRGB[1].ToString("0.000") + "," + stats.meanRGB[2].ToString("0.000")
                    + " maxRGB=" + stats.maxRGB[0].ToString("0.000") + "," + stats.maxRGB[1].ToString("0.000") + "," + stats.maxRGB[2].ToString("0.000")
                    + " stageAvg=" + ctx.StageAvgLightColor.ToString("F3"));

                Debug.Log("[M6] frame " + f + " magenta=" + stats.magentaPx + " white=" + stats.pureWhitePx
                    + " black=" + stats.blackPx
                    + " meanRGB=" + stats.meanRGB[0].ToString("0.000") + "," + stats.meanRGB[1].ToString("0.000") + "," + stats.meanRGB[2].ToString("0.000"));
            }

            // ---- 拼图 ----
            SaveGrid(gridTextures, gridLabels, "m6-volume-grid.png");
            foreach (var t in gridTextures) if (t != null) UnityEngine.Object.Destroy(t);

            // ---- 断言 ----
            report.magentaZero = magentaTotal == 0;
            report.pureWhiteControlled = whiteTotal < 4 * (int)(0.004f * 1280 * 544);
            report.backdropEmissive = report.emissionEnabled > 0 || report.ledDotGrid;
            report.volumeDriven = report.volumeFrames == 4660;

            m6.WriteReport(ctx, OutDir);
            m5.WriteReport(ctx, OutDir);
            m2.WriteReport(ctx, OutDir);
            m1.WriteReport(ctx, OutDir);

            File.WriteAllText(Path.Combine(OutDir, "m6-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"),
                "M6 smoke done\nbackdropRenderers=" + report.backdropRenderers
                + "\nemissionEnabled=" + report.emissionEnabled
                + "\nvolumeFrames=" + report.volumeFrames
                + "\nledDotGrid=" + report.ledDotGrid
                + "\nmagentaZero=" + report.magentaZero
                + "\npureWhiteControlled=" + report.pureWhiteControlled
                + "\nbackdropEmissive=" + report.backdropEmissive
                + "\nvolumeDriven=" + report.volumeDriven);

            Debug.Log("[M6] DONE magentaZero=" + report.magentaZero
                + " whiteControlled=" + report.pureWhiteControlled
                + " backdropEmissive=" + report.backdropEmissive
                + " volumeDriven=" + report.volumeDriven);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M6] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    static void RenderFrame(int frameIndex, double tt, out Texture2D tex, out PixelStats stats)
    {
        m1.EvaluateFrame(ctx, frameIndex, tt);
        m2.EvaluateFrame(ctx, frameIndex, tt);
        m5.EvaluateFrame(ctx, frameIndex, tt);
        m6.EvaluateFrame(ctx, frameIndex, tt);
        Shader.SetGlobalVector("_CameraPos", ctx.MainCamera.transform.position);

        var c = ctx.MainCamera;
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
            grid.SetPixels32(cx * w, cy * h, w, h, texs[i].GetPixels32());
        }
        grid.Apply();
        File.WriteAllBytes(Path.Combine(OutDir, name), grid.EncodeToPNG());
        UnityEngine.Object.Destroy(grid);
    }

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
        RenderSettings.ambientLight = new Color(0.30f, 0.32f, 0.44f);
    }
}
