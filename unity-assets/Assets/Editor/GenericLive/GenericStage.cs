using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.All001;
using Object = UnityEngine.Object;
using Debug = UnityEngine.Debug;

// 类型只承载当前曲目输入。CAB 和 PathID 作为完整字符串传递，避免 JSON 大整数失真。
#pragma warning disable 0649
public static class GenericStage
{
    [Serializable] class Node { public string id,parent,name; public float[] pos,rot,scale; public bool active; }
    [Serializable] class Image { public string id,name; public int fmt,w,h,mips,wrap,filter,length; public bool cube,linear; }
    [Serializable] class Attr { public int attr,dim,stream,fmt,offset; }
    [Serializable] class Sub { public int first,count,topology; public int @base; }
    [Serializable] class Geometry { public string id,name; public int vertexCount,vb,ib; public bool wide; public float[] center,extent,bind; public Attr[] attrs; public Sub[] subs; }
    [Serializable] class Map { public string name,id; public float[] scale,offset; }
    [Serializable] class Tint { public string name; public float[] value; }
    [Serializable] class Scalar { public string name; public float value; }
    [Serializable] class Surface { public string id,name,shader,shaderReference; public int queue; public string[] keywords,disabledPasses; public Map[] textures; public Map defaultBase; public Tint[] colors; public Scalar[] floats; }
    [Serializable] class Draw { public string id,go,mesh,lm,root,anchor; public string[] slots,bones; public float[] st; public int cast; public uint layers,sourceLayerBit; public bool enabled; }
    [Serializable] class Probe { public string go,cube; public float[] center,size; public bool box,enabled; public float intensity,blend; public int importance; }
    [Serializable] class Channel
    {
        public float[] keys;
        public float Value(float t)
        {
            int lo=0,hi=keys.Length/5;
            if(hi==0) throw new InvalidDataException("空动画曲线");
            while(lo+1<hi) {int mid=(lo+hi)/2;if(keys[mid*5]<=t)lo=mid;else hi=mid;}
            int i=lo*5;
            float dt=keys[i]==float.MinValue?0:Math.Max(0,t-keys[i]);
            return ((keys[i+1]*dt+keys[i+2])*dt+keys[i+3])*dt+keys[i+4];
        }
    }
    [Serializable] class Track
    {
        public string go; public int attr; public double start,duration,scale,clipIn; public Channel[] curves;
        public bool relativeRoot;
        public float[] rootOrigin,rootAngles;
        public bool hasEulerOrder;
        public int eulerOrder;
        Quaternion LocalEuler(Vector3 v)
        {
            // Old stage streams omitted the order. Keep their Unity default,
            // and distinguish them from authored zero (extrinsic XYZ).
            if(!hasEulerOrder || eulerOrder==4)return Quaternion.Euler(v);
            if((uint)eulerOrder>5u)throw new InvalidDataException("Invalid Euler order on "+go);
            var xyz=new Unity.Mathematics.float3(v.x,v.y,v.z);
            var rotation=Unity.Mathematics.quaternion.Euler(
                Unity.Mathematics.math.radians(xyz),(Unity.Mathematics.math.RotationOrder)eulerOrder);
            var q=rotation.value;
            return new Quaternion(q.x,q.y,q.z,q.w).normalized;
        }
        public void Sample(double seconds)
        {
            float t=(float)(Math.Min(duration,Math.Max(0,seconds-start))*scale+clipIn);
            var target=Find(go);
            var v=new Vector3(curves[0].Value(t),curves[1].Value(t),curves[2].Value(t));
            Quaternion basis=relativeRoot?Quaternion.Euler(V3(rootAngles)):Quaternion.identity;
            switch(attr)
            {
                case 1:target.localPosition=relativeRoot?V3(rootOrigin)+basis*v:v;break;
                case 2:target.localRotation=basis*new Quaternion(v.x,v.y,v.z,curves[3].Value(t)).normalized;break;
                case 3:target.localScale=v;break;
                case 4:target.localRotation=basis*LocalEuler(v);break;
            }
        }
    }
    // Re-evaluate only the prop anchor and its animated ancestors for secondary motion.
    internal static Func<double,Pose> PropAnchor(string id)
    {
        Transform anchor=Find(id);
        if(!anchor || tracks==null)throw new InvalidDataException("Unbound prop field "+id);
        var chain=new HashSet<Transform>();
        for(var n=anchor;n;n=n.parent)chain.Add(n);
        var motion=tracks.Where(x=>chain.Contains(Find(x.go))).ToArray();
        Debug.Log($"[FieldAnchor] id={id} channels={motion.Length}");
        return time=>{
            foreach(var t in motion)t.Sample(time);
            return new Pose(anchor.position,anchor.rotation);
        };
    }
    internal static GenericProbeHull Hull;
    [Serializable] class SceneTarget { public string owner,source; }
    static readonly Dictionary<string,string> sceneSources=new Dictionary<string,string>();
    internal static string SceneSource(string owner)=>sceneSources.TryGetValue(owner,out var source)?source:null;
    [Serializable] class CameraOverlay
    {
        public string go,source;
        public float offset,magnification;
        public void Apply(Camera camera,int frame)
        {
            var root=Find(go);
            if(!root || !camera)throw new InvalidDataException("Missing overlay binding "+source);
            var depth=camera.nearClipPlane+offset;
            // Scale in units of the vertical half-gate at the authored camera distance.
            var halfHeight=camera.orthographic?camera.orthographicSize:depth*Mathf.Tan(camera.fieldOfView*Mathf.Deg2Rad*.5f);
            var scale=halfHeight*magnification;
            root.SetPositionAndRotation(camera.transform.position+camera.transform.forward*depth,camera.transform.rotation);
            root.localScale=Vector3.one*scale;
            if(Application.isEditor && root.gameObject.activeInHierarchy)
                Debug.Log($"[CameraOverlay] f={frame} source={source} go={go} depth={depth:R} scale={scale:R} fov={camera.fieldOfView:R} cameraLocal={camera.transform.InverseTransformPoint(root.position).ToString("F6")}");
        }
    }
    static CameraOverlay[] overlays;
    [Serializable] class BillboardLeaf
    {
        public string go,id,renderer,material;
        public int layer,cast,probe;
        public uint layers;
        public bool receive;
    }
    [Serializable] class Document
    {
        public string venue,timeline,sky,panorama; public bool hasSH;
        public Node[] nodes; public Image[] textures; public Geometry[] meshes; public Surface[] materials;
        public CameraOverlay[] cameraOverlays;
        public NativeLaser[] nativeLasers,nativeEnvironment;
        public GenericProbeHull hull;
        public SceneTarget[] sceneTargets;
        public Draw[] renderers; public GenericMonitor canvas; public Probe[] probes; public Track[] tracks;
        public GenericFlares.Source[] flares;
        public GenericEmitter[] particles;
        public BillboardLeaf[] billboardLeaves;
        public VenuePerformance venueFx;
    }
    static readonly Dictionary<string,Transform> nodes=new Dictionary<string,Transform>();
    static readonly Dictionary<string,Texture> images=new Dictionary<string,Texture>();
    static readonly Dictionary<string,Mesh> meshes=new Dictionary<string,Mesh>();
    static readonly Dictionary<string,Material> materials=new Dictionary<string,Material>();
    static readonly List<Object> owned=new List<Object>();
    static readonly List<SamplePoint> samples=new List<SamplePoint>(), changed=new List<SamplePoint>();
    static readonly string[] probeFields={"unity_SHAr","unity_SHAg","unity_SHAb","unity_SHBr","unity_SHBg","unity_SHBb","unity_SHC"};
    static readonly string[] fields={"_GenericSHAr","_GenericSHAg","_GenericSHAb","_GenericSHBr","_GenericSHBg","_GenericSHBb","_GenericSHC"};
    static GenericDeferredFeature deferred;
    static GenericActorShadowFeature shadows;
    static Process reader;
    static BinaryReader input;
    static BinaryWriter output;
    internal static GenericMonitor Canvas {get; private set;}
    internal static GenericFlares.Source[] Flares {get; private set;}
    static Track[] tracks;
    static GenericEmitter[] particles;
    static VenuePerformance venueFx;
    static GenericMonitor bandsCanvas;
    static Task004ActorProbeSource offlineProbes;
    public static bool ShowStageFx=true;
    static string shot;
    internal static T Own<T>(T obj) where T:Object {owned.Add(obj);return obj;}
    static Vector2 V2(float[] v)=>new Vector2(v[0],v[1]);
    static Vector3 V3(float[] v)=>new Vector3(v[0],v[1],v[2]);
    static Vector4 V4(float[] v)=>new Vector4(v[0],v[1],v[2],v[3]);
    internal static Func<string,Material> dynamicSurface;
    public static Transform Find(string id)=>!string.IsNullOrEmpty(id)&&nodes.TryGetValue(id,out var t)?t:null;
    public static Texture2D Texture(string id)=>!string.IsNullOrEmpty(id)&&images.TryGetValue(id,out var t)?t as Texture2D:null;
    internal static Cubemap PointCookie(string id)
    {
        if(string.IsNullOrEmpty(id) || !images.TryGetValue(id,out var image) || !(image is Cubemap cube) || !cube)
            throw new InvalidDataException("Missing point light Cubemap "+id);
        return cube;
    }
    static Cubemap Cube(string id)=>!string.IsNullOrEmpty(id)?(Cubemap)images[id]:null;
    static byte[] Bytes(int n)
    {
        var b=input.ReadBytes(n);
        if(b.Length!=n)throw new EndOfStreamException("场景流提前结束 "+b.Length+"/"+n);
        return b;
    }
    static void Load(Image d)
    {
        var data=Bytes(d.length);
        var fmt=(TextureFormat)d.fmt;
        if(!SystemInfo.SupportsTextureFormat(fmt))throw new NotSupportedException(d.name+" "+fmt);
        Texture t;
        if(d.cube)
        {
            var c=Own(new Cubemap(d.w,fmt,d.mips));
            int offset=0;
            for(int face=0;face<6;face++)
            for(int mip=0;mip<d.mips;mip++)
            {
                int s=Math.Max(1,d.w>>mip);
                // The six faces contain each mip in Unity's serialized texture format.
                // Includes the minimum block size for compressed tails and e.g. RGBAHalf.
                int bytes=checked((int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.ComputeMipmapSize(s,s,fmt));
                if(bytes<=0 || offset>data.Length-bytes)
                    throw new InvalidDataException($"Cube {d.name} face={face} mip={mip} fmt={fmt} bytes={bytes} offset={offset} stream={data.Length}");
                c.SetPixelData(data,mip,(CubemapFace)face,offset);
                offset+=bytes;
            }
            if(offset!=data.Length)throw new InvalidDataException("Cube "+d.name);
            c.Apply(false,true);t=c;
        }
        else
        {
            var a=Own(new Texture2D(d.w,d.h,fmt,d.mips,d.linear));
            a.LoadRawTextureData(data);a.Apply(false,true);t=a;
        }
        t.name=d.name;
        if(d.wrap>=0)t.wrapMode=(TextureWrapMode)d.wrap;
        if(d.filter>=0)t.filterMode=(FilterMode)d.filter;
        images.Add(d.id,t);
    }
    static void Load(Geometry g)
    {
        var m=Own(new Mesh {name=g.name});
        var vb=Bytes(g.vb);
        var ib=Bytes(g.ib);
        var layout=g.attrs.Select(x=>new VertexAttributeDescriptor((VertexAttribute)x.attr,(VertexAttributeFormat)x.fmt,x.dim,x.stream)).ToArray();
        m.SetVertexBufferParams(g.vertexCount,layout);
        int offset=0;
        foreach(var a in g.attrs)
            if(m.GetVertexAttributeOffset((VertexAttribute)a.attr)!=a.offset)throw new InvalidDataException("顶点布局 "+g.name);
        for(int stream=0;stream<m.vertexBufferCount;stream++)
        {
            offset=(offset+15)&~15;
            int n=g.vertexCount*m.GetVertexBufferStride(stream);
            m.SetVertexBufferData(vb,offset,0,n,stream,MeshUpdateFlags.DontRecalculateBounds);
            offset+=n;
        }
        if(offset!=vb.Length)throw new InvalidDataException(g.name+" 顶点流 "+offset+"/"+vb.Length);
        int width=g.wide?4:2;
        m.SetIndexBufferParams(ib.Length/width,g.wide?IndexFormat.UInt32:IndexFormat.UInt16);
        m.SetIndexBufferData(ib,0,0,ib.Length);
        var bounds=new Bounds(V3(g.center),V3(g.extent)*2);
        m.subMeshCount=g.subs.Length;
        for(int i=0;i<g.subs.Length;i++)
        {
            var s=g.subs[i];
            m.SetSubMesh(i,new SubMeshDescriptor(s.first/width,s.count,(MeshTopology)s.topology)
            { baseVertex=s.@base,bounds=bounds,vertexCount=g.vertexCount },MeshUpdateFlags.DontRecalculateBounds);
        }
        if(g.bind.Length>0)
        {
            var b=new Matrix4x4[g.bind.Length/16];
            for(int i=0;i<g.bind.Length;i++)b[i/16][i%16/4,i%4]=g.bind[i];
            m.bindposes=b;
        }
        m.bounds=bounds;
        meshes.Add(g.id,m);
    }
    // The stage and an actor can reference different shader assets inside the
    // same UnityFS. Loading a second copy would fail or invalidate the first.
    sealed class SharedBundle { public AssetBundle bundle; public int users; }
    static readonly Dictionary<string,SharedBundle> sourceBundles=new Dictionary<string,SharedBundle>();
    internal static AssetBundle AcquireBundle(byte[] bytes,string digest)
    {
        using(var sha=System.Security.Cryptography.SHA256.Create())
            if(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant()!=digest)
                throw new InvalidDataException("Source shader SHA mismatch");
        if(!sourceBundles.TryGetValue(digest,out var item))
        {
            var bundle=AssetBundle.LoadFromMemory(bytes);
            if(!bundle)throw new InvalidDataException("Cannot load original shader bundle "+digest);
            sourceBundles.Add(digest,item=new SharedBundle{bundle=bundle});
        }
        item.users++;
        return item.bundle;
    }
    internal static void ReleaseBundle(string digest)
    {
        var item=sourceBundles[digest];
        if(--item.users==0){item.bundle.Unload(true);sourceBundles.Remove(digest);}
    }
    [Serializable] sealed class NativeLaser
    {
        public string reference,digest,entry,shader,lightMode;
        public int length;
        public string[] properties;
    }
    static readonly Dictionary<string,Shader> lasers=new Dictionary<string,Shader>();
    static readonly List<string> laserDigests=new List<string>();
    static bool laserBaseline;
    internal static bool OriginalLaser(Material material)=>!laserBaseline && lasers.ContainsValue(material.shader);
    static void ReadLasers(Document doc)
    {
        laserBaseline=System.Environment.GetEnvironmentVariable("GENERIC_LIVE_LASER_BASELINE")=="1";
        foreach(var spec in doc.nativeLasers??Array.Empty<NativeLaser>())
        {
            var bytes=Bytes(spec.length);
            if(laserBaseline)continue;
            var bundle=AcquireBundle(bytes,spec.digest);
            laserDigests.Add(spec.digest);
            var native=bundle.LoadAsset<Shader>(spec.entry);
            if(!native || native.name!=spec.shader || !native.isSupported || native.passCount!=1 ||
                !string.Equals(native.FindPassTagValue(0,new ShaderTagId("LightMode")).name,spec.lightMode,StringComparison.OrdinalIgnoreCase)
                || spec.properties.Any(p=>native.FindPropertyIndex(p)<0))
                throw new InvalidDataException("Laser program mismatch "+spec.reference);
            lasers.Add(spec.reference,native);
            Debug.Log($"[LaserProgram] ref={spec.reference} bundle={spec.digest} entry={spec.entry} shader={native.name} pass={spec.lightMode} properties={spec.properties.Length}");
        }
    }
    static readonly Dictionary<string,Shader> environmentShaders=new Dictionary<string,Shader>();
    static readonly Dictionary<string,AssetBundle> environmentBundles=new Dictionary<string,AssetBundle>();
    static void ReadEnvironment(Document doc)
    {
        foreach(var spec in doc.nativeEnvironment??Array.Empty<NativeLaser>())
        {
            if(spec.length>0)environmentBundles.Add(spec.digest,AcquireBundle(Bytes(spec.length),spec.digest));
            var shader=environmentBundles[spec.digest].LoadAsset<Shader>(spec.entry);
            if(!shader || !shader.isSupported || shader.name!=spec.shader)
                throw new InvalidDataException("Missing source environment shader "+spec.reference);
            environmentShaders.Add(spec.reference,shader);
            Debug.Log($"[StageProgram] ref={spec.reference} bundle={spec.digest} entry={spec.entry} shader={shader.name} passes={shader.passCount} modes={Modes(shader)} active={RenderPipelineManager.currentPipeline!=null}");
        }
    }
    static Camera skyCamera;
    static CameraClearFlags previousClear;
    static StageSkyFeature skyFeature;
    static Material skySource,skyProgram;
    static void BindSky(Camera camera,Material material)
    {
        var image=material.GetTexture("_MainTex");
        if(!camera || !image || material.shader.name!="Environment/Skybox/Panoramic" ||
            !environmentShaders.TryGetValue("globalgamemanagers.assets:110",out var shader) || shader.name!="Hidden/VL/Sky")
            throw new InvalidDataException("Missing VL sky source or shader; rebuild stage stream "+material.name);
        skyCamera=camera;
        skySource=material;
        skyProgram=Own(CoreUtils.CreateEngineMaterial(shader));
        previousClear=camera.clearFlags;
        // The VL full-screen pass replaces the built-in cube skybox.
        camera.clearFlags=CameraClearFlags.SolidColor;
        Debug.Log($"[StageSky] camera={camera.name} material={material.name} map={image.name} size={image.width}x{image.height} exposure={material.GetFloat("_Exposure"):R} rotation={material.GetFloat("_Rotation"):R} tint={material.GetColor("_Tint")}");
    }
    sealed class StageSkyFeature : ScriptableRendererFeature
    {
        StageSkyPass pass;
        public override void Create(){pass=new StageSkyPass();}
        public override void AddRenderPasses(ScriptableRenderer renderer,ref RenderingData data)
        {
            if(skyProgram && data.cameraData.camera==skyCamera && data.cameraData.renderType==CameraRenderType.Base)
                renderer.EnqueuePass(pass);
        }
    }
    sealed class StageSkyPass : ScriptableRenderPass
    {
        readonly MaterialPropertyBlock block=new MaterialPropertyBlock();
        public StageSkyPass(){renderPassEvent=RenderPassEvent.BeforeRenderingSkybox;}
        public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
        {
            var renderer=data.cameraData.renderer;
            ConfigureTarget(renderer.cameraColorTargetHandle,renderer.cameraDepthTargetHandle);
        }
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
            var camera=data.cameraData.camera;
            if(skyProgram.passCount!=2 || camera.orthographic)
                throw new InvalidDataException("Unsupported VL sky program or lens");
            var desc=data.cameraData.cameraTargetDescriptor;
            float w=desc.width,h=desc.height;
            // VLSkyPass uses the GPU projection for aspect and explicit perspective.
            // A jittered projection can switch a physical camera to explicit mode.
            var projection=data.cameraData.GetGPUProjectionMatrix();
            if(projection.m00==0 || projection.m11==0)
                throw new InvalidDataException("Singular VL sky projection");
            float aspect=-projection.m11/projection.m00;
            if(aspect<0)aspect=w*(1f/h);
            float fov=camera.usePhysicalProperties ? camera.GetGateFittedFieldOfView()*Mathf.Deg2Rad
                : 2f*Mathf.Atan(-1f/projection.m11);
            var shift=camera.GetGateFittedLensShift();
            float sy=Mathf.Tan(fov*.5f), sx=sy*aspect;
            var raster=new Matrix4x4(new Vector4(-2f*(1f/w)*sy*aspect,0,0,0),new Vector4(0,-2f*(1f/h)*sy,0,0),
                new Vector4((1f-2f*shift.x)*sx,(1f-2f*shift.y)*sy,-1,0),new Vector4(0,0,0,1));
            var view=data.cameraData.GetViewMatrix();
            view.SetColumn(3,new Vector4(0,0,0,1));
            view.SetRow(2,-view.GetRow(2));
            var matrix=(view.transpose*raster).transpose;
            // VLSkyPass transfers the source properties through a property block.
            // In particular _Exposure is read back and sent by SetFloat.
            float angle=skySource.GetFloat("_Rotation")*(-Mathf.Deg2Rad);
            var tint=skySource.GetColor("_Tint");
            float exposure=skySource.GetFloat("_Exposure");
            block.SetTexture("_MainTex",skySource.GetTexture("_MainTex"));
            block.SetColor("_Tint",tint);
            block.SetFloat("_Exposure",exposure);
            block.SetVector("_SkyParam",new Vector4(0,0,Mathf.Cos(angle),Mathf.Sin(angle)));
            var cmd=CommandBufferPool.Get("Native VL Sky");
            try
            {
                cmd.SetGlobalMatrix("_PixelCoordToViewDirWS",matrix);
                CoreUtils.DrawFullScreen(cmd,skyProgram,block,0);
                context.ExecuteCommandBuffer(cmd);
                if(Application.isEditor && !GenericDeferredFeature.MonitorCapture)
                    Debug.Log($"[StageSkyDraw] source=globalgamemanagers.assets:110 shader={skyProgram.shader.name} pass=0 event={(int)renderPassEvent} target={w}x{h} fov={fov*Mathf.Rad2Deg:R} aspect={aspect:R} physical={camera.usePhysicalProperties} exposure={exposure:R} angle={angle:R} tint={tint}");
            }
            finally {CommandBufferPool.Release(cmd);}
        }
    }
    // Native GBuffer has five targets. DepthID has only one, so use the stage's
    // equal-depth geometric normal + layer pair on the native cutout footprint.
    static readonly List<(Renderer renderer,Material surface,Material aux,int slot,int colorPass,int normalPass)> leaves=
        new List<(Renderer,Material,Material,int,int,int)>();
    static bool leavesSeen,passesReady;
    // Built AssetBundles can omit the editable ShaderLab pass name. The
    // pipeline queries LightMode, which is preserved on the compiled programs.
    static string Modes(Shader shader)=>string.Join(",",Enumerable.Range(0,shader.passCount).Select(i=>shader.FindPassTagValue(i,new ShaderTagId("LightMode")).name));
    static int RequiredMode(Shader shader,string mode)
    {
        var tag=new ShaderTagId("LightMode");
        for(int i=0;i<shader.passCount;i++)
            if(string.Equals(shader.FindPassTagValue(i,tag).name,mode,StringComparison.OrdinalIgnoreCase))return i;
        throw new InvalidDataException($"{shader.name} missing {mode}, count={shader.passCount} available={Modes(shader)}");
    }
    static void RegisterPlant(Renderer renderer,Material material,int slot,Surface source,bool baked)
    {
        var aux=Own(GenericDeferredFeature.CreateMaterial(source.name,source.keywords,baked,false));
        aux.SetFloat("_Cull",material.GetFloat("_Cull"));
        // The stage owns its lightmap atlas; DrawRenderer cannot populate
        // Unity's scene-wide lightmap table. Use the stage's matching UV2 path.
        if(baked)CopySurface(source,aux,false);
        var color=baked?aux:material;
        leaves.Add((renderer,color,aux,slot,-1,-1));
        if(source.shader=="Environment/Emission")
            Debug.Log($"[StageEmission] source={source.id} color={color.shader.name} alpha={material.IsKeywordEnabled("_ALPHATEST_ON")} cull={material.GetFloat("_Cull"):R} emission={material.GetVector("_EmissionColor")}");
        else
            Debug.Log($"[StageVegetation] source={source.id} color={color.shader.name} baked={baked} alpha={material.IsKeywordEnabled("_ALPHATEST_ON")} cull={material.GetFloat("_Cull"):R} wind={material.GetFloat("_WindEnabled"):R}");
    }
    static void DrawPlants(CommandBuffer cmd,Camera camera,bool normal)
    {
        if(!passesReady)
        {
            // Asset loading can precede the first URP frame. At that point
            // Shader Graph may still report only its empty built-in fallback.
            foreach(var shader in environmentShaders.Values)
                Debug.Log($"[StagePasses] shader={shader.name} passes={shader.passCount} modes={Modes(shader)} active={RenderPipelineManager.currentPipeline!=null}");
            for(int i=0;i<leaves.Count;i++)
            {
                var row=leaves[i];
                var native=row.renderer.sharedMaterials[row.slot];
                row.colorPass=RequiredMode(row.surface.shader,row.surface==row.aux?"GenericGBuffer":"UniversalGBuffer");
                row.normalPass=RequiredMode(row.aux.shader,"GenericNormal");
                RequiredMode(native.shader,"ShadowCaster");
                leaves[i]=row;
            }
            passesReady=true;
        }
        var planes=GeometryUtility.CalculateFrustumPlanes(camera);
        int drawn=0,far=0;
        foreach(var row in leaves)
        {
            var renderer=row.renderer;
            if(!renderer || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
                renderer.shadowCastingMode==ShadowCastingMode.ShadowsOnly || (camera.cullingMask&(1<<renderer.gameObject.layer))==0 ||
                !GeometryUtility.TestPlanesAABB(planes,renderer.bounds))continue;
            cmd.DrawRenderer(renderer,normal?row.aux:row.surface,row.slot,normal?row.normalPass:row.colorPass);
            if(row.surface.shader.name=="Environment/Emission")far++;
            drawn++;
        }
        if(!normal && drawn>far && !leavesSeen)
        {
            Debug.Log($"[StageVegetationDraw] camera={camera.name} submitted={drawn-far} emission={far} combinedSlots={leaves.Count}");
            leavesSeen=true;
        }
    }
    static bool Special(string name)=>name=="Campus/Cloud" || name=="Environment/SimpleWater" || name=="Environment/Diamond" || name=="Environment/MobPenlight";
    static readonly List<(Renderer r,Material source,Material normal,int slot)> specialDraws=
        new List<(Renderer,Material,Material,int)>();
    static LightmapData[] previousMaps;
    static float specialTime;
    static void RegisterSpecial(Renderer r,Material m,int slot,Surface s,Draw item)
    {
        bool cloud=s.shader=="Campus/Cloud",baked=!string.IsNullOrEmpty(item.lm);
        Material normal=null;
        if(!cloud)
        {
            normal=Own(GenericDeferredFeature.CreateMaterial(s.name,s.keywords,baked,false));
            normal.SetFloat("_Cull",m.GetFloat("_Cull"));
            if(baked)
            {
                // Native LIGHTMAP_ON reads unity_Lightmap and unity_LightmapST.
                // Only the native renderer receives an index, existing indices stay intact.
                var map=Texture(item.lm);
                if(!map)throw new InvalidDataException("Missing native lightmap "+item.lm);
                var maps=LightmapSettings.lightmaps;
                int i=Array.FindIndex(maps,x=>x!=null && x.lightmapColor==map);
                if(i<0)
                {
                    if(previousMaps==null)previousMaps=maps;
                    i=maps.Length;
                    Array.Resize(ref maps,i+1);
                    maps[i]=new LightmapData{lightmapColor=map};
                    LightmapSettings.lightmaps=maps;
                }
                r.lightmapIndex=i;
                r.lightmapScaleOffset=V4(item.st);
                m.EnableKeyword("LIGHTMAP_ON");
            }
        }
        specialDraws.Add((r,m,normal,slot));
        Debug.Log($"[StageSpecial] source={s.id} renderer={item.id} slot={slot} shader={m.shader.name} baked={baked} maps={s.textures.Length} queue={m.renderQueue}");
    }
    static readonly Dictionary<Renderer,(string id,ParticleSystem system)> billboards=
        new Dictionary<Renderer,(string,ParticleSystem)>();
    static void BindLeaf(BillboardLeaf leaf,Surface source)
    {
        var obj=Find(leaf.go);
        var r=obj?obj.GetComponent<ParticleSystemRenderer>():null;
        var ps=obj?obj.GetComponent<ParticleSystem>():null;
        var m=r?r.sharedMaterial:null;
        if(!r || !ps || !m || m.shader.name!="Environment/Vegetation" || r.renderMode!=ParticleSystemRenderMode.Billboard ||
           r.sharedMaterials.Length!=1 || m!=SurfaceFor(source,false) || !m.GetTexture("_BaseMap") ||
           m.renderQueue!=(int)RenderQueue.AlphaTest || !m.IsKeywordEnabled("_ALPHATEST_ON"))
            throw new InvalidDataException("Missing native leaf billboard "+leaf.id);
        obj.gameObject.layer=leaf.layer;
        r.shadowCastingMode=(ShadowCastingMode)leaf.cast;
        r.receiveShadows=leaf.receive;
        r.renderingLayerMask=leaf.layers;
        r.lightProbeUsage=(LightProbeUsage)leaf.probe;
        GenericDeferredFeature.SetLayers(r);
        RegisterSpecial(r,m,0,source,new Draw{id=leaf.renderer});
        billboards.Add(r,(leaf.id,ps));
        Debug.Log($"[StageLeaf] id={leaf.id} source={leaf.material} go={leaf.go} shader={m.shader.name} queue={m.renderQueue} alpha={m.IsKeywordEnabled("_ALPHATEST_ON")} hasCutoff={m.HasProperty("_Cutoff")} cull={m.GetFloat("_Cull"):R} layer={leaf.layer}");
    }
    static void DrawSpecials(CommandBuffer cmd,Camera camera,bool normals)
    {
        var planes=GeometryUtility.CalculateFrustumPlanes(camera);
        int submitted=0,clouds=0;
        foreach(var item in specialDraws)
        {
            var r=item.r;
            if(!r || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy ||
                r.shadowCastingMode==ShadowCastingMode.ShadowsOnly || (camera.cullingMask&(1<<r.gameObject.layer))==0)continue;
            bool leaf=billboards.TryGetValue(r,out var particle);
            // Particle bounds are computed by the particle renderer. As in the effect pass, let the GPU clip them.
            if(leaf ? particle.system.particleCount==0 : !GeometryUtility.TestPlanesAABB(planes,r.bounds))continue;
            var m=item.source;
            if(!item.normal)
            {
                // Untagged transparent CloudPass is sorted by URP with the other transparents.
                if(m.shader.passCount!=1 || m.renderQueue<(int)RenderQueue.Transparent)
                    throw new InvalidDataException("Invalid CloudPass "+m.name);
                clouds++;
                continue;
            }
            int pass=RequiredMode(normals?item.normal.shader:m.shader,normals?"GenericNormal":"UniversalGBuffer");
            bool water=!normals && m.shader.name=="Environment/SimpleWater";
            if(water)cmd.SetGlobalVector("_TimeParameters",new Vector4(specialTime,Mathf.Sin(specialTime),Mathf.Cos(specialTime),0));
            cmd.DrawRenderer(r,normals?item.normal:m,item.slot,pass);
#if UNITY_EDITOR
            if(!normals && m.shader.name=="Environment/MobPenlight" && m.IsKeywordEnabled("_USE_COLOR_PROJECTION"))
                Debug.Log($"[NPCProjectionDraw] instance={r.GetInstanceID()} pass={pass} t={specialTime:R}");
#endif
            if(!normals && Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_MATERIAL_QA")=="1")
            {
                if(leaf)
                {
                    var ps=particle.system;
                    var main=ps.main;
                    var toWorld=main.simulationSpace==ParticleSystemSimulationSpace.Local?ps.transform:main.customSimulationSpace;
                    var particlesInView=new ParticleSystem.Particle[ps.particleCount];
                    int live=ps.GetParticles(particlesInView);
                    for(int i=0;i<live;i++)
                    {
                        var p=particlesInView[i].position;
                        if(main.simulationSpace!=ParticleSystemSimulationSpace.World && toWorld)p=toWorld.TransformPoint(p);
                        var v=camera.WorldToViewportPoint(p);
                        if(v.z>=camera.nearClipPlane && v.z<=camera.farClipPlane && v.x>=0 && v.x<=1 && v.y>=0 && v.y<=1)
                            Debug.Log($"[StageLeafView] id={particle.id} camera={camera.name} t={specialTime:R} seed={particlesInView[i].randomSeed} viewport={v.x:R},{v.y:R},{v.z:R}");
                    }
                    Debug.Log($"[StageLeafDraw] id={particle.id} camera={camera.name} t={specialTime:R} pass={pass} mode=UniversalGBuffer count={particle.system.particleCount} intersects={GeometryUtility.TestPlanesAABB(planes,r.bounds)}");
                }
                if(m.shader.name=="Environment/MobPenlight")
                {
                    var penBlock=new MaterialPropertyBlock();
                    r.GetPropertyBlock(penBlock);
                    Debug.Log($"[NPCPenlightDraw] instance={r.GetInstanceID()} renderer={r.name} material={m.name} shader={m.shader.name} slot={item.slot} pass={pass} mode={m.shader.FindPassTagValue(pass,new ShaderTagId("LightMode")).name} color={penBlock.GetVector("_PenlightColor").ToString("R")} camera={camera.name} t={specialTime:R}");
                }
            }
            if(water)cmd.SetGlobalVector("_TimeParameters",Shader.GetGlobalVector("_TimeParameters"));
            submitted++;
        }
        if(!normals && Application.isEditor && Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_MATERIAL_QA")=="1")
            Debug.Log($"[StageSpecialDraw] camera={camera.name} t={specialTime:R} gbuffer={submitted} cloudInFrustum={clouds}");
    }
    static Material SurfaceFor(Surface d,bool baked)
    {
        string key=d.id+(baked?"/lm":"/sh");
        if(materials.TryGetValue(key,out var m))return m;
        bool local=d.keywords.Contains("_LOCAL_REFLECTION");
        bool environment=!string.IsNullOrEmpty(d.shaderReference) && environmentShaders.ContainsKey(d.shaderReference);
        if(Special(d.shader) && (!environment || d.disabledPasses==null))
            throw new InvalidDataException("Rebuild stage stream for "+d.id);
        if(environment)
        {
            m=Own(new Material(environmentShaders[d.shaderReference]){name=d.name});
            if(m.shader.name!=d.shader)throw new InvalidDataException("Environment shader mismatch "+d.id);
            m.shaderKeywords=d.keywords;
            if(d.queue>=0)m.renderQueue=d.queue;
            if(d.disabledPasses!=null)foreach(var pass in d.disabledPasses)m.SetShaderPassEnabled(pass,false);
            if(d.shader=="Environment/Vegetation" || d.shader=="Environment/Emission" ||
               d.shader=="Environment/SimpleWater" || d.shader=="Environment/Diamond" || d.shader=="Environment/MobPenlight")
            {
                // Only the explicit deferred submission draws the surface.
                // ShadowCaster remains on the actual renderer.
                foreach(var pass in new[]{"UniversalForward","UniversalForwardPerformance","Distortion","LocalReflection","DepthOnly","DepthNormals"})
                    m.SetShaderPassEnabled(pass,false);
            }
        }
        else if(d.shader=="Campus/LaserShader" && !laserBaseline)
        {
            if(string.IsNullOrEmpty(d.shaderReference) || !lasers.TryGetValue(d.shaderReference,out var native))
                throw new InvalidDataException("Laser shader reference missing; regenerate stage stream "+d.id);
            m=Own(new Material(native){name=d.name});
            foreach(var keyword in d.keywords)m.EnableKeyword(keyword);
            if(d.queue>=0)m.renderQueue=d.queue;
        }
        else if(d.shader=="Environment/Default" && !d.keywords.Contains("_SURFACE_TYPE_TRANSPARENT"))
        {
            m=Own(GenericDeferredFeature.CreateMaterial(d.name,d.keywords,baked,local));
            var cfg=LiveSongConfig.Current;
            if(cfg.sourceRasterWidth>0 && cfg.sourceRasterHeight>0)
            {
                m.SetVector("_GenericSourceRaster",new Vector4(cfg.sourceRasterWidth,cfg.sourceRasterHeight,0,0));
                m.EnableKeyword("GENERIC_SOURCE_RASTER");
            }
        }
        else if(d.shader=="Environment/Default" && d.keywords.Contains("_ALPHAPREMULTIPLY_ON"))
        {
            m=Own(CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Forward")));
            m.name=d.name;
            if(d.queue>=0)m.renderQueue=d.queue;
        }
        else if(d.shader=="Campus/Effect/Particle")
        {
            m=Own(CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Particle")));
            m.SetShaderPassEnabled("Distortion",false);
            m.name=d.name;
            if(d.queue>=0)m.renderQueue=d.queue;
            // The source UniversalForward VS32/PS131 is byte-identical to VS11/PS102.
            // Match the whole keyword set. Scroll, depth fade and crunch use different programs.
            if(d.keywords.Contains("_DISTORTION_TEXTURE"))
            {
                bool verified=d.keywords.Length==1 ||
                    (d.keywords.Length==2 && d.keywords.Contains("_ADDITIONAL_LIGHTS"));
                if(verified)
                {
                    var mode=d.floats.Single(x=>x.name=="_DistortionMode").value;
                    var power=d.floats.Single(x=>x.name=="_DistortionPower").value;
                    // Material pass enablement is serialized separately from the forward keywords.
                    bool refract=d.disabledPasses!=null && !d.disabledPasses.Contains("Distortion");
                    if((mode!=1f && mode!=2f) || (mode==2f && d.disabledPasses==null) ||
                        (refract && m.FindPass("Distortion")<0) ||
                        !m.shader.isSupported || m.FindPass("ForwardEffect")!=0 ||
                        !m.HasProperty("_DistortionTex") || !m.HasProperty("_DistortionPower") ||
                        float.IsNaN(power) || float.IsInfinity(power))
                        throw new InvalidDataException("Invalid source particle distortion "+d.id);
                    m.EnableKeyword("_DISTORTION_TEXTURE");
                    m.SetShaderPassEnabled("Distortion",refract);
                    // JsonUtility can materialize an empty inline Map when the field is absent.
                    if(d.defaultBase?.name=="_BaseMap")
                    {
                        m.SetTexture("_BaseMap",Texture2D.whiteTexture);
                        m.SetTextureScale("_BaseMap",V2(d.defaultBase.scale));
                        m.SetTextureOffset("_BaseMap",V2(d.defaultBase.offset));
                    }
                }
                else Debug.Log($"[ParticleVariantPending] id={d.id} keywords={string.Join(",",d.keywords)}");
            }
            if(d.keywords.Contains("_MULTIPLY_ALPHA"))m.EnableKeyword("_MULTIPLY_ALPHA");
            // Source particle VS14 / PS114. Distortion variants have different UV paths.
            if(d.keywords.Length==2 && d.keywords.Contains("_CRUNCH") && d.keywords.Contains("_MULTIPLY_ALPHA"))
            {
                m.EnableKeyword("_CRUNCH");
                Debug.Log($"[GenericParticle] {d.name} _CRUNCH _MULTIPLY_ALPHA");
            }
            if(d.keywords.Contains("_REFLECT_LIGHT"))m.EnableKeyword("_REFLECT_LIGHT");
        }
        else if(d.shader=="Environment/CanvasEmission" || d.shader=="Environment/CanvasMonitor")
        {
            m=Own(CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Canvas")));
            m.name=d.name;
            if(d.shader=="Environment/CanvasMonitor")m.EnableKeyword("GENERIC_CANVAS_MONITOR");
            if(d.keywords.Contains("_ALPHATEST_ON"))m.EnableKeyword("_ALPHATEST_ON");
        }
        else
        {
            m=Own(CoreUtils.CreateEngineMaterial(Shader.Find("Universal Render Pipeline/Unlit")));
            m.name=d.name;
            if(d.keywords.Contains("_SURFACE_TYPE_TRANSPARENT"))
            {
                m.SetFloat("_Surface",1);m.SetFloat("_ZWrite",0);
                m.SetFloat("_SrcBlend",(int)BlendMode.SrcAlpha);m.SetFloat("_DstBlend",(int)BlendMode.OneMinusSrcAlpha);
                m.renderQueue=(int)RenderQueue.Transparent;m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }
        }
        CopySurface(d,m,environment);
        if(d.shader=="Campus/Effect/Particle" && d.keywords.Contains("_DISTORTION_TEXTURE") &&
            (d.keywords.Length==1 || (d.keywords.Length==2 && d.keywords.Contains("_ADDITIONAL_LIGHTS"))))
        {
            var power=d.floats.Single(x=>x.name=="_DistortionPower").value;
            var tint=d.colors.Single(x=>x.name=="_Color").value;
            if(!m.IsKeywordEnabled("_DISTORTION_TEXTURE") || m.GetFloat("_DistortionPower")!=power ||
                !m.GetVector("_Color").Equals(V4(tint)))
                throw new InvalidDataException("Distortion material mismatch "+d.id);
            foreach(var name in new[]{"_BaseMap","_DistortionTex"})
            {
                bool useWhite=name=="_BaseMap" && d.defaultBase?.name==name;
                var map=useWhite?d.defaultBase:d.textures.Single(t=>t.name==name);
                if(!m.GetTexture(name) || m.GetTexture(name)!=(useWhite?Texture2D.whiteTexture:images[map.id]) ||
                    !m.GetTextureScale(name).Equals(V2(map.scale)) || !m.GetTextureOffset(name).Equals(V2(map.offset)))
                    throw new InvalidDataException("Distortion map mismatch "+d.id+" "+name);
            }
            Debug.Log($"[ParticleDistortion] id={d.id} shader={m.shader.name} pass={m.FindPass("ForwardEffect")} power={power:R} queue={m.renderQueue} maps=2");
        }
        if(d.shader=="Campus/LaserShader")
        {
            if(!laserBaseline && (!m.GetTexture("_BaseMap") || !m.GetTexture("_NoiseMap") || m.renderQueue<(int)RenderQueue.Transparent))
                throw new InvalidDataException("Incomplete laser material "+d.id);
            Debug.Log($"[LaserSurface] input={d.id} shader={m.shader.name} baseline={laserBaseline} queue={m.renderQueue} maps={d.textures.Length}");
        }
        materials.Add(key,m);
        return m;
    }
    static void CopySurface(Surface d,Material m,bool environment)
    {
        foreach(var f in d.floats)if(m.HasProperty(f.name)&&(environment || f.name!="_StencilRef"))m.SetFloat(f.name,f.value);
        foreach(var t in d.textures)if(m.HasProperty(t.name))
        {
            m.SetTexture(t.name,images[t.id]);m.SetTextureScale(t.name,V2(t.scale));m.SetTextureOffset(t.name,V2(t.offset));
        }
        foreach(var c in d.colors)if(m.HasProperty(c.name))
        {
            if((c.name=="_Tint" && environment) || d.shader!="Campus/Effect/Particle" && c.name!="_EmissionColor" && (!environment || c.name!="_SSSColor") && c.name.EndsWith("Color",StringComparison.Ordinal))m.SetColor(c.name,V4(c.value));
            else m.SetVector(c.name,V4(c.value));
        }
    }
    public static void BindCanvas(RenderTexture canvas)
    {
        if(venueFx!=null)venueFx.penCanvas=canvas;
        foreach(var m in materials.Values)if(m.HasProperty("_CanvasTex"))m.SetTexture("_CanvasTex",canvas);
    }
    static ReflectionProbe MakeProbe(Probe p)
    {
        var r=Find(p.go).gameObject.AddComponent<ReflectionProbe>();
        r.mode=ReflectionProbeMode.Custom;r.customBakedTexture=Cube(p.cube);
        r.size=V3(p.size);r.center=V3(p.center);r.boxProjection=p.box;r.importance=p.importance;
        r.blendDistance=p.blend;r.intensity=p.intensity;r.enabled=p.enabled;
        return r;
    }
    class SamplePoint
    {
        public Renderer renderer;public Transform anchor;public Vector3 center,last; public bool sampled;
    }
    static Transform actorProbe;
    static readonly Vector4[] actorSH=new Vector4[fields.Length];
    static void BindActorSH()
    {
        Shader.SetGlobalVectorArray("_Task004VenueSH",actorSH);
        Shader.SetGlobalFloat("_Task004UseVenueSH",1);
    }
    static readonly Vector4[] stageSH=new Vector4[fields.Length];
    static bool SampleVenue(Vector3 point,Vector4[] dest)
    {
        if(Hull!=null && Hull.HasVolume){Hull.SampleVolume(point,dest);return true;}
        return offlineProbes!=null && (offlineProbes.Sample(point,dest) || (Hull?.Sample(point,dest)??false));
    }
    static void UpdateSH()
    {
        changed.Clear();
        foreach(var p in samples)
        {
            var x=p.anchor?p.anchor.position:p.renderer.transform.TransformPoint(p.center);
            if(p.sampled&&x.Equals(p.last))continue;
            p.last=x;p.sampled=true;changed.Add(p);
        }
        if(changed.Count==0 && !actorProbe)return;
        if(actorProbe)
        {
            if(SampleVenue(actorProbe.position,actorSH))BindActorSH();
            else Shader.SetGlobalFloat("_Task004UseVenueSH",0);
        }
        if(changed.Count==0)return;
        var props=new MaterialPropertyBlock();
        foreach(var p in changed)
        {
            if(!SampleVenue(p.last,stageSH))continue;
            p.renderer.GetPropertyBlock(props);
            for(int j=0;j<fields.Length;j++)
            {
                props.SetVector(fields[j],stageSH[j]);
                if(p.renderer.lightProbeUsage==LightProbeUsage.CustomProvided)
                    props.SetVector(probeFields[j],stageSH[j]);
            }
            p.renderer.SetPropertyBlock(props);
        }
    }

    public static void Install(UniversalRendererData rendererData)
    {
        deferred=ScriptableObject.CreateInstance<GenericDeferredFeature>();
        shadows=ScriptableObject.CreateInstance<GenericActorShadowFeature>();
        rendererData.rendererFeatures.Add(shadows);
        rendererData.rendererFeatures.Add(deferred);
        skyFeature=ScriptableObject.CreateInstance<StageSkyFeature>();
        rendererData.rendererFeatures.Add(skyFeature);
        GenericPostBridge.Install(rendererData,LiveSongConfig.Current.postPath);
    }
    // 与场景装载使用同一配置。每次载入校验原包、M1 包和骨架，播放、跳帧不调用 Python。
    static string ExtractSwing(LiveSongConfig cfg)
    {
        var tool=Path.GetFullPath(Path.Combine(Application.dataPath,"../../tools/generic_actor_swing.py"));
        var start=new ProcessStartInfo("D:/uma/audit/tools/python312/python.exe","-B -X utf8 D:/uma/unity-live/tools/live_python6.py \""+tool+"\" --config \""+LiveSongConfig.FileName+"\"")
        { UseShellExecute=false, CreateNoWindow=true, RedirectStandardError=true, RedirectStandardOutput=true };
        var temp=Directory.CreateDirectory(Path.Combine(cfg.outputPath,"tmp")).FullName;
        start.EnvironmentVariables["TEMP"]=start.EnvironmentVariables["TMP"]=start.EnvironmentVariables["XDG_CACHE_HOME"]=temp;
        start.EnvironmentVariables["PYTHONUTF8"]="1";
        start.EnvironmentVariables["M9_OUT_DIR"]=cfg.outputPath;
        using(var process=Process.Start(start))
        {
            var log=process.StandardOutput.ReadToEndAsync();
            var error=process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if(process.ExitCode!=0) throw new InvalidDataException("ActorSwing "+error.Result);
            Debug.Log("[ActorSwing] "+log.Result);
        }
        return Path.Combine(cfg.outputPath,"physics","actor-swing.json");
    }
    public static ILiveModule[] Modules(LiveContext ctx)
    {
        var cfg=LiveSongConfig.Current;
        ctx.RootDir=cfg.actorRoot;ctx.DataDir=cfg.dataDir;ctx.Fps=cfg.fps;ctx.TotalFrames=cfg.totalFrames;
        ctx.RenderWidth=cfg.width;ctx.RenderHeight=cfg.height;
        var modules=new List<ILiveModule>();
        if(!string.IsNullOrEmpty(cfg.castProgram))modules.Add(new GenericCastModule());
        else
        {
        modules.AddRange(new ILiveModule[]{ new M1_RigCameraSyncModule(),new M3_MicrophoneModule(),new M2_ActorMaterialModule() });
        if(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_LEGACY_SWING")=="1")
        {
            if(!string.IsNullOrEmpty(cfg.swingPath)) modules.Add(new M4_GentleSwingModule());
        }
        else modules.Add(new M4_ActorSwingModule(cfg.physicsPath??ExtractSwing(cfg)));
        }
        modules.Add(new M5_StageLightsModule());
        if(cfg.canvasSize!=null && cfg.canvasSize.Length>0)modules.Add(new M8_StageMonitorModule());
        if(!string.IsNullOrEmpty(cfg.crowdPath))modules.Add(new M7_CrowdAndBeamsModule());
        return modules.ToArray();
    }
    static GenericSceneMovie sceneMovie;
    public static GameObject Build(LiveContext ctx)
    {
        var cfg=LiveSongConfig.Current;
        if(!string.IsNullOrEmpty(cfg.stageStream))
        {
            input=new BinaryReader(File.OpenRead(cfg.stageStream));

        }
        else
        {
        var tool=Path.GetFullPath(Path.Combine(Application.dataPath,"../../tools/generic_stage.py"));
        var start=new ProcessStartInfo("D:/uma/audit/tools/python312/python.exe","-B -X utf8 D:/uma/unity-live/tools/live_python6.py \""+tool+"\" \""+LiveSongConfig.FileName+"\"")
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,RedirectStandardError=true};
        var temp=Directory.CreateDirectory(Path.Combine(cfg.outputPath,"tmp")).FullName;
        start.EnvironmentVariables["TEMP"]=start.EnvironmentVariables["TMP"]=start.EnvironmentVariables["XDG_CACHE_HOME"]=temp;
        reader=new Process {StartInfo=start};
        reader.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)Debug.Log("[Stage source] "+e.Data);};
        reader.Start(); reader.BeginErrorReadLine();
        input=new BinaryReader(reader.StandardOutput.BaseStream);
        output=new BinaryWriter(reader.StandardInput.BaseStream);
        }
        var doc=JsonUtility.FromJson<Document>(System.Text.Encoding.UTF8.GetString(Bytes(input.ReadInt32())));
        if(doc.venue!=cfg.venue||doc.timeline!=cfg.timeline)throw new InvalidDataException("场景配置不一致");
        foreach(var image in doc.textures)Load(image);
        foreach(var mesh in doc.meshes)Load(mesh);
        ReadLasers(doc);
        ReadEnvironment(doc);
        var root=Own(new GameObject("M5_StageRoot"));
        foreach(var n in doc.nodes)
        {
            var t=new GameObject(n.name).transform;
            t.SetParent(string.IsNullOrEmpty(n.parent)?root.transform:nodes[n.parent],false);
            t.localPosition=V3(n.pos);t.localRotation=new Quaternion(n.rot[0],n.rot[1],n.rot[2],n.rot[3]);
            t.localScale=V3(n.scale);t.gameObject.SetActive(n.active);nodes.Add(n.id,t);
        }
        Hull=doc.hull;
        if(doc.hasSH)
        {
            if(Hull!=null && Hull.HasVolume)Hull.Validate();
            else if(reader==null)offlineProbes=new Task004ActorProbeSource(ctx);
            else throw new InvalidDataException("Stage export missing venue cells");
        }
        if(reader!=null)
        {
            output.Dispose();output=null;
            if(!reader.WaitForExit(30000) || reader.ExitCode!=0)throw new InvalidDataException("Incomplete venue source stream");
            reader.WaitForExit();reader.Dispose();reader=null;
        }
        input.Dispose();input=null;
        actorProbe=ctx.Rig!=null && doc.hasSH ? ctx.Rig.Nodes.Single(x=>x && x.name=="Head") : null;
        Debug.Log($"[VenueSH] actor={actorProbe!=null} embeddedCells={Hull?.cells?.Length/4}");
        GenericPlanarReflection.ClearStage();
        var catalog=doc.materials.ToDictionary(m=>m.id);
        dynamicSurface=id=>SurfaceFor(catalog[id],false);
        if(!string.IsNullOrEmpty(doc.panorama))BindSky(ctx.MainCamera,SurfaceFor(catalog[doc.panorama],false));
        using(var log=new StreamWriter(Path.Combine(cfg.outputPath,"instances.tsv")))
        {
            log.WriteLine("go\trenderer\tmesh\tslots\tactive\tlightmap\tshader\tvertices\tinstance");
            foreach(var d in doc.renderers)
            {
                var go=nodes[d.go].gameObject;var mesh=meshes[d.mesh];
                Renderer r;
                if(d.bones.Length>0)
                {
                    var sk=go.AddComponent<SkinnedMeshRenderer>();
                    sk.sharedMesh=mesh;sk.bones=d.bones.Select(Find).ToArray();sk.rootBone=Find(d.root);
                    // Offline Camera.Render may sample several poses in one Unity frame.
                    // Refresh venue skinning alongside rigid props on every camera render.
                    sk.updateWhenOffscreen=true;
                    sk.forceMatrixRecalculationPerRender=true;
                    r=sk;
                }
                else
                {
                    go.AddComponent<MeshFilter>().sharedMesh=mesh;
                    r=go.AddComponent<MeshRenderer>();
                }
                bool baked=!string.IsNullOrEmpty(d.lm);
                r.sharedMaterials=d.slots.Select(id=>SurfaceFor(catalog[id],baked)).ToArray();
                bool plant=false;
                for(int slot=0;slot<d.slots.Length;slot++)
                {
                    var surface=catalog[d.slots[slot]];
                    if((surface.shader=="Environment/Vegetation" || surface.shader=="Environment/Emission") && !string.IsNullOrEmpty(surface.shaderReference))
                    {
                        RegisterPlant(r,SurfaceFor(surface,baked),slot,surface,baked);
                        if(surface.shader=="Environment/Vegetation")plant=true;
                    }
                    if(Special(surface.shader))
                    {
                        RegisterSpecial(r,SurfaceFor(surface,baked),slot,surface,d);
                        if(surface.shader!="Campus/Cloud")plant=true;
                    }
                    if(baked && surface.shader=="Environment/CanvasEmission" && surface.keywords.Contains("_ALPHATEST_ON"))
                        GenericPlanarReflection.RegisterCanvas(r,SurfaceFor(surface,true),slot,d.sourceLayerBit,surface.queue);
                    if(surface.shader=="Environment/Default" && surface.keywords.Contains("_SURFACE_TYPE_TRANSPARENT") &&
                       surface.keywords.Contains("_ALPHAPREMULTIPLY_ON"))
                        GenericTransparentDraw.Register(r,SurfaceFor(surface,baked),slot);
                }
                r.enabled=d.enabled;r.renderingLayerMask=d.layers;
                GenericDeferredFeature.SetLayers(r);
                r.shadowCastingMode=(ShadowCastingMode)d.cast;
                r.lightProbeUsage=plant && !baked && doc.hasSH?LightProbeUsage.CustomProvided:LightProbeUsage.Off;
                if(baked)GenericDeferredFeature.SetLightmap(r,Texture(d.lm),V4(d.st));
                else if(doc.hasSH)samples.Add(new SamplePoint{renderer=r,anchor=Find(d.anchor),center=mesh.bounds.center});
                log.WriteLine($"{d.go}\t{d.id}\t{d.mesh}\t{string.Join(",",d.slots)}\t{r.enabled&&go.activeInHierarchy}\t{d.lm}\t{r.sharedMaterial.shader.name}\t{mesh.vertexCount}\t{r.GetInstanceID()}");
            }
        }
        if(leaves.Count!=0)GenericDeferredFeature.DrawProceduralGeometry+=DrawPlants;
        Canvas=doc.canvas;
        particles=doc.particles??Array.Empty<GenericEmitter>();
        foreach(var emitter in particles)emitter.Create(SurfaceFor(catalog[emitter.material],false));
        venueFx=doc.venueFx;
        venueFx?.Bind(root.transform,Find,Texture,key=>meshes[key],key=>SurfaceFor(catalog[key],false),ctx.ActorRenderers,ctx.CastNodes);
        if(Canvas!=null && Canvas.bandsOnly)
        {
            bandsCanvas=Canvas;Canvas=null;
            bandsCanvas.Initialize();
            Debug.Log($"[MonitorBands] spriteOnly={bandsCanvas.spriteBands.Length} size={bandsCanvas.width}x{bandsCanvas.height}");
        }
        if(doc.billboardLeaves!=null)
            foreach(var leaf in doc.billboardLeaves)BindLeaf(leaf,catalog[leaf.material]);
        if(specialDraws.Count!=0)GenericDeferredFeature.DrawProceduralGeometry+=DrawSpecials;
        if(Environment.GetEnvironmentVariable("GENERIC_GRIP_QA")=="1" && venueFx?.sticks?.Length>0)
        {
            gripDir=Path.Combine(cfg.outputPath,"grip");
            Directory.CreateDirectory(gripDir);
            gripCamera=ctx.MainCamera;
            gripSkins=root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(sk=>sk.bones.Any(b=>b && venueFx.sticks.Any(s=>s.target && s.target.transform.IsChildOf(b)))).ToArray();
            RenderPipelineManager.endCameraRendering+=CaptureGrips;
        }
        sceneMovie=GenericSceneMovie.Open();
        Flares=doc.flares;
        tracks=doc.tracks;
        overlays=doc.cameraOverlays;
        if(overlays!=null)foreach(var o in overlays)Debug.Log($"[CameraOverlay] bind {o.source} to {o.go} offset={o.offset:R} magnification={o.magnification:R}");
        foreach(var group in tracks.Where(t=>t.attr==4).GroupBy(t=>t.hasEulerOrder?t.eulerOrder:-1))
            Debug.Log($"[StageEuler] order={group.Key} count={group.Count()} legacy={group.Key==-1}");
        sceneSources.Clear();
        foreach(var binding in doc.sceneTargets??Array.Empty<SceneTarget>())
            sceneSources.Add(binding.owner,binding.source);
        GenericDeferredFeature.Bind(Cube(doc.sky),doc.probes.Select(MakeProbe).ToArray());
        GenericActorShadowFeature.Actors=ctx.ActorRenderers;GenericActorShadowFeature.Microphone=ctx.MicRenderer;
        GenericDeferredFeature.Actors(ctx.ActorRenderers,ctx.MicRenderer);
        GenericDeferredFeature.ActorShadow(ctx.MainShadowLight);
        GenericTemporalAA.RegisterStage(root.GetComponentsInChildren<Renderer>(true));
        GenericTemporalAA.ClearStatistics();
        Debug.Log($"[GenericStage] nodes={nodes.Count} renderers={doc.renderers.Length} meshes={meshes.Count} textures={images.Count} tracks={tracks.Length} SH={samples.Count}");
        return root;
    }
    // Opt-in geometry observations after rendering. Never feed baked vertices back into the scene.
    static string gripDir;
    static Camera gripCamera;
    static SkinnedMeshRenderer[] gripSkins;
    static int gripFrame=-1;
    static void CaptureGrips(ScriptableRenderContext context,Camera camera)
    {
        if(camera!=gripCamera || gripFrame<0 || GenericDeferredFeature.MonitorCapture)return;
        using var writer=new BinaryWriter(File.Create(Path.Combine(gripDir,$"{gripFrame:D5}.bin")));
        writer.Write(venueFx.sticks.Length);
        foreach(var stick in venueFx.sticks)
        {
            var p=stick.target.transform.position;
            writer.Write(stick.go);writer.Write(p.x);writer.Write(p.y);writer.Write(p.z);
        }
        var mesh=new Mesh();
        try
        {
            writer.Write(gripSkins.Length);
            foreach(var sk in gripSkins)
            {
                sk.BakeMesh(mesh,false);
                var matrix=sk.transform.localToWorldMatrix;
                writer.Write(sk.GetInstanceID());writer.Write(mesh.vertexCount);
                foreach(var v in mesh.vertices)
                {
                    var p=matrix.MultiplyPoint3x4(v);
                    writer.Write(p.x);writer.Write(p.y);writer.Write(p.z);
                }
            }
        }
        finally {Object.DestroyImmediate(mesh);}
    }
    public static void Evaluate(LiveContext ctx,int frame,bool dof=true,LiveConsoleEffects preview=null,
        bool sampleTimeline=true,string cameraKey=null)
    {
        double t=LiveSongConfig.Seconds(frame);
        specialTime=(float)t;
        if(skyCamera)skyCamera.clearFlags=CameraClearFlags.SolidColor;
        sceneMovie?.Sample(ctx.MainCamera,t);
        if(gripSkins!=null)gripFrame=frame;
        if(sampleTimeline)foreach(var track in tracks)track.Sample(t);
        if(overlays!=null)foreach(var overlay in overlays)overlay.Apply(ctx.MainCamera,frame);
        if(sampleTimeline)
        {
            if(venueFx!=null)
            {
                bandsCanvas?.Sample(t);
                venueFx.EffectsEnabled=ShowStageFx;venueFx.Sample(t,ctx.MainCamera);
                ctx.ModuleMetrics["emitters"]=venueFx.ActiveSystems;
                ctx.ModuleMetrics["projections"]=venueFx.ActiveProjections;
                ctx.ModuleMetrics["ribbons"]=venueFx.ActiveRibbons;
            }
            int live=0;
            foreach(var emitter in particles)live+=emitter.Sample(t);
            if(Application.isEditor)Debug.Log($"[GenericParticles] t={t:R} systems={venueFx?.particles?.Length??particles.Length} live={venueFx?.LiveParticles??live} active={venueFx?.ActiveSystems} projections={venueFx?.ActiveProjections} ribbons={venueFx?.ActiveRibbons}");
            UpdateSH();
        }
        var next=cameraKey ?? ctx.CurrentShotName;
        if(shot!=next)GenericDeferredFeature.InvalidateHistory();
        shot=next;
        if(preview!=null)
        {
            LiveSongConfig.FlareFrame(frame,shot,ctx.Fps,t);
            GenericLightRig.For(ctx).Preview(preview);
        }
        GenericPostBridge.Evaluate(ctx,frame,t,dof,preview,sampleTimeline);
        var color=GenericPostBridge.Indirect;
        Shader.SetGlobalVector("_VLLightmapColor",color);
        GenericActorShadowFeature.View=ctx.MainCamera;
        int engineSample=LiveSongConfig.EngineSample(frame);
        GenericDeferredFeature.Frame(ctx.MainCamera,frame,color,engineSample,t);
        GenericTemporalAA.PrepareSample(ctx.MainCamera,frame,shot,t,!sampleTimeline,engineSample);
        if(Application.isEditor)Debug.Log($"[GenericStage] f={frame} indirect={color.r:R},{color.g:R},{color.b:R} SHchanged={changed.Count} shot={shot}");
    }
    public static void Cleanup()
    {
        // Batch rendering may exit before the next player loop can deliver HDR readbacks.
        if(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_LAYER_QA")))
            AsyncGPUReadback.WaitAllRequests();
        GenericDeferredFeature.DrawProceduralGeometry-=DrawPlants;
        GenericDeferredFeature.DrawProceduralGeometry-=DrawSpecials;
        billboards.Clear();specialDraws.Clear();
        if(previousMaps!=null){LightmapSettings.lightmaps=previousMaps;previousMaps=null;}
        leaves.Clear();leavesSeen=false;passesReady=false;
        if(skyCamera)skyCamera.clearFlags=previousClear;
        if(skyFeature){skyFeature.Dispose();Object.DestroyImmediate(skyFeature);skyFeature=null;}
        skyCamera=null;skySource=null;skyProgram=null;
        sceneMovie?.Dispose();sceneMovie=null;
        RenderPipelineManager.endCameraRendering-=CaptureGrips;
        gripSkins=null;gripCamera=null;gripFrame=-1;gripDir=null;
        GenericActorShadowFeature.Clear();if(shadows){shadows.Dispose();Object.DestroyImmediate(shadows);shadows=null;}
        bandsCanvas?.Dispose(); bandsCanvas=null;
        venueFx?.Dispose(); venueFx=null;
        if(offlineProbes!=null){input?.Dispose();input=null;offlineProbes=null;}
        if(reader!=null)
        {
            try {output?.Dispose();input?.Dispose();if(!reader.WaitForExit(5000))Debug.LogError("场景读取进程未正常退出");}
            finally {reader.Dispose();reader=null;output=null;input=null;}
        }
        if(deferred)
        {
            Debug.Log($"[GenericStage] rendered={GenericDeferredFeature.RenderedFrames} continuous={GenericDeferredFeature.ContinuousFrames} atlas={GenericDeferredFeature.AtlasTiles} AO={GenericDeferredFeature.HasScreenAO}");
            GenericDeferredFeature.Unbind();deferred.Dispose();Object.DestroyImmediate(deferred);deferred=null;
        }
        GenericPostBridge.Cleanup();
        GenericTransparentDraw.Clear();particles=null;
        foreach(var obj in owned)if(obj)Object.DestroyImmediate(obj);
        environmentShaders.Clear();
        foreach(var digest in environmentBundles.Keys)ReleaseBundle(digest);
        environmentBundles.Clear();
        lasers.Clear();
        foreach(var digest in laserDigests)ReleaseBundle(digest);
        laserDigests.Clear();
        actorProbe=null;Hull=null;dynamicSurface=null;owned.Clear();nodes.Clear();meshes.Clear();materials.Clear();images.Clear();samples.Clear();changed.Clear();
        Flares=null;
        Canvas=null;tracks=null;overlays=null;shot=null;LiveSongConfig.Reset();
        sceneSources.Clear();
    }
}

// Independent background transport. No worker runs without the paired signed plan.
sealed class GenericSceneMovie : IDisposable
{
    [Serializable] sealed class Plan
    {
        public string schema,timeline,venue,atlasSHA,cameraSHA,decoderSHA;
        public int fps,frames,width,height,maxConcurrent;
        public float sensor;
        public View[] views;
        public Source[] sources;
    }
    [Serializable] sealed class Source { public string path,sha256; public Video video; }
    [Serializable] sealed class Video { public int width,height,total_frames,framerate_n,framerate_d; }
    [Serializable] sealed class View
    {
        public int first,stop,source,width,height,layer,order,sort;
        public string canvas,path,controller,rawImage;
        public float plane,match;
        public float[] anchor,position,pivot,size,reference,color,uv,weights;
        public int[] samples;
    }
    static void Require(bool ok,string label)
    {
        if(!ok)throw new InvalidDataException("CRI "+label);
    }
    static string Sha(string filename)
    {
        using(var reader=File.OpenRead(filename))
        using(var sha=System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(reader)).Replace("-","").ToLowerInvariant();
    }
    sealed class Surface : IDisposable
    {
        public GameObject root,child;
        public UnityEngine.Canvas canvas;
        public UnityEngine.UI.RawImage picture;
        public Material material;
        public Texture2D image;
        public byte[] rgb;
        public int sample=-1;
        public void Setup(View row,Camera camera,Surface share)
        {
            if(share!=null){root=share.root;canvas=share.canvas;}
            else
            {
            root=new GameObject("Live CRI "+row.path,typeof(RectTransform),typeof(UnityEngine.Canvas));
            root.hideFlags=HideFlags.HideAndDontSave;
            root.layer=row.layer;
            canvas=root.GetComponent<UnityEngine.Canvas>();
            canvas.renderMode=RenderMode.ScreenSpaceCamera;
            canvas.worldCamera=camera;
            canvas.planeDistance=row.plane;
            canvas.sortingOrder=row.sort;
            }
            child=new GameObject(row.rawImage,typeof(RectTransform),typeof(CanvasRenderer),typeof(UnityEngine.UI.RawImage));
            child.layer=row.layer;
            var rect=child.GetComponent<RectTransform>();
            rect.SetParent(root.transform,false);
            rect.anchorMin=rect.anchorMax=new Vector2(row.anchor[0],row.anchor[1]);
            rect.pivot=new Vector2(row.pivot[0],row.pivot[1]);
            rect.sizeDelta=new Vector2(row.size[0],row.size[1]);
            rect.anchoredPosition=new Vector2(row.position[0],row.position[1]);
            image=new Texture2D(row.width,row.height,TextureFormat.RGB24,false,false);
            image.wrapMode=TextureWrapMode.Clamp;
            image.filterMode=FilterMode.Bilinear;
            rgb=new byte[checked(row.width*row.height*3)];
            picture=child.GetComponent<UnityEngine.UI.RawImage>();
            picture.raycastTarget=false;
            picture.texture=image;
            picture.uvRect=new Rect(row.uv[0],1-row.uv[1],row.uv[2],-row.uv[3]);
            // CPU output is top-first sRGB, no YUV conversion remains on this surface.
            var shader=Shader.Find("Universal Render Pipeline/Unlit");
            Require(shader!=null && shader.isSupported,"unlit surface unavailable");
            material=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
            material.SetFloat("_Surface",1);material.SetFloat("_ZWrite",1);
            material.SetFloat("_SrcBlend",(int)BlendMode.SrcAlpha);
            material.SetFloat("_DstBlend",(int)BlendMode.OneMinusSrcAlpha);
            material.SetFloat("_Cull",(int)CullMode.Back);
            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.renderQueue=(int)RenderQueue.Transparent;
            material.SetTexture("_BaseMap",image);
            picture.material=material;
        }
        public void Apply(Camera camera,View v,Plan p,int at)
        {
            Require(camera.nearClipPlane<v.plane && camera.farClipPlane>v.plane,"camera clipping");
            Require((camera.cullingMask & (1<<v.layer))!=0,"camera excludes canvas layer");
            Require(camera.sensorSize.y>0 && p.sensor>0 && v.match>=0 && v.match<=1,"projection");
            canvas.worldCamera=camera;
            // CampusLiveCanvasProjection rescales referenceResolution by current/start sensor height.
            var ratio=camera.sensorSize.y/p.sensor;
            var x=p.width/(v.reference[0]*ratio);
            var y=p.height/(v.reference[1]*ratio);
            canvas.scaleFactor=Mathf.Pow(2,Mathf.Lerp(Mathf.Log(x,2),Mathf.Log(y,2),v.match));
            var alpha=v.color[3]*v.weights[at];
            Require(alpha>=0 && alpha<=1,"invalid canvas blend");
            material.SetColor("_BaseColor",new Color(v.color[0],v.color[1],v.color[2],alpha));
            picture.SetMaterialDirty();
        }
        public void Dispose()
        {
            if(child)Object.DestroyImmediate(child);
            if(root && root.transform.childCount==0)Object.DestroyImmediate(root);
            if(material)Object.DestroyImmediate(material);
            if(image)Object.DestroyImmediate(image);
            rgb=null;
        }
    }
    Plan plan;
    Surface[] active;
    Process worker;
    BinaryReader reader;
    BinaryWriter writer;
    StreamWriter audit;
    internal static GenericSceneMovie Open()
    {
        var path=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_CRI_PLAN");
        var digest=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_CRI_SHA");
        if(string.IsNullOrEmpty(path)&&string.IsNullOrEmpty(digest))return null;
        var movie=new GenericSceneMovie();
        try {movie.Start(path,digest);return movie;}
        catch {movie.Dispose();throw;}
    }
    void Start(string path,string signature)
    {
        var config=LiveSongConfig.Current;
        Require(!string.IsNullOrEmpty(path)&&!string.IsNullOrEmpty(signature)&&signature.Length==64,"plan and signature");
        path=Path.GetFullPath(path);
        var folder=Path.GetDirectoryName(path);
        var python=Path.Combine(folder,"cri_stream.py");
        Require(path.StartsWith(@"D:\",StringComparison.OrdinalIgnoreCase)&&!path.Contains("\"")&&Sha(path)==signature,"plan digest");
        plan=JsonUtility.FromJson<Plan>(File.ReadAllText(path));
        Require(plan!=null&&plan.schema=="locked-cri/1"&&plan.timeline==config.timeline&&plan.venue==config.venue&&
            plan.fps==config.fps&&plan.width==config.width&&plan.height==config.height&&plan.frames>0&&
            plan.frames<=config.totalFrames&&plan.atlasSHA==Sha(config.atlasPath)&&plan.cameraSHA==Sha(config.directorPath)&&
            Sha(python)==plan.decoderSHA,"configuration drift");
        Require(plan.sources.Length>0 && plan.sources.Length<=64 && plan.maxConcurrent>=1&&plan.maxConcurrent<=8,"source count");
        foreach(var src in plan.sources)
            Require(src.video.total_frames>0&&src.video.framerate_n>0&&src.video.framerate_d>0&&Sha(src.path)==src.sha256,"source payload");
        foreach(var v in plan.views)
        {
            var meta=plan.sources[v.source].video;
            Require(v.first>=0&&v.stop<=plan.frames&&v.samples.Length==v.stop-v.first&&v.samples.Length==v.weights.Length&&
                meta.width==v.width&&meta.height==v.height&&v.width>0&&v.height>0&&v.width<=4096&&v.height<=2160&&
                v.samples.All(x=>x>=0&&x<meta.total_frames)&&v.layer>=0&&v.layer<32,"view metadata");
        }
        active=new Surface[plan.views.Length];
        var args="-B -X utf8 \""+python+"\" \""+path+"\" "+signature;
        var start=new ProcessStartInfo("D:/uma/audit/tools/python312/python.exe",args)
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,
             RedirectStandardError=true,WorkingDirectory=folder};
        var temp=Directory.CreateDirectory(Path.Combine(config.outputPath,"tmp","cri")).FullName;
        foreach(string key in new[]{"TMP","TEMP","USERPROFILE","HOME","XDG_CACHE_HOME","APPDATA","LOCALAPPDATA"})
            start.EnvironmentVariables[key]=temp;
        worker=new Process{StartInfo=start};
        worker.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)Debug.Log("[CRI source] "+e.Data);};
        Require(worker.Start(),"worker start");worker.BeginErrorReadLine();
        reader=new BinaryReader(worker.StandardOutput.BaseStream);
        writer=new BinaryWriter(worker.StandardInput.BaseStream);
        Require(reader.ReadInt32()==0x31495243&&BitConverter.ToString(reader.ReadBytes(32)).Replace("-","").ToLowerInvariant()==signature,"worker identity");
        audit=new StreamWriter(new FileStream(Path.Combine(config.outputPath,"cri-samples.tsv"),FileMode.CreateNew,FileAccess.Write,FileShare.Read));
        audit.WriteLine("frame\tview\tmedia\tsample\tweight\tlayer\tmask\tplane\tscale\twidth\theight");
        Debug.Log("[CRI] plan="+signature+" sources="+plan.sources.Length+" fps="+plan.fps);
    }
    internal void Sample(Camera camera,double seconds)
    {
        var frame=checked((int)Math.Round(seconds*plan.fps));
        Require(frame>=0 && frame<plan.frames && seconds==frame/(double)plan.fps,"unscheduled clock");
        int count=0;
        for(int i=0;i<active.Length;i++)
        {
            var v=plan.views[i];
            if(frame<v.first||frame>=v.stop){active[i]?.Dispose();active[i]=null;}
            else count++;
        }
        Require(count<=plan.maxConcurrent,"concurrency bound");
        if(count==0)return;
        for(int i=0;i<active.Length;i++)
        {
            var v=plan.views[i];
            if(frame<v.first||frame>=v.stop)continue;
            if(active[i]==null)
            {
                active[i]=new Surface();
                Surface share=null;
                for(int j=0;j<active.Length;j++)
                    if(j!=i && active[j]!=null && plan.views[j].canvas==v.canvas)share=active[j];
                active[i].Setup(v,camera,share);
            }
            var surface=active[i];
            int at=frame-v.first,index=v.samples[at];
            if(surface.sample!=index)
            {
                writer.Write(frame);writer.Write(i);writer.Write(index);writer.Flush();
                Require(reader.ReadInt32()==frame && reader.ReadInt32()==i && reader.ReadInt32()==index &&
                    reader.ReadInt32()==surface.rgb.Length,"decoder response");
                for(int pos=0;pos<surface.rgb.Length;)
                {
                    int n=reader.Read(surface.rgb,pos,surface.rgb.Length-pos);
                    if(n==0)throw new EndOfStreamException("CRI frame");
                    pos+=n;
                }
                surface.image.LoadRawTextureData(surface.rgb);
                surface.image.Apply(false,false);
                surface.sample=index;
            }
            if(count>1)surface.child.transform.SetAsLastSibling();
            surface.Apply(camera,v,plan,at);
            audit.WriteLine(FormattableString.Invariant($"{frame}\t{i}\t{v.source}\t{index}\t{v.weights[at]:R}\t{v.layer}\t{camera.cullingMask:x8}\t{v.plane:R}\t{surface.canvas.scaleFactor:R}\t{v.width}\t{v.height}"));
        }
        UnityEngine.Canvas.ForceUpdateCanvases();
        audit.Flush();
    }
    public void Dispose()
    {
        if(active!=null)foreach(var item in active)item?.Dispose();
        audit?.Dispose();
        if(worker==null)return;
        try
        {
            writer?.Dispose();reader?.Dispose();
            if(!worker.WaitForExit(5000)){worker.Kill();worker.WaitForExit();throw new IOException("CRI worker timeout");}
            Require(worker.ExitCode==0,"worker exit");
        }
        finally {worker.Dispose();worker=null;}
    }
}

#pragma warning restore 0649
