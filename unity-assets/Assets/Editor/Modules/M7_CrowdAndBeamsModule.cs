using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Rendering;
using TrueLive.Replay;

// =============================================================================
// M7 · CrowdAndBeamsModule  (Id="M7", Order=70)
// -----------------------------------------------------------------------------
// 职责（严格隔离：只新增本文件与 M7SmokeEntry.cs，不改 M1/M2/M5/Shader/ILiveModule）：
//   1. 观众席与荧光棒灯海：
//        - 官方 bundle `crw_mdl_mix_00-02_00` 含 Mesh_Penlight(16v)/Mesh_Crowd(3624v,
//          8 submesh)/7 张 audience 纹理 + CrowdModelData(18 bones + bindPoses)。
//        - `crw_layout_env_3d_live_all001-00-noon` 含 CrowdData.personInfos(7142 人，
//          世界坐标 x/y/z + scale + flags)，离线烘焙到 data/crowd_layout_7142.json。
//        - 官方 crowd bundle 的 8 个材质引用私有 crowd shader（会造成 magenta），
//          本模块一律替换为 URP/Unlit（保留官方 audience 纹理），保证 magentaPx==0。
//        - 观众身体：把 Mesh_Crowd（8 人/组）按降采样后的坐席位置实例化（~90 组）；
//          荧光棒：把 Mesh_Penlight 按更密的坐席位置实例化（~1400 支，6 色桶）。
//   2. 舞台光束与地灯体积光晕：
//        - 从 data/stage_light_positions.json 读取两侧地灯（Campus Decal Light）位置，
//          结合 M5 已驱动的 14 组地灯（GROUP_POS[0..13]），在其上构建：
//           * 柔和半透明加法锥形光束（procedural cone + axial 渐变贴图，additive）；
//           * 地灯体积光晕（radial 渐变 disc，平贴地面，additive）。
//        - 8.4s 两侧青蓝地灯光晕成立且不遮挡人物（加法叠加、强度克制、远离角色）。
//   3. EvaluateFrame：荧光棒随节拍轻微挥动，光束/光晕随舞台主色（ctx.StageAvgLightColor）
//      与强弱（ctx.StageLightBoost）变化。
//
// 诚实边界（写入 report，不夸大）：
//   * crowd bundle 的私有 shader 未解析；材质统一替换为 URP/Unlit（保留官方贴图），
//     因此观众为「贴图剪影 + 荧光棒发光」效果，非逐骨骼 crowd skinning 动画。
//   * 观众静态（不播 crw_mot_live_audience_* AnimationClip 的挥手/挥棒动画）。
//   * 光束/光晕为程序化 additive 几何，非原游戏体积光后处理；Bloom 属 M6，本模块不叠加。
// =============================================================================
namespace TrueLive.All001
{
    public sealed class M7_CrowdAndBeamsModule : ILiveModule
    {
        public string Id => "M7";
        public int Order => 70;

        const string URP_UNLIT = "Universal Render Pipeline/Unlit";

        [Serializable] private class Bundle { public string key, path, sha256, decodedSha256, prefix; }
        [Serializable] private class Inputs { public Bundle[] bundles; public string[] scenes; }
        [Serializable] private class PersonInfo
        {
            public int flags;
            public float x, y, z, rotX, rotY, scale, intensity;
        }
        [Serializable] private class CrowdLayout { public int version, length; public PersonInfo[] personInfos; }
        [Serializable] private class LightPos { public string name; public float x, y, z; }
        [Serializable] private class AnchorDoc { public LightPos[] anchors; }

        private LiveContext ctx;
        private bool initialized;

        private GameObject m7Root;
        internal GameObject PreviewRoot => m7Root;

        // Stage6 carbon（7,142 席 + 170 BPM 荧光棒）
        private Stage6CarbonConsumer stage6;
        private GenericGpuCrowd gpuCrowd;
        private bool externalCrowd;

        // 观众身体
        private readonly List<Renderer> crowdRenderers = new List<Renderer>();
        private Material[] crowdMaterials;              // 每张 audience 纹理一个 URP/Unlit 材质

        // 荧光棒
        private readonly List<Transform> penlightTransforms = new List<Transform>();
        private readonly List<int> penlightBucket = new List<int>();
        private float[] penlightPhase;
        private double[] penlightBaseY;
        private Material[] penlightMaterials;            // 6 色桶 additive 材质
        private Mesh penlightMesh;
        private Texture2D glowTex;                       // 径向渐变（软光点）

        // 光束 + 光晕
        private readonly List<BeamInst> beams = new List<BeamInst>();
        private readonly List<HaloInst> halos = new List<HaloInst>();
        private Material beamMaterial;                   // additive + axial 渐变
        private Material haloMaterial;                   // additive + radial 渐变
        private Mesh coneMesh, discMesh;
        private Texture2D axialTex;                      // 轴向渐变（光束尖亮→底暗）

