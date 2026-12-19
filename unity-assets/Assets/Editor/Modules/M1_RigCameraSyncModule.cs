using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEditor;
using TrueLive.Replay;

namespace TrueLive.All001
{
    /// <summary>
    /// M1 — Rig + Camera 同步模块。
    ///
    /// 把已验证通过（slope = 1.000000000，actorFrame == frame）的确定性同步逻辑
    /// 封装为独立 ILiveModule：
    ///   - Initialize：从 ctx.RootDir 读 pose.f32 / layout-face.f32 / actor.json /
    ///                 manifest/task003-actor-camera-curves.json，装配 CandidateRig + SakiActorAssembly，
    ///                 创建 All001_MainCamera，填充 ctx.Rig / ctx.ActorRenderers / ctx.MainCamera。
    ///   - EvaluateFrame：强制 timeSec = frameIndex / 30.0（确定性帧时间，禁用墙钟累加），
    ///                     同步驱动相机与 ctx.Rig.Set(timeSec)，并写回帧级状态。
    ///
    /// 本模块不渲染、不切换材质、不驱动灯光——那些由 M2/M4/M5 等后续模块负责。
    /// </summary>
    public sealed class M1_RigCameraSyncModule : ILiveModule
    {
        public string Id => "M1";
        public int Order => 10;

        [Serializable] private class ShotsSet
        {
            public LiveShot[] shots;
            public SourceFaceCurves face;
            public SourceTransformCurves move;
            public SourceHandEuler hand;
            public SourceAvatarDescription humanoid;
            public float aspect;
        }
        private ShotsSet shotsSet;
        private LivePerformance performance;
        private Camera camera;
        private LiveCameraTimeline director;
        private RenderTexture cameraRT;
        readonly System.Collections.Generic.List<AssetBundle> ownedBundles = new System.Collections.Generic.List<AssetBundle>();

        public void Initialize(LiveContext ctx)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (string.IsNullOrEmpty(ctx.RootDir)) throw new InvalidOperationException("ctx.RootDir is empty");
            if (!Directory.Exists(ctx.RootDir)) throw new DirectoryNotFoundException("RootDir missing: " + ctx.RootDir);

            // ---- 1. 相机运动 + 镜头表 ----
            var config = LiveSongConfig.Enabled ? LiveSongConfig.Current : null;
            shotsSet = JsonUtility.FromJson<ShotsSet>(
                File.ReadAllText(config != null ? config.cameraPath : Path.Combine(ctx.RootDir, "manifest", "task003-actor-camera-curves.json")));
            if (shotsSet == null || shotsSet.shots == null || (config != null ? shotsSet.shots.Length == 0 : shotsSet.shots.Length != 81) ||
                shotsSet.face == null || shotsSet.move == null || shotsSet.hand == null || shotsSet.humanoid == null || shotsSet.aspect <= 0 ||
                shotsSet.shots.Any(s => s.curves == null || s.curves.Length != 8 || s.near <= 0 || s.far <= s.near))
                throw new InvalidDataException("Invalid source camera or actor curves");

            // ---- 2. Rig：CandidateRig 读 actor.json 的 pose 路径 + <RootDir>/layout-face.f32 ----
            var rigInfo = JsonUtility.FromJson<RigInfo>(
                File.ReadAllText(Path.Combine(ctx.RootDir, "actor.json")));
            // 确保 pose 绝对路径指向 ctx.RootDir（若无根路径则拼回 RootDir）
            if (string.IsNullOrEmpty(rigInfo.pose))
            {
                rigInfo.pose = Path.Combine(ctx.RootDir, "pose.f32");
            }
            else if (!Path.IsPathRooted(rigInfo.pose))
            {
                rigInfo.pose = Path.Combine(ctx.RootDir, rigInfo.pose);
            }

            var rig = new CandidateRig(rigInfo, ctx.RootDir, shotsSet.face, shotsSet.move, shotsSet.hand);
            ctx.Rig = rig;

            // ---- 3. 角色装配：从 bundles 目录加载 body/hair/face ----
            GameObject LoadPrefab(string key)
            {
                var p = Path.Combine(ctx.RootDir, "bundles", key + ".unity3d");
                if (!File.Exists(p)) throw new FileNotFoundException("missing bundle: " + p);
                var ab = AssetBundle.LoadFromFile(p);
                if (ab == null) throw new IOException("AssetBundle.LoadFromFile failed: " + p);
                if (LiveSongConfig.Enabled) ownedBundles.Add(ab);
                var go = ab.LoadAsset<GameObject>(key);
                if (go == null) go = ab.LoadAllAssets<GameObject>().FirstOrDefault();
                if (go == null) throw new IOException("no GameObject in bundle: " + key);
                return go;
            }

            var faceMesh = AssetDatabase.LoadAssetAtPath<Mesh>(config != null ? config.faceMesh : "Assets/SakiFaceMesh.asset");
            if (faceMesh == null) throw new FileNotFoundException("Face mesh missing");

            rig.actor = new SakiActorAssembly(
                rig,
                LoadPrefab(config != null ? config.body : "mdl_chr_hski-cstm-0000_body"),
                LoadPrefab(config != null ? config.hair : "mdl_chr_hski-cstm-0000_hair"),
                LoadPrefab(config != null ? config.face : "mdl_chr_hski-base-0000_face"),
                faceMesh);

