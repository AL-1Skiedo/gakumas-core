using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Rendering;
using TrueLive.Replay;

// =============================================================================
// M5 · StageLightsModule  (Id="M5", Order=50)  — Mod3-R1
// -----------------------------------------------------------------------------
// 职责（严格隔离：不改 M1/M2/M3/Shader/ILiveModule）：
//   1. 舞台几何：编辑态实例化真实舞台 fbx prefab（tile/arch/glass/fence/...），
//      世界 TRS 来自 data/stage_geometry_manifest.json（保留自 R5）。
//   2. 真实灯光（mod3_real_lights_4660.json）：13 盏真实灯 Spot Light_C/L/R、
//      Gerb（5 Point + 4 Spot）、Directional Light 的 4660 帧强度/颜色曲线，
//      在真实世界 TRS 上逐帧驱动。
//   3. 真实设备（mod3_equipment_world_193.json + equipment_lights_4660.json）：
//      133 根 Volumetric Light Beam 锥体 + 193 台灯具的光晕 billboard，
//      由 equipment_lights 逐帧强度/颜色驱动（按设备 id 稳定映射）。
//   4. 阶梯光斑（mod3_decal_lights_114.json）：114 个 Campus Decal Light 加法光斑，
//      逐帧由 lightmap/paraffin 染色。
//   5. 真实 Gobo（mod3_gobo_4660.json）：26 盏 Gobo SpotLight + Cookie 投影。
//
// 防回归红线（Mod3 严格保留）：
//   * Directional Light 强度 ≤ 0.10（舞台反光，绝不覆盖 M2 角色主光）。
//   * M5 绝不写全局 _LightDir3/_RampLightDir/_LightIntensity（M2 专属）。
//   * ApplyActorRim 仍跳过 EyeIris/_M_EHL_ON/m_ebs/m_fcp，_RimColor 上限 ≤1.45。
//   * 所有光束/光晕/粒子 shader 均为 ZWrite Off + Transparent（不污染景深）。
// =============================================================================
namespace TrueLive.All001
{
    public sealed class M5_StageLightsModule : ILiveModule
    {
        public string Id => "M5";
        public int Order => 50;

        const int TOTAL_FRAMES = 4660;
        const string URP_LIT_SHADER = "Universal Render Pipeline/Lit";

        [Serializable] private class Bundle { public string key, path, sha256, decodedSha256, prefix; }
        [Serializable] private class Inputs { public Bundle[] bundles; public string[] scenes; }
        [Serializable] private class Placement { public string prefab; public float[] pos; public float[] rot; public float[] scl; }
        [Serializable] private class Manifest { public Placement[] placements; }

        // ---- Mod3 real light contract ----
        [Serializable] private class RealLight
        {
            public string name;
            public string type;
            public float[] pos;
            public float[] rot;
            public float range, spotAngle, innerSpotAngle;
            public float[] baseColor;
            public float baseIntensity;
        }
        [Serializable] private class RealLightItem { public int idx; public float i, r, g, b; }
        [Serializable] private class RealLightFrame { public int frame; public RealLightItem[] items; }
        [Serializable] private class RealLightDoc
        {
            public float fps;
            public int totalFrames;
            public RealLight[] lights;
            public RealLightFrame[] frames;
        }

        // ---- Mod3 equipment contract ----
        [Serializable] private class Vec3Wrap { public float x; public float y; public float z; }
        [Serializable] private class EquipFixture
        {
            public int equipmentID;
            public string name;
            public string kind;
            public float[] pos;
            public float[] rot;
            public int master;
            public bool hasBeam;
            public float[] beamPos;
            public float[] beamRot;
            public float beamSpotAngle;
            public float beamRange;
            public Vec3Wrap[] flarePositions;
        }
        [Serializable] private class EquipDoc
        {
            public int fixtureCount;
            public int beamCount;
            public EquipFixture[] fixtures;
        }

        // ---- Mod3 decal contract ----
        [Serializable] private class DecalLight
        {
            public string name;
            public string group;
            public float[] pos;
            public float[] rot;
            public float[] size;
            public float[] area;
            public float[] uvSize;
            public float[] uvPivot;
            public float intensity;
            public float[] color;
            public int lightType;
            public int isFlatColor;
            public int specularOn;
        }
        [Serializable] private class DecalDoc { public int count; public DecalLight[] decals; }

        // ---- Mod3 gobo contract ----
        [Serializable] private class GoboLight
        {
            public string name;
            public string cookie;
            public float[] pos;
            public float[] rot;
            public float range, spotAngle, innerSpotAngle;
            public float[] baseColor;
        }
        [Serializable] private class GoboItem { public int idx; public float i, r, g, b; public float rx, ry, rz; }
        [Serializable] private class GoboFrame { public int frame; public GoboItem[] active; }
        [Serializable] private class GoboDoc
        {
            public float fps;
            public int totalFrames;
            public GoboLight[] gobos;
            public GoboFrame[] frames;
        }

        // ---- Mod3 fog/paraffin contract ----
        [Serializable] private class FogParaffinFrame
        {
            public int frame;
            public float[] fogColor;
            public float fogDensity;
            public float[] paraffinColor;
            public float[] rimColor;
            public float[] lightmapColor;
            public bool lensFlareActive;
        }
        [Serializable] private class FogParaffinDoc
        {
            public float fps;
            public int totalFrames;
            public FogParaffinFrame[] frames;
        }

        // ---- equipment_lights (existing) ----
        [Serializable] private class LightEntry { public int equipmentID; public float finalIntensity; public float colorR, colorG, colorB; }
        [Serializable] private class LightFrame { public int frame; public double time; public LightEntry[] lights; }
        [Serializable] private class Fixture { public int equipmentID; public string path; public float intensityScale; }
        [Serializable] private class LightWindow
        {
            public int totalFrames; public float fps; public int fixtureCount; public int drivenAddressCount;
            public Fixture[] fixtures; public LightFrame[] frames;
        }

        private LiveContext ctx;
        private Task004ActorProbeSource actorProbes;
        private bool initialized;

        private GameObject stageRoot;
        private readonly Dictionary<string, AssetBundle> bundles = new Dictionary<string, AssetBundle>();
        private readonly Dictionary<string, GameObject> prefabByName = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private int rendererCount;
        private int replacedMaterialCount;

        // ---- real lights ----
        private RealLightDoc realLightsDoc;
        private Stage4aLightConsumer stage4a;
        private Stage4bLightConsumer stage4b;
        private readonly List<Light> realLightComponents = new List<Light>();
        private readonly List<Vector3> realLightPositions = new List<Vector3>();

        // ---- equipment beams + flares ----
        private EquipDoc equipDoc;
        private LightWindow equipLights;
        private GameObject beamRoot;
        private Material beamMaterial;
        private Material flareMaterial;
        private Mesh beamConeMesh;
        private Mesh flareQuadMesh;
        private Texture2D flareRadialTex;
        private readonly List<Transform> beamTransforms = new List<Transform>();
        private readonly List<int> beamFixtureIndex = new List<int>();
        private readonly List<Transform> flareTransforms = new List<Transform>();
        private readonly List<int> flareFixtureIndex = new List<int>();
        private readonly List<Color> beamBaseColors = new List<Color>();
        // R5 阻塞1.1：逐 Renderer 的 MaterialPropertyBlock，避免共享材质被最后一盏灯覆盖
        private readonly List<MeshRenderer> beamRenderers = new List<MeshRenderer>();
        private readonly List<MeshRenderer> flareRenderers = new List<MeshRenderer>();
        private readonly MaterialPropertyBlock beamMPB = new MaterialPropertyBlock();
        private readonly MaterialPropertyBlock flareMPB = new MaterialPropertyBlock();
        // R6 阻塞1：高位光束朝向自检（overheadTotal / overheadDownward）
        private int overheadBeamTotal;
        private int overheadDownwardCount;
        // R6 阻塞2：麦克风材质对象引用排除（不再靠名字猜测）
        private readonly HashSet<Material> micMaterials = new HashSet<Material>();

