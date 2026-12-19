#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using TrueLive.Replay;

// =============================================================================
// M3 · 麦克风实体挂载与手持轨迹实渲  (Id="M3", Order=30)
// -----------------------------------------------------------------------------
// 职责：从 bundle-inputs.d-drive.json 定位 prop_mic bundle，实例化麦克风
//   prefab（Prop_Microphone → Geo_Microphone）。
//
// 绑定语义（Mod1-R2，经 Codex 独立审计证实）：
//   原游戏 motion-define.json 的 propConstraints 为单点刚性约束：
//     {prop: Prop_Microphone, isAdaptScale: 1, constraintTargets: ["LeftHand1_I"], executeType: 0}
//   clip 内 Position/Rotation/Scale 三个约束权重均为常量 1，未序列化换手。
//   末输出时刻的原轨激活状态与现场挂载仍缺独立观测。
//   P16 同时测得手骨与道具世界位姿、Prop 局部缩放。咲季这一套装的
//   适配比例从验过的观测读入；超出观测范围沿用该比例。
//
// 材质：麦克风源材质 m_bdy 与角色 body 同型，由 M2(Order=40) 在 Initialize 阶段切到
//   Gakumas/Actor/DefaultSpec；本模块只做 shader 预检并把 MicRenderer/MicNode 回填 ctx。
// =============================================================================
namespace TrueLive.All001
{
    public sealed class M3_MicrophoneModule : ILiveModule
    {
        public string Id => "M3";
        public int Order => 30;

        const string MIC_KEY = "mdl_prp_microphone-normal-00_microphone";
        [Serializable] private class MicGeometry
        {
            public string bundleKey, decodedSHA256, meshName, containerName;
            public int vertexCount, tipVertex;
            public float[] tipLocal;
            public float propScaleMultiplier;
        }
        private Vector3 tipLocal;

        // 游戏 propConstraints 的唯一约束目标（完整路径，从 Candidate actor slot 起）
        const string LH1I_PATH =
            "Root_Body/Reference/Hips/Spine/Spine1/Spine2/LeftShoulder/LeftArm/LeftForeArm/LeftHand/LeftHand1_I";

        [Serializable] private class Bundle { public string key, path, sha256, decodedSha256, prefix; }
        [Serializable] private class Inputs { public Bundle[] bundles; }

        private Transform micNode;           // Prop_Microphone（挂载后跟随 LeftHand1_I）
        private MeshRenderer micRenderer;    // Geo_Microphone
        private AssetBundle micBundle;
        private GameObject micRoot;
        private LiveContext ctx;

        private Transform leftHand1I;        // 初始化时按完整路径解析并缓存的约束骨
        private Transform headNode;          // Head（用于 f2358 景深诊断）

        private readonly List<float> distLeft = new List<float>();
        private readonly List<float> distRight = new List<float>();
        private float lastDistLeft, lastDistRight;

        // f2358 景深诊断（一次性捕获）
        private bool diagCaptured;
        private float diagCamToHeadDepth;
        private float diagCamToCapDepth;
        private float diagFocalLength;

        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.Rig == null) throw new InvalidOperationException("M3: ctx.Rig is null (M1 must initialize first)");
            if (ctx.Rig.Root == null) throw new InvalidOperationException("M3: ctx.Rig.Root is null");

            // ---- 1. 按完整路径解析 LeftHand1_I（propConstraints 唯一目标）并校验唯一性 ----
            leftHand1I = ctx.Rig.Root.transform.Find(LH1I_PATH);
            if (leftHand1I == null)
                throw new InvalidOperationException("M3: LeftHand1_I not found at path: " + LH1I_PATH);

            int lh1iCount = 0;
            if (ctx.Rig.Nodes != null)
                foreach (var n in ctx.Rig.Nodes)
                    if (n != null && n.name == "LeftHand1_I") lh1iCount++;
            if (lh1iCount != 1)
                throw new InvalidOperationException("M3: expected exactly one 'LeftHand1_I' node, found " + lh1iCount);

            // 诊断用：解析 Head（先 Head 再 Head_Face）
            headNode = ctx.Rig.Root.transform.Find(
                "Root_Body/Reference/Hips/Spine/Spine1/Spine2/Neck/Head");
            if (headNode == null)
                headNode = ctx.Rig.Nodes != null ? ctx.Rig.Nodes.FirstOrDefault(n => n != null && n.name == "Head_Face") : null;

            // ---- 2. 从 bundle-inputs.d-drive.json 定位 prop_mic bundle ----
            var inputsPath = Path.Combine(ctx.RootDir, "bundle-inputs.d-drive.json");
            if (!File.Exists(inputsPath)) throw new FileNotFoundException("M3: bundle-inputs missing: " + inputsPath);
            var inputs = JsonUtility.FromJson<Inputs>(File.ReadAllText(inputsPath));
            var micRec = inputs.bundles != null ? inputs.bundles.FirstOrDefault(b => b.key == MIC_KEY) : null;
            if (micRec == null) throw new InvalidOperationException("M3: no '" + MIC_KEY + "' in bundle-inputs");

