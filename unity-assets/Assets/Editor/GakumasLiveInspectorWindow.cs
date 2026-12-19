using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.All001;

/// <summary>
/// 通用 Live 舞台控制台与旧版回归检查器。
/// 打开方式：Unity 顶部菜单「Gakumas Studio / 自由视角实时检查器」。
/// </summary>
public sealed partial class GakumasLiveInspectorWindow : EditorWindow
{
    const string DefaultSwitchesPath = @"D:\uma\render-out\codex_rebuild\run-001\FINAL-work\full\switches.json";
    const string RootDir = @"D:\uma\unity-live";
    int RenderW => generic ? LiveSongConfig.Current.width : 1280;
    int RenderH => generic ? LiveSongConfig.Current.height : 544;
    int TotalFrames => generic ? LiveSongConfig.Current.totalFrames : 4660;
    double Seconds(int frame) => generic ? LiveSongConfig.Seconds(frame) : frame / 30.0;
    bool generic, savedSettings;
    int previousMipLimit;
    bool previousAsyncCompilation;
    RenderPipelineAsset previousGraphics, previousQuality;
    readonly Dictionary<string,string> previousEnvironment = new Dictionary<string,string>();

    static readonly int[] KeyFrames = { 15, 555, 1200, 2100, 2375, 3200, 4200 };

    LiveContext ctx;
    ILiveModule[] modules;
    RenderTexture hdrRT;
    GakumasNativeDoFRendererFeature nativeDoF;
    UniversalRenderPipelineAsset urpAsset;
    UniversalRendererData rendererData;
    bool nativeGradingInstalled;
    bool initialized;
    string statusMessage = "选择「加载通用舞台」进入导播模式。";

    int currentFrame = 555;
    int lastEvaluatedFrame = -1;
    int lastRenderedFrame = -1;
    bool isPlaying;
    double lastPlayTime;
    float playbackFps = 30f;

    // 自由视角控制
    bool freeCamEnabled;
    bool syncFromSceneView = true;
    Vector3 freeCamPos = new Vector3(0f, 3.5f, -8f);
    Quaternion freeCamRot = Quaternion.identity;
    float freeCamFov = 35f;

    // 快捷调试开关
    bool enableDof = true;
    bool enableStageVfx = true;
    bool lowVramMode = true;
    bool showFreeCamGizmoInfo = true;

    [MenuItem("Gakumas Studio/舞台控制台 (Live Console)")]
    public static void OpenConsole() => OpenWindow();

    [MenuItem("Gakumas Studio/自由视角实时检查器 (Live Inspector)")]
    public static void OpenWindow()
    {
        var win = GetWindow<GakumasLiveInspectorWindow>("学园 Studio · 舞台控制台");
        win.minSize = new Vector2(720f, 520f);
        win.Show();
    }

    void OnEnable()
    {
        EditorApplication.update += OnEditorUpdate;
        SceneView.duringSceneGui += OnSceneGUI;
    }

    void OnDisable()
    {
        EditorApplication.update -= OnEditorUpdate;
        SceneView.duringSceneGui -= OnSceneGUI;
        CleanupAll();
    }

    void OnEditorUpdate()
    {
        if (!initialized) return;

        if(generic) { UpdateConsole(); return; }
        bool needRender = false;
        if (isPlaying)
        {
            double now = EditorApplication.timeSinceStartup;
            double dt = now - lastPlayTime;
            if (dt >= 1.0 / Mathf.Max(1f, playbackFps))
            {
                int step = Mathf.Max(1, Mathf.FloorToInt((float)(dt * playbackFps)));
                currentFrame = (currentFrame + step) % TotalFrames;
                lastPlayTime = now;
                needRender = true;
            }
        }

        if (freeCamEnabled && syncFromSceneView && SceneView.lastActiveSceneView != null)
        {
            var svCam = SceneView.lastActiveSceneView.camera;
            if (svCam != null)
            {
                if (Vector3.Distance(freeCamPos, svCam.transform.position) > 1e-4f
                    || Quaternion.Angle(freeCamRot, svCam.transform.rotation) > 1e-3f)
                {
                    freeCamPos = svCam.transform.position;
                    freeCamRot = svCam.transform.rotation;
                    needRender = true;
                }
            }
        }

        if (lastEvaluatedFrame != currentFrame)
        {
            EvaluateAndRender(currentFrame, true);
            Repaint();
        }
        else if (needRender || lastRenderedFrame != currentFrame)
        {
            EvaluateAndRender(currentFrame, false);
            Repaint();
        }
    }

