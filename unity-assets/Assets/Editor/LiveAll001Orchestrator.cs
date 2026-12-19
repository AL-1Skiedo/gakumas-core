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
using RgbBytes = Unity.Collections.NativeArray<byte>;

// =============================================================================
// M9-Unity · 全模块合流编排器  (batchmode: -executeMethod LiveAll001Orchestrator.RunPreview
//                                                        / LiveAll001Orchestrator.RunRange)
// -----------------------------------------------------------------------------
// 职责：把 Wave 3 全部已签收模块按确定性 Order 装配成单一 ILiveModule 链，
//   逐帧 EvaluateFrame 后手动 camera.Render() 出 1280x544 PNG 序列。
//
//   严格装配顺序（由各模块 Order 字段保证，本文件只排序 + 硬断言）：
//     M1(10) → M4(20) → M3(30) → M2(40) → M5(50) → M6(60) → M7(70)
//   该顺序同时满足跨模块数据依赖：
//     M4 依赖 ctx.Rig.body（M1 装配）；M3 依赖 ctx.Rig（M1）；
//     M2 依赖 ctx.ActorRenderers(M1) 与 ctx.MicRenderer(M3)；
//     M5 依赖 ctx.ManagedActorMaterials(M2)；M6 依赖 M5.stageRoot(M5)；
//     M7 依赖 ctx.StageAvgLightColor/StageLightBoost(M5/M6)。
//
//   M4 血泪教训：batchmode 手动 camera.Render() 会复用上一帧蒙皮矩阵，
//     必须对角色全部 SkinnedMeshRenderer 强制
//     forceMatrixRecalculationPerRender=true（每帧）+ updateWhenOffscreen=true
//     + 扩大 localBounds（初始化一次）。
//
//   M1 血泪教训：确定性时间轴 tt = frameIndex / 30.0，禁止 Time.deltaTime 累加。
//
//   渲染输出：1280x544 PNG 序列直接写 D:\uma\render-out\m9-preview\frames\
//   （预览阶段），RunRange 可经环境变量 / 命令行参数指定 startFrame/endFrame/outDir。
//
//   严格隔离：不改 ILiveModule.cs / M1..M7 源码 / Shader；不写 C 盘；不删除文件。
// =============================================================================
public static class LiveAll001Orchestrator
{
    // ---- 7 个权威时刻：time -> frame（tt = frame/30.0） ----
    [Serializable] public class MomentDef { public double time; public int frame; public string refName; }
    static readonly MomentDef[] MOMENTS =
    {
        new MomentDef { time = 0.5,  frame = 15,  refName = "f02-0.5.png"  },
        new MomentDef { time = 5.0,  frame = 150, refName = "f02-5.0.png"  },
        new MomentDef { time = 8.4,  frame = 252, refName = "f02-8.4.png"  },
        new MomentDef { time = 9.9,  frame = 297, refName = "f02-9.9.png"  },
        new MomentDef { time = 13.2, frame = 396, refName = "f02-13.2.png" },
        new MomentDef { time = 18.5, frame = 555, refName = "f02-18.5.png" },
        new MomentDef { time = 26.0, frame = 780, refName = "f02-26.0.png" },
    };

    // 预览两个连续窗（覆盖全部 7 个权威时刻）
    [Serializable] public class WindowDef { public int startFrame; public int endFrameExclusive; public string tag;
        [NonSerialized] public int engineId=-1;
        [NonSerialized] public float engineDt;
        [NonSerialized] public double unscaledDt=double.NaN;
    }
    static readonly WindowDef[] PREVIEW_WINDOWS =
    {
        new WindowDef { startFrame = 0,   endFrameExclusive = 300, tag = "winA" }, // 0.0s-10.0s
        new WindowDef { startFrame = 360, endFrameExclusive = 810, tag = "winB" }, // 12.0s-27.0s
    };

    [Serializable] public class MomentStat
    {
        public int frame; public double time; public string refName; public string png;
        public int magentaPx, blackPx, pureWhitePx, nonzeroPx, totalPx;
        public float[] meanRGB, maxRGB;
    }

    [Serializable] public class RenderManifest
    {
        public string module = "M9_LiveAll001Orchestrator";
        public string outDir;
        public int renderWidth, renderHeight;
        public int outputWidth, outputHeight, supersample, cropTop, cropBottom;
        public double fps;
        public List<string> moduleOrder = new List<string>();
        public List<WindowDef> windows = new List<WindowDef>();
        public int totalFramesRendered;
        public List<string> missingFrames = new List<string>();
        public List<MomentStat> moments = new List<MomentStat>();
        public List<string> logs = new List<string>();
        public bool allModulesInitialized;
        public bool allModulesCleanedUp;
    }

    static string Root => Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
    static LiveContext ctx;
    static ILiveModule[] modules;
    static RenderTexture rt;
    static RenderManifest manifest = new RenderManifest();
    static bool runStarted;

    // ---- Neon R2 光能预算标定（合流后置协调，不改 M5/M6 源码） ----
    // 缓存引用：全局 Bloom / M5 41 组灯 / M6 自发光材质（moodDome / LED 点阵 / 背景）
    static Bloom bloomOv;
    static readonly List<Light> m5RigLights = new List<Light>();
    static Material moodDomeMat, ledDotMat;
    static readonly List<Material> backdropEmissionMats = new List<Material>();

    // Neon R2：M5 主控基线（HDR RT 下需更高；亮场段照亮 45/40 灯镜头）
    const float M5_LIGHT_MASTER          = 2.0f;
    // Neon xHigh RC-1：moodDome 已去硬下限，orchestrator 不再额外压（1.0 = 让 M6 新逻辑生效）
    const float MOOD_DOME_MASTER         = 1.0f;
    const float LED_DOT_MASTER           = 1.0f;
    const float BACKDROP_EMISSION_MASTER = 1.0f;

    // ---- 环境光：演唱会暗场氛围底光（HDR RT 下需更高补偿） ----
    static Vector3 AMBIENT = new Vector3(0.55f, 0.60f, 0.85f);