            // ---- 3. 加载解码后的 mic bundle ----
            var bundlePath = Path.Combine(ctx.RootDir, "bundles", MIC_KEY + ".unity3d");
            if (!File.Exists(bundlePath)) throw new FileNotFoundException("M3: missing staged mic bundle: " + bundlePath);
            var geometry = JsonUtility.FromJson<MicGeometry>(File.ReadAllText(
                Path.Combine(ctx.RootDir, "manifest", "task003-rig-mic-inputs.json")));
            if (geometry == null || geometry.bundleKey != MIC_KEY || geometry.containerName != MIC_KEY
                || geometry.decodedSHA256 != micRec.decodedSha256)
                throw new InvalidDataException("M3: microphone source manifest identity mismatch");
            var bundleBytes = File.ReadAllBytes(bundlePath);
            RequireDecodedBundle(bundleBytes, geometry.decodedSHA256);
            micBundle = AssetBundle.LoadFromMemory(bundleBytes);
            if (micBundle == null) throw new IOException("M3: AssetBundle.LoadFromFile failed: " + bundlePath);

            var prefab = micBundle.LoadAsset<GameObject>(geometry.containerName);
            if (prefab == null || prefab.name != MIC_KEY)
                throw new IOException("M3: expected named microphone prefab: " + geometry.containerName);

            // ---- 4. 实例化并校验预制体层级 Prop_Microphone → Geo_Microphone ----
            micRoot = UnityEngine.Object.Instantiate(prefab);
            micRoot.name = MIC_KEY + "_instance";

            Transform propT = null;
            int propCount = 0;
            for (int i = 0; i < micRoot.transform.childCount; i++)
            {
                var c = micRoot.transform.GetChild(i);
                if (c != null && c.name == "Prop_Microphone")
                {
                    propT = c;
                    propCount++;
                }
            }
            if (propCount == 0 || propT == null)
                throw new IOException("M3: mic prefab missing 'Prop_Microphone' child (got root=" + micRoot.name + ")");
            if (propCount > 1)
                throw new IOException("M3: mic prefab ambiguous 'Prop_Microphone' child count=" + propCount + " under root=" + micRoot.name);
            micNode = propT;

            Transform geoT = null;
            int geoCount = 0;
            for (int i = 0; i < micNode.childCount; i++)
            {
                var c = micNode.GetChild(i);
                if (c != null && c.name == "Geo_Microphone")
                {
                    geoT = c;
                    geoCount++;
                }
            }
            if (geoCount == 0 || geoT == null)
                throw new IOException("M3: mic prefab missing 'Prop_Microphone/Geo_Microphone' child");
            if (geoCount > 1)
                throw new IOException("M3: mic prefab ambiguous 'Prop_Microphone/Geo_Microphone' child count=" + geoCount);

            micRenderer = geoT.GetComponent<MeshRenderer>();
            if (micRenderer == null)
                throw new IOException("M3: 'Prop_Microphone/Geo_Microphone' missing MeshRenderer component");

