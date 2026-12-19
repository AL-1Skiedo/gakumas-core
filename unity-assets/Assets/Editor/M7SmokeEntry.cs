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
// M7 冒烟渲染入口 (batchmode: -executeMethod M7SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 装配 ILiveModule 链  M1 (Rig+Camera) → M2 (Material) → M5 (Stage+Lights)
//   → M7 (Crowd+Beams)，编辑态直接执行（与 M5SmokeEntry 相同，不进入 play mode）。
// 渲染 4 个关键帧（f15=0.5s / f252=8.4s / f297=9.9s / f396=13.2s），
// 输出 D:\uma\render-out\m7-crowd\：
//   m7-crowd-grid.png  f015-0.5s.png  f252-8.4s.png  f297-9.9s.png  f396-13.2s.png
//   m7-report.json
//
// 严格隔离：不改 M1/M2/M5/Shader/ILiveModule；不写 C 盘；不删除文件。
// =============================================================================
public static class M7SmokeEntry
{
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }

    [Serializable] class M7Report
    {
        public string module;
        public int crowdGroups;
        public int crowdTexCount;
        public int crowdMeshSubmeshes;
        public int penlights;
        public int penlightBuckets;
        public int beams;
        public int halos;
        public int layoutPersons;
        public List<string> framesDetail = new List<string>();
        public List<string> logs = new List<string>();
        public bool magentaZero;
        public bool pureWhiteControlled;
        public bool crowdLoaded;
        public bool beamsBuilt;
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static LiveContext ctx;
    static M1_RigCameraSyncModule m1;
    static M2_ActorMaterialModule m2;
    static M5_StageLightsModule m5;
    static M7_CrowdAndBeamsModule m7;
    static RenderTexture rt;
    static readonly M7Report report = new M7Report();
    static bool runStarted;

    static readonly int[] FRAMES = { 15, 252, 297, 396 };

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m7-crowd";
            Directory.CreateDirectory(OutDir);
            report.module = "M7_CrowdAndBeamsModule";
            Debug.Log("[M7] out=" + OutDir);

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

            // M4 同款：batchmode 手动 camera.Render() 下离屏蒙皮不刷新，强制离屏更新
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

            // ---- M2：演员材质 ----
            m2 = new M2_ActorMaterialModule();
            m2.Initialize(ctx);

            SetupVolume();

            // ---- M5：舞台 + 灯光 ----
            m5 = new M5_StageLightsModule();
            m5.Initialize(ctx);

            // ---- M7：观众席荧光棒灯海 + 光束/地灯光晕 ----
            m7 = new M7_CrowdAndBeamsModule();
            m7.Initialize(ctx);
            report.crowdGroups = ctx.ModuleMetrics.ContainsKey("M7.crowdGroups") ? (int)ctx.ModuleMetrics["M7.crowdGroups"] : -1;
            report.penlights = ctx.ModuleMetrics.ContainsKey("M7.penlights") ? (int)ctx.ModuleMetrics["M7.penlights"] : -1;
            report.penlightBuckets = ctx.ModuleMetrics.ContainsKey("M7.penlightBuckets") ? (int)ctx.ModuleMetrics["M7.penlightBuckets"] : -1;
            report.beams = ctx.ModuleMetrics.ContainsKey("M7.beams") ? (int)ctx.ModuleMetrics["M7.beams"] : -1;
            report.halos = ctx.ModuleMetrics.ContainsKey("M7.halos") ? (int)ctx.ModuleMetrics["M7.halos"] : -1;
            report.layoutPersons = ctx.ModuleMetrics.ContainsKey("M7.layoutPersons") ? (int)ctx.ModuleMetrics["M7.layoutPersons"] : -1;
            report.crowdMeshSubmeshes = ctx.ModuleMetrics.ContainsKey("M7.crowdMeshSubmeshes") ? (int)ctx.ModuleMetrics["M7.crowdMeshSubmeshes"] : -1;
            report.crowdLoaded = report.crowdGroups > 0 && report.penlights > 0;
            report.beamsBuilt = report.beams > 0 && report.halos > 0;

            Debug.Log("[M7] modules assembled. crowdGroups=" + report.crowdGroups
                + " penlights=" + report.penlights
                + " beams=" + report.beams + " halos=" + report.halos
                + " persons=" + report.layoutPersons);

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
                    + " stageAvg=" + ctx.StageAvgLightColor.ToString("F3"));

                Debug.Log("[M7] frame " + f + " magenta=" + stats.magentaPx + " white=" + stats.pureWhitePx
                    + " stageAvg=" + ctx.StageAvgLightColor.ToString("F3"));
            }

            // ---- 拼图 ----
            SaveGrid(gridTextures, gridLabels, "m7-crowd-grid.png");
            foreach (var t in gridTextures) if (t != null) UnityEngine.Object.Destroy(t);

            // ---- 断言 ----
            report.magentaZero = magentaTotal == 0;
            report.pureWhiteControlled = whiteTotal < 4 * (int)(0.004f * 1280 * 544);

            m7.WriteReport(ctx, OutDir);
            m5.WriteReport(ctx, OutDir);
            m2.WriteReport(ctx, OutDir);
            m1.WriteReport(ctx, OutDir);

            File.WriteAllText(Path.Combine(OutDir, "m7-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"),
                "M7 smoke done\ncrowdLoaded=" + report.crowdLoaded
                + "\ncrowdGroups=" + report.crowdGroups + " penlights=" + report.penlights
                + "\nbeamsBuilt=" + report.beamsBuilt + " beams=" + report.beams + " halos=" + report.halos
                + "\nmagentaZero=" + report.magentaZero
                + "\npureWhiteControlled=" + report.pureWhiteControlled
                + "\nlayoutPersons=" + report.layoutPersons);

            Debug.Log("[M7] DONE magentaZero=" + report.magentaZero
                + " whiteControlled=" + report.pureWhiteControlled
                + " crowdLoaded=" + report.crowdLoaded + " beamsBuilt=" + report.beamsBuilt);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M7] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    static void RenderFrame(int frameIndex, double tt, out Texture2D tex, out PixelStats stats)
    {
        m1.EvaluateFrame(ctx, frameIndex, tt);
        m2.EvaluateFrame(ctx, frameIndex, tt);
        m5.EvaluateFrame(ctx, frameIndex, tt);
        m7.EvaluateFrame(ctx, frameIndex, tt);
        Shader.SetGlobalVector("_CameraPos", ctx.MainCamera.transform.position);

        // M4 同款：batchmode 手动 render 需强制蒙皮重算
        foreach (var r in ctx.ActorRenderers)
        {
            if (r == null) continue;
            r.forceMatrixRecalculationPerRender = true;
        }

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
        var volGo = new GameObject("M7 Volume");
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
