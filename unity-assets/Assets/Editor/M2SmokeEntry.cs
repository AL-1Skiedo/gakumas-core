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
// M2 冒烟渲染入口 (batchmode: -executeMethod M2SmokeEntry.Run)
// -----------------------------------------------------------------------------
// 复用 LiveAll001Probe 的场景/相机/Actor 装配 + tt = i / 30.0 确定性帧驱动，
// 叠加 M2_ActorMaterialModule 把演员从白色剪影 (ActorBase.shader) 切到
// Gakumas/Actor/DefaultSpec + Gakumas/EyeIris，渲染：
//   frame 252 (8.4s)   → 中景 1280×544
//   frame 780 (26.0s)  → 全景 1280×544 + 512×512 面部特写
// 输出 D:\uma\render-out\m2-lookdev\ ，并写 shader-report.json 断言。
// =============================================================================
public static class M2SmokeEntry
{
    [Serializable] class Bundle { public string key, path, sha256, decodedSha256, prefix; }
    [Serializable] class Inputs { public Bundle[] bundles; public string[] scenes; }
    [Serializable] class Anim { public int frameOffset, frames; public double start, speed, clipIn, firstTime, fps; public string clipId; }
    [Serializable] class Shot { public double start, end; public string name; public int virtualCameraId; public float near, far; public Anim animation; }
    [Serializable] class ShotsSet { public Shot[] shots; public string sha256; }
    [Serializable] class PixelStats { public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx; public float[] meanRGB, maxRGB; }
    [Serializable] class ShaderReport
    {
        public bool magentaPxZero;
        public bool pureWhitePxZero;
        public bool allEyesUseEyeIris;
        public int mEyeTotal;
        public int mEyeOnIris;
        public int eyeIrisMaterialCount;
        public float mainLightIntensity;
        public string specShader;
        public string eyeShader;
        public PixelStats midShotPixels;
        public PixelStats fullShotPixels;
        public PixelStats closeupPixels;
        public List<string> logs = new List<string>();
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static string OutDir;
    static float[] motion;
    static ShotsSet shotsSet;
    static SkinnedMeshRenderer[] skin;
    static CandidateRig rig;
    static Camera cam;
    static Camera closeupCam;
    static Volume ctx_volume;
    static LiveContext ctx;
    static M2_ActorMaterialModule m2;
    static readonly ShaderReport report = new ShaderReport();
    static bool runStarted;

    public static void Run()
    {
        try
        {
            if (runStarted) return;
            runStarted = true;
            OutDir = Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\m2-lookdev";
            Directory.CreateDirectory(OutDir);
            report.specShader = "Gakumas/Actor/DefaultSpec";
            report.eyeShader = "Gakumas/EyeIris";
            Debug.Log("[M2] out=" + OutDir);

            // ---- URP 管线 (Gakumas spec shader 依赖 URP; 无管线则退回粉/白) ----
            var rendererData = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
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
            Debug.Log("[M2] URP pipeline created");

            // ---- camera motion + shots ----
            shotsSet = JsonUtility.FromJson<ShotsSet>(File.ReadAllText(Path.Combine(Root, "shots.json")));
            var mb = File.ReadAllBytes(Path.Combine(Root, "motion.bin"));
            motion = new float[mb.Length / 4];
            Buffer.BlockCopy(mb, 0, motion, 0, mb.Length);

            // ---- load bundles (复用 LiveAll001Probe 的 staged bundles + actor-shader) ----
            var bundles = new Dictionary<string, AssetBundle>();
            GameObject Pref(string key)
            {
                var p = Path.Combine(Root, "bundles", key + ".unity3d");
                if (!File.Exists(p)) throw new IOException("missing bundle " + p);
                var ab = AssetBundle.LoadFromFile(p);
                if (ab == null) throw new IOException("LoadFromFile failed " + p);
                bundles[key] = ab;
                var go = ab.LoadAsset<GameObject>(key);
                if (go == null) { var all = ab.LoadAllAssets<GameObject>(); go = all.FirstOrDefault(); }
                if (go == null) throw new IOException("no GameObject in " + key + " assets=" + ab.GetAllAssetNames().Length);
                return go;
            }

            // actor-shader bundle: 注册 Campus/Actor/Default (源材质 shader 名)，满足「加载 actor-shader」交付要求
            var ashPath = Path.Combine(Root, "bundles", "actor-shader.unity3d");
            if (!File.Exists(ashPath)) throw new IOException("missing actor-shader bundle");
            var actorShaderBundle = AssetBundle.LoadFromFile(ashPath);
            if (actorShaderBundle == null) throw new IOException("actor-shader LoadFromFile failed");
            bundles["actor-shader"] = actorShaderBundle;
            Debug.Log("[M2] actor-shader assets=" + string.Join(",", actorShaderBundle.GetAllAssetNames()));

            // ---- actor assembly (复用 LiveAll001Probe) ----
            rig = new CandidateRig(JsonUtility.FromJson<RigInfo>(File.ReadAllText(Path.Combine(Root, "actor.json"))), Root);
            var faceMesh = AssetDatabase.LoadAssetAtPath<Mesh>("Assets/SakiFaceMesh.asset");
            if (faceMesh == null) throw new IOException("SakiFaceMesh.asset missing");
            rig.actor = new SakiActorAssembly(rig,
                Pref("mdl_chr_hski-cstm-0000_body"),
                Pref("mdl_chr_hski-cstm-0000_hair"),
                Pref("mdl_chr_hski-base-0000_face"),
                faceMesh);
            skin = new[] { rig.actor.Body, rig.actor.Hair, rig.actor.HairProp, rig.actor.Face };
            foreach (var r in skin)
            {
                r.updateWhenOffscreen = true;
                r.enabled = true;
                if (r.sharedMesh) { var b = r.sharedMesh.bounds; r.localBounds = new Bounds(b.center, b.size * 1.5f); }
            }
            rig.Root.transform.SetParent(null, true);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(rig.Root, UnityEngine.SceneManagement.SceneManager.GetActiveScene());
            Debug.Log("[M2] actor assembled body=" + (rig.actor.Body != null) + " hair=" + (rig.actor.Hair != null) + " face=" + (rig.actor.Face != null));

            // ---- main camera (1280×544) ----
            var camObj = new GameObject("M2 Camera");
            cam = camObj.AddComponent<Camera>();
            cam.enabled = false;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.02f, 0.03f, 0.07f);
            cam.usePhysicalProperties = true;
            cam.sensorSize = new Vector2(36, 24);
            cam.gateFit = Camera.GateFitMode.Vertical;
            cam.aspect = 1280f / 544f;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 1000f;
            var rt = new RenderTexture(1280, 544, 24);
            rt.Create();
            cam.targetTexture = rt;
            var camData = cam.GetUniversalAdditionalCameraData();
            camData.renderPostProcessing = true;
            camData.renderShadows = true;

            // ---- closeup camera (512×512, 帧内定位到面部) ----
            var closeupObj = new GameObject("M2 Closeup");
            closeupCam = closeupObj.AddComponent<Camera>();
            closeupCam.enabled = false;
            closeupCam.clearFlags = CameraClearFlags.SolidColor;
            closeupCam.backgroundColor = new Color(0.10f, 0.10f, 0.14f);
            closeupCam.usePhysicalProperties = true;
            closeupCam.sensorSize = new Vector2(36, 24);
            closeupCam.gateFit = Camera.GateFitMode.Vertical;
            closeupCam.aspect = 1f;
            closeupCam.focalLength = 60f;
            closeupCam.nearClipPlane = 0.05f;
            closeupCam.farClipPlane = 50f;
            var crt = new RenderTexture(512, 512, 24);
            crt.Create();
            closeupCam.targetTexture = crt;
            var closeupData = closeupCam.GetUniversalAdditionalCameraData();
            closeupData.renderPostProcessing = true;
            closeupData.renderShadows = true;

            // ---- 全局 Volume: ACES 软滚降 (根治纯白过曝, 对齐 036 验收通过版) ----
            var volGo = new GameObject("M2 Volume");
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
            // P0-3: 中性 colorFilter, 移除强蓝紫偏色滤镜 (舞台色域留给 M5/M6)
            ca.colorFilter.Override(Color.white);
            // P0-3: ShadowsMidtonesHighlights 置中性 (不再抬亮暗部)
            var smh = profile.Add<ShadowsMidtonesHighlights>();
            smh.shadows.Override(new Vector4(1f, 1f, 1f, 0f));
            smh.midtones.Override(new Vector4(1f, 1f, 1f, 0f));
            smh.highlights.Override(new Vector4(1f, 1f, 1f, 0f));
            volume.sharedProfile = profile;
            ctx_volume = volume;
            Debug.Log("[M2] ACES volume created (neutral color)");

            // ---- build LiveContext + run M2 module ----
            ctx = new LiveContext
            {
                RootDir = Root,
                DataDir = Path.Combine(Root, "data"),
                OutDir = OutDir,
                RenderWidth = 1280,
                RenderHeight = 544,
                Fps = 30.0,
                TotalFrames = 4660,
                Bundles = bundles,
                Rig = rig,
                ActorRenderers = skin,
                MainCamera = cam,
                ManagedActorMaterials = new List<Material>(),
                MicRenderer = null,
                MicNode = null
            };

            m2 = new M2_ActorMaterialModule();
            m2.Initialize(ctx);
            report.mainLightIntensity = ctx.MainShadowLight != null ? ctx.MainShadowLight.intensity : -1f;
            Debug.Log("[M2] module initialized");

            // ---- 渲染 frame 252 (8.4s 中景) ----
            RenderFrame(252, "mid-8.4s.png", null, out PixelStats midStats);
            report.midShotPixels = midStats;

            // ---- 渲染 frame 780 (26.0s 全景 + 面部特写) ----
            RenderFrame(780, "full-26.0s.png", "closeup-26.0s.png", out PixelStats fullStats, out PixelStats closeStats);
            report.fullShotPixels = fullStats;
            report.closeupPixels = closeStats;

            // ---- M2 报告 (material list + eye assertion metrics) ----
            m2.WriteReport(ctx, OutDir);
            report.mEyeTotal = ctx.ModuleMetrics.ContainsKey("mEyeTotal") ? (int)ctx.ModuleMetrics["mEyeTotal"] : -1;
            report.mEyeOnIris = ctx.ModuleMetrics.ContainsKey("mEyeOnIris") ? (int)ctx.ModuleMetrics["mEyeOnIris"] : -1;
            report.eyeIrisMaterialCount = ctx.ModuleMetrics.ContainsKey("eyeIrisMaterialCount") ? (int)ctx.ModuleMetrics["eyeIrisMaterialCount"] : -1;
            report.allEyesUseEyeIris = ctx.ModuleMetrics.ContainsKey("allEyesUseEyeIris") && (bool)ctx.ModuleMetrics["allEyesUseEyeIris"];
            report.logs.Add("M2 report done; eyeIris=" + report.eyeIrisMaterialCount
                + " mEye=" + report.mEyeTotal + "/" + report.mEyeOnIris
                + " allEyesIris=" + report.allEyesUseEyeIris);

            // ---- 断言 ----
            report.magentaPxZero = midStats.magentaPx == 0 && fullStats.magentaPx == 0 && closeStats.magentaPx == 0;
            report.pureWhitePxZero = midStats.pureWhitePx == 0 && fullStats.pureWhitePx == 0 && closeStats.pureWhitePx == 0;
            report.logs.Add("magenta mid=" + midStats.magentaPx + " full=" + fullStats.magentaPx + " closeup=" + closeStats.magentaPx);
            report.logs.Add("pureWhite mid=" + midStats.pureWhitePx + " full=" + fullStats.pureWhitePx + " closeup=" + closeStats.pureWhitePx);

            File.WriteAllText(Path.Combine(OutDir, "shader-report.json"), JsonUtility.ToJson(report, true));
            File.WriteAllText(Path.Combine(OutDir, "done.txt"), "M2 smoke done\nmagentaPxZero=" + report.magentaPxZero + "\npureWhitePxZero=" + report.pureWhitePxZero + "\nallEyesUseEyeIris=" + report.allEyesUseEyeIris);
            Debug.Log("[M2] DONE magentaZero=" + report.magentaPxZero + " whiteZero=" + report.pureWhitePxZero + " allEyesIris=" + report.allEyesUseEyeIris);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "failure.txt"), e.ToString());
            Debug.LogError("[M2] FAILED " + e);
            EditorApplication.Exit(3);
        }
    }

    static void RenderFrame(int frameIndex, string fullName, string closeupName, out PixelStats fullStats)
    {
        RenderFrame(frameIndex, fullName, closeupName, out fullStats, out _);
    }

    static void RenderFrame(int frameIndex, string fullName, string closeupName, out PixelStats fullStats, out PixelStats closeStats)
    {
        double tt = frameIndex / 30.0;
        ApplyCamMotion(cam, tt);
        rig.Set(tt);
        Shader.SetGlobalVector("_CameraPos", cam.transform.position);
        m2.EvaluateFrame(ctx, frameIndex, tt);

        RenderAndSave(cam, fullName, out fullStats);

        closeStats = null;
        if (closeupName != null)
        {
            var headPos = rig.Nodes.Single(n => n.name == "Head").position;
            Vector3 cameraDir = (cam.transform.position - headPos).normalized;
            closeupCam.transform.position = headPos + cameraDir * 0.6f;
            closeupCam.transform.LookAt(headPos);
            Shader.SetGlobalVector("_CameraPos", closeupCam.transform.position);
            RenderAndSave(closeupCam, closeupName, out closeStats);
        }
        Debug.Log("[M2] rendered frame " + frameIndex + " (" + tt + "s)");
    }

    static void ApplyCamMotion(Camera c, double t)
    {
        var s = shotsSet.shots.LastOrDefault(x => t >= x.start) ?? shotsSet.shots[0];
        var a = s.animation;
        double frame = Math.Max(0, Math.Min(a.frames - 1, ((t - a.start) * a.speed + a.clipIn - a.firstTime) * a.fps));
        int lo = (int)frame, hi = Math.Min(lo + 1, a.frames - 1);
        float lerp = (float)(frame - lo);
        Func<int, float> read = k => Mathf.Lerp(motion[(a.frameOffset + lo) * 8 + k], motion[(a.frameOffset + hi) * 8 + k], lerp);
        var pos = new Vector3(read(0), read(1), read(2));
        var rot = new Quaternion(read(3), read(4), read(5), read(6));
        c.transform.SetPositionAndRotation(pos, rot);
        c.nearClipPlane = s.near;
        c.farClipPlane = s.far;
        c.focalLength = read(7);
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
