// =============================================================================
// Stage4bLightConsumer · 193 接收器束 + 114 Decal 的运行时消费者（Wave1-S4B）
// -----------------------------------------------------------------------------
// 严格读取 DSH-STAGE4B-SPEC.md / TASK006-L3-B-STAGE4B-CONTRACT.json 的 sidecar
// 分片（优先 task006_stage4b_batch 下通过 merge 的 10 分片，否则 task006_l4
// sidecars 单帧文件）。每帧：
//   1. 133 controlledBeam（kind=controlledBeam 且 effectiveEnable=true）：
//      按 worldOrigin(pivot) / worldBeamDirection / effectiveCone 渲染半透明
//      加法体积光锥（Gakumas/VolumetricBeam），颜色=premultipliedOpticalChannels
//      （已预乘线性 RGB）。不遮挡/不漂白演员（加法叠加、强度克制）。
//   2. 114 decals：按 worldPosition / size / authoredColorTimesIntensity 投射
//      加法贴片（Gakumas/StageDecalGlow），保留 APPROX_TEMP 账表。
// 零 C 盘、只读分片、默认全关（GAKUMAS_STAGE4B_ENABLED!=1 时 no-op）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    sealed partial class Stage4bLightConsumer : IDisposable
    {
        public static bool Enabled => LiveSongConfig.Enabled || Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_ENABLED") == "1";

        // Read native-range controls by the active writer IDs, never by frame number.
        [Serializable] class Aim { public int mode; public string target; public float mix; }
        [Serializable] class Target { public string target; public float[] position; }
        [Serializable] class Writer { public int id, flareIndex; public float limit, edge, noise, flareScale; }
        [Serializable] class Optic
        {
            public string component, beam;
            public float fallOffStart, fallOffEnd, fresnelPow, coneRadiusStart, noiseIntensity, depthBlendDistance, spotAngle;
            public float[] rgb;
        }
        [Serializable] class Catalog { public Target[] targets; public Writer[] writers; public Optic[] beams; }
        [Serializable] class Direct
        {
            public string component, sourceAttachedNative;
            public bool activeHierarchy, serializedEnabled;
            public DirOp effectiveDirection;
            public float effectivePower;
            public float[] sourceLocalToWorld;
        }
        [Serializable] class BeamState
        {
            public string component, beam, target;
            public int writer;
            public bool direct, enabled;
            public float range, angle, power, fresnel;
            public Vector3 origin, axis, linear;
        }

        readonly bool native = LiveSongConfig.Enabled || Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_NATIVE") == "1";
        readonly string isolate = Environment.GetEnvironmentVariable("GAKUMAS_C9_ISOLATE");
        Dictionary<string,Optic> optics;
        Dictionary<int,Writer> writers;
        Dictionary<string,Vector3> targets;
        bool restoreCookies;
        const string CookieKeyword = "GAKUMAS_C9_COOKIES";

        // Members. No mutation of lights or renderer data.
        readonly Vector4[] c9EmissionPositions = new Vector4[26];
        Light[] c9Gobos;
        void BindC9GoboPositions()
        {
            if (c9Gobos == null)
            {
                var selected = new List<Light>(26);
                foreach (var lamp in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (!lamp.name.StartsWith("S4A|CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b:", StringComparison.Ordinal)
                        || lamp.cookie == null) continue;
                    string tex = lamp.cookie.name;
                    if (tex == "eff_gobo_atlas_all-001_01" || tex == "eff_gobo_atlas_all-001_02")
                        selected.Add(lamp);
                }
                c9Gobos = selected.ToArray();
                Debug.Log("[C9] PS209 candidates=" + c9Gobos.Length + "/26");
            }
            int n = 0;
            foreach (var lamp in c9Gobos)
            {
                if (!lamp || !lamp.enabled || lamp.intensity <= 0 || n == c9EmissionPositions.Length) continue;
                var pos=lamp.transform.localToWorldMatrix.GetColumn(3);
            // Actor_Gobo uses layer 4. It has no overlap with the stage receiver mask 257.
            string id=lamp.name.Substring(lamp.name.LastIndexOf(':')+1);
            pos.w=(id=="11034" || id=="11035" || id=="11036") ? 0f : 1f;
            c9EmissionPositions[n++]=pos;
            }
            Shader.SetGlobalVectorArray("_C9EmissionPositions", c9EmissionPositions);
            Shader.SetGlobalInt("_C9EmissionCount", n);
        }
        // Call BindC9GoboPositions() only during C9 Apply (after Stage4a). On Dispose, set _C9EmissionCount=0.
        // Request the current camera's opaque depth before our transparent draws.
        // A demand only at post-processing time can leave the previous frame bound.
        sealed class BeamDepth : ScriptableRenderPass
        {
            public BeamDepth()
            {
                renderPassEvent=RenderPassEvent.BeforeRenderingTransparents;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data) {}
        }
        BeamDepth needDepth;
        Texture2D flareAtlas;
        void BeforeCamera(ScriptableRenderContext context, Camera camera)
        {
            if (GenericDeferredFeature.IsView(camera,ctx.MainCamera))
                camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(needDepth);
        }
        [Serializable] class Pitch { public int frame; public string component; public float[] origin, axis; }
        [Serializable] class PitchTable { public Pitch[] rows; }
        Dictionary<int, Dictionary<string, Pitch>> pitchCorrections;
        void InitNative()
        {
            string path = Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_OPTICS");
            var data = JsonUtility.FromJson<Catalog>(File.ReadAllText(path));
            optics = data.beams.ToDictionary(x=>x.component);
            writers = data.writers.ToDictionary(x=>x.id);
            targets = data.targets.ToDictionary(x=>x.target,x=>Vec(x.position,Vector3.zero));
            if (optics.Count != 140 || writers.Count == 0) throw new InvalidDataException("C9 optics");
            var pitchPath=Path.Combine(Path.GetDirectoryName(path),"mapping","weighted-pitch.json");
            pitchCorrections=JsonUtility.FromJson<PitchTable>(File.ReadAllText(pitchPath)).rows
                .GroupBy(x=>x.frame).ToDictionary(g=>g.Key,g=>g.ToDictionary(x=>x.component));
            flareAtlas=new Texture2D(2048,2048,TextureFormat.DXT1,true,false);
            string atlasPath=Path.Combine(ctx.RootDir,"..","live-re","data-recovery","source-shader-programs",
                "graphics-unity","eff_flare_atlas_tex_01.bc1");
            flareAtlas.LoadRawTextureData(File.ReadAllBytes(atlasPath));
            flareAtlas.Apply(false,true);
            beamMaterial.SetTexture("_C9Atlas",flareAtlas);
            needDepth=new BeamDepth();
            RenderPipelineManager.beginCameraRendering+=BeforeCamera;
            beamMaterial.SetFloat("_C9Native", 1f);
            beamMaterial.SetFloat("_C9SrcBlend", (float)BlendMode.One);
            if (isolate != "noCookie" && isolate != "noGround" && !Shader.IsKeywordEnabled(CookieKeyword))
            {
                Shader.EnableKeyword(CookieKeyword);
                restoreCookies = true;
            }
        }

        static Mesh BuildRings(int sides)
        {
            int count=2*sides;
            Vector3[] v = new Vector3[count+4];
            Vector2[] corners = new Vector2[count+4];
            int[] idx = new int[6*sides+6];
            for (int i=0;i<sides;++i)
            {
                float a = 2f*Mathf.PI*i/sides;
                int j = 2*i, n = (j+2)%count, k = i*6;
                v[j] = new Vector3(2.5f*Mathf.Cos(a),0,2.5f*Mathf.Sin(a));
                v[j+1] = v[j]+Vector3.down*BEAM_LENGTH;
                idx[k]=j; idx[k+1]=n; idx[k+2]=j+1;
                idx[k+3]=j+1; idx[k+4]=n; idx[k+5]=n+1;
            }
            // Extra four vertices form the fixture aperture in clip space. They
            // collapse for clips without the authored group-4 flare.
            corners[count]=new Vector2(-1,-1); corners[count+1]=new Vector2(1,-1);
            corners[count+2]=new Vector2(1,1); corners[count+3]=new Vector2(-1,1);
            int first=6*sides;
            idx[first]=count; idx[first+1]=count+1; idx[first+2]=count+2;
            idx[first+3]=count; idx[first+4]=count+2; idx[first+5]=count+3;
            var mesh = new Mesh { name="C9_EmitterRings", vertices=v, uv=corners, triangles=idx };
            mesh.RecalculateBounds();
            return mesh;
        }

        BeamState ResolveBeam(Receiver r, Direct d)
        {
            var o = optics[r != null ? r.component : d.component];
            var b = new BeamState { component=o.component, beam=o.beam, range=o.fallOffEnd, fresnel=o.fresnelPow, direct=d!=null };
            Vector3 tint;
            float noise = o.noiseIntensity, flareScale = 0f;
            if (r != null)
            {
                b.enabled = r.effectiveEnable;
                b.power = r.emitterPower;
                b.origin = Vec(r.worldOrigin, Vector3.zero);
                b.axis = Vec(r.worldBeamDirection.value, Vector3.zero).normalized;
                // The sealed exporter omits weighted Pitch tangents. Restore only those
                // missing poses using the clip phase and cubic Bezier from the same source row.
                if (pitchCorrections.TryGetValue(cachedFrame,out var patch) &&
                    patch.TryGetValue(r.component,out var restored))
                {
                    b.origin=Vec(restored.origin,b.origin);
                    b.axis=Vec(restored.axis,b.axis).normalized;
                }
                b.angle = r.effectiveCone;
                tint = Vec(r.premultipliedOpticalChannels, Vector3.zero);
                foreach (int id in r.writers)
                {
                    if (!writers.TryGetValue(id, out var clip)) continue;
                    b.writer=id;
                    if (clip.limit>0f) b.range=clip.limit;
                    b.fresnel=Mathf.Max(.001f,10f*(1f-clip.edge));
                    noise=clip.noise;
                    if (clip.flareIndex==4) flareScale=clip.flareScale;
                    break;
                }
                foreach (var aim in r.lookAtInputs)
                {
                    if (aim.mode!=0 || aim.mix<=0 || string.IsNullOrEmpty(aim.target) ||
                        !targets.TryGetValue(aim.target, out var goal)) continue;
                    b.target=aim.target;
                    b.axis=Vector3.Slerp(b.axis,(goal-b.origin).normalized,Mathf.Clamp01(aim.mix)).normalized;
                    break;
                }
            }
            else
            {
                b.power=d.effectivePower;
                b.enabled=d.activeHierarchy && d.serializedEnabled && b.power>0f;
                float[] m=d.sourceLocalToWorld;
                if (m==null || m.Length!=16) throw new InvalidDataException("Direct beam matrix "+d.component);
                b.origin=new Vector3(m[3],m[7],m[11]);
                b.axis=Vec(d.effectiveDirection.value,new Vector3(m[2],m[6],m[10])).normalized;
                b.angle=o.spotAngle;
                tint=Vec(o.rgb,Vector3.one);
                if (!string.IsNullOrEmpty(d.sourceAttachedNative))
                {
                    var lamp=GameObject.Find("S4A|"+d.sourceAttachedNative)?.GetComponent<Light>();
                    if (lamp!=null)
                    {
                        b.origin=lamp.transform.position; b.axis=lamp.transform.forward;
                        b.angle=lamp.spotAngle; b.range=lamp.range;
                        tint=new Vector3(lamp.color.r,lamp.color.g,lamp.color.b);
                    }
                }
            }
            b.linear=new Vector3(Mathf.GammaToLinearSpace(tint.x),Mathf.GammaToLinearSpace(tint.y),Mathf.GammaToLinearSpace(tint.z));
            if (d!=null) b.linear*=b.power;
            b.enabled &= isolate!="noBeam";
            if (!b.enabled) return b;
            if (!(b.angle>0f && b.angle<180f && b.range>0f && b.axis.sqrMagnitude>.99f))
                throw new InvalidDataException("Invalid beam "+b.component+" angle="+b.angle+" range="+b.range);
            beamMPB.SetVector("_Color",new Vector4(b.linear.x,b.linear.y,b.linear.z,b.power));
            beamMPB.SetFloat("_FresnelPow",b.fresnel);
            beamMPB.SetFloat("_C9StartRadius",o.coneRadiusStart);
            beamMPB.SetFloat("_C9FallStart",o.fallOffStart);
            beamMPB.SetFloat("_C9DepthBlend",o.depthBlendDistance);
            beamMPB.SetFloat("_C9NoiseIntensity",noise);
            beamMPB.SetFloat("_C9FlareScale",flareScale);
            return b;
        }


        // ---- sidecar 行契约（JsonUtility 字段名与 sidecar JSON 键一致） ----
        [Serializable] class DirOp { public string op; public float[] value; }
        [Serializable] class Receiver
        {
            public string kind, component, label;
            public bool effectiveEnable;
            public float effectiveCone;
            public float[] worldOrigin;
            public DirOp worldBeamDirection;
            public float[] premultipliedOpticalChannels;
            public float emitterPower;
            public int[] writers;
            public Aim[] lookAtInputs;
        }
        [Serializable] class XY { public float x, y; }
        [Serializable] class Decal
        {
            public string component, identityLabel;
            public bool sourceEnabled;
            public int sourceLightType;
            public float[] worldPosition, size, authoredColorTimesIntensity, sourceColorRGBA;
            public float sourceAlpha, sourceIntensity;
            public XY area, uvPivot, uvSize;
        }
        [Serializable] class Record
        {
            public int frame;
            public double seconds;
            public string sourceFrameSHA256;
            public Receiver[] receivers;
            public Direct[] directBeams;
            public Decal[] decals;
        }
        [Serializable] class Ledger
        {
            public int frame, beamsApplied, decalsApplied, beamsEnabled, decalsEnabled;
            public BeamState[] optics;
            public int nativeReceiverRefs;
            public string canvas;
            public string[] approxBeams;
            public string[] approxDecals;
        }

        readonly LiveContext ctx;
        readonly string directory;
        readonly GameObject root;
        readonly List<Transform> beamTransforms = new List<Transform>();
        readonly List<MeshRenderer> beamRenderers = new List<MeshRenderer>();
        readonly List<Transform> decalTransforms = new List<Transform>();
        readonly List<MeshRenderer> decalRenderers = new List<MeshRenderer>();
        readonly MaterialPropertyBlock beamMPB = new MaterialPropertyBlock();
        readonly MaterialPropertyBlock decalMPB = new MaterialPropertyBlock();
        Material beamMaterial, decalMaterial;
        Mesh beamConeMesh, decalQuadMesh;

        StreamReader reader;
        string shard;
        int nextFrame, cachedFrame = -1;
        Record cached;

        const float BEAM_LENGTH = 15f;      // APPROX_TEMP：sidecar 无 beamRange，取 15m
        const float BEAM_INTENSITY = 1.0f;
        const float DECAL_GAIN = 1.0f;      // authoredColorTimesIntensity 已预乘，直接使用

        public Stage4bLightConsumer(LiveContext context)
        {
            ctx = context;
            if(LiveSongConfig.Enabled)
            {
                program=GenericLightRig.For(ctx).data;
                root=new GameObject("Generic_Optics");
                try{InitOptics();}
                catch{Dispose();throw;}
                return;
            }
            directory = Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_DIR");
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("GAKUMAS_STAGE4B_DIR");

            root = new GameObject("M5_Stage4b_NativeBeams");
            root.transform.SetParent(null, false);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(
                root, UnityEngine.SceneManagement.SceneManager.GetActiveScene());

            beamMaterial = new Material(Shader.Find("Gakumas/VolumetricBeam")) { name = "S4B_Beam" };
            beamMaterial.SetFloat("_Intensity", BEAM_INTENSITY);
            beamMaterial.SetFloat("_FresnelPow", 1.6f);
            beamMaterial.SetFloat("_ApexFade", 1.0f);
            beamMaterial.SetFloat("_BaseFade", 1.0f);
            beamMaterial.SetFloat("_BeamHeight", BEAM_LENGTH);
            if (native) InitNative();
            beamConeMesh = native ? BuildRings(48) : BuildConeMesh(20, 2.5f, BEAM_LENGTH);

            decalMaterial = new Material(Shader.Find("Gakumas/StageDecalGlow")) { name = "S4B_Decal" };
            decalMaterial.SetFloat("_Intensity", DECAL_GAIN);
            if (native)
            {
                decalMaterial.EnableKeyword("GAKUMAS_C9_DECAL");
                decalMaterial.SetInt("_C9Cull", (int)UnityEngine.Rendering.CullMode.Back);
                decalQuadMesh = UnityEngine.Object.Instantiate(Resources.GetBuiltinResource<Mesh>("Cube.fbx"));
            }
            else decalQuadMesh = BuildQuadMesh(1.0f);
        }

        static Vector3 Vec(float[] a, Vector3 def)
        {
            if (a == null) return def;
            if (a.Length >= 3) return new Vector3(a[0], a[1], a[2]);
            return def;
        }

        Record Read(int frame)
        {
            if (frame == cachedFrame) return cached;
            string raw = null;
            // 1) 单帧 sidecar 文件
            var path = Path.Combine(directory, "f" + frame.ToString("D4") + ".jsonl");
            if (File.Exists(path)) { raw = File.ReadAllText(path, System.Text.Encoding.UTF8); }
            else
            {
                // 2) 分片读取（merge 通过的分片：shard-XX-FIRST-LAST.jsonl）
                int i = frame / 466, first = i * 466, last = first + 465;
                var name = Path.Combine(directory, string.Format(CultureInfo.InvariantCulture,
                    "shard-{0:D2}-{1:D4}-{2:D4}.jsonl", i, first, last));
                if (!File.Exists(name))
                    throw new FileNotFoundException("Stage4b missing requested frame " + frame, name);
                if (shard != name || frame < nextFrame)
                {
                    reader?.Dispose();
                    reader = new StreamReader(name, System.Text.Encoding.UTF8, true, 131072);
                    shard = name; nextFrame = first;
                }
                while (nextFrame <= frame)
                {
                    raw = reader.ReadLine();
                    if (raw == null) throw new EndOfStreamException(name);
                    nextFrame++;
                }
            }
            // Unity JsonUtility has no jagged-array support. Flatten only the seven
            // row-major 4x4 matrices from the canonical compact sidecar.
            if (native)
            {
                const string key = "\"sourceLocalToWorld\":[[";
                int start = raw.IndexOf(key, StringComparison.Ordinal);
                if (start < 0) throw new InvalidDataException("C9 missing beam transforms");
                raw = raw.Substring(0,start) + System.Text.RegularExpressions.Regex.Replace(
                    raw.Substring(start), @"""sourceLocalToWorld"":\[\[([-+0-9eE.,\[\]]+?)\]\]",
                    m => "\"sourceLocalToWorld\":[" + m.Groups[1].Value.Replace("],[",",") + "]");
            }
            var value = JsonUtility.FromJson<Record>(raw);
            if (value == null || value.frame != frame)
                throw new InvalidDataException("Stage4b frame mismatch: " + frame);
            cached = value; cachedFrame = frame;
            return value;
        }

        public void Apply(int frame)
        {
            if(program!=null){DrawOptics(frame);return;}
            var state = Read(frame);
            if (state == null) { root.SetActive(false); return; }
            root.SetActive(true);

            var approxBeams = new List<string>();
            var approxDecals = new List<string>();
            int beamsApplied = 0, beamsEnabled = 0, decalsApplied = 0, decalsEnabled = 0;

            // Native spots, points and directional lights are already routed by 4a.
            // Never draw a duplicate cone for those 60 references.
            var resolved = new List<BeamState>();
            int bi = 0, refs = 0;
            if (native && (state.receivers.Length!=193 || state.directBeams.Length!=7 || state.decals.Length!=114))
                throw new InvalidDataException("Stage4b source row counts");
            int count=state.receivers.Length+(native ? state.directBeams.Length : 0);
            for (int index=0; index<count; ++index)
            {
                bool direct=index>=state.receivers.Length;
                var r=direct ? null : state.receivers[index];
                if (!direct && r.kind!="controlledBeam") { ++refs; continue; }
                if (bi >= beamTransforms.Count)
                {
                    var go = new GameObject("S4B_Beam_" + bi);
                    go.transform.SetParent(root.transform, false);
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = beamConeMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = beamMaterial;
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    beamTransforms.Add(go.transform);
                    beamRenderers.Add(mr);
                }
                var tr = beamTransforms[bi];
                var renderer = beamRenderers[bi];
                bi++;

                if (native)
                {
                    var b=ResolveBeam(r, direct ? state.directBeams[index-state.receivers.Length] : null);
                    resolved.Add(b);
                    tr.gameObject.SetActive(b.enabled);
                    if (b.enabled)
                    {
                        tr.position=b.origin;
                        tr.rotation=Quaternion.FromToRotation(Vector3.down,b.axis);
                        float scale=b.range*Mathf.Tan(.5f*Mathf.Deg2Rad*b.angle)/2.5f;
                        tr.localScale=new Vector3(scale,b.range/BEAM_LENGTH,scale);
                        renderer.SetPropertyBlock(beamMPB);
                        ++beamsEnabled;
                    }
                    ++beamsApplied;
                    continue;
                }
                bool enable = r.effectiveEnable;
                if (enable)
                {
                    Vector3 origin = Vec(r.worldOrigin, Vector3.zero);
                    Vector3 dir = r.worldBeamDirection != null ? Vec(r.worldBeamDirection.value, Vector3.up) : Vector3.up;
                    if (dir.sqrMagnitude < 1e-12f) dir = Vector3.up;
                    tr.position = origin;
                    tr.rotation = Quaternion.FromToRotation(Vector3.down, dir.normalized);
                    float coneDeg = float.IsFinite(r.effectiveCone) && r.effectiveCone > 0 ? r.effectiveCone : 30f;
                    float radius = Mathf.Clamp(BEAM_LENGTH * Mathf.Tan(coneDeg * 0.5f * Mathf.Deg2Rad), 1.0f, 8f);
                    tr.localScale = new Vector3(radius / 2.5f, 1f, radius / 2.5f);
                    Vector3 rgb = Vec(r.premultipliedOpticalChannels, Vector3.zero);
                    // premultipliedOpticalChannels 已预乘线性 RGB（color × source intensity）。
                    // VolumetricBeam 为加法混合（Blend SrcAlpha One，输出 rgb*alpha）。
                    // APPROX_TEMP：sidecar 无体积散射密度/距离衰减；沿用本工程 M5 体积光束
                    // 的 alpha 约定（约 0.10，见 M5 每帧 MPB _Color.a 上限），而非满强度 1.0，
                    // 避免 103 根加法叠加把 stageROI 抬到 ~89 L*（实测）。alpha 上限取 0.10。
                    float a = 0.10f;
                    beamMPB.SetColor("_Color", new Color(rgb.x, rgb.y, rgb.z, a));
                    renderer.SetPropertyBlock(beamMPB);
                    beamsEnabled++;
                    if (!tr.gameObject.activeSelf) tr.gameObject.SetActive(true);
                }
                else
                {
                    if (tr.gameObject.activeSelf) tr.gameObject.SetActive(false);
                    approxBeams.Add(r.component + " disabled");
                }
                beamsApplied++;
            }
            // 多余的已分配 beam 关闭
            for (int k = bi; k < beamTransforms.Count; k++)
                if (beamTransforms[k] != null && beamTransforms[k].gameObject.activeSelf)
                    beamTransforms[k].gameObject.SetActive(false);

            if (native && (resolved.Count!=140 || refs!=60)) throw new InvalidDataException("Stage4b beam routes");
            if (native && isolate!="noCookie" && isolate!="noGround") BindC9GoboPositions();
            if (native && decalMaterial.mainTexture == null)
            {
                var canvas=Resources.FindObjectsOfTypeAll<RenderTexture>().FirstOrDefault(t=>t.name=="M8_CanvasRT0");
                decalMaterial.mainTexture = canvas!=null ? (Texture)canvas : Texture2D.blackTexture;
            }
            // ---- 114 decals ----
            int di = 0;
            foreach (var d in state.decals)
            {
                if (d == null) continue;
                if (di >= decalTransforms.Count)
                {
                    var go = new GameObject("S4B_Decal_" + di);
                    go.transform.SetParent(root.transform, false);
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = decalQuadMesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = decalMaterial;
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    decalTransforms.Add(go.transform);
                    decalRenderers.Add(mr);
                }
                var tr = decalTransforms[di];
                var renderer = decalRenderers[di];
                di++;

                bool enable = d.sourceEnabled && !(native && (isolate=="noDecal" || isolate=="noGround"));
                if (enable)
                {
                    Vector3 pos = Vec(d.worldPosition, Vector3.zero);
                    Vector3 size = Vec(d.size, new Vector3(0.18f, 0.18f, 0.18f));
                    tr.position = pos;
                    // APPROX_TEMP：sidecar 无旋转，Campus Decal Light 为贴地/贴阶光斑，
                    // 统一平贴地面（绕 X 90°），世界尺寸 = size.xy。
                    tr.rotation = Quaternion.Euler(90f, 0f, 0f);
                    tr.localScale = new Vector3(Mathf.Max(size.x, 0.05f), Mathf.Max(size.y, 0.05f), 1f);
                    Vector3 rgb = Vec(d.authoredColorTimesIntensity, Vector3.zero);
                    decalMPB.SetColor("_Color", new Color(rgb.x, rgb.y, rgb.z, 1f));
                    if (native)
                    {
                        bool point = d.sourceLightType == 2;
                        // GPA PS16 right bank: inward heading 34.73° (35° for deeper bottom step).
                        // Left bank is mirrored. PS18 radial volume, rotation invariant.
                        float yaw = point ? 0f : -Mathf.Sign(pos.x) * (size.z > .5f ? 35f : 34.73f);
                        tr.rotation = Quaternion.Euler(0, yaw, 0);
                        tr.position = point ? pos : pos + tr.forward * (.5f * size.z);
                        tr.localScale = point ? 2f * size : size;
                        decalMPB.SetVector("_DecalAreaType", new Vector4(d.area.x, d.area.y, d.sourceLightType, size.x));
                        decalMPB.SetVector("_DecalSize", new Vector4(size.x, size.y, size.z, 0f));
                        decalMPB.SetVector("_DecalUV", new Vector4(d.uvSize.x, d.uvSize.y, d.uvPivot.x, d.uvPivot.y));
                    }
                    renderer.SetPropertyBlock(decalMPB);
                    decalsEnabled++;
                    if (!tr.gameObject.activeSelf) tr.gameObject.SetActive(true);
                    approxDecals.Add(d.component + " authored=" + rgb.ToString("F4"));
                }
                else
                {
                    if (tr.gameObject.activeSelf) tr.gameObject.SetActive(false);
                    approxDecals.Add(d.component + " disabled");
                }
                decalsApplied++;
            }
            for (int k = di; k < decalTransforms.Count; k++)
                if (decalTransforms[k] != null && decalTransforms[k].gameObject.activeSelf)
                    decalTransforms[k].gameObject.SetActive(false);

            // APPROX_TEMP 账表
            var outPath = Path.Combine(ctx.OutDir, "stage4b-consumed");
            Directory.CreateDirectory(outPath);
            var ledger = new Ledger
            {
                frame = frame,
                beamsApplied = beamsApplied,
                decalsApplied = decalsApplied,
                beamsEnabled = beamsEnabled,
                decalsEnabled = decalsEnabled,
                optics = native ? resolved.ToArray() : null,
                nativeReceiverRefs = refs,
                canvas = native ? decalMaterial.mainTexture.name : null,
                approxBeams = approxBeams.ToArray(),
                approxDecals = approxDecals.ToArray(),
            };
            File.WriteAllText(Path.Combine(outPath, "f" + frame.ToString("D4") + ".json"), JsonUtility.ToJson(ledger, true));
        }

        static Mesh BuildConeMesh(int segments, float radius, float height)
        {
            var mesh = new Mesh { name = "S4B_BeamCone" };
            var verts = new List<Vector3>();
            var tris = new List<int>();
            verts.Add(new Vector3(0f, 0f, 0f));
            int apex = 0;
            for (int i = 0; i < segments; i++)
            {
                float ang = (float)i / segments * Mathf.PI * 2f;
                verts.Add(new Vector3(Mathf.Cos(ang) * radius, -height, Mathf.Sin(ang) * radius));
            }
            for (int i = 0; i < segments; i++)
            {
                int a = 1 + i;
                int b = 1 + (i + 1) % segments;
                tris.Add(apex); tris.Add(b); tris.Add(a);
            }
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        static Mesh BuildQuadMesh(float size)
        {
            var mesh = new Mesh { name = "S4B_Quad" };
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

        public void Dispose()
        {
            if (native)
            {
                RenderPipelineManager.beginCameraRendering-=BeforeCamera;
                Shader.SetGlobalInt("_C9EmissionCount",0);
                if (restoreCookies) Shader.DisableKeyword(CookieKeyword);
            }
            reader?.Dispose();
            if (root != null) UnityEngine.Object.DestroyImmediate(root);
            if (flareAtlas != null) UnityEngine.Object.DestroyImmediate(flareAtlas);
            if (beamMaterial != null) UnityEngine.Object.DestroyImmediate(beamMaterial);
            if (decalMaterial != null) UnityEngine.Object.DestroyImmediate(decalMaterial);
            if (beamConeMesh != null) UnityEngine.Object.DestroyImmediate(beamConeMesh);
            if (decalQuadMesh != null) UnityEngine.Object.DestroyImmediate(decalQuadMesh);
        }
    }
}