        struct BeamInst
        {
            public Transform tr; public float phase;
        }
        struct HaloInst
        {
            public Transform tr; public float phase;
        }

        // 6 色荧光棒桶（偶像 Live 常见应援色）
        static readonly Color[] PENLIGHT_COLORS =
        {
            new Color(0.20f, 0.80f, 1.00f), // 青
            new Color(0.30f, 0.50f, 1.00f), // 蓝
            new Color(1.00f, 0.40f, 0.80f), // 品红粉
            new Color(0.92f, 0.96f, 1.00f), // 白
            new Color(1.00f, 0.62f, 0.30f), // 暖橙
            new Color(0.40f, 1.00f, 0.55f), // 绿
        };

        const float BEAT_HZ = 2.0f;                       // ~120 BPM

        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (initialized) return;
            initialized = true;

            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.RootDir == null) throw new InvalidOperationException("M7: ctx.RootDir null");
            if (ctx.DataDir == null) throw new InvalidOperationException("M7: ctx.DataDir null");

            m7Root = new GameObject("M7_CrowdAndBeamsRoot");
            m7Root.transform.SetParent(null, false);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(m7Root, UnityEngine.SceneManagement.SceneManager.GetActiveScene());

            // Stage6 carbon：7,142 席 + 170 BPM 荧光棒（默认全关，不破坏 OFF 基线）
            if (LiveSongConfig.Enabled && !string.IsNullOrEmpty(LiveSongConfig.Current.programDir))
            {
                var config=LiveSongConfig.Current;
                externalCrowd=true;
                gpuCrowd=GenericGpuCrowd.Open(ctx.MainCamera,config.programDir,config.programId,config.crowdTextures);
                if(gpuCrowd!=null)
                {
                    gpuCrowd.CanDraw=()=>{gpuCrowd.Bake=(Color)Shader.GetGlobalVector("_VLLightmapColor");return !(ctx.ModuleMetrics.TryGetValue("LiveConsole",out var ctl) && ctl is LiveConsoleEffects view) || view.Crowd;};
                    gpuCrowd.OnDraw=()=>
                    {
                        if(ctx.ModuleMetrics.TryGetValue("LiveConsole",out var ctl) && ctl is LiveConsoleEffects view)
                            view.DrewCrowd=true;
                    };
                    ctx.ModuleMetrics["M7.stage6Seats"]=gpuCrowd.SeatCount;
                    ctx.ModuleMetrics["M7.gpuBones"]=gpuCrowd.Bones;
                }
                return;
            }
            LoadCrowdAssets();
            if (Stage6CarbonConsumer.Enabled || LiveSongConfig.Enabled)
            {
                stage6 = new Stage6CarbonConsumer(ctx, _crowdMesh, penlightMesh);
                ctx.ModuleMetrics["M7.stage6Carbon"] = true;
                ctx.ModuleMetrics["M7.stage6Seats"] = stage6.SeatCount;
            }

            if (LiveSongConfig.Enabled) return;
            var layout = LoadCrowdLayout();
            BuildCrowd(layout);
            if (stage6 == null) BuildPenlights(layout);
            if (stage6 == null && !LiveSongConfig.Enabled) BuildBeamsAndHalos();

            ctx.ModuleMetrics["M7.crowdGroups"] = crowdRenderers.Count;
            ctx.ModuleMetrics["M7.penlights"] = penlightTransforms.Count;
            ctx.ModuleMetrics["M7.penlightBuckets"] = penlightMaterials.Length;
            ctx.ModuleMetrics["M7.beams"] = beams.Count;
            ctx.ModuleMetrics["M7.halos"] = halos.Count;
            ctx.ModuleMetrics["M7.layoutPersons"] = layout.length;