            rig.Humanoid = new SourceHumanoidReplay(shotsSet.humanoid, ctx.RootDir, rig.Nodes);
            if (config != null && !string.IsNullOrEmpty(config.performancePath))
            {
                performance = new LivePerformance(config.performancePath, config.face, rig);
                ctx.ModuleMetrics["M1.cameraHeightBindings"] = performance.HeightBindings;
            }

            ctx.ActorRenderers = new[]
            {
                rig.actor.Body,
                rig.actor.Hair,
                rig.actor.HairProp,
                rig.actor.Face
            };

            // ---- 4. 相机：All001_MainCamera（物理相机，与已验证探针一致） ----
            var camObj = new GameObject("All001_MainCamera");
            camera = camObj.AddComponent<Camera>();
            camera.enabled = true;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.02f, 0.03f, 0.07f);
            camera.usePhysicalProperties = true;
            camera.sensorSize = new Vector2(36f, 24f);
            camera.gateFit = Camera.GateFitMode.Vertical;
            camera.aspect = shotsSet.aspect;
            camera.allowHDR = true;
            camera.allowMSAA = false;

            cameraRT = new RenderTexture(ctx.RenderWidth, ctx.RenderHeight, 24);
            cameraRT.Create();
            camera.targetTexture = cameraRT;

            ctx.MainCamera = camera;
            if (config != null) director = new LiveCameraTimeline(camera, config);

            // ---- 5. 首帧定位（确定性帧时间，初始状态一致） ----
            // 不在此处 Evaluate，交由调度器按 frameIndex 顺序调用；这里只把状态清零。
            ctx.CurrentShotName = null;
            ctx.CurrentFocalLength = 0f;
            ctx.CurrentActorFrame = -1;

            ctx.ModuleMetrics["M1.rigNodes"] = rig.Nodes.Length;
            ctx.ModuleMetrics["M1.bodyFloats"] = rig.body != null ? rig.body.Length : 0;
            ctx.ModuleMetrics["M1.cameraCurves"] = shotsSet.shots.Sum(s => s.curves.Length);
            ctx.ModuleMetrics["M1.shots"] = shotsSet.shots.Length;
            ctx.ModuleMetrics["M1.actorBody"] = rig.actor.Body != null;
            ctx.ModuleMetrics["M1.actorFace"] = rig.actor.Face != null;
        }

        public void EvaluateFrame(LiveContext ctx, int frameIndex, double timeSec)
        {
            // 铁律：强制确定性帧时间，绝不允许调用方传入墙钟时间破坏 1:1 同步。
            double tt = LiveSongConfig.Enabled ? timeSec : frameIndex / 30.0;

            // ---- 相机 ----
            LiveShot s;
            if(director!=null) s=director.Evaluate(tt);
            else
            {
                s=shotsSet.shots.LastOrDefault(x => (long)(tt/1e-12+0.5) >= (long)(x.start/1e-12+0.5)) ?? shotsSet.shots[0];
                s.Apply(camera,(tt-s.animStart)*s.speed+s.clipIn);
            }
            var pos=camera.transform.position;
            float focal=camera.focalLength;

            // ---- 演员：同一个确定性 tt（身体骨骼 + BlendShape 一起驱动） ----
            int af = ctx.Rig.Set(tt);
            if (performance != null)
            {
                camera.transform.position = performance.Evaluate(tt, s.cameraKey[2], pos);
                ctx.ModuleMetrics["M1.faceLayerWeight"] = performance.LayerWeight;
                ctx.ModuleMetrics["M1.motionEffects"] = performance.ActiveEffects;
            }

            // ---- 写回帧级状态总线 ----
            ctx.CurrentShotName = s.name;
            ctx.CurrentFocalLength = focal;
            ctx.CurrentActorFrame = af;
        }

        public void WriteReport(LiveContext ctx, string reportDir)
        {
            if (ctx == null || string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            var lines = new[]
            {
                "[M1] RigCameraSyncModule",
                "  Id=" + Id + " Order=" + Order,
                "  rigNodes=" + (ctx.Rig != null ? ctx.Rig.Nodes.Length : -1),
                "  shots=" + (shotsSet != null ? shotsSet.shots.Length : -1),
                "  sourceCurvesPerShot=8",
                "  currentShot=" + (ctx.CurrentShotName ?? "(none)"),
                "  currentFocal=" + ctx.CurrentFocalLength,
                "  currentActorFrame=" + ctx.CurrentActorFrame
            };
            File.WriteAllLines(Path.Combine(reportDir, "M1-report.txt"), lines);
        }

        public void Cleanup(LiveContext ctx)
        {
            director?.Dispose();director=null;
            performance?.Dispose();
            performance = null;
            if (ctx.Rig != null && ctx.Rig.Humanoid != null)
            {
                ctx.Rig.Humanoid.Dispose();
                ctx.Rig.Humanoid = null;
            }
            if (cameraRT != null)
            {
                cameraRT.Release();
                if (Application.isPlaying) UnityEngine.Object.Destroy(cameraRT);
                else UnityEngine.Object.DestroyImmediate(cameraRT);
                cameraRT = null;
            }
            if (camera != null)
            {
                if (camera.gameObject != null)
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(camera.gameObject);
                    else UnityEngine.Object.DestroyImmediate(camera.gameObject);
                }
                camera = null;
            }
            ctx.MainCamera = null;
            foreach (var ab in ownedBundles) if (ab) ab.Unload(true);
            ownedBundles.Clear();
        }
    }
}