    // ---- Neon R2 标定旋钮环境变量覆盖（扫描调参用，Wave 4 复用） ----
    static float EnvF(string key, float def)
    {
        string v = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrEmpty(v)) return def;
        float r;
        return float.TryParse(v, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out r) ? r : def;
    }

    // ---- 预览入口（两个连续窗） ----
    public static void RunPreview()
    {
        RunInternal(PREVIEW_WINDOWS.ToList(), @"D:\uma\render-out\m9-preview");
    }

    // ---- 分段渲染入口（Wave 4 复用；环境变量或命令行参数） ----
    public static void RunRange()
    {
        int start = ReadInt("M9_START_FRAME", "CHUNK_START_FRAME", "-startFrame", 0);
        int end   = ReadInt("M9_END_FRAME",   "CHUNK_END_FRAME",   "-endFrame",   300);
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\m9-preview");
        if (end <= start) throw new ArgumentException("RunRange: endFrame(" + end + ") <= startFrame(" + start + ")");
        RunInternal(new List<WindowDef> { new WindowDef { startFrame = start, endFrameExclusive = end, tag = "range" } }, outDir);
    }

    // ---- 7 时刻快速探针（标定用：单次会话只渲 7 帧，避免 7× 模块重初始化） ----
    public static void RunMoments()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\m9-moments");
        var wins = new List<WindowDef>();
        foreach (var m in MOMENTS)
            wins.Add(new WindowDef { startFrame = m.frame, endFrameExclusive = m.frame + 1, tag = "moment_" + m.frame });
        RunInternal(wins, outDir);
    }

    // ---- R8 DoF 定点复验：13 个关键帧（6 失焦重点 + 7 基线防回归） ----
    public static void RunR8()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\m9-r8-dof-fix");
        int[] frames = { 2358, 2375, 2391, 4533, 4560, 4605, 15, 150, 252, 297, 396, 555, 780 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "r8_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod3-R1 舞台灯光与 VFX：13 帧定点复验（与 RunR8 同帧集） ----
    public static void RunMod3()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod3-lighting-vfx-r1");
        int[] frames = { 2358, 2375, 2391, 4533, 4560, 4605, 15, 150, 252, 297, 396, 555, 780 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod3_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod1 麦克风定点复验：10 个持麦/特写帧 ----
    public static void RunMod1()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod1-mic-fix");
        int[] frames = { 252, 297, 396, 780, 2358, 2375, 2391, 4533, 4560, 4605 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod1_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod2 v2 人物 Shader 深度复刻：4 帧实拍验证（蓝图 §3.1 Step 3 交付） ----
    public static void RunMod2V2()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod2_v2_r1");
        int[] frames = { 2375, 15, 555, 2100 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod2v2_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod2 v2 R2（修复 _MultiplyColor 黑 + 相机空间主光转换） ----
    public static void RunMod2V2R2()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod2_v2_r2");
        int[] frames = { 2375, 15, 555, 2100 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod2v2r2_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod2 v2 R3（修复 Blend Zero Zero 纯黑：渲染状态不读源材质） ----
    public static void RunMod2V2R3()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod2_v2_r3");
        int[] frames = { 2375, 15, 555, 2100 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod2v2r3_" + f });
        RunInternal(wins, outDir);
    }

    // ---- Mod2 v2 R4（曝光与色彩曲线标定：去 +2EV 硬提亮、URP ACES 柔化映射） ----
    public static void RunMod2V2R4()
    {
        string outDir = ReadString("M9_OUT_DIR", "CHUNK_OUT_DIR", "-outDir", @"D:\uma\render-out\mod2_v2_r4");
        int[] frames = { 2375, 15, 555, 2100 };
        var wins = new List<WindowDef>();
        foreach (var f in frames)
            wins.Add(new WindowDef { startFrame = f, endFrameExclusive = f + 1, tag = "mod2v2r4_" + f });
        RunInternal(wins, outDir);
    }

    static int ReadInt(string envA, string envB, string cli, int def)
    {
        string v = Environment.GetEnvironmentVariable(envA);
        if (string.IsNullOrEmpty(v)) v = Environment.GetEnvironmentVariable(envB);
        if (string.IsNullOrEmpty(v)) v = ReadCliValue(cli);
        return string.IsNullOrEmpty(v) ? def : int.Parse(v);
    }

    static string ReadString(string envA, string envB, string cli, string def)
    {
        string v = Environment.GetEnvironmentVariable(envA);
        if (string.IsNullOrEmpty(v)) v = Environment.GetEnvironmentVariable(envB);
        if (string.IsNullOrEmpty(v)) v = ReadCliValue(cli);
        return string.IsNullOrEmpty(v) ? def : v;
    }

    static string ReadCliValue(string key)
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == key && i + 1 < args.Length) return args[i + 1];
            if (a.StartsWith(key + "=", StringComparison.Ordinal)) return a.Substring(key.Length + 1);
        }
        return null;
    }

    static readonly Dictionary<int,double> sampleTimes=new Dictionary<int,double>();
    static int captureId=-1;
    public static int EngineCaptureId => captureId;
    // Production samples and the terminal retry run in different Editor processes.
    // No environment switch grants success to a pending/rejected sequence.
    enum SamplePurpose { Legacy, Isolated, RetryLast }
    static SamplePurpose purpose;
    static bool finalRetryRan;
    static bool filmStream;
    // The production runner verifies the actual display PNG and full-resolution
    // warning image. Other diagnostic runs keep the independent retry contract.
    static bool VerifyDisplay => filmStream || (purpose==SamplePurpose.Isolated && (manifest.supersample==1 || manifest.supersample==2)
        && Environment.GetEnvironmentVariable("GAKUMAS_VERIFY_DISPLAY")=="1");

    // Keep the complete timing, post, camera, and warning/error logs. Sample only
    // high-volume informational geometry messages after the first saved frame.
    sealed class FilmLog : ILogHandler
    {
        readonly ILogHandler original;
        static readonly string[] verbose = { "[GenericCast] frame=", "[GenericStage] f=", "[PropPose] t=",
            "[FaceLayer] frame=", "[CastForward] frame=", "[GenericParticles] t=", "[StageSkyDraw] source=", "[GenericFlares] f=" };
        public FilmLog(ILogHandler original) { this.original=original; }
        public void LogException(Exception ex, UnityEngine.Object owner) => original.LogException(ex,owner);
        public void LogFormat(LogType type, UnityEngine.Object owner, string format, params object[] args)
        {
            if (type==LogType.Log && captureId>0 && format=="{0}" && args?.Length==1 && args[0] is string line)
                foreach (string prefix in verbose)
                    if (line.StartsWith(prefix,StringComparison.Ordinal)) return;
            original.LogFormat(type,owner,format,args);
        }
    }
    public static void RunIsolatedSamples() => RunIsolated(SamplePurpose.Isolated);
    public static void RunSampleRetry() => RunIsolated(SamplePurpose.RetryLast);
    static void RunIsolated(SamplePurpose requested)
    {
        if (purpose!=SamplePurpose.Legacy || runStarted) throw new InvalidOperationException("Fresh process required");
        purpose=requested;
        filmStream=requested==SamplePurpose.Isolated && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_FRAME_STREAM"));
        var trace=Application.GetStackTraceLogType(LogType.Log);
        var handler=Debug.unityLogger.logHandler;
        float originalStep=Time.fixedDeltaTime;
        bool stepChanged=false;
        try
        {
            var song=LiveSongConfig.Enabled ? LiveSongConfig.Current : null;
            if(song!=null && song.fixedStepRate>0)
            {
                if(song.fixedStepRate!=song.fps) throw new InvalidDataException("Sample and physics rates differ");
                Time.fixedDeltaTime=1f/song.fixedStepRate;
                stepChanged=true;
                Debug.Log(FormattableString.Invariant($"[M9] fixedStepRate={song.fixedStepRate} fixedDeltaTime={Time.fixedDeltaTime:R}"));
            }
            if (filmStream)
            {
                Application.SetStackTraceLogType(LogType.Log,StackTraceLogType.None);
                Debug.unityLogger.logHandler=new FilmLog(handler);
            }
            RunSamples();
        }
        finally
        {
            if(stepChanged)Time.fixedDeltaTime=originalStep;
            if (filmStream)
            {
                Debug.unityLogger.logHandler=handler;
                Application.SetStackTraceLogType(LogType.Log,trace);
            }
            filmStream=false;
            purpose=SamplePurpose.Legacy;
        }
    }
    public static void RunSamples()
    {
        if (!LiveSongConfig.Enabled) throw new InvalidOperationException("Sample schedule requires generic pipeline");
        var song=LiveSongConfig.Current;
        string csv=Environment.GetEnvironmentVariable("GAKUMAS_SAMPLE_SCHEDULE");
        var windows=new List<WindowDef>();
        var culture=System.Globalization.CultureInfo.InvariantCulture;
        int width=0,prior=-1;
        sampleTimes.Clear();
        try
        {
            foreach(var line in File.ReadLines(csv))
            {
                // Existing files contain seconds only. Engine captures carry
                // sequence ID, director time, engine delta and expected pose.
                var fields=line.Split('\t');
                if(width==0)width=fields.Length;
                if(fields.Length!=width || (width!=1 && width!=4 && width!=5))
                    throw new InvalidDataException("Mixed or invalid sample columns");
                bool engine=width>=4;
                double t=double.Parse(fields[engine?1:0],culture);
                if(!double.IsFinite(t) || t<0)throw new InvalidDataException(line);
                int frame=checked((int)Math.Round(t*song.fps));
                if(frame>=song.totalFrames)throw new InvalidDataException(line);
                var w=new WindowDef{startFrame=frame,endFrameExclusive=frame+1,tag="sample"};
                if(engine)
                {
                    w.engineId=int.Parse(fields[0],culture);
                    w.engineDt=float.Parse(fields[2],culture);
                    if(w.engineId<=prior || !(w.engineDt>=0) || !float.IsFinite(w.engineDt) ||
                       frame!=int.Parse(fields[3],culture))throw new InvalidDataException(line);
                    // Optional fifth column: unscaled elapsed seconds for VideoTimeUpdateMode.UnscaledGameTime.
                    if(width==5)
                    {
                        w.unscaledDt=double.Parse(fields[4],culture);
                        if(!double.IsFinite(w.unscaledDt) || w.unscaledDt<0)throw new InvalidDataException(line);
                    }
                    prior=w.engineId;
                }
                sampleTimes.Add(engine?w.engineId:frame,t);
                windows.Add(w);
            }
            if(windows.Count==0)throw new InvalidDataException("Empty sample schedule");
            RunInternal(windows,song.outputPath);
        }
        finally { captureId=-1;sampleTimes.Clear(); }
    }

    static void RunInternal(List<WindowDef> windows, string outDir)
    {
        try
        {
            if (runStarted) return;
            runStarted = true;

            Directory.CreateDirectory(outDir);
            manifest.outDir = outDir;
            var song = LiveSongConfig.Enabled ? LiveSongConfig.Current : null;
            if(song!=null)presentation=new LivePresentation(song);
            manifest.renderWidth = song?.width ?? 1280;
            manifest.renderHeight = song?.height ?? 544;
            manifest.fps = song?.fps ?? 30.0;
            manifest.windows = windows;
            Debug.Log("[M9] outDir=" + outDir + " windows=" + windows.Count);

            // ---- URP 管线（M2/M5/M6 依赖 URP；无独立 Volume，M6 自建/接管） ----
            SetupPipeline();

            // ---- LiveContext ----
            ctx = new LiveContext
            {
                RootDir = Root,
                DataDir = Path.Combine(Root, "data"),
                OutDir = outDir,
                RenderWidth = manifest.renderWidth,
                RenderHeight = manifest.renderHeight,
                Fps = manifest.fps,
                TotalFrames = song?.totalFrames ?? 4660,
                Bundles = new Dictionary<string, AssetBundle>(),
                ManagedActorMaterials = new List<Material>()
            };

            // ---- 装配模块（按 Order 确定性排序） ----
            modules = LiveSongConfig.Enabled ? GenericStage.Modules(ctx) : new ILiveModule[]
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

            var orderIds = modules.Select(m => m.Id).ToArray();
            string expected = "M1,M4,M3,M2,M5,M8,M6,M7";
            string actual = string.Join(",", orderIds);
            if (!LiveSongConfig.Enabled && actual != expected)
                throw new InvalidOperationException("M9 module order mismatch: " + actual + " (expected " + expected + ")");
            foreach (var m in modules) manifest.moduleOrder.Add(m.Id + "(" + m.Order + ")");
            Debug.Log("[M9] module order = " + actual);

            // ---- 逐个 Initialize（顺序已保证依赖） ----
            foreach (var m in modules)
            {
                m.Initialize(ctx);
                Debug.Log("[M9] initialized " + m.Id);
            }
            if (ctx.Rig == null && (ctx.CastNodes==null || ctx.CastNodes.Length==0)) throw new InvalidOperationException("M9: M1 failed to assemble Rig");
            if (ctx.MainCamera == null) throw new InvalidOperationException("M9: M1 failed to create camera");
            manifest.allModulesInitialized = true;

            // ---- 相机补 URP 附加数据 ----
            var cam = ctx.MainCamera;
            if (GakumasNativeFogRendererFeature.Enabled)
                GakumasNativeFogRendererFeature.SetCameraActors(cam, ctx.ActorRenderers, ctx.MicRenderer);
            cam.aspect = (float)ctx.RenderWidth / ctx.RenderHeight;
            var camData = cam.GetUniversalAdditionalCameraData();
            camData.renderPostProcessing = true;
            camData.renderShadows = true;

            // Neon R2 P1 (RC-4)：M1 创建的 RT 是 ARGB32 (LDR)，会在 Bloom/ACES 前
            // 把 HDR 截断到 [0,1]，导致全片 maxRGB 锁顶 0.84。此处重建 HDR RT
            // (ARGBHalf)，让 URP 后处理拿到真实 Linear HDR，PNG 输出时再转 LDR。
            var m1rt = cam.targetTexture;
            if (m1rt != null) { m1rt.Release(); UnityEngine.Object.DestroyImmediate(m1rt); }
            var hdrRT = new RenderTexture(ctx.RenderWidth, ctx.RenderHeight, 24, RenderTextureFormat.ARGBHalf);
            hdrRT.Create();
            cam.targetTexture = hdrRT;
            cam.allowHDR = true;
            rt = hdrRT;
            if(!rt.IsCreated() || rt.width!=ctx.RenderWidth || rt.height!=ctx.RenderHeight)
                throw new InvalidOperationException("Camera target does not match the requested raster");
            var output=Task004DisplayPngExporter.Layout(rt);
            manifest.outputWidth=output.width;
            manifest.outputHeight=output.height;
            manifest.cropTop=manifest.cropBottom=output.trim;
            manifest.supersample=Task004DisplayPngExporter.Box2 ? 2 : 1;
            Debug.Log($"[M9] HDR={rt.width}x{rt.height} format={rt.format} ss={manifest.supersample} crop={output.trim}+{output.trim} PNG={output.width}x{output.height}");

            // Neon xHigh RC-3：氛围底光由相机 clearColor 提供（深靛暗场背景）
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = LiveSongConfig.Enabled ? Color.black : new Color(
                EnvF("M9_CLEAR_R", 0.20f),
                EnvF("M9_CLEAR_G", 0.28f),
                EnvF("M9_CLEAR_B", 0.60f));

            // ---- M4 血泪教训（初始化期）：强制离屏更新 + 扩大局部包围盒 ----
            ForceSkinnedOffscreen();

            // ---- Neon R2：初始化后缓存光能引用（用于合流后置标定） ----
            if (!LiveSongConfig.Enabled)
            {
                CacheLightBudgetRefs();
                FinalPropsEnv.Initialize(ctx);
            }
            else
            {
                manifest.renderWidth=ctx.RenderWidth;
                manifest.renderHeight=ctx.RenderHeight;
                manifest.fps=ctx.Fps;
            }

            // ---- 首帧预热（确定性修复） ----
            // batchmode 下「首次 camera.Render()」非确定性（shader 编译 / 阴影烘焙 /
            // 材质首绑 / Volume 首帧状态），已实测同一配置两次渲染 f015 99% 像素不同、
            // 而后续帧字节一致。故在保存任何帧之前，先对首个帧做一次丢弃式渲染，
            // 使后续所有已保存帧（含首帧）字节级确定，MP4 首帧不再闪烁。
            WarmupRender(windows);
            if (LiveSongConfig.Enabled)
            {
                GenericTemporalAA.Reset();
                GenericTemporalAA.ClearStatistics();
                GenericDeferredFeature.InvalidateHistory();
            }

            // ---- 渲染各窗 ----
            if(LiveSongConfig.Enabled && Environment.GetEnvironmentVariable("GAKUMAS_LOGIC_PATROL")=="1")
            {
                using(var file=new StreamWriter(Path.Combine(ctx.OutDir,"logic.tsv")))
                {
                    file.WriteLine("frame\tshot\tactor\tseatFrame\tseats\tsticks\tlamps\temitters\tprojections\tribbons\tcontactsResidual\tmaxDepth\tfaceLayerWeight\tmotionEffects");
                    object Value(string key)=>ctx.ModuleMetrics.TryGetValue(key,out object item)?item:null;
                    for(int f=0;f<ctx.TotalFrames;f++)
                    {
                        foreach(var m in modules)m.EvaluateFrame(ctx,f,f/ctx.Fps);
                        GenericStage.Evaluate(ctx,f);
                        file.WriteLine(string.Join("\t", f,ctx.CurrentShotName,ctx.CurrentActorFrame,Value("seatFrame"),Value("seats"),Value("sticks"),ctx.StageLitLights,Value("emitters"),Value("projections"),Value("ribbons"),Value("M4.residualPairs"),Value("M4.maxOverlapMeters"),Value("M1.faceLayerWeight"),Value("M1.motionEffects")));
                    }
                }
                GenericTemporalAA.Reset();
                GenericDeferredFeature.InvalidateHistory();
            }
            int total = 0;
            foreach (var w in windows)
                total += (w.endFrameExclusive - w.startFrame);
            manifest.totalFramesRendered = 0;

            var token=Environment.GetEnvironmentVariable("GAKUMAS_FRAME_STREAM");
            var stream=purpose==SamplePurpose.Isolated && !string.IsNullOrEmpty(token)
                ? new FrameStream(outDir,token) : null;
            using var timings=Environment.GetEnvironmentVariable("GAKUMAS_FRAME_TIMINGS")=="1"
                ? new StreamWriter(Path.Combine(outDir,"frame-times.tsv")){ AutoFlush=true } : null;
            timings?.WriteLine("frame\tseconds\twallMs\twaitMs\trenderWidth\trenderHeight\toutputWidth\toutputHeight");
            var timer=timings!=null ? new System.Diagnostics.Stopwatch() : null;
            var guard=Environment.GetEnvironmentVariable("GAKUMAS_MEMORY_GUARD")=="1"
                ? Path.Combine(outDir,"stream","failure.txt") : null;
            // Allocate the reusable CPU surface only for schedules with an RGB consumer.
            if (diagnosticRgb || MOMENTS.Any(m=>{
                double frame=Math.Round(m.time*ctx.Fps);
                return windows.Any(w=>frame>=w.startFrame && frame<w.endFrameExclusive);
            })) EnsureRgb();
            LiveFrameMemory.Start(outDir);
            foreach (var w in windows)
            {
                Debug.Log("[M9] render window " + w.tag + " [" + w.startFrame + "," + w.endFrameExclusive + ")");
                for (int i = w.startFrame; i < w.endFrameExclusive; i++)
                {
                    timer?.Restart();
                    if(guard!=null && File.Exists(guard))throw new IOException(File.ReadAllText(guard));
                    stream?.WaitForSlot(w.engineId,i);
                    LiveFrameMemory.Begin(i);
                    double waitMs=stream!=null && timer!=null ? timer.Elapsed.TotalMilliseconds : 0;
                    timer?.Restart();
                    double tt = i / ctx.Fps;   // M1 血泪教训：确定性帧时间，禁止 Time.deltaTime 累加
                    captureId=w.engineId;
                    if (sampleTimes.TryGetValue(captureId>=0 ? captureId : i,out var exact))
                    {
                        tt=exact;
                        if(captureId>=0)LiveSongConfig.SetSample(i,tt,captureId,w.engineDt,w.unscaledDt);
                        else LiveSongConfig.SetSample(i,tt);
                    }
                    var mom = MOMENTS.FirstOrDefault(x => Math.Round(x.time*ctx.Fps) == i);
                    RenderFrame(i, tt, mom != null, out string pngPath, out MomentStat st);
                    manifest.totalFramesRendered++;

                    // 7 个权威时刻：另存单帧到根目录 + 记录像素统计
                    if (mom != null)
                    {
                        string singleName = "f" + i.ToString("D3") + ".png";
                        File.Copy(pngPath, Path.Combine(outDir, singleName), true);
                        st.png = singleName;
                        st.refName = mom.refName;
                        st.time = mom.time;
                        st.frame = i;
                        manifest.moments.Add(st);
                        Debug.Log("[M9] moment " + singleName + " (" + mom.time + "s) magenta=" + st.magentaPx
                            + " white=" + st.pureWhitePx + " black=" + st.blackPx);
                    }

                    stream?.Publish(i,pngPath);
                    LiveFrameMemory.End();
                    if(timings!=null)
                        timings.WriteLine(FormattableString.Invariant($"{i}\t{tt:R}\t{timer.Elapsed.TotalMilliseconds:R}\t{waitMs:R}\t{rt.width}\t{rt.height}\t{output.width}\t{output.height}"));
                    if ((i % 50) == 0) Debug.Log("[M9] rendered frame " + i + " (tt=" + tt.ToString("0.00") + ")");
                }
            }
            LiveFrameMemory.Close();
            Debug.Log("[M9] total frames rendered = " + manifest.totalFramesRendered);
            if (LiveSongConfig.Enabled && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_TAA_QA"))) UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
            if (LiveSongConfig.Enabled) Debug.Log($"[GenericTAA] accumulated={GenericTemporalAA.AccumulatedFrames} seed={GenericTemporalAA.SeedFrames} enabled={GenericTemporalAA.Enabled}");

            // Opt-in stream consumers acknowledge actual encoded packets, including flush.
            stream?.Drain();
            // ---- 缺帧核验（对每个窗逐个检查文件存在） ----
            foreach (var w in windows)
                for (int i = w.startFrame; i < w.endFrameExclusive; i++)
                {
                    captureId=w.engineId;
                    string p = FramePath(i);
                    if (stream!=null ? !stream.Verified(i,p) : !File.Exists(p)) manifest.missingFrames.Add(p);
                }

            // ---- 模块报告 ----
            foreach (var m in modules)
            {
                try { m.WriteReport(ctx, outDir); }
                catch (Exception e) { manifest.logs.Add("WriteReport(" + m.Id + ") failed: " + e.Message); }
            }

            // ---- 清理（逆序），再写终态 manifest，确保 allModulesCleanedUp 反映真实状态 ----
            Cleanup();

            File.WriteAllText(Path.Combine(outDir, "render-manifest.json"), JsonUtility.ToJson(manifest, true));
            if((purpose!=SamplePurpose.Legacy || LiveSongConfig.Enabled) && File.Exists(Path.Combine(outDir,"rejected-frames.tsv")))
                throw new InvalidOperationException("Diagnostic sweep failed magenta validation. See rejected-frames.tsv");
            if (purpose!=SamplePurpose.Legacy)
            {
                if (manifest.missingFrames.Count!=0 || !manifest.allModulesInitialized || !manifest.allModulesCleanedUp)
                    throw new InvalidOperationException("Incomplete isolated run");
                if (purpose==SamplePurpose.RetryLast)
                {
                    if (!finalRetryRan) throw new InvalidOperationException("No terminal retry captured");
                    File.WriteAllText(Path.Combine(outDir,"retry-reviewed.txt"),"QA only\n");
                    EditorApplication.Exit(0);
                    return;
                }
                if (File.Exists(Path.Combine(outDir,"pending-retry.tsv")))
                {
                    Debug.LogWarning("[M9] Isolated sequence pending independent retry evidence");
                    EditorApplication.Exit(4);
                    return;
                }
            }
            File.WriteAllText(Path.Combine(outDir, "done.txt"),
                "M9 done\nmoduleOrder=" + actual
                + "\ntotalFramesRendered=" + manifest.totalFramesRendered
                + "\nmissingFrames=" + manifest.missingFrames.Count
                + "\nallModulesInitialized=" + manifest.allModulesInitialized
                + "\nallModulesCleanedUp=" + manifest.allModulesCleanedUp
                + "\nmoments=" + manifest.moments.Count);

            Debug.Log("[M9] DONE totalFrames=" + manifest.totalFramesRendered
                + " missing=" + manifest.missingFrames.Count
                + " moments=" + manifest.moments.Count);

            EditorApplication.Exit(manifest.missingFrames.Count == 0 ? 0 : 2);
        }
        catch (Exception e)
        {
            try
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "failure.txt"), e.ToString());
            }
            catch { }
            Debug.LogError("[M9] FAILED " + e);
            Cleanup();
            EditorApplication.Exit(3);
        }
    }

    // Isolated full schedules only. A new consumer owns a fresh token and directory.
    // No consumer or a mismatched digest fails closed, even if a PNG remains.
    sealed class FrameStream
    {
        const int MaxInflight=32;
        readonly string folder, token;
        readonly List<string> claims=new List<string>();
        int acknowledged;
        public FrameStream(string root,string session)
        {
            folder=Path.Combine(root,"stream");
            token=session;
            if(!Directory.Exists(folder) || File.ReadAllText(Path.Combine(folder,"session"))!=session)
                throw new InvalidDataException("Frame stream session mismatch");
        }
        string Receipt(int i,string suffix) => Path.Combine(folder,i.ToString("D5")+suffix);
        void CheckConsumer()
        {
            if(File.Exists(Path.Combine(folder,"failure.txt"))) throw new IOException("Frame encoder failed");
        }
        void WaitForAck()
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            string path=Receipt(acknowledged,".ack");
            while(!File.Exists(path))
            {
                CheckConsumer();
                if(watch.Elapsed.TotalSeconds>120)throw new TimeoutException("Frame acknowledgement "+acknowledged);
                System.Threading.Thread.Sleep(20);
            }
            if(File.ReadAllText(path)!=claims[acknowledged])throw new InvalidDataException("Frame acknowledgement mismatch "+acknowledged);
            acknowledged++;
        }
        public void WaitForSlot(int engine,int frame)
        {
            CheckConsumer();
            if(engine!=frame || frame!=claims.Count)throw new InvalidDataException("Stream needs dense sample IDs");
            while(claims.Count-acknowledged>=MaxInflight)WaitForAck();
        }
        public void Publish(int i,string png)
        {
            string hash;
            using(var sha=System.Security.Cryptography.SHA256.Create())
            using(var data=File.OpenRead(png))
                hash=BitConverter.ToString(sha.ComputeHash(data)).Replace("-","").ToLowerInvariant();
            string claim=token+"\t"+i+"\t"+hash;
            claims.Add(claim);
            File.WriteAllText(Receipt(i,".partial"),claim,System.Text.Encoding.ASCII);
            File.Move(Receipt(i,".partial"),Receipt(i,".ready"));
        }
        public void Drain(){while(acknowledged<claims.Count)WaitForAck();}
        public bool Verified(int i,string png)
        {
            if(i>=acknowledged || File.ReadAllText(Receipt(i,".ack"))!=claims[i])return false;
            if(!File.Exists(png))return true;
            using(var sha=System.Security.Cryptography.SHA256.Create())
            using(var data=File.OpenRead(png))
                return claims[i]==token+"\t"+i+"\t"+BitConverter.ToString(sha.ComputeHash(data)).Replace("-","").ToLowerInvariant();
        }
    }

    static string FramePath(int i) => Path.Combine(manifest.outDir, "frames", (captureId>=0 ? "sample-"+captureId.ToString("D5") : "frame-"+i.ToString("D4"))+".png");

    static bool diagnosticRgb;
    static Texture2D legacyRgb;
    static byte[] hashRow;
    static void ReleaseRgb()
    {
        EditorApplication.quitting-=ReleaseRgb;
        AssemblyReloadEvents.beforeAssemblyReload-=ReleaseRgb;
        if (legacyRgb) UnityEngine.Object.DestroyImmediate(legacyRgb);
        legacyRgb=null;
        hashRow=null;
    }
    static Texture2D EnsureRgb()
    {
        if (legacyRgb && legacyRgb.width==rt.width && legacyRgb.height==rt.height) return legacyRgb;
        ReleaseRgb();
        legacyRgb=new Texture2D(rt.width,rt.height,TextureFormat.RGB24,false){hideFlags=HideFlags.HideAndDontSave};
        EditorApplication.quitting+=ReleaseRgb;
        AssemblyReloadEvents.beforeAssemblyReload+=ReleaseRgb;
        return legacyRgb;
    }
    static RgbBytes RgbData(Texture2D tex)
    {
        var bytes=tex.GetRawTextureData<byte>();
        if (tex.format!=TextureFormat.RGB24 || bytes.Length!=checked(tex.width*tex.height*3))
            throw new InvalidDataException("Expected tightly packed RGB24");
        return bytes;
    }
    static Color32 ReadRgb(RgbBytes bytes,int offset) =>
        new Color32(bytes[offset],bytes[offset+1],bytes[offset+2],byte.MaxValue);
    static string RgbDigest(Texture2D tex)
    {
        var bytes=RgbData(tex);
        int stride=checked(3*tex.width);
        if (hashRow==null || hashRow.Length!=stride) hashRow=new byte[stride];
        using var hash=System.Security.Cryptography.SHA256.Create();
        for (int offset=0;offset<bytes.Length;offset+=stride)
        {
            RgbBytes.Copy(bytes,offset,hashRow,0,stride);
            hash.TransformBlock(hashRow,0,stride,hashRow,0);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(),0,0);
        return BitConverter.ToString(hash.Hash).Replace("-","");
    }

    // Diagnostic only. Isolate dispersion in the original grading shader on a retry,
    // preserving the submitted frame, LUT, source, exposure and both histories.
    sealed class HighlightCheck : IDisposable
    {
        readonly int frame;
        readonly bool enabled;
        RenderTexture control;
        Texture2D controlCopy;
        GraphicsBuffer constants;
        public HighlightCheck(int number)
        {
            frame=number;
            enabled=LiveSongConfig.Enabled && Environment.GetEnvironmentVariable("GAKUMAS_VERIFY_HDR_HIGHLIGHTS")=="1";
            if(enabled) GenericPostFeature.InspectUber=Inspect;
        }
        void Inspect(CommandBuffer cmd,Material shader,GenericPostFrame sample,RenderTexture source)
        {
            if(sample.Number!=frame || sample.Uber[145].x<=0 || control)return;
            var cb=(Vector4[])sample.Uber.Clone();
            cb[145].x=0;
            constants=new GraphicsBuffer(GraphicsBuffer.Target.Constant,cb.Length,16);
            constants.SetData(cb);
            var props=new MaterialPropertyBlock();
            props.SetConstantBuffer("NativeUber",constants,0,cb.Length*16);
            var desc=source.descriptor;
            desc.depthBufferBits=0;
            desc.graphicsFormat=UnityEngine.Experimental.Rendering.GraphicsFormat.B10G11R11_UFloatPack32;
            control=RenderTexture.GetTemporary(desc);
            cmd.SetRenderTarget(control);
            cmd.DrawProcedural(Matrix4x4.identity,shader,0,MeshTopology.Triangles,3,1,props);
        }
        public void Dispose()
        {
            if(enabled)GenericPostFeature.InspectUber=null;
            if(controlCopy)UnityEngine.Object.DestroyImmediate(controlCopy);
            if(control)RenderTexture.ReleaseTemporary(control);
            constants?.Dispose();
        }
        public void SaveControl(string path)
        {
            if(control) Task004DisplayPngExporter.Write(control,path,null);
        }
        RgbBytes ReadControl(Texture2D tex)
        {
            if(!control || control.width!=tex.width || control.height!=tex.height)return default;
            var saved=RenderTexture.active;
            if(!controlCopy)controlCopy=new Texture2D(tex.width,tex.height,TextureFormat.RGB24,false,true);
            try
            {
                RenderTexture.active=control;
                controlCopy.ReadPixels(new Rect(0,0,tex.width,tex.height),0,0,false);
                return RgbData(controlCopy);
            }
            finally {RenderTexture.active=saved;}
        }
        public bool Confirm(Texture2D tex, int expected=-1)
        {
            if(!enabled)return false;
            foreach(var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                if(r.enabled && r.sharedMaterials.Any(m=>m && (!m.shader || !m.shader.isSupported || m.shader.name=="Hidden/InternalErrorShader")))return false;
            var pixels=RgbData(tex);
            RgbBytes off=default;
            int hits=0,dispersed=0,unresolved=0;
            using(var log=new StreamWriter(Path.Combine(ctx.OutDir,"highlight-check.tsv"),true))
            for(int i=0,offset=0;offset<pixels.Length;i++,offset+=3)
            {
                var p=ReadRgb(pixels,offset);
                if(p.r<=200 || p.b<=200 || p.g>=40)continue;
                ++hits;
                byte green=Task004DisplayPngExporter.EncodeChannel(p.g/255f);
                log.Write($"{frame}\t{i}\t{p.r}\t{p.g}\t{p.b}\t{green}");
                // A linear RGB24 bin can straddle the sRGB cutoff. In a native
                // window defer that bin to the mandatory full PNG check.
                bool boundary=VerifyDisplay && !filmStream && manifest.supersample==1
                    && Task004DisplayPngExporter.EncodeChannel((p.g+0.5f)/255f)>=40;
                if(green<40 && !boundary)
                {
                    if(!off.IsCreated)off=ReadControl(tex);
                    // The control must recover green above the original raw RGB gate.
                    // A missing readback, black control or persistent magenta still fails.
                    if(!off.IsCreated || off[offset+1]<40) ++unresolved;
                    else ++dispersed;
                    if(off.IsCreated)log.Write($"\t{off[offset]}\t{off[offset+1]}\t{off[offset+2]}");
                }
                log.WriteLine();
            }
            Debug.Log($"[HighlightCheck] f={frame} candidates={hits} dispersion={dispersed} unresolved={unresolved}");
            if (VerifyDisplay)
            {
                // A resolved RGB24 highlight remains a warning until the runner
                // verifies the original display transfer and scans the final PNG.
                return hits==expected && hits>0 && unresolved==0 && dispersed==0;
            }
            return hits>0 && unresolved==0;
        }
    }
    // Inspect the active draw slots after stage and actor sampling. This counter
    // is independent of the missing-frame and device-binding counters.
    static void AuditDrawMaterials(int frameIndex)
    {
        int renderers=0, slots=0, missing=0, trails=0;
        foreach(var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if(!r.enabled || r.forceRenderingOff || !r.gameObject.scene.IsValid()) continue;
            var mats=r.sharedMaterials;
            int first=0;
            if(r is ParticleSystemRenderer pr && pr.renderMode==ParticleSystemRenderMode.None)
            {
                if(!pr.TryGetComponent<ParticleSystem>(out var ps) || !ps.trails.enabled) continue;
                if(mats.Length==2 && !mats[0] && mats[1] && pr.trailMaterial==mats[1])
                { first=1; ++trails; }
            }
            ++renderers;
            if(mats.Length==0) { ++missing; Debug.LogWarning($"[DrawSlot] no slots on {r.name}"); }
            for(int i=first;i<mats.Length;++i)
            {
                var mat=mats[i]; ++slots;
                if(mat && mat.shader && mat.shader.isSupported && mat.shader.name!="Hidden/InternalErrorShader") continue;
                ++missing;
                Debug.LogWarning($"[DrawSlot] invalid {r.name} slot={i} material={mat}");
            }
        }
        Debug.Log($"[DrawBindings] frame={frameIndex} renderers={renderers} slots={slots} trailOnly={trails} missing={missing}");
    }
    static void RenderFrame(int frameIndex, double tt, bool needStats, out string pngPath, out MomentStat st)
    {
        // 所有模块共享调度器下发的时间，采样表优先，其余取 frameIndex/ctx.Fps。
        foreach (var m in modules)
            m.EvaluateFrame(ctx, frameIndex, tt);
        if(sampleTimes.Count>0)
        {
            var c0=ctx.MainCamera;var pos=c0.transform.position;
            File.AppendAllText(Path.Combine(ctx.OutDir,"poses.tsv"),(captureId>=0?captureId.ToString(System.Globalization.CultureInfo.InvariantCulture)+"\t":"")+FormattableString.Invariant($"{frameIndex}\t{tt:R}\t{ctx.CurrentShotName}\t{pos.x:R}\t{pos.y:R}\t{pos.z:R}\t{c0.focalLength:R}\n"));
        }
        Task004R3Diagnostics.RecordEvaluation(ctx, frameIndex, "saved");

        // M2 精修 R3/R5（阻塞1）：统一经由有限性兜底写入 _CameraPos，并在进入 URP 渲染前显式拦截缺失主相机。
        SetSafeCameraPosGlobal(ctx.MainCamera);

        // Neon R2：M7 驱动完成后、渲染前，应用合流光能预算标定
        if (!LiveSongConfig.Enabled) { ApplyLightBudget(); FinalPropsEnv.Evaluate(frameIndex); }

        // M4 血泪教训（每帧渲染前）：强制蒙皮矩阵重算
        foreach (var r in ctx.ActorRenderers)
        {
            if (r == null) continue;
            r.forceMatrixRecalculationPerRender = true;
        }

        var c = ctx.MainCamera;
        if (c == null)
            throw new InvalidOperationException("[M9] RenderFrame: ctx.MainCamera is null on frame " + frameIndex);
        var camData = c.GetUniversalAdditionalCameraData();
        // Neon xHigh RC-8：每帧强制同步 VolumeManager，杜绝切镜帧 LUT/Bloom 滞后一帧
        if (LiveSongConfig.Enabled) GenericStage.Evaluate(ctx, frameIndex);
        else
        {
        if (GakumasNativeDoFRendererFeature.Enabled)
            GakumasNativeDoFRendererFeature.SetFrame(c, frameIndex, ctx.GlobalVolumeProfile);
        VolumeManager.instance.Update(c.transform, camData != null ? camData.volumeLayerMask : 0);
        ConfigureNativeGrading(c, frameIndex);
        FinalStageVfx.Apply(c, frameIndex);
        }
        if (needStats)
        {
            var stack = VolumeManager.instance.stack;
            var adjust = stack.GetComponent<ColorAdjustments>();
            var bloom = stack.GetComponent<Bloom>();
            Debug.Log("[M9][Task004] frame=" + frameIndex + " EV=" + adjust.postExposure.value
                + " gain=" + Mathf.Pow(2f, adjust.postExposure.value) + " bloom=" + bloom.intensity.value
                + " bloomThreshold=" + bloom.threshold.value + " bloomScatter=" + bloom.scatter.value
                + " matcap=" + Shader.GetGlobalColor("_MatCapLightColor")
                + " colorScale=" + Shader.GetGlobalVector("_ColorScale"));
        }
        bool isolated=purpose!=SamplePurpose.Legacy;
        bool retryLast=purpose==SamplePurpose.RetryLast && manifest.totalFramesRendered==sampleTimes.Count-1;
        if (retryLast && !needStats) throw new InvalidOperationException("Retry requires an original validation sample");
        // Collect a dispersion-off control before the first display is read back.
        // No shader callback, RT allocation or extra draw on non-checked frames.
        bool inspect=isolated && !filmStream && manifest.supersample==1
            && Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_MATERIAL_QA")=="1";
        using var primaryCheck=isolated && (needStats || inspect) ? new HighlightCheck(frameIndex) : null;
        Task004R3Diagnostics.Begin(ctx, frameIndex, tt);
        LiveFrameMemory.Mark("evaluate");
        c.enabled = true;
        if (LiveSongConfig.Enabled) { GenericStage.Canvas?.Capture(c,tt); GenericTemporalAA.Render(c,frameIndex,ctx.CurrentShotName); presentation.Composite(rt,frameIndex,tt,c); } else c.Render();
        c.enabled = false;

        if(sampleTimes.Count>0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_FRAME_STREAM")))
            AuditDrawMaterials(frameIndex);
        LiveFrameMemory.Mark("render");
        RenderTexture.active = rt;
        var tex = needStats || diagnosticRgb ? EnsureRgb() : null;
        if (tex) tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        LiveFrameMemory.Mark("rgb-read");
        if (diagnosticRgb) tex.Apply();
        LiveFrameMemory.Mark("rgb-apply");

        // Neon xHigh RC-8：自动防洋红门禁——magentaPx > 0 立即重渲一次，仍 >0 则写帧后非零退出
        if (needStats)
        {
            st = ComputeStats(tex);
            if (isolated)
            {
                bool hit=st.magentaPx>0;
                bool accepted=!hit || primaryCheck.Confirm(tex, st.magentaPx);
                string digest=RgbDigest(tex);
                string record=$"{manifest.totalFramesRendered}\t{captureId}\t{frameIndex}\t{st.magentaPx}\t{(accepted?1:0)}\t{digest}\n";
                File.AppendAllText(Path.Combine(ctx.OutDir,"primary-checks.tsv"),record);
                if (hit && VerifyDisplay)
                {
                    if (accepted)
                    {
                        File.AppendAllText(Path.Combine(ctx.OutDir,"highlight-warnings.tsv"),record);
                        Debug.LogWarning($"[DisplayHighlight] f={frameIndex} linearCandidates={st.magentaPx} displayCheck=required");
                    }
                }
                else if (hit && purpose==SamplePurpose.Isolated)
                    File.AppendAllText(Path.Combine(ctx.OutDir,"pending-retry.tsv"),record);
                if (!accepted)
                {
                    File.AppendAllText(Path.Combine(ctx.OutDir,"rejected-frames.tsv"),frameIndex+"\t"+st.magentaPx+"\n");
                    Debug.LogWarning("[M9] rejected primary frame "+frameIndex);
                }
                if (retryLast && !hit) throw new InvalidOperationException("Terminal primary did not reproduce the gate");
            }
            // Keep the original retry chain only on the final sample of an independent QA process.
            if (st.magentaPx > 0 && (!isolated || retryLast))
            {
                Debug.LogWarning("[M9] magenta gate triggered on frame " + frameIndex + " (magenta=" + st.magentaPx + "), re-render");
                using var diagnostic=new HighlightCheck(frameIndex);
                Task004R3Diagnostics.Retry();
                c.enabled = true;
                if (LiveSongConfig.Enabled) { GenericStage.Canvas?.Capture(c,tt); GenericTemporalAA.Render(c,frameIndex,ctx.CurrentShotName); presentation.Composite(rt,frameIndex,tt,c); } else c.Render();
                c.enabled = false;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                if (diagnosticRgb) tex.Apply();
                st = ComputeStats(tex);
                bool rejected=st.magentaPx > 0 && !Wave2Entry.ConfirmGradedHighlights(ctx.OutDir, frameIndex, tex)
                    && !diagnostic.Confirm(tex);
                if (retryLast)
                {
                    finalRetryRan=true;
                    File.AppendAllText(Path.Combine(ctx.OutDir,"retry-checks.tsv"),
                        $"{manifest.totalFramesRendered}\t{captureId}\t{frameIndex}\t{st.magentaPx}\t{(rejected?0:1)}\n");
                }
                if (rejected)
                {
                    // Diagnostic sweeps keep every rejection and fail after collecting the remaining evidence.
                    // Production and OFF still fail immediately.
                    if(retryLast || (LiveSongConfig.Enabled && Environment.GetEnvironmentVariable("GAKUMAS_DIAGNOSTIC_SWEEP")=="1"))
                    {
                        File.AppendAllText(Path.Combine(ctx.OutDir,"rejected-frames.tsv"),frameIndex+"\t"+st.magentaPx+"\n");
                        Debug.LogWarning("[M9] rejected diagnostic frame "+frameIndex);
                    }
                    else
                    {
                    // 仍洋红：先落盘供定位，再抛出终止
                    Directory.CreateDirectory(Path.GetDirectoryName(FramePath(frameIndex)));
                    Task004R3Diagnostics.WriteProduction(rt, FramePath(frameIndex), tex, failed: true);
                    RenderTexture.active = null;
                    throw new InvalidOperationException("[M9] magenta gate FAILED on frame " + frameIndex + " (magenta=" + st.magentaPx + ")");
                    }
                }
            }
        }
        else
        {
            st = new MomentStat();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(FramePath(frameIndex)));
        pngPath = FramePath(frameIndex);
        LiveFrameMemory.Mark("checked");
        Task004R3Diagnostics.WriteProduction(rt, pngPath, tex);
        if(inspect)primaryCheck.SaveControl(Path.Combine(ctx.OutDir,$"dispersion-off-{frameIndex:D5}.png"));
        LiveFrameMemory.Mark("display-saved");
        // A box-filtered display pixel cannot identify one internal HDR sample.
        // Keep its exact full-resolution transfer when the linear gate fires.
        if (manifest.supersample==2)
        {
            string reference=Environment.GetEnvironmentVariable("GENERIC_DISPLAY_REFERENCE");
            if(reference!="1" && (st.magentaPx>0 || (reference=="first" && manifest.totalFramesRendered==0)))
                Task004DisplayPngExporter.WriteReference(rt,pngPath);
        }
        Task004R3Diagnostics.End(ctx, frameIndex, rt, pngPath);
        RenderTexture.active = null;
        if (isolated && needStats && File.Exists(Path.Combine(ctx.OutDir,"rejected-frames.tsv"))
            && Environment.GetEnvironmentVariable("GAKUMAS_DIAGNOSTIC_SWEEP")!="1")
            throw new InvalidOperationException("[M9] magenta gate FAILED on frame "+frameIndex);
    }

    // ---- 预热：丢弃式渲染代表性帧（首/末窗各关键段），消除 batchmode 首次 Render 非确定性
    // 与不同段落 Shader 关键字变体的异步编译洋红闪帧 ----
    static void WarmupRender(List<WindowDef> windows)
    {
        if (windows == null || windows.Count == 0) return;

        // Neon xHigh RC-8：全量变体预热，配合 allowAsyncCompilation=false 同步编译完成
        if (!LiveSongConfig.Enabled) Shader.WarmupAllShaders();

        // 收集要预热的代表性帧：首窗首帧、末窗末帧，加上全部 7 个权威时刻帧
        // （覆盖暗场/中景/暖金/粉青高潮等不同 Shader 关键字组合，杜绝洋红闪帧）。
        var warmFrames = new List<int>();
        if (windows.Count > 0) warmFrames.Add(windows[0].startFrame);
        var last = windows[windows.Count - 1];
        if (!LiveSongConfig.Enabled)
        {
            warmFrames.Add(last.endFrameExclusive - 1);
            foreach (var m in MOMENTS) if (!warmFrames.Contains(m.frame)) warmFrames.Add(m.frame);
        }

        foreach (var wf in warmFrames)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                double tt = wf / ctx.Fps;
                foreach (var m in modules) m.EvaluateFrame(ctx, wf, tt);
                Task004R3Diagnostics.RecordEvaluation(ctx, wf, "warmup-" + pass);
                SetSafeCameraPosGlobal(ctx.MainCamera);
                if (!LiveSongConfig.Enabled) { ApplyLightBudget(); FinalPropsEnv.Evaluate(wf); }
                foreach (var r in ctx.ActorRenderers)
                {
                    if (r == null) continue;
                    r.forceMatrixRecalculationPerRender = true;
                }
                var c = ctx.MainCamera;
                if (c == null)
                    throw new InvalidOperationException("[M9] WarmupRender: ctx.MainCamera is null on frame " + wf);
                var camData = c.GetUniversalAdditionalCameraData();
                if (LiveSongConfig.Enabled) GenericStage.Evaluate(ctx, wf);
                else
                {
                if (GakumasNativeDoFRendererFeature.Enabled)
                    GakumasNativeDoFRendererFeature.SetFrame(c, wf, ctx.GlobalVolumeProfile);
                VolumeManager.instance.Update(c.transform, camData != null ? camData.volumeLayerMask : 0);
                ConfigureNativeGrading(c, wf);
                FinalStageVfx.Apply(c, wf);
                }
                c.enabled = true;
                if (LiveSongConfig.Enabled) { GenericStage.Canvas?.Capture(c,tt); GenericTemporalAA.Render(c,wf,ctx.CurrentShotName); } else c.Render(); // 丢弃式：不读回、不落盘
                c.enabled = false;
                GL.Flush();
            }
        }
        Debug.Log("[M9] warmup render done (" + warmFrames.Count + " representative frames x2)");
    }

    static void SetSafeCameraPosGlobal(Camera cam)
    {
        var camPos = (cam != null && cam.transform != null) ? cam.transform.position : Vector3.zero;
        if (!(float.IsFinite(camPos.x) && float.IsFinite(camPos.y) && float.IsFinite(camPos.z)))
            camPos = Vector3.zero;
        Shader.SetGlobalVector("_CameraPos", camPos);
    }

    static void ForceSkinnedOffscreen()
    {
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
        Debug.Log("[M9] actor SkinnedMeshRenderers forced updateWhenOffscreen=true + expanded localBounds (count="
            + (ctx.ActorRenderers != null ? ctx.ActorRenderers.Length : 0) + ")");
    }

    // ---- Neon R2：缓存光能预算引用（合流后置，不改 M5/M6 源码） ----
    static void CacheLightBudgetRefs()
    {
        m5RigLights.Clear();
        backdropEmissionMats.Clear();
        moodDomeMat = null;
        ledDotMat = null;
        bloomOv = null;

        // 全局 Bloom（M6 已建/接管 Volume）
        if (ctx.GlobalVolumeProfile != null)
        {
            var vol = ctx.GlobalVolumeProfile;
            if (vol.Has<Bloom>()) { vol.TryGet<Bloom>(out bloomOv); }
        }
        if (bloomOv == null)
        {
            foreach (var v in UnityEngine.Object.FindObjectsOfType<Volume>())
            {
                if (v == null || v.sharedProfile == null || !v.sharedProfile.Has<Bloom>()) continue;
                v.sharedProfile.TryGet<Bloom>(out bloomOv);
                if (bloomOv != null) break;
            }
        }

        // M5 41 组灯光
        foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
        {
            if (l == null) continue;
            if (l.gameObject != null && l.gameObject.name != null && l.gameObject.name.StartsWith("M5_Light_", StringComparison.Ordinal))
                m5RigLights.Add(l);
        }

        // M6 自发光材质（moodDome / LED 点阵 / 背景）
        foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
        {
            if (r == null || r.sharedMaterials == null) continue;
            foreach (var m in r.sharedMaterials)
            {
                if (m == null) continue;
                var n = m.name ?? "";
                if (n.StartsWith("M6_MoodDome", StringComparison.Ordinal)) moodDomeMat = m;
                else if (n.StartsWith("M6_LEDDot", StringComparison.Ordinal)) ledDotMat = m;
                else if (n.EndsWith("_M6emi", StringComparison.Ordinal)) backdropEmissionMats.Add(m);
            }
        }

        Debug.Log("[M9] light-budget refs: bloom=" + (bloomOv != null)
            + " m5Lights=" + m5RigLights.Count
            + " moodDome=" + (moodDomeMat != null)
            + " ledDot=" + (ledDotMat != null)
            + " backdropEmission=" + backdropEmissionMats.Count);
    }

    // ---- Neon R2：每帧光能标定（在 M7 驱动后、渲染前应用） ----
    static void ApplyLightBudget()
    {
        // Wave1 Step4 Arm2/3：舞台层隔离全局平行主光与默认环境 SH。
        // 角色层走 matcap 全局向量（_MatCapMainLight/_Task004VenueSH），不依赖
        // RenderSettings.ambientLight 与 URP 主方向光；舞台静态几何（URP/Lit +
        // Gakumas/EnvironmentDefault）才吃这两项。隔离后舞台仅受 Stage4a/4b
        // 舞台灯与自身自发光照明。默认关（GAKUMAS_STAGE_ISOLATE!=1）。
        bool stageIsolate = Environment.GetEnvironmentVariable("GAKUMAS_STAGE_ISOLATE") == "1";
        if (stageIsolate)
        {
            RenderSettings.ambientLight = Color.black;
            if (ctx.MainShadowLight != null)
                ctx.MainShadowLight.intensity = 0f;
        }

        float m5Master = EnvF("M9_M5_MASTER", M5_LIGHT_MASTER);
        float domeK    = EnvF("M9_DOME_MASTER",     MOOD_DOME_MASTER);
        float ledK     = EnvF("M9_LED_MASTER",      LED_DOT_MASTER);
        float backK    = EnvF("M9_BACKDROP_MASTER", BACKDROP_EMISSION_MASTER);
        // Neon R4：保持统一 ambientLight（不做逐帧覆盖，避免与 clear 叠加回归）
        // ambient 在 SetupPipeline 已设为 (0.55,0.60,0.85)。

        // M5 41 组灯：统一主控倍率 + 强度封顶（R5 任务2：20-23s 舞台前沿白点爆发）
        // 根因：20-23s 灯光 RGB 近白 (0.96,0.99,0.88) 且 intensity=3.0，乘 m5Master=3.2 后
        // 多灯加法叠加成纯白死光带（f687 白点 23245 px）。
        // R5：20-23.5s 段落用更低主控（0.6×），杜绝近白多灯叠加冲白。
        float ttLight = ctx.CurrentActorFrame >= 0 ? (float)(ctx.CurrentActorFrame / 30.0) : 0f;
        // R5：近白灯段落（16-18s 暖金前奏、20-23.5s 高潮）用更低主控，杜绝多灯叠加冲白
        float m5Seg = 1.0f;
        if ((ttLight >= 16.0f && ttLight < 18.0f) || (ttLight >= 20.0f && ttLight < 23.5f))
            m5Seg = 0.35f;
        foreach (var l in m5RigLights)
        {
            if (l == null) continue;
            l.intensity *= (m5Master * m5Seg);
            if (l.intensity > 4.5f) l.intensity = 4.5f;
        }

        // Mod3-R1：舞台背景色改由 M6 逐帧驱动真实 fog（mod3_fog_paraffin_4660.json），
        // 此处删除 8.4s/9.5-12.5s/18.5s/26.0s 的硬编码时间桶背景色覆盖，
        // 避免把真实暖金 f2358-2391 与冷青 f4533-4605 又打回紫/粉。
        // 仅在 M6 未提供 fog 时回退到 stage 主色的深色版本。
        if (ctx.MainCamera != null)
        {
            // M6 已在 EvaluateFrame 写入 camera.backgroundColor（fogColor*0.35）。
            // 这里不再覆盖，保留 M6 的真实雾色背景。
        }

        // M6 自发光：moodDome 用 URP/Lit _EmissionColor
        if (moodDomeMat != null && moodDomeMat.HasProperty("_EmissionColor"))
        {
            var c = moodDomeMat.GetColor("_EmissionColor");
            moodDomeMat.SetColor("_EmissionColor", c * domeK);
        }
        if (ledDotMat != null && ledDotMat.HasProperty("_EmissionColor"))
        {
            var c = ledDotMat.GetColor("_EmissionColor");
            ledDotMat.SetColor("_EmissionColor", c * ledK);
        }
        foreach (var m in backdropEmissionMats)
        {
            if (m == null || !m.HasProperty("_EmissionColor")) continue;
            var c = m.GetColor("_EmissionColor");
            m.SetColor("_EmissionColor", c * backK);
        }
    }

    static MomentStat ComputeStats(Texture2D tex)
    {
        var st = new MomentStat { totalPx = tex.width * tex.height };
        var px = RgbData(tex);
        float[] sums = new float[3];
        float[] mx = new float[] { -1, -1, -1 };
        for (int offset=0;offset<px.Length;offset+=3)
        {
            var c=ReadRgb(px,offset);
            sums[0] += c.r / 255f; sums[1] += c.g / 255f; sums[2] += c.b / 255f;
            mx[0] = Mathf.Max(mx[0], c.r / 255f); mx[1] = Mathf.Max(mx[1], c.g / 255f); mx[2] = Mathf.Max(mx[2], c.b / 255f);
            if (c.r > 200 && c.b > 200 && c.g < 40) st.magentaPx++;
            if (c.r < 8 && c.g < 8 && c.b < 8) st.blackPx++;
            if (c.r > 250 && c.g > 250 && c.b > 250) st.pureWhitePx++;
            if (c.r + c.g + c.b > 0) st.nonzeroPx++;
        }
        st.meanRGB = new float[] { sums[0] / st.totalPx, sums[1] / st.totalPx, sums[2] / st.totalPx };
        st.maxRGB = mx;
        return st;
    }

    static GakumasNativeDoFRendererFeature nativeDoF;
    static LivePresentation presentation;
    static void Cleanup()
    {
        ReleaseRgb();
        LiveFrameMemory.Close();
        presentation?.Dispose(); presentation=null;
        FinalPropsEnv.Cleanup();
        FinalStageVfx.Cleanup();
        GakumasNativeDoFRendererFeature.ResetFrames();
        if (nativeDoF)
        {
            nativeDoF.Dispose();
            nativeDoF = null;
        }
        try
        {
            if (modules != null)
            {
                // 逆序清理（后装配的先清理，释放依赖）
                for (int i = modules.Length - 1; i >= 0; i--)
                {
                    try { modules[i].Cleanup(ctx); } catch { }
                }
            }
            if (LiveSongConfig.Enabled) GenericStage.Cleanup();
            manifest.allModulesCleanedUp = true;
        }
        catch { }
    }

    static bool nativeGradingInstalled;
    static void ConfigureNativeGrading(Camera camera, int frame)
    {
        if (!GakumasBakedGradingRendererFeature.Enabled) return;
        if (!nativeGradingInstalled) throw new InvalidOperationException("Native feature not installed for this entry");
        float gain = Mathf.Pow(2f, VolumeManager.instance.stack.GetComponent<ColorAdjustments>().postExposure.value);
        bool native = GakumasBakedGradingRendererFeature.SetFrame(camera, frame, gain);
        camera.GetUniversalAdditionalCameraData().renderPostProcessing = !native;
    }

    static void SetupPipeline()
    {
        // Neon xHigh RC-8：禁用异步 Shader 编译，杜绝 batchmode 下任意帧突发洋红占位闪屏
        ShaderUtil.allowAsyncCompilation = false;

        var rendererData = UnityEngine.Object.Instantiate(
            AssetDatabase.LoadAssetAtPath<UniversalRendererData>(
                "Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
        // Neon xHigh RC-6：升级 Forward+，解除默认 Forward 每物体 4–8 盏附加光截断。
        // 41 盏舞台灯全部生效——这是亮场段(f555/f780 45/40 灯)反暗的根因。
        rendererData.renderingMode = RenderingMode.ForwardPlus;

        if (LiveSongConfig.Enabled) GenericStage.Install(rendererData);
        else
        {
        if (GakumasNativeFogRendererFeature.Enabled)
            rendererData.rendererFeatures.Add(ScriptableObject.CreateInstance<GakumasNativeFogRendererFeature>());

        if (GakumasNativeDoFRendererFeature.Enabled)
        {
            nativeDoF = ScriptableObject.CreateInstance<GakumasNativeDoFRendererFeature>();
            rendererData.rendererFeatures.Add(nativeDoF);
        }

        nativeGradingInstalled = false;
        if (GakumasBakedGradingRendererFeature.Enabled)
        {
            if (!rendererData.rendererFeatures.OfType<GakumasBakedGradingRendererFeature>().Any())
                rendererData.rendererFeatures.Add(ScriptableObject.CreateInstance<GakumasBakedGradingRendererFeature>());
            nativeGradingInstalled = true;
        }
        // Wave2 Task2.1：原生 Bloom 激活时（GakumasBakedGradingRendererFeature + UseBloom）
        // 跳过旧占位 VLParaffin（2×Ellipse），禁止在 Bloom 前再往 t0 刷一次光斑，
        // 避免原生 Bloom 已含 Ellipse 的 2×Ellipse 双重渲染。
        bool skipLegacyParaffin = GakumasBakedGradingRendererFeature.Enabled
            && Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_BLOOM") == "1";
        if (!skipLegacyParaffin && !rendererData.rendererFeatures.OfType<GakumasParaffinRendererFeature>().Any())
            rendererData.rendererFeatures.Add(ScriptableObject.CreateInstance<GakumasParaffinRendererFeature>());
        }
        Task004R3Diagnostics.Install(rendererData);
        // Install adds this feature exactly when WriteProduction needs the legacy RGB image.
        diagnosticRgb=rendererData.rendererFeatures.Any(f=>f is Task004R3Diagnostics);
        var rp = UniversalRenderPipelineAsset.Create(rendererData);
        var so = new SerializedObject(rp);
        so.FindProperty("m_MainLightShadowsSupported").boolValue = true;
        so.FindProperty("m_MainLightShadowmapResolution").intValue = 2048;
        so.FindProperty("m_ShadowDistance").floatValue = 25f;
        // Neon R2 P1 (RC-4)：确保 URP 支持 HDR 输出（配合 ARGBHalf 相机 RT）
        so.FindProperty("m_SupportsHDR").boolValue = true;
        so.ApplyModifiedPropertiesWithoutUndo();
        QualitySettings.shadowDistance = 25f;
        GraphicsSettings.defaultRenderPipeline = rp;
        QualitySettings.renderPipeline = rp;
        if (LiveSongConfig.Enabled) return;
        RenderSettings.ambientMode = AmbientMode.Flat;
        // R4 标定：柔和暖桃灰 ambient，防止头发/暗部发死黑（用户要求 0.24/0.18/0.20）
        AMBIENT = new Vector3(
            EnvF("M9_AMBIENT_R", 0.24f),
            EnvF("M9_AMBIENT_G", 0.18f),
            EnvF("M9_AMBIENT_B", 0.20f));
        RenderSettings.ambientLight = new Color(AMBIENT.x, AMBIENT.y, AMBIENT.z);
    }
}