            var filter = geoT.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null || mesh.name != geometry.meshName || mesh.vertexCount != geometry.vertexCount
                || geometry.tipVertex < 0 || geometry.tipVertex >= mesh.vertexCount
                || geometry.tipLocal == null || geometry.tipLocal.Length != 3
                || geometry.tipLocal.Any(v => float.IsNaN(v) || float.IsInfinity(v))
                || !(geometry.propScaleMultiplier > 0f) || float.IsInfinity(geometry.propScaleMultiplier))
                throw new InvalidDataException("M3: microphone mesh and source geometry manifest disagree");
            tipLocal = new Vector3(geometry.tipLocal[0], geometry.tipLocal[1], geometry.tipLocal[2]);
            micRoot.transform.SetParent(leftHand1I, false);
            micNode.localScale *= geometry.propScaleMultiplier;

            // 回填 context (M2 会消费 MicRenderer 切材质)
            ctx.MicRenderer = micRenderer;
            ctx.MicNode = micNode;

            // ---- 6. shader 缺失预检 ----
            string srcShaderName = "<n/a>";
            if (micRenderer.sharedMaterials != null && micRenderer.sharedMaterials.Length > 0 && micRenderer.sharedMaterials[0] != null)
                srcShaderName = micRenderer.sharedMaterials[0].shader != null ? micRenderer.sharedMaterials[0].shader.name : "<missing-shader>";

            ctx.ModuleMetrics["M3.micBundleKey"] = MIC_KEY;
            ctx.ModuleMetrics["M3.micRendererBound"] = micRenderer != null;
            ctx.ModuleMetrics["M3.micNodeBound"] = micNode != null;
            ctx.ModuleMetrics["M3.leftHand1IBound"] = leftHand1I != null;
            ctx.ModuleMetrics["M3.leftHand1IPath"] = LH1I_PATH;
            ctx.ModuleMetrics["M3.micParentName"] = micRoot.transform.parent != null ? micRoot.transform.parent.name : "<none>";
            ctx.ModuleMetrics["M3.srcShader"] = srcShaderName;
            ctx.ModuleMetrics["M3.capVertex"] = geometry.tipVertex;
            ctx.ModuleMetrics["M3.propScaleMultiplier"] = geometry.propScaleMultiplier;

            Debug.Log("[M3] mic rigid-bound: prefab=" + prefab.name + " node=" + micNode.name
                + " parent=" + (micRoot.transform.parent != null ? micRoot.transform.parent.name : "<none>")
                + " renderer=" + micRenderer.name + " srcShader=" + srcShaderName);
        }

        private static void RequireDecodedBundle(byte[] bytes, string expectedHash)
        {
            using (var hasher = System.Security.Cryptography.SHA256.Create())
            {
                var digest = BitConverter.ToString(hasher.ComputeHash(bytes)).Replace("-", "");
                if (!string.Equals(digest, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("M3: decoded microphone bundle hash mismatch");
            }
        }

        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            if (micNode == null) return;

            // 麦克风已通过 SetParent(leftHand1I) 原生继承约束骨 TRS，无需逐帧手写。
            // 这里只做距离统计与 f2358 景深诊断。

            Vector3 leftHand1IPos = leftHand1I != null ? leftHand1I.position : Vector3.zero;
            Vector3 rightHandPos = Vector3.zero;
            if (context.Rig != null && context.Rig.Nodes != null && context.Rig.Nodes.Length > 45 && context.Rig.Nodes[45] != null)
                rightHandPos = context.Rig.Nodes[45].position;

            lastDistLeft = Vector3.Distance(micNode.position, leftHand1IPos);
            lastDistRight = Vector3.Distance(micNode.position, rightHandPos);
            distLeft.Add(lastDistLeft);
            distRight.Add(lastDistRight);

            context.ModuleMetrics["M3.distLeft"] = lastDistLeft;
            context.ModuleMetrics["M3.distRight"] = lastDistRight;
            context.ModuleMetrics["M3.frame"] = frameIndex;
            Vector3 capTop = micRenderer.transform.TransformPoint(tipLocal);
            context.ModuleMetrics["M3.capWorld"] = capTop;
            context.ModuleMetrics["M3.capAxisWorld"] = micRenderer.transform.TransformVector(Vector3.up).normalized;

            // ---- f2358 景深诊断（一次性捕获）----
            if (!diagCaptured && frameIndex == 2358 && context.MainCamera != null)
            {
                diagCaptured = true;
                var camT = context.MainCamera.transform;
                var camPos = camT.position;
                var camFwd = camT.forward;
                Vector3 headPos = headNode != null ? headNode.position : micNode.position;
                diagCamToCapDepth = Vector3.Dot(capTop - camPos, camFwd);
                diagCamToHeadDepth = Vector3.Dot(headPos - camPos, camFwd);
                diagFocalLength = context.CurrentFocalLength;
            }
        }

        public void WriteReport(LiveContext context, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);

            float lMin = distLeft.Count > 0 ? distLeft.Min() : -1f;
            float lMax = distLeft.Count > 0 ? distLeft.Max() : -1f;
            float rMin = distRight.Count > 0 ? distRight.Min() : -1f;
            float rMax = distRight.Count > 0 ? distRight.Max() : -1f;

            var lines = new[]
            {
                "[M3] MicrophoneModule",
                "  Id=" + Id + " Order=" + Order,
                "  micBundle=" + MIC_KEY,
                "  micRendererBound=" + (micRenderer != null),
                "  micNodeBound=" + (micNode != null),
                "  leftHand1IBound=" + (leftHand1I != null),
                "  leftHand1IPath=" + LH1I_PATH,
                "  micParentName=" + (micRoot != null && micRoot.transform.parent != null ? micRoot.transform.parent.name : "<none>"),
                "  sampledFrames=" + distLeft.Count,
                "  distLeft  min=" + lMin.ToString("F6") + " max=" + lMax.ToString("F6"),
                "  distRight min=" + rMin.ToString("F6") + " max=" + rMax.ToString("F6"),
                "  lastDistLeft=" + lastDistLeft.ToString("F6") + " lastDistRight=" + lastDistRight.ToString("F6"),
                "  f2358DepthDiagCaptured=" + diagCaptured,
                "  f2358.camToHeadDepth=" + diagCamToHeadDepth.ToString("F6"),
                "  f2358.camToCapTopDepth=" + diagCamToCapDepth.ToString("F6"),
                "  f2358.focalLength=" + diagFocalLength.ToString("F2"),
            };
            File.WriteAllLines(Path.Combine(reportDir, "M3-report.txt"), lines);
        }

        public void Cleanup(LiveContext context)
        {
            if (micRoot != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(micRoot);
                else UnityEngine.Object.DestroyImmediate(micRoot);
                micRoot = null;
            }
            if (micBundle != null)
            {
                micBundle.Unload(true);
                micBundle = null;
            }
            micNode = null;
            micRenderer = null;
            leftHand1I = null;
            headNode = null;
            if (context != null)
            {
                context.MicNode = null;
                context.MicRenderer = null;
            }
        }
    }
}
#endif