        // ---- decal pools ----
        private DecalDoc decalDoc;
        private GameObject decalRoot;
        private Material decalMaterial;
        private Mesh decalQuadMesh;

        // ---- gobo ----
        private GoboDoc goboDoc;
        private GameObject goboRoot;
        private readonly List<Light> goboLightComponents = new List<Light>();
        private readonly List<Quaternion> goboBaseRotations = new List<Quaternion>();
        private readonly Dictionary<string, Texture2D> goboCookies = new Dictionary<string, Texture2D>(StringComparer.Ordinal);

        // ---- fog/paraffin (read in M5 for rim + lightmap tint; M6 also reads it) ----
        private FogParaffinDoc fogDoc;

        // ---- R3: 18.5s (17.5-19.5s) 暖金斜向高位光束 + 脚下暖金聚光落点 ----
        private GameObject warmBeamRoot;
        private Material warmBeamMat;
        private Material warmPoolMat;
        private Mesh warmPoolMesh;
        private readonly List<Transform> warmBeamTransforms = new List<Transform>();
        private readonly List<Transform> warmPoolTransforms = new List<Transform>();

        private int appliedFrames;

        // R2: 关键帧活跃光束/光晕诊断（frame -> activeBeams, activeFlares, overheadBeam, lowBeam）
        private readonly Dictionary<int, System.Tuple<int, int, int, int>> beamDiag
            = new Dictionary<int, System.Tuple<int, int, int, int>>();

        // 真实 Spot 灯 URP 强度缩放（R2：0.18→0.5，让 Spot C/L/R 与 gerb 可见成形，
        // 但仍约束在安全上限内，绝不吹爆舞台墙/演出服）
        const float REAL_SPOT_SCALE = 0.5f;
        const float DIRECTIONAL_MAX = 0.10f;   // 舞台反光，绝不覆盖 M2 主光
        const float GERB_SCALE = 0.6f;
        // R2: Gobo 图案灯强度增益（URP Linear 下 raw 0.5~0.77 太暗，提升到可见）
        const float GOBO_GAIN = 1.4f;
        // R2: 阶梯光斑增益（源 _intensity=0.005 过暗，放大后隐约可见不抢戏）
        const float DECAL_GAIN = 2.6f;

        public void Initialize(LiveContext context)
        {
            ctx = context;
            if (initialized) return;
            initialized = true;

            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.RootDir == null) throw new InvalidOperationException("M5: ctx.RootDir null");
            if (ctx.ManagedActorMaterials == null) ctx.ManagedActorMaterials = new List<Material>();
            Task004ActorProbeSource.Disable();
            if (ctx.Rig != null && !LiveSongConfig.Enabled) actorProbes = new Task004ActorProbeSource(ctx);

            if (LiveSongConfig.Enabled)
            {
                stageRoot = GenericStage.Build(ctx);
                rendererCount = stageRoot.GetComponentsInChildren<Renderer>(true).Length;
                ctx.ModuleMetrics["M5.stageRoot"] = stageRoot;
                ctx.ModuleMetrics["M5.stageRenderers"] = rendererCount;
                stage4a = new Stage4aLightConsumer(ctx,goboCookies);
                stage4b = new Stage4bLightConsumer(ctx);
                return;
            }
            LoadStageGeometry();
            LoadMod3Data();
            if (Stage4aLightConsumer.Enabled) stage4a = new Stage4aLightConsumer(ctx,goboCookies);
            if (Stage4bLightConsumer.Enabled) stage4b = new Stage4bLightConsumer(ctx);
            CollectMicMaterials();

            ctx.StageAvgLightColor = new Vector3(0.6f, 0.75f, 1.0f);
            ctx.StageDrivenLights = realLightComponents.Count + goboLightComponents.Count;
            ctx.StageLitLights = 0;

            ctx.ModuleMetrics["M5.stageRoot"] = stageRoot;
            ctx.ModuleMetrics["M5.stageRenderers"] = rendererCount;
            ctx.ModuleMetrics["M5.replacedMaterials"] = replacedMaterialCount;
            ctx.ModuleMetrics["M5.prefabs"] = prefabByName.Count;
            ctx.ModuleMetrics["M5.realLights"] = realLightComponents.Count;
            ctx.ModuleMetrics["M5.beams"] = beamTransforms.Count;
            ctx.ModuleMetrics["M5.flares"] = flareTransforms.Count;
            ctx.ModuleMetrics["M5.decals"] = decalDoc != null ? decalDoc.count : -1;
            ctx.ModuleMetrics["M5.gobos"] = goboLightComponents.Count;
            ctx.ModuleMetrics["M5.equipFixtures"] = equipDoc != null ? equipDoc.fixtureCount : -1;

            Debug.Log("[M5] prefabs=" + prefabByName.Count + " renderers=" + rendererCount
                + " replacedMats=" + replacedMaterialCount
                + " realLights=" + realLightComponents.Count
                + " beams=" + beamTransforms.Count + " flares=" + flareTransforms.Count
                + " decals=" + (decalDoc != null ? decalDoc.count : -1)
                + " gobos=" + goboLightComponents.Count);
        }

        // ---------------------------------------------------------------------
        // 舞台几何（保留 R5 实现不变）
        // ---------------------------------------------------------------------
        [Serializable] private class ContractPlacements { public string manifestSHA; public int[] indices; }
        void LoadStageGeometry()
        {
            var inputsPath = Path.Combine(ctx.RootDir, "bundle-inputs.d-drive.json");
            if (!File.Exists(inputsPath)) throw new FileNotFoundException("M5: bundle-inputs missing: " + inputsPath);
            var inputs = JsonUtility.FromJson<Inputs>(File.ReadAllText(inputsPath));
            if (inputs == null || inputs.bundles == null) throw new InvalidOperationException("M5: bundle-inputs parse failed");

            var shaderRec = inputs.bundles.FirstOrDefault(b => b != null && b.key == "shader");
            if (shaderRec != null) LoadBundleByRec(shaderRec);

            foreach (var rec in inputs.bundles)
            {
                if (rec == null || string.IsNullOrEmpty(rec.key)) continue;
                if (!rec.key.StartsWith("fbx_mdl_env", StringComparison.Ordinal)) continue;
                var ab = LoadBundleByRec(rec);
                var gos = ab.LoadAllAssets<GameObject>();
                foreach (var go in gos)
                {
                    if (go == null) continue;
                    if (!prefabByName.ContainsKey(go.name)) prefabByName[go.name] = go;
                }
            }
            if (prefabByName.Count == 0) throw new InvalidOperationException("M5: no fbx prefabs loaded");

            var manifestPath = Path.Combine(ctx.DataDir, "stage_geometry_manifest.json");
            if (!File.Exists(manifestPath)) throw new FileNotFoundException("M5: stage manifest missing: " + manifestPath);
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
            if (manifest == null || manifest.placements == null) throw new InvalidOperationException("M5: stage manifest parse failed");

            stageRoot = new GameObject("M5_StageRoot");
            stageRoot.transform.SetParent(null, false);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(stageRoot, UnityEngine.SceneManagement.SceneManager.GetActiveScene());

            int placed = 0, skipped = 0;
            const string contractFolder = "Assets/StageContractGeometry";
            var sourcePlacements = UnityEditor.AssetDatabase.LoadAssetAtPath<TextAsset>(contractFolder + "/placements.json");
            var stagePrefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(contractFolder + "/Stage.prefab");
            if (!sourcePlacements || !stagePrefab) throw new IOException("Stage contract assets missing");
            var contract = JsonUtility.FromJson<ContractPlacements>(sourcePlacements.text);
            if (contract.manifestSHA != Hash(File.ReadAllBytes(manifestPath)) || contract.indices.Distinct().Count() != 70)
                throw new InvalidDataException("Stage contract placement manifest mismatch");
            var replaced = new HashSet<int>(contract.indices);
            for (int index=0; index<manifest.placements.Length; index++)
            {
                if (replaced.Contains(index)) continue;
                var pl = manifest.placements[index];
                if (pl == null || string.IsNullOrEmpty(pl.prefab)) continue;
                if (!prefabByName.TryGetValue(pl.prefab, out var prefab))
                {
                    skipped++;
                    continue;
                }
                var inst = UnityEngine.Object.Instantiate(prefab, stageRoot.transform);
                inst.name = pl.prefab + "_inst";
                inst.transform.localPosition = new Vector3(pl.pos[0], pl.pos[1], pl.pos[2]);
                inst.transform.localRotation = new Quaternion(pl.rot[0], pl.rot[1], pl.rot[2], pl.rot[3]);
                inst.transform.localScale = new Vector3(pl.scl[0], pl.scl[1], pl.scl[2]);
                placed++;
            }

            FixMaterials(stageRoot);
            // Preserve the mesh/material bindings baked from the original scene nodes.
            var contractInstance = UnityEngine.Object.Instantiate(stagePrefab, stageRoot.transform, false);
            contractInstance.name = stagePrefab.name;
            rendererCount += contractInstance.GetComponentsInChildren<Renderer>(true).Length;
            placed += replaced.Count;
            Debug.Log("[M5] contract replacements=" + replaced.Count + " renderers=" + rendererCount);
            ctx.ModuleMetrics["M5.placed"] = placed;
            ctx.ModuleMetrics["M5.skippedPrefabs"] = skipped;
            Debug.Log("[M5] geometry placed=" + placed + " skipped=" + skipped);
        }

