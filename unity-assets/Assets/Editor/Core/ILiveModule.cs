using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using TrueLive.Replay;

namespace TrueLive.All001
{
    public sealed class LiveContext
    {
        public string RootDir;                          // D:\uma\unity-live
        public string DataDir;                          // D:\uma\unity-live\data
        public string OutDir;                           // D:\uma\render-out\<tag>
        public int RenderWidth = 1280;
        public int RenderHeight = 544;
        public double Fps = 30.0;
        public int TotalFrames = 4660;

        public Dictionary<string, AssetBundle> Bundles = new Dictionary<string, AssetBundle>();
        public Scene VenueScene;                        // env_3d_live_all001-00-noon
        public Scene TimelineScene;                     // tln_live_all-001
        public Camera MainCamera;
        public CandidateRig Rig;
        public Transform[][] CastNodes;
        public SkinnedMeshRenderer[] ActorRenderers;    // Body, Hair, HairProp, Face
        public MeshRenderer MicRenderer;
        public Transform MicNode;
        public List<Material> ManagedActorMaterials = new List<Material>();
        public Volume GlobalVolume;
        public VolumeProfile GlobalVolumeProfile;
        public Light MainShadowLight;

        // 帧级跨模块只读状态总线（由上游写入、下游只读）
        public string CurrentShotName;
        public float CurrentFocalLength;
        public int CurrentActorFrame;
        public Vector3 StageAvgLightColor = new Vector3(0.6f, 0.75f, 1.0f);
        public float StageLightBoost = 0f;
        public int StageDrivenLights = 0;
        public int StageLitLights = 0;

        public Dictionary<string, object> ModuleMetrics = new Dictionary<string, object>();
    }

    public interface ILiveModule
    {
        string Id { get; }          // "M0" .. "M7"
        int Order { get; }          // 确定性执行序：M0=0, M1=10, M4=20, M3=30, M2=40, M5=50, M6=60, M7=70
        void Initialize(LiveContext ctx);
        void EvaluateFrame(LiveContext ctx, int frameIndex, double timeSec);
        void WriteReport(LiveContext ctx, string reportDir);
        void Cleanup(LiveContext ctx);
    }
}