    void OnSceneGUI(SceneView sv)
    {
        if (generic || !initialized || !showFreeCamGizmoInfo || ctx == null || ctx.MainCamera == null) return;
        Handles.BeginGUI();
        GUILayout.BeginArea(new Rect(12, 12, 340, 68), EditorStyles.helpBox);
        GUILayout.Label($"Gakumas Live 实时检查 | 帧: {currentFrame} ({Seconds(currentFrame):F2}s)");
        GUILayout.Label(freeCamEnabled
            ? "模式: 自由视角（在 Scene 视图用右键+WASD 飞行）"
            : "模式: 原版运镜（可随时在 Scene 视图自由查看 3D 舞台）");
        GUILayout.EndArea();
        Handles.EndGUI();
    }

    void OnGUI()
    {
        DrawToolbar();

        if (!initialized)
        {
            EditorGUILayout.HelpBox(statusMessage, MessageType.Info);
            if (GUILayout.Button("加载通用舞台 · 导播 / 自由 / 环绕 / 巡检", GUILayout.Height(36)))
                InitializeLiveScene(true);
            GUILayout.Space(8);
            if (GUILayout.Button("加载旧版回归场景", GUILayout.Height(28)))
            {
                InitializeLiveScene(false);
            }
            return;
        }

        if(generic) { DrawConsole(); return; }
        DrawTimelineControls();
        DrawCameraAndQuickSelect();
        DrawLivePreview();
    }

    void DrawToolbar()
    {
        EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
        if (!initialized)
        {
            if (GUILayout.Button("加载 Live 场景", EditorStyles.toolbarButton, GUILayout.Width(110)))
                InitializeLiveScene(LiveSongConfig.Enabled);
        }
        else
        {
            if (GUILayout.Button("卸载并释放资源", EditorStyles.toolbarButton, GUILayout.Width(110)))
                CleanupAll();
            if (GUILayout.Button("强制重绘当前帧", EditorStyles.toolbarButton, GUILayout.Width(100)))
                EvaluateAndRender(currentFrame,!generic);
            if (!generic && GUILayout.Button("切换通用管线", EditorStyles.toolbarButton, GUILayout.Width(95)))
                InitializeLiveScene(true);
            if (!generic && GUILayout.Button("清理显存缓存", EditorStyles.toolbarButton, GUILayout.Width(90)))
                TrimGradingCache(0);
        }
        GUILayout.FlexibleSpace();
        GUILayout.Label(initialized ? $"{(generic ? "通用管线" : "旧版回归")} | 帧 {currentFrame}/{TotalFrames - 1} ({Seconds(currentFrame):F2}s)" : "状态: 未加载", EditorStyles.miniLabel);
        EditorGUILayout.EndHorizontal();
    }

    void DrawTimelineControls()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        EditorGUILayout.BeginHorizontal();

        if (GUILayout.Button(isPlaying ? "暂停" : "播放", GUILayout.Width(54)))
        {
            isPlaying = !isPlaying;
            lastPlayTime = EditorApplication.timeSinceStartup;
        }
        if (GUILayout.Button("-10", GUILayout.Width(36))) StepFrame(-10);
        if (GUILayout.Button("-1", GUILayout.Width(32))) StepFrame(-1);
        if (GUILayout.Button("+1", GUILayout.Width(32))) StepFrame(1);
        if (GUILayout.Button("+10", GUILayout.Width(36))) StepFrame(10);