            Debug.Log("[M7] crowdGroups=" + crowdRenderers.Count
                + " penlights=" + penlightTransforms.Count
                + " beams=" + beams.Count + " halos=" + halos.Count
                + " persons=" + layout.length);
        }

        // ---------------------------------------------------------------------
        // bundle 载入（与 M5 相同的 344 字节 header 还原 + sha 校验）
        // ---------------------------------------------------------------------
        Bundle FindBundle(string key, string inputsPath)
        {
            var inputs = JsonUtility.FromJson<Inputs>(File.ReadAllText(inputsPath));
            if (inputs == null || inputs.bundles == null) throw new InvalidOperationException("M7: bundle-inputs parse failed");
            var rec = inputs.bundles.FirstOrDefault(b => b != null && b.key == key);
            if (rec == null) throw new FileNotFoundException("M7: bundle record missing: " + key);
            return rec;
        }

        AssetBundle LoadBundleRestored(Bundle rec)
        {
            var data = File.ReadAllBytes(rec.path);
            if (!string.IsNullOrEmpty(rec.sha256))
            {
                var h = Hash(data);
                if (!string.Equals(h, rec.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("M7: sha256 mismatch for " + rec.key);
            }
            if (!string.IsNullOrEmpty(rec.prefix))
            {
                var head = Convert.FromBase64String(rec.prefix);
                Array.Copy(head, data, head.Length);
                if (!string.IsNullOrEmpty(rec.decodedSha256))
                {
                    var h2 = Hash(data);
                    if (!string.Equals(h2, rec.decodedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("M7: decodedSha256 mismatch for " + rec.key);
                }
            }
            var ab = AssetBundle.LoadFromMemory(data);
            if (ab == null) throw new IOException("M7: LoadFromMemory failed for " + rec.key);
            return ab;
        }

        static string Hash(byte[] b)
        {
            using (var h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
        }

        void LoadCrowdAssets()
        {
            var inputsPath = Path.Combine(ctx.RootDir, "bundle-inputs.d-drive.json");
            if (!File.Exists(inputsPath)) throw new FileNotFoundException("M7: bundle-inputs missing: " + inputsPath);

            var rec = FindBundle(LiveSongConfig.Enabled ? LiveSongConfig.Current.crowdBundle : "crw_mdl_mix_00-02_00", inputsPath);
            var ab = LoadBundleRestored(rec);
            if(LiveSongConfig.Enabled) crowdOwner=ab;

            var meshes = ab.LoadAllAssets<Mesh>();
            penlightMesh = meshes.FirstOrDefault(m => m != null && m.name == "Mesh_Penlight");
            var crowdMesh = meshes.FirstOrDefault(m => m != null && m.name == "Mesh_Crowd");
            if (penlightMesh == null) throw new InvalidOperationException("M7: Mesh_Penlight not in crowd bundle");
            if (crowdMesh == null) throw new InvalidOperationException("M7: Mesh_Crowd not in crowd bundle");

            if (LiveSongConfig.Enabled)
            {
                _crowdMesh = crowdMesh;
                penlightMaterials = Array.Empty<Material>();
                // Bundle 继续持有 Mesh，直至绘制批次全部释放。
                return;
            }
            // 观众纹理：优先官方 bundle 纹理；但 crowd 纹理是外部 .resS 流式数据
            // （archive:/CAB-*.resS），batchmode 下 Unity 无法解析 → LoadAllAssets<Texture2D>
            // 返回空。此时回退到程序化观众剪影纹理（保证不纯黑 + magentaPx==0），
            // 并在 report 中如实记录所用路径。
            var unlit = Shader.Find(URP_UNLIT);
            if (unlit == null) unlit = Shader.Find("Unlit/Texture");
            if (unlit == null) throw new InvalidOperationException("M7: no Unlit shader available");

            Texture2D[] texs = null;
            try { texs = ab.LoadAllAssets<Texture2D>(); } catch { texs = null; }
            var audienceTexs = (texs != null)
                ? texs.Where(t => t != null && t.name != null && t.name.StartsWith("t_crw_audience", StringComparison.Ordinal))
                       .OrderBy(t => t.name, StringComparer.Ordinal).ToArray()
                : new Texture2D[0];

            if (audienceTexs.Length == 0)
            {
                // 程序化观众剪影图集（4 张变体：不同身高/色相的远景人群剪影）
                audienceTexs = new Texture2D[4];
                audienceTexs[0] = BuildCrowdSilhouetteTexture(256, 0.58f, new Color(0.30f, 0.32f, 0.44f));
                audienceTexs[1] = BuildCrowdSilhouetteTexture(256, 0.62f, new Color(0.24f, 0.26f, 0.40f));
                audienceTexs[2] = BuildCrowdSilhouetteTexture(256, 0.55f, new Color(0.34f, 0.34f, 0.46f));
                audienceTexs[3] = BuildCrowdSilhouetteTexture(256, 0.60f, new Color(0.28f, 0.30f, 0.42f));
                _usedOfficialCrowdTexture = false;
            }
            else
            {
                _usedOfficialCrowdTexture = true;
            }

            crowdMaterials = new Material[audienceTexs.Length];
            var crowdShader = Shader.Find("Gakumas/M7CrowdUnlit");
            if (crowdShader == null) crowdShader = Shader.Find(URP_UNLIT);
            for (int i = 0; i < audienceTexs.Length; i++)
            {
                var m = new Material(crowdShader) { name = "M7_Crowd_" + i };
                m.SetTexture("_BaseMap", audienceTexs[i]);
                // Neon R2 P0-1：观众剪影透明背景(0,0,0,0) 需 Alpha 混合穿透，
                // 否则渲染成黑 T-Pose 小人；暗场基色压极深避免发灰。
                m.SetColor("_BaseColor", new Color(0.02f, 0.025f, 0.06f, 0.80f));
                crowdMaterials[i] = m;
            }

            // 荧光棒 additive 材质（6 色桶）+ 软光点贴图
            glowTex = BuildRadialTexture(64);
            penlightMaterials = new Material[PENLIGHT_COLORS.Length];
            for (int i = 0; i < PENLIGHT_COLORS.Length; i++)
            {
                var m = MakeAdditiveUnlit("M7_Penlight_" + i, glowTex, PENLIGHT_COLORS[i]);
                penlightMaterials[i] = m;
            }

            // 荧光棒杆身（Mesh_Penlight submesh 1 = 4 顶点细杆）：Neon R2 P0-1 要求隐藏
            // 不透明黑杆身（放大 2.4–3.0× 远景全是黑块），用加法 Shader + 全零 alpha
            // 使其完全不贡献，只保留 submesh 0 发光头。
            var stickMat = new Material(Shader.Find("Gakumas/M7AdditiveUnlit")) { name = "M7_Penlight_Stick" };
            stickMat.SetColor("_BaseColor", new Color(0f, 0f, 0f, 0f));
            _penlightStickMaterial = stickMat;

            // crowdMesh 8 submesh → 循环使用观众纹理材质
            var crowdSubmeshCount = crowdMesh.subMeshCount;
            var submeshMats = new Material[crowdSubmeshCount];
            for (int s = 0; s < crowdSubmeshCount; s++) submeshMats[s] = crowdMaterials[s % crowdMaterials.Length];

            // 观众身体：把 8 人/组 mesh 存为静态 MeshFilter 用（不蒙皮）
            ctx.ModuleMetrics["M7.crowdMeshSubmeshes"] = crowdSubmeshCount;
            ctx.ModuleMetrics["M7.usedOfficialCrowdTexture"] = _usedOfficialCrowdTexture;
            // 存到字段供 BuildCrowd 使用
            _crowdMesh = crowdMesh;
            _crowdSubmeshMats = submeshMats;
            _crowdTexCount = audienceTexs.Length;

            ab.Unload(false);
        }

        AssetBundle crowdOwner;
        Mesh _crowdMesh;
        Material[] _crowdSubmeshMats;
        Material _penlightStickMaterial;
        int _crowdTexCount;
        bool _usedOfficialCrowdTexture = true;

        CrowdLayout LoadCrowdLayout()
        {
            var path = Path.Combine(ctx.DataDir, "crowd_layout_7142.json");
            if (!File.Exists(path)) throw new FileNotFoundException("M7: crowd layout missing: " + path);
            var layout = JsonUtility.FromJson<CrowdLayout>(File.ReadAllText(path));
            if (layout == null || layout.personInfos == null || layout.personInfos.Length == 0)
                throw new InvalidOperationException("M7: crowd layout parse failed");
            return layout;
        }

        void BuildCrowd(CrowdLayout layout)
        {
            // Neon/Codex R5 任务1：官方观众贴图为 .resS 流在 batchmode 下读不到，
            // 回退的 Mesh_Crowd 静态 T-Pose 实体人形在浅色背景下呈现大片黑色 T 形/十字黑块。
            // F02 原片观众席本质是 1429 支发光荧光棒构成的璀璨星海，不需要粗糙黑剪影网格。
            // 因此直接关闭 Mesh_Crowd 渲染（保留坐席位置数据仅供荧光棒使用）。
            var people = layout.personInfos.OrderBy(p => p.z).ThenBy(p => p.x).ToArray();
            const int STRIDE = 72;   // ~7142/72 ≈ 99 组 × 8 人 ≈ 790 人
            for (int i = 0; i < people.Length; i += STRIDE)
            {
                var p = people[i];
                var go = new GameObject("M7_CrowdGroup_" + crowdRenderers.Count);
                go.transform.SetParent(m7Root.transform, false);
                go.transform.localPosition = new Vector3(p.x, p.y, p.z);
                go.transform.localRotation = Quaternion.Euler(0f, p.rotY * Mathf.Rad2Deg, 0f);
                go.transform.localScale = Vector3.one * p.scale;
                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = _crowdMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterials = _crowdSubmeshMats;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                // R5: 关闭 Mesh_Crowd 渲染，杜绝黑色 T-Pose 人形剪影
                mr.enabled = false;
                crowdRenderers.Add(mr);
            }
        }

        void BuildPenlights(CrowdLayout layout)
        {
            var people = layout.personInfos.OrderBy(p => p.z).ThenBy(p => p.x).ToArray();
            const int STRIDE = 5;    // ~7142/5 ≈ 1428 支
            const int MAX = 1500;
            penlightPhase = new float[people.Length / STRIDE + 1];
            penlightBaseY = new double[people.Length / STRIDE + 1];
            int idx = 0;
            for (int i = 0; i < people.Length && idx < MAX; i += STRIDE)
            {
                var p = people[i];
                var go = new GameObject("M7_Penlight_" + idx);
                go.transform.SetParent(m7Root.transform, false);
                // 荧光棒举在坐席上方（手部高度）
                double baseY = p.y + 1.35;
                go.transform.localPosition = new Vector3(p.x, (float)baseY, p.z);
                go.transform.localScale = Vector3.one * (2.4f + (idx % 3) * 0.3f);
                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = penlightMesh;
                var mr = go.AddComponent<MeshRenderer>();
                int bucket = (idx + (int)(p.x * 7f)) % penlightMaterials.Length;
                if (bucket < 0) bucket = (-bucket) % penlightMaterials.Length;
                // 两 submesh：[0] 发光头部 → 色桶 additive；[1] 杆身 → 暗色
                mr.sharedMaterials = new Material[] { penlightMaterials[bucket], _penlightStickMaterial };
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                penlightTransforms.Add(go.transform);
                penlightBucket.Add(bucket);
                penlightPhase[idx] = (idx * 0.6180339887f) % 1f;
                penlightBaseY[idx] = baseY;
                idx++;
            }
        }

        // ---------------------------------------------------------------------
        // 光束 + 光晕
        // ---------------------------------------------------------------------
        void BuildBeamsAndHalos()
        {
            axialTex = BuildAxialTexture(64);
            beamMaterial = MakeAdditiveUnlit("M7_Beam", axialTex, new Color(0.35f, 0.75f, 1.0f));

            var radial = BuildRadialTexture(128);
            haloMaterial = MakeAdditiveUnlit("M7_Halo", radial, new Color(0.30f, 0.70f, 1.0f));

            coneMesh = BuildConeMesh(24, 0.5f, 5.0f);
            discMesh = BuildDiscMesh(1.6f);

            // 地灯位置：读离线烘焙的 stage_floor_light_anchors.json（干净 object 结构，
            // 已去重），并做 x 轴对称镜像（源数据以右侧+中列为主），补齐两侧青蓝地灯。
            var anchors = new List<Vector3>();
            var lightPosPath = Path.Combine(ctx.DataDir, "stage_floor_light_anchors.json");
            if (File.Exists(lightPosPath))
            {
                var doc = JsonUtility.FromJson<AnchorDoc>(File.ReadAllText(lightPosPath));
                if (doc != null && doc.anchors != null)
                {
                    foreach (var lp in doc.anchors)
                    {
                        if (lp == null) continue;
                        anchors.Add(new Vector3(lp.x, 0.02f, lp.z));
                        // 对称镜像（左侧），跳过近零避免重复
                        if (Mathf.Abs(lp.x) > 0.3f)
                            anchors.Add(new Vector3(-lp.x, 0.02f, lp.z));
                    }
                }
            }
            // M5 地灯组（GROUP_POS 前 14 个，两侧成排）
            for (int i = 0; i < 14; i++)
            {
                float x = -3f + (i % 7) * 1.6f;
                float z = (i < 7) ? 2.6f : 1.8f;
                anchors.Add(new Vector3(x, 0.02f, z));
            }

            // 去重（按 0.2 栅格），避免重复光晕
            var seen = new HashSet<long>();
            var unique = new List<Vector3>();
            var actorXZ = new Vector2(0f, -5.6f);  // 花海咲季本体大致位置（8.4s 中景）
            foreach (var a in anchors)
            {
                // 排除过于靠近角色的锚点，避免加法光晕糊在人物上
                var dxz = new Vector2(a.x - actorXZ.x, a.z - actorXZ.y);
                if (dxz.magnitude < 2.4f) continue;
                long k = ((long)Mathf.RoundToInt(a.x * 5f) & 0xFFFF) << 32
                       | ((long)Mathf.RoundToInt(a.z * 5f) & 0xFFFF);
                if (seen.Add(k)) unique.Add(a);
            }
            // 限制数量，控制 draw call / 曝光；按 z 排序保留近舞台地灯
            if (unique.Count > 34) unique = unique.OrderBy(a => a.z).Take(34).ToList();

            for (int i = 0; i < unique.Count; i++)
            {
                var a = unique[i];

                // 光晕：平贴地面 disc
                var hGo = new GameObject("M7_Halo_" + i);
                hGo.transform.SetParent(m7Root.transform, false);
                hGo.transform.localPosition = new Vector3(a.x, 0.03f, a.z);
                hGo.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                hGo.transform.localScale = Vector3.one;
                var hmf = hGo.AddComponent<MeshFilter>();
                hmf.sharedMesh = discMesh;
                var hmr = hGo.AddComponent<MeshRenderer>();
                hmr.sharedMaterial = haloMaterial;
                hmr.shadowCastingMode = ShadowCastingMode.Off;
                hmr.receiveShadows = false;
                halos.Add(new HaloInst { tr = hGo.transform, phase = i * 0.37f });

                // 光束：从地灯向上锥形
                var bGo = new GameObject("M7_Beam_" + i);
                bGo.transform.SetParent(m7Root.transform, false);
                bGo.transform.localPosition = new Vector3(a.x, 0.05f, a.z);
                // 轻微外倾，形成扇形
                float tilt = (a.x >= 0f ? 1f : -1f) * 6f;
                bGo.transform.localRotation = Quaternion.Euler(tilt, 0f, 0f);
                bGo.transform.localScale = Vector3.one;
                var bmf = bGo.AddComponent<MeshFilter>();
                bmf.sharedMesh = coneMesh;
                var bmr = bGo.AddComponent<MeshRenderer>();
                bmr.sharedMaterial = beamMaterial;
                bmr.shadowCastingMode = ShadowCastingMode.Off;
                bmr.receiveShadows = false;
                beams.Add(new BeamInst { tr = bGo.transform, phase = i * 0.53f });
            }
        }

        // ---------------------------------------------------------------------
        // 每帧驱动
        // ---------------------------------------------------------------------
        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            if (!initialized) return;
            if(externalCrowd)
            {
                gpuCrowd?.Apply(timeSec);
                if(gpuCrowd!=null)
                {
                    context.ModuleMetrics["seats"]=gpuCrowd.Bodies;
                    context.ModuleMetrics["sticks"]=gpuCrowd.Props;
                    context.ModuleMetrics["seatFrame"]=gpuCrowd.Frame;
                }
                return;
            }
            double tt = frameIndex / 30.0;
            float t = (float)tt;

            // Stage6 carbon：全量接管观众席与荧光棒，跳过旧 M7 占位（旧 120 BPM 棒、
            // 34 假地灯盘 M7_Halo_*、34 假光柱 M7_Beam_*）。
            if (stage6 != null)
            {
                stage6.Apply(frameIndex);
                return;
            }

            float beat = Mathf.Sin(t * Mathf.PI * 2f * BEAT_HZ);

            // 舞台主色（M5 已写入），8.4s 前后为青蓝主调
            Vector3 stageCol = ctx.StageAvgLightColor;
            float boost = Mathf.Clamp01(ctx.StageLightBoost);
            // 青蓝地板灯主色（8.4s 两侧青蓝）
            Color beamColor = new Color(
                Mathf.Lerp(0.05f, stageCol.x, 0.35f),
                Mathf.Lerp(0.62f, stageCol.y, 0.30f),
                Mathf.Lerp(1.00f, stageCol.z, 0.25f), 1f);
            beamColor.r = Mathf.Min(beamColor.r, 0.45f);
            beamColor.g = Mathf.Min(beamColor.g, 0.80f);
            beamColor.b = Mathf.Min(beamColor.b, 1.00f);

            // 荧光棒随节拍轻微挥动
            float amp = 0.10f + 0.06f * boost;
            for (int i = 0; i < penlightTransforms.Count; i++)
            {
                var tr = penlightTransforms[i];
                if (tr == null) continue;
                float ph = penlightPhase[i];
                float sw = Mathf.Sin(t * Mathf.PI * 2f * BEAT_HZ + ph * 6.283f);
                float sw2 = Mathf.Sin(t * Mathf.PI * 2f * BEAT_HZ * 0.5f + ph * 6.283f);
                tr.localRotation = Quaternion.Euler(sw * amp * 55f, i * 137.5f, sw2 * amp * 28f);
                // y 基准：坐席 y + 1.35（不含增量，避免逐帧漂移）
                float baseY = (float)penlightBaseY[i];
                tr.localPosition = new Vector3(tr.localPosition.x, baseY + Mathf.Sin(sw2) * 0.03f, tr.localPosition.z);
            }

            // 光束/光晕随舞台强弱脉冲
            // Neon R5 任务2：20-23s 舞台前沿白点爆发（f687 23245px）根因是 34 个地光晕
            // 加法叠加冲白。光束保持克制，光晕 Alpha 大幅压低（地面 disc 前缘重叠最多）。
            float beamAlpha = Mathf.Clamp(0.06f + 0.20f * boost, 0.06f, 0.26f);
            float haloAlpha = Mathf.Clamp(0.03f + 0.07f * boost, 0.03f, 0.10f);
            beamMaterial.SetColor("_BaseColor", beamColor * beamAlpha);
            haloMaterial.SetColor("_BaseColor", beamColor * haloAlpha);

            // 荧光棒 HDR 提亮：只让 2–4px 微小荧光棒头突破 Bloom threshold=1.05，
            // 在暗场馆中绽放星海（Neon xHigh RC-2 建议 1.6–2.4×）。
            for (int i = 0; i < penlightMaterials.Length; i++)
            {
                if (penlightMaterials[i] == null) continue;
                penlightMaterials[i].SetColor("_BaseColor", PENLIGHT_COLORS[i] * 2.0f);
            }

            for (int i = 0; i < beams.Count; i++)
            {
                var tr = beams[i].tr;
                if (tr == null) continue;
                float sw = Mathf.Sin(t * Mathf.PI * 2f * BEAT_HZ + beams[i].phase);
                var sc = tr.localScale;
                sc.y = 0.85f + 0.15f * sw;
                tr.localScale = sc;
            }
            for (int i = 0; i < halos.Count; i++)
            {
                var tr = halos[i].tr;
                if (tr == null) continue;
                float sw = Mathf.Sin(t * Mathf.PI * 2f * BEAT_HZ + halos[i].phase);
                var sc = tr.localScale;
                sc.x = sc.z = 0.85f + 0.25f * sw;
                tr.localScale = sc;
            }
        }

        // ---------------------------------------------------------------------
        // 材质 / 贴图 / 网格构建
        // ---------------------------------------------------------------------
        Material MakeAdditiveUnlit(string name, Texture2D tex, Color color)
        {
            // Neon R2 P0-1：改用硬编码加法 Shader，GPU 状态层保证物理上不可能画黑像素。
            var sh = Shader.Find("Gakumas/M7AdditiveUnlit");
            if (sh == null) throw new InvalidOperationException("M7: Gakumas/M7AdditiveUnlit not found");
            var m = new Material(sh) { name = name };
            m.SetTexture("_BaseMap", tex);
            m.SetColor("_BaseColor", color);
            return m;
        }

        // 程序化观众剪影贴图（用于官方纹理 .resS 无法解析时的回退）：
        // 在 alpha 通道画若干「头部圆 + 肩部椭圆」的远景人群剪影，颜色由 _BaseColor 染色。
        static Texture2D BuildCrowdSilhouetteTexture(int size, float headSize, Color color)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            var rng = new System.Random(1234);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                    px[y * size + x] = new Color(0f, 0f, 0f, 0f);
            }
            // 画 24 个剪影（头 + 肩）
            for (int i = 0; i < 24; i++)
            {
                float cx = (rng.Next(size * 100) / 100f);
                float cy = (rng.Next(size * 55) / 100f) + size * 0.30f;
                float hs = headSize * size * 0.14f;
                // 头
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        float dx = (x - cx) / hs, dy = (y - cy) / hs;
                        if (dx * dx + dy * dy <= 1f)
                            px[y * size + x] = new Color(color.r, color.g, color.b, 1f);
                    }
                // 肩
                float sw = hs * 2.2f;
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        float dx = (x - cx) / sw, dy = (y - (cy + hs * 1.2f)) / (hs * 0.8f);
                        if (dx * dx + dy * dy <= 1f && dy > -0.6f)
                            px[y * size + x] = new Color(color.r, color.g, color.b, 1f);
                    }
            }
            t.SetPixels(px);
            t.Apply();
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        // 径向渐变（中心白 → 边缘黑），用于软光点/光晕
        static Texture2D BuildRadialTexture(int size)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float d = Mathf.Clamp01(Mathf.Sqrt(dx * dx + dy * dy));
                    float g = Mathf.SmoothStep(1f, 0f, d);
                    g = g * g; // 更集中的软核
                    px[y * size + x] = new Color(g, g, g, g);
                }
            }
            t.SetPixels(px);
            t.Apply();
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        // 轴向渐变（底=地灯=亮 → 顶=尖=暗），用于从地面向上打出的锥形光束
        static Texture2D BuildAxialTexture(int size)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                // v=0 顶部（尖，暗） → v=1 底部（地灯，亮）
                float v = (float)y / (size - 1);
                float g = Mathf.Pow(v, 1.4f);
                for (int x = 0; x < size; x++)
                    px[y * size + x] = new Color(g, g, g, g);
            }
            t.SetPixels(px);
            t.Apply();
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        // 锥形光束：顶点在 (0,height,0)，底面圆在 y=0，v 从尖(0)到底(1)
        static Mesh BuildConeMesh(int segments, float radius, float height)
        {
            var mesh = new Mesh { name = "M7_ConeBeam" };
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();

            // 底面圆心（y=0），用于封底（可选，不封底更省）
            verts.Add(new Vector3(0f, 0f, 0f));
            uvs.Add(new Vector2(0.5f, 1f));
            int centerIdx = 0;

            // 底圆环顶点（y=0）
            for (int i = 0; i < segments; i++)
            {
                float ang = (float)i / segments * Mathf.PI * 2f;
                verts.Add(new Vector3(Mathf.Cos(ang) * radius, 0f, Mathf.Sin(ang) * radius));
                uvs.Add(new Vector2((float)i / segments, 1f));
            }
            // 顶点（尖，y=height）
            verts.Add(new Vector3(0f, height, 0f));
            uvs.Add(new Vector2(0.5f, 0f));
            int apexIdx = verts.Count - 1;

            // 侧面三角形：尖 → 环(i) → 环(i+1)
            for (int i = 0; i < segments; i++)
            {
                int a = 1 + i;
                int b = 1 + (i + 1) % segments;
                tris.Add(apexIdx); tris.Add(b); tris.Add(a);
            }

            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        // 圆盘（平贴地面光晕）
        static Mesh BuildDiscMesh(float radius)
        {
            var mesh = new Mesh { name = "M7_Disc" };
            int seg = 32;
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();
            verts.Add(new Vector3(0f, 0f, 0f));
            uvs.Add(new Vector2(0.5f, 0.5f));
            for (int i = 0; i < seg; i++)
            {
                float ang = (float)i / seg * Mathf.PI * 2f;
                verts.Add(new Vector3(Mathf.Cos(ang) * radius, 0f, Mathf.Sin(ang) * radius));
                uvs.Add(new Vector2(Mathf.Cos(ang) * 0.5f + 0.5f, Mathf.Sin(ang) * 0.5f + 0.5f));
            }
            for (int i = 0; i < seg; i++)
            {
                int a = 1 + i;
                int b = 1 + (i + 1) % seg;
                tris.Add(0); tris.Add(a); tris.Add(b);
            }
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        // ---------------------------------------------------------------------
        // 报告 + 清理
        // ---------------------------------------------------------------------
        public void WriteReport(LiveContext context, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            if(externalCrowd)
            {
                File.WriteAllText(Path.Combine(reportDir,"M7-report.txt"),gpuCrowd?.Status ?? "No crowd in external program");
                return;
            }
            if (LiveSongConfig.Enabled)
            {
                File.WriteAllText(Path.Combine(reportDir,"M7-report.txt"),"Stage6 seats=" + stage6.SeatCount + " instances=" + stage6.InstanceCount + " beams=" + beams.Count + " halos=" + halos.Count + " APPROX_TEMP");
                return;
            }
            var lines = new List<string>
            {
                "[M7] CrowdAndBeamsModule",
                "  Id=" + Id + " Order=" + Order,
                "  stage6Carbon=" + (stage6 != null),
                "  crowdGroups=" + crowdRenderers.Count,
                "  crowdTexCount=" + _crowdTexCount,
                "  usedOfficialCrowdTexture=" + _usedOfficialCrowdTexture,
                "  crowdMeshSubmeshes=" + (ctx.ModuleMetrics.ContainsKey("M7.crowdMeshSubmeshes") ? ctx.ModuleMetrics["M7.crowdMeshSubmeshes"].ToString() : "-"),
                "  penlights=" + penlightTransforms.Count,
                "  penlightBuckets=" + penlightMaterials.Length,
                "  beams=" + beams.Count,
                "  halos=" + halos.Count,
                "  layoutPersons=" + (ctx.ModuleMetrics.ContainsKey("M7.layoutPersons") ? ctx.ModuleMetrics["M7.layoutPersons"].ToString() : "-"),
                "  stageAvgLightColor=" + ctx.StageAvgLightColor.ToString("F3"),
                "  stageLightBoost=" + ctx.StageLightBoost.ToString("F3"),
                "  stage6Instances=" + (stage6 != null ? stage6.InstanceCount.ToString() : "-"),
                "  note=crowd geometry/mesh/penlight from official crw_mdl_mix bundle",
                "  note=crowd textures are external .resS stream data (unresolvable in batchmode); "
                    + (_usedOfficialCrowdTexture ? "official textures used" : "procedural silhouette fallback used"),
                "  note=crowd static (no crw_mot AnimationClip playback); penlights procedurally waved by beat",
                "  note=beams/halos are procedural additive geometry (Bloom is M6, not stacked here)",
                "  note=stage6 carbon consumes task008_stage6_batch shards (7142 seats, 170 BPM, APPROX_TEMP per-seat penlight sampling)",
            };
            File.WriteAllLines(Path.Combine(reportDir, "M7-report.txt"), lines);
        }

        public void Cleanup(LiveContext context)
        {
            gpuCrowd?.Dispose();gpuCrowd=null;externalCrowd=false;
            stage6?.Dispose(); stage6 = null;
            foreach (var r in crowdRenderers) { if (r != null) UnityEngine.Object.DestroyImmediate(r.gameObject); }
            crowdRenderers.Clear();
            foreach (var tr in penlightTransforms) { if (tr != null) UnityEngine.Object.DestroyImmediate(tr.gameObject); }
            penlightTransforms.Clear();
            penlightBucket.Clear();
            foreach (var b in beams) { if (b.tr != null) UnityEngine.Object.DestroyImmediate(b.tr.gameObject); }
            beams.Clear();
            foreach (var h in halos) { if (h.tr != null) UnityEngine.Object.DestroyImmediate(h.tr.gameObject); }
            halos.Clear();
            if (m7Root != null) { UnityEngine.Object.DestroyImmediate(m7Root); m7Root = null; }
            if (glowTex != null) UnityEngine.Object.DestroyImmediate(glowTex);
            if (axialTex != null) UnityEngine.Object.DestroyImmediate(axialTex);
            if (coneMesh != null) UnityEngine.Object.DestroyImmediate(coneMesh);
            if (discMesh != null) UnityEngine.Object.DestroyImmediate(discMesh);
            if(crowdOwner)
            {
                crowdOwner.Unload(true);
                crowdOwner=null; penlightMesh=null;
            }
            _crowdMesh = null;
            _crowdSubmeshMats = null;
            initialized = false;
        }
    }
}