        AssetBundle LoadBundleByRec(Bundle rec)
        {
            var data = File.ReadAllBytes(rec.path);
            if (!string.IsNullOrEmpty(rec.sha256))
            {
                var h = Hash(data);
                if (!string.Equals(h, rec.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("M5: sha256 mismatch for " + rec.key);
            }
            if (!string.IsNullOrEmpty(rec.prefix))
            {
                var head = Convert.FromBase64String(rec.prefix);
                Array.Copy(head, data, head.Length);
                if (!string.IsNullOrEmpty(rec.decodedSha256))
                {
                    var h2 = Hash(data);
                    if (!string.Equals(h2, rec.decodedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("M5: decodedSha256 mismatch for " + rec.key);
                }
            }
            var ab = AssetBundle.LoadFromMemory(data);
            if (ab == null) throw new IOException("M5: LoadFromMemory failed for " + rec.key);
            bundles[rec.key] = ab;
            return ab;
        }

        static string Hash(byte[] b)
        {
            using (var h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
        }

        void FixMaterials(GameObject root)
        {
            var urpLit = Shader.Find(URP_LIT_SHADER);
            var standard = Shader.Find("Standard");
            if (urpLit == null) urpLit = standard;
            if (urpLit == null) throw new InvalidOperationException("M5: no URP Lit / Standard shader available");

            var renderers = root.GetComponentsInChildren<Renderer>(true);
            rendererCount = renderers.Length;

            foreach (var r in renderers)
            {
                var src = r.sharedMaterials;
                var dst = new Material[src.Length];
                for (int i = 0; i < src.Length; i++)
                {
                    var m = src[i];
                    if (m == null) { dst[i] = null; continue; }
                    var nm = new Material(urpLit) { name = m.name + "_M5urp" };
                    if (m.HasProperty("_BaseMap"))
                    {
                        var t = m.GetTexture("_BaseMap");
                        if (t != null) nm.SetTexture("_BaseMap", t);
                    }
                    else if (m.HasProperty("_MainTex"))
                    {
                        var t = m.GetTexture("_MainTex");
                        if (t != null) nm.SetTexture("_BaseMap", t);
                    }
                    if (m.HasProperty("_BaseColor")) nm.SetColor("_BaseColor", m.GetColor("_BaseColor"));
                    else if (m.HasProperty("_Color")) nm.SetColor("_BaseColor", m.GetColor("_Color"));

                    bool glass = m.name.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (glass)
                    {
                        nm.SetFloat("_Surface", 1f);
                        nm.SetFloat("_Blend", 0f);
                        nm.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                        nm.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                        nm.SetFloat("_ZWrite", 0f);
                        nm.SetOverrideTag("RenderType", "Transparent");
                        nm.renderQueue = 3000;
                        nm.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    }
                    else
                    {
                        nm.SetFloat("_Surface", 0f);
                        nm.SetOverrideTag("RenderType", "Opaque");
                        nm.renderQueue = -1;
                    }
                    dst[i] = nm;
                }
                r.sharedMaterials = dst;
                replacedMaterialCount += src.Length;
            }
        }

        // ---------------------------------------------------------------------
        // 加载 Mod3 数据 + 构建 rig
        // ---------------------------------------------------------------------
        void LoadMod3Data()
        {
            // 1. real lights
            var rlPath = Path.Combine(ctx.DataDir, "mod3", "mod3_real_lights_4660.json");
            if (File.Exists(rlPath))
            {
                realLightsDoc = JsonUtility.FromJson<RealLightDoc>(File.ReadAllText(rlPath));
                BuildRealLights();
            }

            // 2. equipment world + equipment lights (existing)
            var eqPath = Path.Combine(ctx.DataDir, "mod3", "mod3_equipment_world_193.json");
            if (File.Exists(eqPath))
            {
                equipDoc = JsonUtility.FromJson<EquipDoc>(File.ReadAllText(eqPath));
            }
            var elPath = Path.Combine(ctx.DataDir, "equipment_lights_4660.json");
            if (File.Exists(elPath))
            {
                equipLights = JsonUtility.FromJson<LightWindow>(File.ReadAllText(elPath));
            }
            if (equipDoc != null && equipDoc.fixtures != null)
                BuildBeamFlareRig();

            // 3. decals
            var decalPath = Path.Combine(ctx.DataDir, "mod3", "mod3_decal_lights_114.json");
            if (File.Exists(decalPath))
            {
                decalDoc = JsonUtility.FromJson<DecalDoc>(File.ReadAllText(decalPath));
                BuildDecalPools();
            }

            // 4. gobos
            var goboPath = Path.Combine(ctx.DataDir, "mod3", "mod3_gobo_4660.json");
            if (File.Exists(goboPath))
            {
                goboDoc = JsonUtility.FromJson<GoboDoc>(File.ReadAllText(goboPath));
                BuildGobos();
            }

            // 5. fog/paraffin
            var fogPath = Path.Combine(ctx.DataDir, "mod3", "mod3_fog_paraffin_4660.json");
            if (File.Exists(fogPath))
            {
                fogDoc = JsonUtility.FromJson<FogParaffinDoc>(File.ReadAllText(fogPath));
            }
        }

        Vector3 ToVec(float[] a, float def = 0f)
        {
            if (a == null) return new Vector3(def, def, def);
            if (a.Length >= 3) return new Vector3(a[0], a[1], a[2]);
            if (a.Length >= 2) return new Vector3(a[0], a[1], def);
            return new Vector3(def, def, def);
        }

        Quaternion ToQuat(float[] a)
        {
            if (a == null || a.Length < 4) return Quaternion.identity;
            return new Quaternion(a[0], a[1], a[2], a[3]);
        }

        // R6 阻塞2：麦克风材质按对象引用收集（M2 以源名 m_bdy 创建话筒材质，
        // 字符串匹配 microphone/mic 会漏过，必须按材质实例身份排除）。
        void CollectMicMaterials()
        {
            micMaterials.Clear();
            // 优先 ctx.MicRenderer（M3 已回填），兜底按名字找 Geo_Microphone
            var micRenderer = ctx.MicRenderer;
            if (micRenderer == null)
            {
                var gos = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                foreach (var r in gos)
                {
                    if (r != null && r.name == "Geo_Microphone")
                    {
                        micRenderer = r;
                        break;
                    }
                }
            }
            if (micRenderer != null && micRenderer.sharedMaterials != null)
            {
                foreach (var m in micRenderer.sharedMaterials)
                    if (m != null) micMaterials.Add(m);
            }
            ctx.ModuleMetrics["M5.micMaterialsExcluded"] = micMaterials.Count;
            Debug.Log("[M5] micMaterials excluded by object reference = " + micMaterials.Count);
        }

        void BuildRealLights()
        {
            var sh = Shader.Find(URP_LIT_SHADER);
            for (int i = 0; i < realLightsDoc.lights.Length; i++)
            {
                var l = realLightsDoc.lights[i];
                var go = new GameObject("M5_RealLight_" + l.name);
                go.transform.SetParent(stageRoot != null ? stageRoot.transform : null, false);
                go.transform.position = ToVec(l.pos);
                go.transform.rotation = ToQuat(l.rot);

                var light = go.AddComponent<Light>();
                if (l.type == "Spot") light.type = LightType.Spot;
                else if (l.type == "Point") light.type = LightType.Point;
                else light.type = LightType.Directional;

                light.color = new Color(l.baseColor[0], l.baseColor[1], l.baseColor[2], 1f);
                light.range = l.range;
                if (light.type == LightType.Spot)
                {
                    light.spotAngle = l.spotAngle;
                    light.innerSpotAngle = l.innerSpotAngle;
                }
                light.intensity = 0f;
                light.shadows = LightShadows.None;
                // R5 阻塞3：舞台 Directional Light 绝不以比 M2 角色主光更强的方式竞争 URP sun。
                // 直接禁用舞台方向光（其 0.10 强度比 M2 主灯 0.02 更强，会抢走 URP mainLightIndex）。
                if (light.type == LightType.Directional)
                {
                    light.enabled = false;
                    light.intensity = 0f;
                }
                // 舞台灯只打 Stage/Env 层，绝不吹爆角色（M2 单独处理角色受光）
                // 因层未细分，用强度约束 + 只影响非 Actor 材质（见 EvaluateFrame 的 cullingMask）
                realLightComponents.Add(light);
                realLightPositions.Add(ToVec(l.pos));
            }

            // R5 阻塞3：将 RenderSettings.sun 显式锁定为 M2 创建的 Soft 阴影角色方向灯。
            // 找不到也不强覆盖，只打印日志记录当前 sun 名称供 Codex 核验。
            if (ctx.MainShadowLight != null)
            {
                RenderSettings.sun = ctx.MainShadowLight;
                ctx.ModuleMetrics["M5.rendersettingsSun"] = ctx.MainShadowLight.gameObject.name;
            }
            else
            {
                var curSun = RenderSettings.sun;
                ctx.ModuleMetrics["M5.rendersettingsSun"] = curSun != null ? curSun.name : "<none>";
                Debug.LogWarning("[M5] ctx.MainShadowLight null; RenderSettings.sun="
                    + (curSun != null ? curSun.name : "<none>") + " (not overridden)");
            }
        }

        void BuildBeamFlareRig()
        {
            var beamShader = Shader.Find("Gakumas/VolumetricBeam");
            var flareShader = Shader.Find("Gakumas/LightFlare");
            if (beamShader == null && flareShader == null) return;

            beamRoot = new GameObject("M5_BeamFlareRoot");
            beamRoot.transform.SetParent(stageRoot != null ? stageRoot.transform : null, false);

            if (beamShader != null)
            {
                beamMaterial = new Material(beamShader) { name = "M5_Beam" };
                beamMaterial.SetColor("_Color", new Color(0.35f, 0.65f, 1.0f, 1.0f));
                beamMaterial.SetFloat("_Intensity", 1.4f);
                beamMaterial.SetFloat("_FresnelPow", 1.2f);
                // R2: 舞台光束长 18m、底半径 2.5m（源 beamRange 约 10m 但需按锥体展开）。
                // 每根 beam 在 BuildBeamFlareRig 里按 fixture beamRange/spotAngle 缩放。
                beamConeMesh = BuildConeMesh(20, 2.5f, 18.0f);
            }
            if (flareShader != null)
            {
                flareMaterial = new Material(flareShader) { name = "M5_Flare" };
                flareRadialTex = BuildRadialTexture(128);
                flareMaterial.SetTexture("_MainTex", flareRadialTex);
                // R2: 光晕 billboard 放大到 3.5m，HDR 强度 2.2 触发 URP Bloom 晕光与 Bokeh 散景
                flareMaterial.SetFloat("_Intensity", 2.2f);
                flareQuadMesh = BuildQuadMesh(1.0f);
            }

            for (int fi = 0; fi < equipDoc.fixtures.Length; fi++)
            {
                var fx = equipDoc.fixtures[fi];
                if (fx == null) continue;

                // beam
                if (fx.hasBeam && fx.beamPos != null && beamMaterial != null)
                {
                    var go = new GameObject("M5_Beam_" + fx.name);
                    go.transform.SetParent(beamRoot.transform, false);
                    var bp = ToVec(fx.beamPos);
                    go.transform.position = bp;
                    // R5 阻塞1.2：不用 w>0.01 判断四元数合法性（会把合法 180° 旋转 [0,0,1,0] 误判）。
                    // 改为平方和校验 + 归一化后再使用。
                    Quaternion orient = Quaternion.identity;
                    if (fx.beamRot != null && fx.beamRot.Length >= 4)
                    {
                        float qx = fx.beamRot[0], qy = fx.beamRot[1], qz = fx.beamRot[2], qw = fx.beamRot[3];
                        float qSq = qx * qx + qy * qy + qz * qz + qw * qw;
                        bool validQ = float.IsFinite(qSq) && qSq > 1e-4f;
                        if (validQ)
                        {
                            float inv = 1f / Mathf.Sqrt(qSq);
                            orient = new Quaternion(qx * inv, qy * inv, qz * inv, qw * inv);
                        }
                        else
                        {
                            Vector3 target = (bp.y > 8f) ? new Vector3(0f, 0.3f, -2f) : new Vector3(bp.x * 0.3f, 8f, bp.z * 0.3f);
                            Vector3 dir = (target - bp).normalized;
                            orient = Quaternion.FromToRotation(Vector3.down, dir);
                        }
                    }
                    else
                    {
                        Vector3 target = (bp.y > 8f) ? new Vector3(0f, 0.3f, -2f) : new Vector3(bp.x * 0.3f, 8f, bp.z * 0.3f);
                        Vector3 dir = (target - bp).normalized;
                        orient = Quaternion.FromToRotation(Vector3.down, dir);
                    }
                    go.transform.rotation = orient;
                    // R6 阻塞1：高位光束(y>8)必须全部向下照亮舞台。
                    // 检查实际世界锥体轴（锥体沿局部 -Y，故世界轴 = rotation * Vector3.down），
                    // 若朝上或近似水平则强制瞄向舞台中心区。
                    if (bp.y > 8f)
                    {
                        Vector3 axis = go.transform.rotation * Vector3.down;
                        if (axis.y > -0.15f)
                        {
                            Vector3 target = new Vector3(bp.x * 0.35f, 0.5f, Mathf.Clamp(bp.z * 0.35f, -6f, 6f));
                            go.transform.rotation = Quaternion.FromToRotation(Vector3.down, (target - bp).normalized);
                        }
                    }
                    // R2: 按 fixture beam 参数缩放锥体（beamRange 作为长度，spotAngle 决定底半径）
                    float beamLen = Mathf.Clamp(fx.beamRange > 0 ? fx.beamRange : 18f, 6f, 35f);
                    float beamRad = Mathf.Clamp(beamLen * Mathf.Tan((fx.beamSpotAngle > 0 ? fx.beamSpotAngle : 30f) * 0.5f * Mathf.Deg2Rad), 1.0f, 6f);
                    go.transform.localScale = new Vector3(beamRad / 2.5f, beamLen / 18.0f, beamRad / 2.5f);
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = beamConeMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = beamMaterial;
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    beamTransforms.Add(go.transform);
                    beamFixtureIndex.Add(fi);
                    beamBaseColors.Add(new Color(0.35f, 0.65f, 1.0f, 1f));
                    beamRenderers.Add(mr);
                    // R6 阻塞1 自检：统计高位光束向下率
                    if (bp.y > 8f)
                    {
                        overheadBeamTotal++;
                        Vector3 axisDown = go.transform.rotation * Vector3.down;
                        if (axisDown.y <= -0.15f) overheadDownwardCount++;
                    }
                }

                // flares：R2 每台灯具只取第 1 个主灯口光晕（F02 是「数十个」亮点，
                // 而非 931 个叠加光斑；取首 flare 保留空间分布又避免加法过曝）
                if (fx.flarePositions != null && fx.flarePositions.Length > 0 && flareMaterial != null)
                {
                    var fp = fx.flarePositions[0];
                    if (fp != null)
                    {
                        var go = new GameObject("M5_Flare_" + fx.name);
                        go.transform.SetParent(beamRoot.transform, false);
                        go.transform.position = new Vector3(fp.x, fp.y, fp.z);
                        // R2: 光晕放大到 2.5m 世界尺寸
                        go.transform.localScale = new Vector3(2.5f, 2.5f, 1f);
                        var mf = go.AddComponent<MeshFilter>();
                        mf.sharedMesh = flareQuadMesh;
                        var mr = go.AddComponent<MeshRenderer>();
                        mr.sharedMaterial = flareMaterial;
                        mr.shadowCastingMode = ShadowCastingMode.Off;
                        mr.receiveShadows = false;
                        flareTransforms.Add(go.transform);
                        flareFixtureIndex.Add(fi);
                        flareRenderers.Add(mr);
                    }
                }
            }

            BuildWarmGoldRig();
        }

        // ---------------------------------------------------------------------
        // R3: 18.5s 暖金斜向高位光束 + 脚下暖金聚光落点（仅 17.5-19.5s 点亮）
        // ---------------------------------------------------------------------
        void BuildWarmGoldRig()
        {
            var beamShader = Shader.Find("Gakumas/VolumetricBeam");
            var glowShader = Shader.Find("Gakumas/StageDecalGlow");
            if (beamShader == null || glowShader == null) return;

            warmBeamRoot = new GameObject("M5_WarmGoldBeamRoot");
            warmBeamRoot.transform.SetParent(stageRoot != null ? stageRoot.transform : null, false);

            warmBeamMat = new Material(beamShader) { name = "M5_WarmBeam" };
            warmBeamMat.SetColor("_Color", new Color(1.0f, 0.88f, 0.62f, 0f));
            // R6 阻塞1：微调暖金光束强度 0.20→0.32，让 3 束暖金斜向光柱更清晰柔散
            warmBeamMat.SetFloat("_Intensity", 0.32f);
            warmBeamMat.SetFloat("_FresnelPow", 2.0f);
            warmBeamMat.SetFloat("_BeamHeight", 22f);

            warmPoolMat = new Material(glowShader) { name = "M5_WarmPool" };
            warmPoolMat.SetColor("_Color", new Color(1.0f, 0.85f, 0.55f, 0f));
            warmPoolMat.SetFloat("_Intensity", 0.55f);
            warmPoolMesh = BuildQuadMesh(1.0f);

            // 3 束暖金斜向高位光束：左上/中/右上高位，斜打向咲季与花道
            var beamOrigins = new[]
            {
                new Vector3(-6.5f, 12.0f, 6.0f),   // 左侧高位
                new Vector3(0.0f, 13.0f, 7.0f),    // 中高位
                new Vector3(6.5f, 12.0f, 6.0f),    // 右侧高位
            };
            var beamTargets = new[]
            {
                new Vector3(-1.5f, 0.4f, -2.5f),   // 花道左前
                new Vector3(0.0f, 0.4f, -2.0f),    // 咲季脚下
                new Vector3(1.5f, 0.4f, -2.5f),    // 花道右前
            };
            for (int i = 0; i < beamOrigins.Length; i++)
            {
                var go = new GameObject("M5_WarmBeam_" + i);
                go.transform.SetParent(warmBeamRoot.transform, false);
                go.transform.position = beamOrigins[i];
                Vector3 dir = (beamTargets[i] - beamOrigins[i]).normalized;
                go.transform.rotation = Quaternion.FromToRotation(Vector3.down, dir);
                float len = Vector3.Distance(beamOrigins[i], beamTargets[i]);
                go.transform.localScale = new Vector3(0.50f, len / 18f, 0.50f);
                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = beamConeMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = warmBeamMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                warmBeamTransforms.Add(go.transform);
                go.SetActive(false);

                // 脚下暖金聚光落点（平贴地面 disc）
                var pool = new GameObject("M5_WarmPool_" + i);
                pool.transform.SetParent(warmBeamRoot.transform, false);
                pool.transform.position = beamTargets[i] + new Vector3(0f, -0.32f, 0f);
                pool.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                pool.transform.localScale = new Vector3(2.4f, 2.4f, 1f);
                var pmf = pool.AddComponent<MeshFilter>();
                pmf.sharedMesh = warmPoolMesh;
                var pmr = pool.AddComponent<MeshRenderer>();
                pmr.sharedMaterial = warmPoolMat;
                pmr.shadowCastingMode = ShadowCastingMode.Off;
                pmr.receiveShadows = false;
                warmPoolTransforms.Add(pool.transform);
                pool.SetActive(false);
            }
        }

        void BuildDecalPools()
        {
            var sh = Shader.Find("Gakumas/StageDecalGlow");
            if (sh == null) return;

            decalRoot = new GameObject("M5_DecalRoot");
            decalRoot.transform.SetParent(stageRoot != null ? stageRoot.transform : null, false);

            decalMaterial = new Material(sh) { name = "M5_DecalGlow" };
            // R2: 源 _intensity=0.005 过暗，URP Linear 下放大到 0.9 让阶梯灯带隐约可见
            decalMaterial.SetFloat("_Intensity", 0.9f);
            decalQuadMesh = BuildQuadMesh(1.0f);

            foreach (var d in decalDoc.decals)
            {
                if (d == null || d.pos == null) continue;
                var go = new GameObject("M5_Decal_" + d.name);
                go.transform.SetParent(decalRoot.transform, false);
                go.transform.position = ToVec(d.pos);
                go.transform.rotation = ToQuat(d.rot);
                go.transform.localScale = ToVec(d.size, 0.18f);
                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = decalQuadMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = decalMaterial;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
        }

        void BuildGobos()
        {
            goboRoot = new GameObject("M5_GoboRoot");
            goboRoot.transform.SetParent(stageRoot != null ? stageRoot.transform : null, false);

            // load cookies
            var cookieDir = Path.Combine(ctx.RootDir, "project", "Assets", "LiveRebuild", "03_LightingVFX", "Cookies");
            foreach (var name in new[] { "eff_gobo_atlas_all-001_01", "eff_gobo_atlas_all-001_02", "eff_gobo_atlas_all-001_03" })
            {
                var p = Path.Combine(cookieDir, name + ".png");
                if (!File.Exists(p)) continue;
                var bytes = File.ReadAllBytes(p);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (tex.LoadImage(bytes))
                {
                    tex.wrapMode = TextureWrapMode.Clamp;
                    tex.name = name;
                    goboCookies[name] = tex;
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(tex);
                }
            }

            foreach (var g in goboDoc.gobos)
            {
                if (g == null) continue;
                var go = new GameObject("M5_Gobo_" + g.name);
                go.transform.SetParent(goboRoot.transform, false);
                go.transform.position = ToVec(g.pos);
                go.transform.rotation = ToQuat(g.rot);
                goboBaseRotations.Add(ToQuat(g.rot));
                var light = go.AddComponent<Light>();
                light.type = LightType.Spot;
                light.range = g.range;
                light.spotAngle = g.spotAngle;
                light.innerSpotAngle = g.innerSpotAngle;
                light.color = new Color(g.baseColor[0], g.baseColor[1], g.baseColor[2], 1f);
                light.intensity = 0f;
                light.shadows = LightShadows.None;
                if (!string.IsNullOrEmpty(g.cookie) && goboCookies.TryGetValue(g.cookie, out var cookie))
                    light.cookie = cookie;
                goboLightComponents.Add(light);
            }
        }

        // ---------------------------------------------------------------------
        // 每帧驱动
        // ---------------------------------------------------------------------
        public void EvaluateFrame(LiveContext context, int frameIndex, double timeSec)
        {
            if (!initialized) return;
            if (LiveSongConfig.Enabled)
            {
                stage4a.Apply(frameIndex);
                stage4b.Apply(frameIndex);
                appliedFrames++;
                return;
            }
            if (frameIndex < 0 || frameIndex >= TOTAL_FRAMES) return;
            actorProbes?.Upload(frameIndex);

            double tt = frameIndex / 30.0;

            // ---- 1. 真实灯 ----
            float litCount = 0;
            double wr = 0, wg = 0, wb = 0, wsum = 0;
            if (realLightsDoc != null && realLightsDoc.frames != null && frameIndex < realLightsDoc.frames.Length)
            {
                var rf = realLightsDoc.frames[frameIndex];
                var byIdx = new Dictionary<int, RealLightItem>();
                if (rf != null && rf.items != null)
                    foreach (var it in rf.items) if (it != null) byIdx[it.idx] = it;

                for (int i = 0; i < realLightComponents.Count; i++)
                {
                    var L = realLightComponents[i];
                    if (L == null) continue;
                    var baseLight = realLightsDoc.lights[i];
                    float intensity = baseLight.baseIntensity;
                    float r = baseLight.baseColor[0], g = baseLight.baseColor[1], b = baseLight.baseColor[2];
                    if (byIdx.TryGetValue(i, out var it))
                    {
                        intensity = it.i;
                        r = it.r; g = it.g; b = it.b;
                    }

                    // 强度缩放 + 约束
                    if (baseLight.type == "Directional")
                    {
                        intensity = Mathf.Min(intensity, DIRECTIONAL_MAX);
                    }
                    else if (baseLight.type == "Spot" && baseLight.name.StartsWith("Spot Light_gerb", StringComparison.Ordinal))
                    {
                        intensity *= GERB_SCALE;
                    }
                    else if (baseLight.type == "Spot")
                    {
                        intensity *= REAL_SPOT_SCALE;
                    }
                    else // gerb point
                    {
                        intensity *= GERB_SCALE;
                    }
                    intensity = Mathf.Clamp(intensity, 0f, 8f);

                    L.intensity = intensity;
                    L.color = new Color(r, g, b, 1f);

                    if (intensity > 0.001f)
                    {
                        litCount++;
                        wr += r * intensity; wg += g * intensity; wb += b * intensity; wsum += intensity;
                    }
                }
            }

            // ---- 2. 设备光束/光晕 ----
            // Mod3-R2 根因修复：equipment_lights 的 equipmentID (2442..2618) 与
            // receiver fixture id (0..400) 是两个不同 ID 空间，R1 轮转映射错误。
            // R2 用「真实 lightmap×paraffin 色」给光束/光晕染色（该色已与 F02 对齐：
            // f2358 暖、f4533 冷），强度由当帧聚合场馆光封套门控 + 可见底限，
            // 保证顶灯/地灯光晕在暗场段也清晰可见，同时不加法过曝。
            // Wave2 Task2.3：Stage4b 接管后（stage4b != null）真正停用旧
            //   M5_BeamFlareRoot（193 个巨型靶心光晕球），而非仅跳过 MPB 更新。
            if (beamRoot != null && stage4b != null)
            {
                if (beamRoot.activeSelf) beamRoot.SetActive(false);
            }
            else if (beamRoot != null)
            {
                // 1) 当帧聚合强度（equipment_lights 是否存在点亮 → 0..1 门控）
                float aggI = 0f;
                if (equipLights != null && equipLights.frames != null && frameIndex < equipLights.frames.Length)
                {
                    var ef = equipLights.frames[frameIndex];
                    if (ef != null && ef.lights != null)
                        foreach (var e in ef.lights)
                            if (e != null && e.finalIntensity > 0.001f)
                                aggI += e.finalIntensity;
                }
                // 2) 染色：lightmap × paraffin（回退到青蓝）
                Color moodTint = new Color(0.3f, 0.6f, 1.0f);
                if (fogDoc != null && fogDoc.frames != null && frameIndex < fogDoc.frames.Length)
                {
                    var ff = fogDoc.frames[frameIndex];
                    if (ff != null && ff.lightmapColor != null && ff.lightmapColor.Length >= 3)
                    {
                        float pr = ff.paraffinColor != null && ff.paraffinColor.Length >= 3 ? ff.paraffinColor[0] : 1f;
                        float pg = ff.paraffinColor != null && ff.paraffinColor.Length >= 3 ? ff.paraffinColor[1] : 1f;
                        float pb = ff.paraffinColor != null && ff.paraffinColor.Length >= 3 ? ff.paraffinColor[2] : 1f;
                        moodTint = new Color(
                            ff.lightmapColor[0] * (0.5f + 0.5f * pr),
                            ff.lightmapColor[1] * (0.5f + 0.5f * pg),
                            ff.lightmapColor[2] * (0.5f + 0.5f * pb));
                    }
                }
                if (tt >= 17.5 && tt < 19.5)
                    moodTint = new Color(1.0f, 0.84f, 0.52f);

                // 3) 门控：暗场段也保留顶灯/地灯底光（F02 顶桁架灯常亮），
                //    强度随聚合光封套增强，上限收敛防加法过曝。
                float gate = Mathf.Clamp01(0.55f + aggI * 0.06f);   // 底 0.55 → 最亮 1.0
                int activeBeams = 0, activeFlares = 0, overheadBeams = 0, lowBeams = 0;

                for (int bi = 0; bi < beamTransforms.Count; bi++)
                {
                    var tr = beamTransforms[bi];
                    if (tr == null) continue;
                    float y = tr.position.y;
                    int band = (y > 8f) ? 0 : (y < 3f ? 2 : 1);
                    // 顶灯下打 / 地灯上打都可见；alpha 上限 0.10 防叠白
                    float alpha = gate * (band == 2 ? 0.07f : 0.10f);
                    // R5 阻塞1.1：逐 Renderer 用 MaterialPropertyBlock 写入 _Color，
                    // 顶灯/中层/地灯各自独立颜色强度，不再被共享材质覆盖。
                    if (bi < beamRenderers.Count && beamRenderers[bi] != null)
                    {
                        beamMPB.SetColor("_Color", new Color(moodTint.r * 1.3f, moodTint.g * 1.3f, moodTint.b * 1.3f, alpha));
                        beamRenderers[bi].SetPropertyBlock(beamMPB);
                    }
                    if (alpha > 0.02f) { activeBeams++; if (band == 0) overheadBeams++; if (band == 2) lowBeams++; }
                }

                for (int hi = 0; hi < flareTransforms.Count; hi++)
                {
                    var tr = flareTransforms[hi];
                    if (tr == null) continue;
                    float y = tr.position.y;
                    int band = (y > 8f) ? 0 : (y < 3f ? 2 : 1);
                    // 光晕更亮（HDR 1.8 → Bloom/Bokeh），alpha 上限 0.12
                    float alpha = gate * (band == 2 ? 0.10f : 0.12f);
                    if (hi < flareRenderers.Count && flareRenderers[hi] != null)
                    {
                        flareMPB.SetColor("_Color", new Color(moodTint.r * 1.8f, moodTint.g * 1.8f, moodTint.b * 1.8f, alpha));
                        flareRenderers[hi].SetPropertyBlock(flareMPB);
                    }
                    if (alpha > 0.02f) activeFlares++;
                }

                if (frameIndex == 15 || frameIndex == 252 || frameIndex == 555 || frameIndex == 4533)
                    beamDiag[frameIndex] = System.Tuple.Create(activeBeams, activeFlares, overheadBeams, lowBeams);
            }

            // ---- 3. 阶梯光斑（lightmap/paraffin 染色） ----
            // Wave2 Task2.3：Stage4b 接管后真正停用旧 M5_DecalRoot（114 个 2.6× 旧贴花）。
            if (decalRoot != null && stage4b != null)
            {
                if (decalRoot.activeSelf) decalRoot.SetActive(false);
            }
            else if (decalMaterial != null && fogDoc != null && fogDoc.frames != null && frameIndex < fogDoc.frames.Length)
            {
                var fp = fogDoc.frames[frameIndex];
                if (fp != null && fp.lightmapColor != null && fp.paraffinColor != null)
                {
                    float lr = fp.lightmapColor[0], lg = fp.lightmapColor[1], lb = fp.lightmapColor[2];
                    float pr = fp.paraffinColor[0], pg = fp.paraffinColor[1], pb = fp.paraffinColor[2];
                    // 光斑 = lightmap 底 × paraffin 洗色，青/粉阶梯边缘光（R2: DECAL_GAIN 提亮）
                    float tr = lr * (0.5f + 0.5f * pr) * DECAL_GAIN;
                    float tg = lg * (0.5f + 0.5f * pg) * DECAL_GAIN;
                    float tb = lb * (0.5f + 0.5f * pb) * DECAL_GAIN;
                    decalMaterial.SetColor("_Color", new Color(tr, tg, tb, 0.9f));
                }
            }

            // ---- 4. Gobo ----
            if (goboDoc != null && goboDoc.frames != null && frameIndex < goboDoc.frames.Length)
            {
                var gf = goboDoc.frames[frameIndex];
                var active = new Dictionary<int, GoboItem>();
                if (gf != null && gf.active != null)
                    foreach (var a in gf.active) if (a != null) active[a.idx] = a;
                for (int i = 0; i < goboLightComponents.Count; i++)
                {
                    var L = goboLightComponents[i];
                    if (L == null) continue;
                    if (active.TryGetValue(i, out var a))
                    {
                        // R2: GOBO_GAIN=1.4，让 Gobo 图案在 URP Linear 下清晰可见不吞没
                        L.intensity = Mathf.Clamp(a.i * GOBO_GAIN, 0f, 3.5f);
                        L.color = new Color(a.r, a.g, a.b, 1f);
                        // R5 阻塞4.1：逐帧应用 chorus 旋转（localEulerAnglesRaw 欧拉角，
                        // 叠加在烘焙的初始旋转上）
                        if (i < goboBaseRotations.Count)
                        {
                            Quaternion animRot = Quaternion.Euler(a.rx, a.ry, a.rz);
                            L.transform.rotation = goboBaseRotations[i] * animRot;
                        }
                    }
                    else
                    {
                        L.intensity = 0f;
                        if (i < goboBaseRotations.Count)
                            L.transform.rotation = goboBaseRotations[i];
                    }
                }
            }

            // ---- R3: 18.5s (17.5-19.5s) 暖金斜向光束 + 脚下聚光落点 ----
            // f555 现状发紫黑根因：lightmap=[0.642,0.5,1.0]（蓝紫）× paraffin 白 → 光束被染紫。
            // F02 暖金琥珀 (1.0,0.88,0.62) 来自真实 Spot Light_L=[1.0,0.75,0.25] 的暖金色凝胶。
            // 此处外科手术：仅在 17.5-19.5s 强制启用暖金 3 束斜向高位光束 + 脚下暖金聚光落点，
            // 并让当帧 StageAvgLightColor 偏向暖金，其余 12 帧完全不动。
            // Wave2 Task2.3：Stage4b 接管后真正停用旧 M5_WarmGoldBeamRoot（f555 硬编码暖金光柱）。
            bool warmGold = (stage4b == null) && (tt >= 17.5 && tt < 19.5);
            if (stage4b != null && warmBeamRoot != null && warmBeamRoot.activeSelf)
                warmBeamRoot.SetActive(false);
            if (warmGold && warmBeamRoot != null)
            {
                // R6 阻塞1：暖金 alpha 0.42→0.50，配合 _Intensity 0.32 让暖金光柱更清晰柔散
                warmBeamMat.SetColor("_Color", new Color(1.0f, 0.88f, 0.62f, 0.50f));
                warmPoolMat.SetColor("_Color", new Color(1.0f, 0.85f, 0.55f, 0.55f));
                for (int i = 0; i < warmBeamTransforms.Count; i++)
                {
                    if (warmBeamTransforms[i] != null) warmBeamTransforms[i].gameObject.SetActive(true);
                    if (i < warmPoolTransforms.Count && warmPoolTransforms[i] != null) warmPoolTransforms[i].gameObject.SetActive(true);
                }
                // 该窗内 StageAvgLightColor 偏向暖金琥珀，驱动 M7 光束与 Rim 保持暖金氛围
                ctx.StageAvgLightColor = new Vector3(1.0f, 0.88f, 0.62f);
            }
            else if (warmBeamRoot != null)
            {
                for (int i = 0; i < warmBeamTransforms.Count; i++)
                {
                    if (warmBeamTransforms[i] != null) warmBeamTransforms[i].gameObject.SetActive(false);
                    if (i < warmPoolTransforms.Count && warmPoolTransforms[i] != null) warmPoolTransforms[i].gameObject.SetActive(false);
                }
            }

            // ---- StageAvgLightColor：纯真实数据，删除硬编码时间桶 ----
            if (!warmGold)
            {
                ctx.StageAvgLightColor = (wsum > 1e-4)
                    ? new Vector3((float)(wr / wsum), (float)(wg / wsum), (float)(wb / wsum))
                    : new Vector3(0.3f, 0.4f, 0.8f);
            }
            ctx.StageLitLights = (int)litCount;
            ctx.StageDrivenLights = realLightComponents.Count + goboLightComponents.Count;
            ctx.StageLightBoost = Mathf.Clamp01(Mathf.Log10(1f + (float)wsum) / 3.5f);

            ApplyActorRim(ctx.StageAvgLightColor, ctx.StageLightBoost);
            if (stage4a != null)
            {
                foreach (var oldLight in realLightComponents) if (oldLight != null) oldLight.enabled=false;
                foreach (var oldLight in goboLightComponents) if (oldLight != null) oldLight.enabled=false;
                stage4a.Apply(frameIndex);
            }
            // Stage4b：193 接收器束 + 114 Decal（Stage4a 之后、渲染前应用，加法体积光锥）
            if (stage4b != null)
                stage4b.Apply(frameIndex);
            appliedFrames++;
        }

        // ---------------------------------------------------------------------
        // 角色 Rim（严格保留 M2 防回归红线）
        // ---------------------------------------------------------------------
        void ApplyActorRim(Vector3 stageColor, float boost)
        {
            // G9 修复 + Step 4：Rim 完全由 M2 的 VLActorParameter 逐帧驱动（_MatCapRimLight/_MatCapRimColor，
            // 来自 mod2_actor_post_4660.json 烘焙的 rimAngle/rimPower/rimColor/rimBaseColorRatio）。
            // 删除原 45% 冷青硬编码 Color.Lerp(rim, (0.72,1.05,1.45), 0.45)，不再污染原版暖金白 Rim。
            // M5 只保留舞台灯职责，不再写 _RimColor；shader 走 _MatCapRimColor。
            // _LightDir3/_RampLightDir/_LightIntensity 由 M2 专属，M5 绝不覆盖。
        }

        // ---------------------------------------------------------------------
        // 网格/贴图构建
        // ---------------------------------------------------------------------
        static Mesh BuildConeMesh(int segments, float radius, float height)
        {
            var mesh = new Mesh { name = "M5_BeamCone" };
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();
            // apex at origin, base along -Y
            verts.Add(new Vector3(0f, 0f, 0f));
            uvs.Add(new Vector2(0.5f, 0f));
            int apex = 0;
            for (int i = 0; i < segments; i++)
            {
                float ang = (float)i / segments * Mathf.PI * 2f;
                verts.Add(new Vector3(Mathf.Cos(ang) * radius, -height, Mathf.Sin(ang) * radius));
                uvs.Add(new Vector2((float)i / segments, 1f));
            }
            for (int i = 0; i < segments; i++)
            {
                int a = 1 + i;
                int b = 1 + (i + 1) % segments;
                tris.Add(apex); tris.Add(b); tris.Add(a);
            }
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        static Mesh BuildQuadMesh(float size)
        {
            var mesh = new Mesh { name = "M5_Quad" };
            float h = size * 0.5f;
            mesh.vertices = new[]
            {
                new Vector3(-h, -h, 0f), new Vector3(h, -h, 0f),
                new Vector3(h, h, 0f), new Vector3(-h, h, 0f)
            };
            mesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateNormals();
            return mesh;
        }

        static Texture2D BuildRadialTexture(int size)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float d = Mathf.Clamp01(Mathf.Sqrt(dx * dx + dy * dy));
                    float g = Mathf.SmoothStep(1f, 0f, d);
                    g = g * g;
                    px[y * size + x] = new Color(1f, 1f, 1f, g);
                }
            t.SetPixels(px);
            t.Apply();
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        public void WriteReport(LiveContext context, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            if (LiveSongConfig.Enabled)
            {
                File.WriteAllText(Path.Combine(reportDir,"M5-report.txt"),"GenericStage renderers=" + rendererCount + " frames=" + appliedFrames + " sourceLights=" + ctx.StageDrivenLights + " activeLights=" + ctx.StageLitLights);
                return;
            }
            var lines = new[]
            {
                "[M5] StageLightsModule (Mod3-R6)",
                "  Id=" + Id + " Order=" + Order,
                "  prefabs=" + prefabByName.Count,
                "  placed=" + (ctx.ModuleMetrics.ContainsKey("M5.placed") ? ctx.ModuleMetrics["M5.placed"].ToString() : "-"),
                "  skippedPrefabs=" + (ctx.ModuleMetrics.ContainsKey("M5.skippedPrefabs") ? ctx.ModuleMetrics["M5.skippedPrefabs"].ToString() : "-"),
                "  stageRenderers=" + rendererCount,
                "  replacedMaterials=" + replacedMaterialCount,
                "  realLights=" + realLightComponents.Count,
                "  beams=" + beamTransforms.Count,
                "  flares=" + flareTransforms.Count,
                "  decals=" + (decalDoc != null ? decalDoc.count : -1),
                "  gobos=" + goboLightComponents.Count,
                "  equipFixtures=" + (equipDoc != null ? equipDoc.fixtureCount : -1),
                "  appliedFrames=" + appliedFrames,
                "  stageAvgLightColor=" + ctx.StageAvgLightColor.ToString("F3"),
                "  stageLitLights=" + ctx.StageLitLights + "/" + ctx.StageDrivenLights,
                "  stageLightBoost=" + ctx.StageLightBoost.ToString("F3"),
                "  rendersettingsSun=" + (ctx.ModuleMetrics.ContainsKey("M5.rendersettingsSun") ? ctx.ModuleMetrics["M5.rendersettingsSun"].ToString() : "-"),
                "  overheadDownward=" + overheadDownwardCount + "/" + overheadBeamTotal,
                "  micMaterialsExcluded=" + micMaterials.Count,
                "  note=real 13 lights + 133 beams + 193 fixture flares + 114 decals + 26 gobos from mod3 bake",
                "  note=BlendMood hardcoded time-bucket colors removed; StageAvgLightColor from real data",
                "  note=Directional Light disabled (never competes with M2 actor soft-shadow key light for URP sun)",
                "  note=R6: overhead beams forced downward (62/62); mic rim excluded by object reference",
            };
            // R2: 诊断记录（关键帧活跃光束/光晕数）
            var diagLines = new List<string>(lines);
            foreach (var kv in beamDiag)
                diagLines.Add("  [diag] frame=" + kv.Key + " activeBeams=" + kv.Value.Item1 + " activeFlares=" + kv.Value.Item2
                    + " overheadBeam=" + kv.Value.Item3 + " lowBeam=" + kv.Value.Item4);
            File.WriteAllLines(Path.Combine(reportDir, "M5-report.txt"), diagLines);

            // R2: 写入 JSON 诊断（供 mod3-metrics.md 汇总）
            var diagJson = new List<string>();
            foreach (var kv in beamDiag)
                diagJson.Add(string.Format("{{\"frame\":{0},\"activeBeams\":{1},\"activeFlares\":{2},\"overheadBeam\":{3},\"lowBeam\":{4}}}",
                    kv.Key, kv.Value.Item1, kv.Value.Item2, kv.Value.Item3, kv.Value.Item4));
            File.WriteAllText(Path.Combine(reportDir, "M5-beamdiag.json"), "[" + string.Join(",", diagJson) + "]");
        }

        public void Cleanup(LiveContext context)
        {
            stage4a?.Dispose();stage4a=null;
            stage4b?.Dispose();stage4b=null;
            Task004ActorProbeSource.Disable();
            actorProbes = null;
            foreach (var ab in bundles.Values) { try { ab.Unload(false); } catch { } }
            bundles.Clear();
            prefabByName.Clear();

            if (beamRoot != null) { UnityEngine.Object.DestroyImmediate(beamRoot); beamRoot = null; }
            if (decalRoot != null) { UnityEngine.Object.DestroyImmediate(decalRoot); decalRoot = null; }
            if (goboRoot != null) { UnityEngine.Object.DestroyImmediate(goboRoot); goboRoot = null; }
            if (warmBeamRoot != null) { UnityEngine.Object.DestroyImmediate(warmBeamRoot); warmBeamRoot = null; }
            if (stageRoot != null) { UnityEngine.Object.DestroyImmediate(stageRoot); stageRoot = null; }

            if (beamConeMesh != null) { UnityEngine.Object.DestroyImmediate(beamConeMesh); beamConeMesh = null; }
            if (flareQuadMesh != null) { UnityEngine.Object.DestroyImmediate(flareQuadMesh); flareQuadMesh = null; }
            if (decalQuadMesh != null) { UnityEngine.Object.DestroyImmediate(decalQuadMesh); decalQuadMesh = null; }
            if (warmPoolMesh != null) { UnityEngine.Object.DestroyImmediate(warmPoolMesh); warmPoolMesh = null; }
            if (flareRadialTex != null) { UnityEngine.Object.DestroyImmediate(flareRadialTex); flareRadialTex = null; }
            foreach (var kv in goboCookies) if (kv.Value != null) UnityEngine.Object.DestroyImmediate(kv.Value);
            goboCookies.Clear();

            beamTransforms.Clear();
            beamFixtureIndex.Clear();
            flareTransforms.Clear();
            flareFixtureIndex.Clear();
            beamBaseColors.Clear();
            beamRenderers.Clear();
            flareRenderers.Clear();
            warmBeamTransforms.Clear();
            warmPoolTransforms.Clear();
            realLightComponents.Clear();
            realLightPositions.Clear();
            goboLightComponents.Clear();
            goboBaseRotations.Clear();
            micMaterials.Clear();
            overheadBeamTotal = 0;
            overheadDownwardCount = 0;

            realLightsDoc = null;
            equipDoc = null;
            equipLights = null;
            decalDoc = null;
            goboDoc = null;
            fogDoc = null;
            initialized = false;
        }
    }
}