        int nextFrame = EditorGUILayout.IntSlider(currentFrame, 0, TotalFrames - 1);
        if (nextFrame != currentFrame)
        {
            currentFrame = nextFrame;
            EvaluateAndRender(currentFrame);
        }

        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        GUILayout.Label("快捷跳转:", GUILayout.Width(60));
        if (generic) GUILayout.Label(LiveSongConfig.Current.timeline, EditorStyles.miniLabel);
        else foreach (int kf in KeyFrames)
        {
            if (GUILayout.Button($"f{kf}", GUILayout.Width(48)))
            {
                currentFrame = kf;
                EvaluateAndRender(currentFrame);
            }
        }
        GUILayout.FlexibleSpace();
        GUILayout.Label("帧率:", GUILayout.Width(32));
        playbackFps = EditorGUILayout.FloatField(playbackFps, GUILayout.Width(40));
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.EndVertical();
    }

    void DrawCameraAndQuickSelect()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        EditorGUILayout.BeginHorizontal();

        bool nextFree = GUILayout.Toggle(freeCamEnabled, "自由视角覆盖主画面（跟随 Scene 视图飞行）", "Button", GUILayout.Height(24));
        if (nextFree != freeCamEnabled)
        {
            freeCamEnabled = nextFree;
            if (freeCamEnabled && ctx != null && ctx.MainCamera != null)
            {
                freeCamPos = ctx.MainCamera.transform.position;
                freeCamRot = ctx.MainCamera.transform.rotation;
                freeCamFov = ctx.MainCamera.fieldOfView;
                SyncSceneViewToCamera(ctx.MainCamera);
            }
            EvaluateAndRender(currentFrame);
        }

        if (GUILayout.Button("把 Scene 视图对齐原版机位", GUILayout.Width(175), GUILayout.Height(24)))
        {
            if (ctx != null && ctx.MainCamera != null)
                SyncSceneViewToCamera(ctx.MainCamera);
        }

        bool nextDof = GUILayout.Toggle(enableDof, "景深 DoF", GUILayout.Width(76));
        bool nextVfx = !generic && GUILayout.Toggle(enableStageVfx, "星芒/VFX", GUILayout.Width(78));
        bool nextLowVram = GUILayout.Toggle(lowVramMode, "防爆显存(半纹理)", GUILayout.Width(115));
        if (nextDof != enableDof || nextVfx != enableStageVfx || nextLowVram != lowVramMode)
        {
            enableDof = nextDof;
            enableStageVfx = nextVfx;
            lowVramMode = nextLowVram;
            QualitySettings.globalTextureMipmapLimit = lowVramMode ? 1 : 0;
            EvaluateAndRender(currentFrame, false);
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        GUILayout.Label("快捷选中排查:", GUILayout.Width(82));
        if (GUILayout.Button("演员")) SelectObject(ctx?.ActorRenderers?.FirstOrDefault(r => r != null)?.gameObject);
        if (GUILayout.Button("舞台根")) SelectMetricObject("M5.stageRoot");
        if (GUILayout.Button("4b 光束/Decal")) SelectByName("M5_Stage4b_NativeBeams");
        if (GUILayout.Button("舞台灯根")) SelectByName("M5_StageLights");
        if (!generic && GUILayout.Button("摇臂/工作人员")) SelectByName("FinalPropsEnv");
        if (GUILayout.Button("观众/荧光棒")) SelectByName("M7_Crowd");
        if (GUILayout.Button("主相机")) SelectObject(ctx?.MainCamera != null ? ctx.MainCamera.gameObject : null);
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.EndVertical();
    }

    void DrawLivePreview()
    {
        if (hdrRT == null) return;
        Rect avail = GUILayoutUtility.GetRect(10f, 10f, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
        float targetAspect = (float)RenderW / RenderH;
        float w = avail.width;
        float h = w / targetAspect;
        if (h > avail.height)
        {
            h = avail.height;
            w = h * targetAspect;
        }
        Rect drawRect = new Rect(avail.x + (avail.width - w) * 0.5f, avail.y + (avail.height - h) * 0.5f, w, h);
        EditorGUI.DrawRect(avail, new Color(0.08f, 0.08f, 0.10f, 1f));
        GUI.DrawTexture(drawRect, hdrRT, ScaleMode.StretchToFill, false);
        if(generic) HandlePreviewInput(drawRect);
    }

    void StepFrame(int delta)
    {
        currentFrame = ((currentFrame + delta) % TotalFrames + TotalFrames) % TotalFrames;
        EvaluateAndRender(currentFrame);
    }

    void SyncSceneViewToCamera(Camera cam)
    {
        var sv = SceneView.lastActiveSceneView;
        if (sv == null || cam == null) return;
        sv.LookAtDirect(cam.transform.position + cam.transform.forward * 4f, cam.transform.rotation, 4f);
        sv.Repaint();
    }

    void SelectObject(GameObject go)
    {
        if (go == null) { ShowNotification(new GUIContent("未找到该对象")); return; }
        Selection.activeGameObject = go;
        EditorGUIUtility.PingObject(go);
    }

    void SelectMetricObject(string key)
    {
        if (ctx != null && ctx.ModuleMetrics != null && ctx.ModuleMetrics.TryGetValue(key, out object val) && val is GameObject go)
        {
            SelectObject(go);
            return;
        }
        ShowNotification(new GUIContent("未找到 " + key));
    }

    void SelectByName(string contains)
    {
        var all = Resources.FindObjectsOfTypeAll<GameObject>();
        var hit = all.FirstOrDefault(g => g != null && g.scene.IsValid() && g.name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0);
        SelectObject(hit);
    }

    void ApplyDefaultSwitches()
    {
        if (!File.Exists(DefaultSwitchesPath))
            throw new FileNotFoundException("未找到 switches.json: " + DefaultSwitchesPath);

        string json = File.ReadAllText(DefaultSwitchesPath);
        // 轻量解析平铺 JSON 键值对，不依赖第三方库
        foreach (string rawLine in json.Split('\n'))
        {
            string line = rawLine.Trim().TrimEnd(',');
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string k = line.Substring(0, colon).Trim().Trim('"');
            string v = line.Substring(colon + 1).Trim().Trim('"').Replace("\\\\", "\\");
            if (!string.IsNullOrEmpty(k))
                SetSwitch(k, v);
        }
        SetSwitch("GAKUMAS_TASK004_R3_ARM", "fixed");
    }

    void SetSwitch(string name, string value)
    {
        if (!previousEnvironment.ContainsKey(name))
            previousEnvironment.Add(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.Process);
    }

    void InitializeLiveScene(bool useGeneric)
    {
        CleanupAll();
        try
        {
            previousMipLimit = QualitySettings.globalTextureMipmapLimit;
            previousGraphics = GraphicsSettings.defaultRenderPipeline;
            previousQuality = QualitySettings.renderPipeline;
            previousAsyncCompilation = ShaderUtil.allowAsyncCompilation;
            savedSettings = true;
            SetSwitch("GAKUMAS_GENERIC_PIPELINE", useGeneric ? "1" : "0");
            generic = LiveSongConfig.Enabled;
            if (generic)
            {
                LiveSongConfig.Reset();
                SavePreviewState();
            }
            else ApplyDefaultSwitches();
            playbackFps = generic ? (float)LiveSongConfig.Current.fps : 30f;
            freeCamEnabled = false;
            currentFrame = generic ? 0 : Mathf.Clamp(currentFrame, 0, TotalFrames-1);
            QualitySettings.globalTextureMipmapLimit = generic ? previousMipLimit : lowVramMode ? 1 : 0;
            SetupLocalPipeline();

            string outDir = generic ? LiveSongConfig.Current.outputPath : @"D:\uma\render-out\live_inspector_tmp";
            Directory.CreateDirectory(outDir);

            ctx = new LiveContext
            {
                RootDir = generic ? Path.GetFullPath(Path.Combine(Application.dataPath, "../..")) : RootDir,
                DataDir = generic ? LiveSongConfig.Current.dataDir : Path.Combine(RootDir, "data"),
                OutDir = outDir,
                RenderWidth = RenderW,
                RenderHeight = RenderH,
                Fps = generic ? LiveSongConfig.Current.fps : 30.0,
                TotalFrames = TotalFrames,
                Bundles = new Dictionary<string, AssetBundle>(),
                ManagedActorMaterials = new List<Material>()
            };

            modules = generic ? GenericStage.Modules(ctx) : new ILiveModule[]
            {
                new M1_RigCameraSyncModule(),
                new M4_GentleSwingModule(),
                new M3_MicrophoneModule(),
                new M2_ActorMaterialModule(),
                new M5_StageLightsModule(),
                new M8_StageMonitorModule(),
                new M6_StageBackdropVolumeModule(),
                new M7_CrowdAndBeamsModule(),
            };
            Array.Sort(modules, (a, b) => a.Order.CompareTo(b.Order));

            foreach (var m in modules)
                m.Initialize(ctx);

            var cam = ctx.MainCamera;
            if (!generic && GakumasNativeFogRendererFeature.Enabled)
                GakumasNativeFogRendererFeature.SetCameraActors(cam, ctx.ActorRenderers, ctx.MicRenderer);

            cam.aspect = (float)RenderW / RenderH;
            var camData = cam.GetUniversalAdditionalCameraData();
            camData.renderPostProcessing = !generic;
            camData.renderShadows = true;

            if (cam.targetTexture != null)
            {
                var original=cam.targetTexture;
                cam.targetTexture=null;
                original.Release();
                DestroyImmediate(original);
            }
            hdrRT = new RenderTexture(RenderW, RenderH, 24, RenderTextureFormat.ARGBHalf);
            hdrRT.Create();
            cam.targetTexture = hdrRT;
            cam.allowHDR = true;
            cam.clearFlags = CameraClearFlags.SolidColor;
            if (!generic) cam.backgroundColor = new Color(0.20f, 0.28f, 0.60f);

            if (ctx.ActorRenderers != null)
            {
                foreach (var r in ctx.ActorRenderers)
                {
                    if (r == null) continue;
                    r.updateWhenOffscreen = true;
                }
            }

            if (generic) BindConsole();
            else FinalPropsEnv.Initialize(ctx);

            initialized = true;
            lastEvaluatedFrame = -1;
            lastRenderedFrame = -1;
            statusMessage = "已加载完成。可在 Scene 视图自由飞行，或勾选「自由视角覆盖主画面」。";
            EvaluateAndRender(currentFrame, true);
            if (!generic && ctx.MainCamera != null) SyncSceneViewToCamera(ctx.MainCamera);
        }
        catch (Exception e)
        {
            statusMessage = "加载失败: " + e.Message;
            Debug.LogError("[LiveInspector] Init failed: " + e);
            CleanupAll();
        }
    }

    void SetupLocalPipeline()
    {
        ShaderUtil.allowAsyncCompilation = false;
        rendererData = Instantiate(AssetDatabase.LoadAssetAtPath<UniversalRendererData>(
            "Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
        rendererData.renderingMode = RenderingMode.ForwardPlus;

        if (generic) GenericStage.Install(rendererData);
        else if (GakumasNativeFogRendererFeature.Enabled)
            rendererData.rendererFeatures.Add(CreateInstance<GakumasNativeFogRendererFeature>());

        if (!generic && GakumasNativeDoFRendererFeature.Enabled)
        {
            nativeDoF = CreateInstance<GakumasNativeDoFRendererFeature>();
            rendererData.rendererFeatures.Add(nativeDoF);
        }

        nativeGradingInstalled = false;
        if (!generic && GakumasBakedGradingRendererFeature.Enabled)
        {
            rendererData.rendererFeatures.Add(CreateInstance<GakumasBakedGradingRendererFeature>());
            nativeGradingInstalled = true;
        }

        urpAsset = UniversalRenderPipelineAsset.Create(rendererData);
        urpAsset.supportsHDR = true;
        urpAsset.msaaSampleCount = 1;
        urpAsset.shadowDistance = 50f;
        urpAsset.maxAdditionalLightsCount = 8;
        GraphicsSettings.defaultRenderPipeline = urpAsset;
        QualitySettings.renderPipeline = urpAsset;
    }

    void EvaluateAndRender(int frameIndex, bool forceReEvaluate = true)
    {
        if (!initialized || ctx == null || ctx.MainCamera == null) return;
        double tt = Seconds(frameIndex);

        bool sample=forceReEvaluate || lastEvaluatedFrame!=frameIndex;
        if (sample)
        {
            foreach (var m in modules)
            {
                m.EvaluateFrame(ctx,frameIndex,tt);
                if(generic && m is M1_RigCameraSyncModule && lastEvaluatedFrame>=0)
                    CaptureView();
            }
            if(generic)
            {
                if(lastEvaluatedFrame<0) CaptureView();
                CacheLighting();
                TimelineSamples++;
            }

            if (!generic) FinalPropsEnv.Evaluate(frameIndex);

            if (ctx.ActorRenderers != null)
            {
                foreach (var r in ctx.ActorRenderers)
                    if (r != null) r.forceMatrixRecalculationPerRender = true;
            }
            lastEvaluatedFrame = frameIndex;
        }

        var c = ctx.MainCamera;
        if(generic) PrepareView();
        else if (freeCamEnabled)
        {
            c.transform.position = freeCamPos;
            c.transform.rotation = freeCamRot;
            c.fieldOfView = freeCamFov;
        }

        Vector3 cp = c.transform.position;
        if (float.IsFinite(cp.x) && float.IsFinite(cp.y) && float.IsFinite(cp.z))
            Shader.SetGlobalVector("_CameraPos", new Vector4(cp.x, cp.y, cp.z, 1f));

        var camData = c.GetUniversalAdditionalCameraData();
        if (generic) GenericStage.Evaluate(ctx,frameIndex,Effects.DoF,Effects,sample,Views.ShotKey(ctx.CurrentShotName));
        else if (GakumasNativeDoFRendererFeature.Enabled)
        {
            if (enableDof) GakumasNativeDoFRendererFeature.SetFrame(c, frameIndex, ctx.GlobalVolumeProfile);
            else GakumasNativeDoFRendererFeature.ResetFrames();
        }

        if (!generic) VolumeManager.instance.Update(c.transform, camData != null ? camData.volumeLayerMask : 0);

        if (!generic && GakumasBakedGradingRendererFeature.Enabled && nativeGradingInstalled)
        {
            TrimGradingCache(16);
            float gain = Mathf.Pow(2f, VolumeManager.instance.stack.GetComponent<ColorAdjustments>().postExposure.value);
            bool native = GakumasBakedGradingRendererFeature.SetFrame(c, frameIndex, gain);
            camData.renderPostProcessing = !native;
        }

        if (!generic && enableStageVfx && !freeCamEnabled)
            FinalStageVfx.Apply(c, frameIndex);

        c.enabled = true;
        try
        {
            if(generic) GenericTemporalAA.Render(c,frameIndex,Views.ShotKey(ctx.CurrentShotName));
            else c.Render();
        }
        finally { c.enabled = false; }

        lastRenderedFrame = frameIndex;
        if (forceReEvaluate && !generic) SceneView.RepaintAll();
    }

    void TrimGradingCache(int maxKeep)
    {
        try
        {
            var field = typeof(GakumasBakedGradingRendererFeature).GetField("cache", BindingFlags.Static | BindingFlags.NonPublic);
            if (field == null) return;
            var dict = field.GetValue(null) as System.Collections.IDictionary;
            if (dict == null || dict.Count <= maxKeep) return;
            var keys = new List<object>();
            foreach (var k in dict.Keys) keys.Add(k);
            int removeCount = keys.Count - maxKeep;
            for (int i = 0; i < removeCount; i++)
            {
                if (dict[keys[i]] is IDisposable disp) disp.Dispose();
                dict.Remove(keys[i]);
            }
            if (maxKeep == 0)
            {
                Resources.UnloadUnusedAssets();
                GC.Collect();
            }
        }
        catch { }
    }

    void CleanupAll()
    {
        if (!savedSettings) return;
        isPlaying = false;
        initialized = false;
        lastRenderedFrame = -1;

        if(generic) ReleaseConsole();
        else try { FinalStageVfx.Cleanup(); } catch { }
        try { GakumasNativeDoFRendererFeature.ResetFrames(); } catch { }
        if (nativeDoF != null) { try { nativeDoF.Dispose(); } catch { } nativeDoF = null; }

        if (modules != null && ctx != null)
        {
            for (int i = modules.Length - 1; i >= 0; i--)
            {
                try { modules[i].Cleanup(ctx); } catch(Exception e) { if(generic) ReportCleanup(e); }
            }
        }
        modules = null;
        if (generic)
        {
            try { GenericStage.Cleanup(); } catch (Exception e) { ReportCleanup(e); }
            RestorePreviewState();
            if (ctx?.Rig?.Root != null) DestroyImmediate(ctx.Rig.Root);
        }

        if (hdrRT != null)
        {
            if (ctx != null && ctx.MainCamera != null && ctx.MainCamera.targetTexture == hdrRT)
                ctx.MainCamera.targetTexture = null;
            hdrRT.Release();
            DestroyImmediate(hdrRT);
            hdrRT = null;
        }

        ctx = null;
        GraphicsSettings.defaultRenderPipeline = previousGraphics;
        QualitySettings.renderPipeline = previousQuality;
        QualitySettings.globalTextureMipmapLimit = previousMipLimit;
        ShaderUtil.allowAsyncCompilation = previousAsyncCompilation;
        foreach (var entry in previousEnvironment)
            Environment.SetEnvironmentVariable(entry.Key, entry.Value, EnvironmentVariableTarget.Process);
        previousEnvironment.Clear();
        generic = savedSettings = false;
        if (urpAsset != null) { DestroyImmediate(urpAsset); urpAsset = null; }
        if (rendererData != null) { DestroyImmediate(rendererData); rendererData = null; }
    }
}
