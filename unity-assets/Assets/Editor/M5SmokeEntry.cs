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
// M5 冒烟渲染入口 (batchmode: -executeMethod M5SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 装配 ILiveModule 链  M1 (Rig+Camera) → M2 (Material) → M5 (Stage+Lights)，
// 编辑态直接执行（M5 实例化 fbx prefab，不进入 play mode，兼容 -quit），
// 渲染 4 个关键帧（f15=0.5s / f252=8.4s / f555=18.5s / f780=26.0s），
// 输出 D:\uma\render-out\m5-lights\：
//   f015-0.5s.png  f252-8.4s.png  f555-18.5s.png  f780-26.0s.png
//   m5-lights-grid.png  m5-report.json
//
// 严格隔离：不改 M1/M2/Shader/ILiveModule；不写 C 盘；不删除文件。
// =============================================================================
public static class M5SmokeEntry
{
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }

    [Serializable] class M5Report
    {
        public string module;
        public int prefabs;
        public int placed;
        public int skippedPrefabs;
        public int stageRenderers;
        public int replacedMaterials;
        public int lightGroups;
        public int fixtures;
        public int frames;
        public List<string> framesDetail = new List<string>();
        public List<string> logs = new List<string>();
        public bool magentaZero;
        public bool pureWhiteControlled;
        public bool stageGeometryLoaded;
        public bool lightsDriven;
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static LiveContext ctx;
    static M1_RigCameraSyncModule m1;
    static M2_ActorMaterialModule m2;
    static M5_StageLightsModule m5;
    static RenderTexture rt;
    static readonly M5Report report = new M5Report();
    static bool runStarted;

    static readonly int[] FRAMES = { 15, 252, 555, 780 };

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m5-lights";
            Directory.CreateDirectory(OutDir);
            report.module = "M5_StageLightsModule";
            Debug.Log("[M5] out=" + OutDir);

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

            SetupVolume();

            // ---- M5：舞台 + 灯光 ----
            m5 = new M5_StageLightsModule();
            m5.Initialize(ctx);
            report.prefabs = ctx.ModuleMetrics.ContainsKey("M5.prefabs") ? (int)ctx.ModuleMetrics["M5.prefabs"] : -1;
            report.placed = ctx.ModuleMetrics.ContainsKey("M5.placed") ? (int)ctx.ModuleMetrics["M5.placed"] : -1;
            report.skippedPrefabs = ctx.ModuleMetrics.ContainsKey("M5.skippedPrefabs") ? (int)ctx.ModuleMetrics["M5.skippedPrefabs"] : -1;
            report.stageRenderers = ctx.ModuleMetrics.ContainsKey("M5.stageRenderers") ? (int)ctx.ModuleMetrics["M5.stageRenderers"] : -1;
            report.replacedMaterials = ctx.ModuleMetrics.ContainsKey("M5.replacedMaterials") ? (int)ctx.ModuleMetrics["M5.replacedMaterials"] : -1;
            report.lightGroups = ctx.ModuleMetrics.ContainsKey("M5.lightGroups") ? (int)ctx.ModuleMetrics["M5.lightGroups"] : -1;
            report.fixtures = ctx.ModuleMetrics.ContainsKey("M5.fixtures") ? (int)ctx.ModuleMetrics["M5.fixtures"] : -1;
            report.frames = ctx.ModuleMetrics.ContainsKey("M5.frames") ? (int)ctx.ModuleMetrics["M5.frames"] : -1;
            report.stageGeometryLoaded = ctx.ModuleMetrics.ContainsKey("M5.stageRoot") && ctx.ModuleMetrics["M5.stageRoot"] != null;

            Debug.Log("[M5] modules assembled. stageLoaded=" + report.stageGeometryLoaded
                + " prefabs=" + report.prefabs + " placed=" + report.placed
                + " renderers=" + report.stageRenderers + " groups=" + report.lightGroups);

            // ---- 渲染 4 帧 ----
            var gridTextures = new List<Texture2D>();
            var gridLabels = new List<string>();
            int magentaTotal = 0, whiteTotal = 0;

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
                report.framesDetail.Add(f + " (" + tt.ToString("0.00") + "s) magenta=" + stats.magentaPx
                    + " white=" + stats.pureWhitePx
                    + " meanRGB=" + stats.meanRGB[0].ToString("0.000") + "," + stats.meanRGB[1].ToString("0.000") + "," + stats.meanRGB[2].ToString("0.000")
                    + " stageAvg=" + ctx.StageAvgLightColor.ToString("F3")
                    + " lit=" + ctx.StageLitLights + "/" + ctx.StageDrivenLights);

                Debug.Log("[M5] frame " + f + " magenta=" + stats.magentaPx + " white=" + stats.pureWhitePx
                    + " stageAvg=" + ctx.StageAvgLightColor.ToString("F3"));
            }

            // ---- 拼图 ----
            SaveGrid(gridTextures, gridLabels, "m5-lights-grid.png");
            foreach (var t in gridTextures) if (t != null) UnityEngine.Object.Destroy(t);

            // ---- 断言 ----
            report.magentaZero = magentaTotal == 0;
            report.pureWhiteControlled = whiteTotal < 4 * (int)(0.004f * 1280 * 544);
            report.lightsDriven = ctx.StageLitLights > 0;

            m5.WriteReport(ctx, OutDir);
            m2.WriteReport(ctx, OutDir);
            m1.WriteReport(ctx, OutDir);

            File.WriteAllText(Path.Combine(OutDir, "m5-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"),
                "M5 smoke done\nstageGeometryLoaded=" + report.stageGeometryLoaded
                + "\nprefabs=" + report.prefabs + " placed=" + report.placed + " skipped=" + report.skippedPrefabs
                + "\nmagentaZero=" + report.magentaZero
                + "\npureWhiteControlled=" + report.pureWhiteControlled
                + "\nlightsDriven=" + report.lightsDriven
                + "\nstageRenderers=" + report.stageRenderers
                + "\nlightGroups=" + report.lightGroups
                + "\nfixtures=" + report.fixtures);

            Debug.Log("[M5] DONE magentaZero=" + report.magentaZero
                + " whiteControlled=" + report.pureWhiteControlled
                + " lightsDriven=" + report.lightsDriven);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M5] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    static void RenderFrame(int frameIndex, double tt, out Texture2D tex, out PixelStats stats)
    {
        m1.EvaluateFrame(ctx, frameIndex, tt);
        m2.EvaluateFrame(ctx, frameIndex, tt);
        m5.EvaluateFrame(ctx, frameIndex, tt);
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

    static void SetupVolume()
    {
        var volGo = new GameObject("M5 Volume");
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
    }
}
