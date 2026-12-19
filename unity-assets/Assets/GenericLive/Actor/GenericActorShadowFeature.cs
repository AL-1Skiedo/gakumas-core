using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Actor-only D16 with a separate stage-light projection. Both maps use the
// current skinned positions, independent of the expanded culling bounds.
public sealed class GenericActorShadowFeature : ScriptableRendererFeature
{
    public static Camera View;
    public static Renderer[] Actors;
    public static Renderer Microphone;
    public static Vector3 Matcap, Scenic;
    public static Light ScenicLight;
#if !UNITY_EDITOR
    [System.Serializable] sealed class PlayerSpotSources
    {
        public CampusSource[] campus;
    }
    [System.Serializable] sealed class CampusSource { public string lamp; public CampusCue[] clips; }
    [System.Serializable] sealed class CampusCue { public int useShadow; }
#endif
    [System.Serializable] sealed class SpotSources { public SpotSource[] spotShadowSources; }
    [System.Serializable] sealed class SpotSource
    {
        public string id;
        public int layers,resolution,mode,quality;
        public float near,strength,bias,normal;
        [System.NonSerialized] public RenderTexture map;
        [System.NonSerialized] public Matrix4x4 receiver;
        [System.NonSerialized] public bool rendered;
    }
    static readonly Dictionary<Light,SpotSource> spots=new Dictionary<Light,SpotSource>();
    public static void ClearSpots()
    {
#if !UNITY_EDITOR
        foreach(var spot in spots.Values)if(spot.map)StudioResources.Free("Shadow.Spot");
#endif
        foreach(var s in spots.Values)CoreUtils.Destroy(s.map);
        spots.Clear();
    }
    public static void BindSpots(string program,string[] ids,Light[] lamps)
    {
        ClearSpots();
#if !UNITY_EDITOR
        var sourceData=JsonUtility.FromJson<PlayerSpotSources>(program);
#endif
        var sources=JsonUtility.FromJson<SpotSources>(program).spotShadowSources;
        if(sources==null)return;
        foreach(var s in sources)
        {
            int i=System.Array.IndexOf(ids,s.id);
            if(i>=0 && lamps[i].type==LightType.Spot && (s.layers&4)!=0 && s.resolution>0)
                spots.Add(lamps[i],s);
        }
#if !UNITY_EDITOR
        // Strength and intensity are blended independently of the selected enable bit.
        // Include every potentially enabled cue, even when its lamp starts disabled.
        var requested=new HashSet<string>();
        if(sourceData.campus!=null)foreach(var group in sourceData.campus)
            if(group?.clips!=null)foreach(var cue in group.clips)
                if(cue!=null && cue.useShadow!=0){requested.Add(group.lamp);break;}
        int reserved=0;
        foreach(var spot in spots.Values)if(requested.Contains(spot.id))
        {
            ShadowPass.ReserveSpot(spot);
            ++reserved;
        }
        // Create() alone does not issue a D3D depth write. Touch each approved map once
        // while binding the show, outside all measured camera and caster passes.
        if(reserved>0)
        {
            var previous=RenderTexture.active;
            var previousColor=Graphics.activeColorBuffer;
            var previousDepth=Graphics.activeDepthBuffer;
            var warmup=CommandBufferPool.Get("Studio spot depth warmup");
            int touched=0;
            try
            {
                foreach(var spot in spots.Values)
                {
                    if(!spot.map)continue;
                    warmup.SetRenderTarget(spot.map);
                    warmup.ClearRenderTarget(true,false,Color.clear);
                    ++touched;
                }
                Graphics.ExecuteCommandBuffer(warmup);
            }
            finally
            {
                CommandBufferPool.Release(warmup);
                if(previous)Graphics.SetRenderTarget(previousColor,previousDepth);
                else RenderTexture.active=null;
            }
            Debug.Log($"[ShadowWarmup] submitted={touched} restored={RenderTexture.active==previous}");
        }
        Debug.Log($"[ShadowReserve] candidates={spots.Count} created={reserved}");
#endif
    }
    // CampusLightMixerBehaviour.ApplyLightInfo 0x2A6EEC0 writes None or Soft,
    // then the weighted shadowStrength. This only affects actor-to-stage spot projections.
    public static void SetCampusSpot(Light lamp,bool enabled,float strength)
    {
        if(!spots.TryGetValue(lamp,out var s))return;
        s.mode=enabled?2:0;
        s.strength=strength;
        s.rendered=false;
    }
    public static void SetSpotReceiver(MaterialPropertyBlock block,Light lamp)
    {
        if(!spots.TryGetValue(lamp,out var s) || !s.rendered){block.SetVector("_LocalShadowParams",Vector4.zero);return;}
        block.SetTexture("_LocalShadowMap",s.map);
        block.SetMatrix("_LocalShadowVP",s.receiver);
        block.SetVector("_LocalShadowParams",new Vector4(s.strength,s.mode==2?1f/s.resolution:0,0,0));
    }
    public static Vector2 Angles;
    static Camera preparedCamera;
    static ScriptableCullingParameters preparedParameters;
    // Snapshot the camera before temporal sampling shifts its projection. The
    // feed owns a different camera and obtains its own culling parameters.
    internal static void PrepareShadowView(Camera view)
    {
        preparedCamera=view && view==View && view.TryGetCullingParameters(false,out preparedParameters) ? view : null;
    }
    internal static void FinishShadowView() { preparedCamera=null; }
    public static int DirectionalType;
    public static float Strength, Offset, FaceParts;
    ShadowPass pass;
    public override void Create() { pass = new ShadowPass(); }
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
    {
        if(GenericDeferredFeature.IsView(data.cameraData.camera,View) && Actors!=null) renderer.EnqueuePass(pass);
    }
    protected override void Dispose(bool disposing) { pass?.Release(); }
    public static void Clear()
    {
        ClearSpots();ScenicLight=null; FinishShadowView(); View=null; Actors=null; Microphone=null; Scenic=Vector3.zero;
        Shader.DisableKeyword("_ACTOR_SHADOWS");
    }
    sealed class ShadowPass : ScriptableRenderPass
    {
        const int Size=4096;
        // globalgamemanagers.assets DrawActorShadowPass 14382 and 14405.
        // Resolution is selected by the active quality level (GPA shadow offsets).
        const float ActorDepthBias=2f,ActorNormalBias=0.5f,ActorFar=2f,ActorFade=0.7f;
        static readonly bool trace=System.Environment.GetEnvironmentVariable("GAKUMAS_LIGHT_EVIDENCE")=="1";

#if !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("StudioShadowFit")]
        static extern int ShadowTransform(System.IntPtr points,int count,ref Matrix4x4 matrix);
        [System.Runtime.InteropServices.DllImport("StudioShadowFit")]
        static extern int ShadowFit(System.IntPtr points,int count,ref Matrix4x4 basis,
            out Vector3 lightCenter,out Vector3 lightExtents,out Vector3 worldCenter,out Vector3 worldExtents);

        [System.Runtime.InteropServices.DllImport("StudioShadowFit")]
        static extern int ShadowFitWide(System.IntPtr points,int count,ref Matrix4x4 basis,
            out Vector3 lightCenter,out Vector3 lightExtents,out Vector3 worldCenter,out Vector3 worldExtents);

        // Local and world positions share a reusable, blittable array. Pin only for synchronous calls.
        sealed class PointSet
        {
            Vector3[] data=new Vector3[1024];
            public int Count {get;private set;}
            public Vector3 this[int i]=>data[i];
            public readonly HashSet<Renderer> checkedMeshes=new HashSet<Renderer>();
            public readonly HashSet<Renderer> fallbackMeshes=new HashSet<Renderer>();
            bool transformUnavailable,fitUnavailable;
            public void Clear(){Count=0;}
            void Ensure(int n){if(n>data.Length)System.Array.Resize(ref data,Mathf.NextPowerOfTwo(n));}
            public void Add(Vector3 v){Ensure(Count+1);data[Count++]=v;}
            public void Transform(List<Vector3> source,Matrix4x4 matrix,Renderer renderer)
            {
                int n=source.Count;
                if(n==0)return;
                Ensure(Count+n);
                bool useNative=!transformUnavailable && !fallbackMeshes.Contains(renderer);
                if(useNative)
                {
                    source.CopyTo(data,Count);
                    var pin=System.Runtime.InteropServices.GCHandle.Alloc(data,System.Runtime.InteropServices.GCHandleType.Pinned);
                    try
                    {
                        useNative=ShadowTransform(System.IntPtr.Add(pin.AddrOfPinnedObject(),Count*12),n,ref matrix)==1;
                    }
                    catch(System.Exception e)
                    {
                        transformUnavailable=true;useNative=false;
                        Debug.LogWarning("[ShadowTransform] "+e.Message);
                    }
                    finally{pin.Free();}
                    if(useNative && checkedMeshes.Add(renderer))
                    {
                        for(int i=0;i<n;++i)
                        {
                            var expected=matrix.MultiplyPoint3x4(source[i]);
                            var actual=data[Count+i];
                            if(SameBits(actual,expected))continue;
                            Debug.Log($"[ShadowTransform] mesh={renderer.name} vertices={n} vertex={i} actual={actual:R} expected={expected:R} fallback=renderer");
                            useNative=false;
                            break;
                        }
                    }
                    if(!useNative)fallbackMeshes.Add(renderer);
                }
                if(!useNative)for(int i=0;i<n;++i)data[Count+i]=matrix.MultiplyPoint3x4(source[i]);
                Count+=n;
            }
            public Bounds light,world;
            public bool Fit(Matrix4x4 basis,bool wide=false)
            {
                if(fitUnavailable || Count<1)return false;
                var pin=System.Runtime.InteropServices.GCHandle.Alloc(data,System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    Vector3 lc,le,wc,we;
                    int ok=wide ? ShadowFitWide(pin.AddrOfPinnedObject(),Count,ref basis,out lc,out le,out wc,out we)
                                : ShadowFit(pin.AddrOfPinnedObject(),Count,ref basis,out lc,out le,out wc,out we);
                    if(ok!=1)
                    {fitUnavailable=true;return false;}
                    light.center=lc;light.extents=le;world.center=wc;world.extents=we;
                    return true;
                }
                catch(System.Exception e){fitUnavailable=true;Debug.LogWarning("[ShadowFit] "+e.Message);return false;}
                finally{pin.Free();}
            }
        }
        readonly PointSet points=new PointSet();
#endif
#if !UNITY_EDITOR
        // Match Bounds.Encapsulate one vertex at a time, including its intermediate
        // rounded center and extents. A min/max reduction alone would round differently.
        enum PathMode { Check, Native, Scalar, Reference }
        PathMode lightMode,worldMode;
        static bool SameBits(Vector3 a,Vector3 b)
        {
            return System.BitConverter.SingleToInt32Bits(a.x)==System.BitConverter.SingleToInt32Bits(b.x)
                && System.BitConverter.SingleToInt32Bits(a.y)==System.BitConverter.SingleToInt32Bits(b.y)
                && System.BitConverter.SingleToInt32Bits(a.z)==System.BitConverter.SingleToInt32Bits(b.z);
        }
        static bool Identical(Bounds a,Bounds b)=>SameBits(a.center,b.center) && SameBits(a.extents,b.extents);

        // Match the center and extents rounding at each Encapsulate step. Use
        // only after independently checking the complete real input against Unity.
        Bounds ScalarFit(Bounds seed,Matrix4x4 basis,bool project)
        {
            var c=seed.center;
            var e=seed.extents;
            for(int i=project?0:1;i<points.Count;++i)
            {
                var v=points[i];
                if(project)v=basis.MultiplyPoint3x4(v);
                float x0=c.x-e.x, x1=c.x+e.x;
                float y0=c.y-e.y, y1=c.y+e.y;
                float z0=c.z-e.z, z1=c.z+e.z;
                x0=x0<v.x?x0:v.x; x1=x1>v.x?x1:v.x;
                y0=y0<v.y?y0:v.y; y1=y1>v.y?y1:v.y;
                z0=z0<v.z?z0:v.z; z1=z1>v.z?z1:v.z;
                e.x=(x1-x0)*.5f; e.y=(y1-y0)*.5f; e.z=(z1-z0)*.5f;
                c.x=x0+e.x; c.y=y0+e.y; c.z=z0+e.z;
            }
            seed.center=c;seed.extents=e;
            return seed;
        }
        bool fitReady,wideProjection;
        Bounds FitPoints(Bounds seed,Matrix4x4 basis,bool project)
        {
            // The two fits share one native call, but their equivalence tests are
            // independent. A transform fallback still supplies exact world points.
            if(project)
            {
                bool needNative=lightMode==PathMode.Check || lightMode==PathMode.Native || worldMode==PathMode.Check || worldMode==PathMode.Native;
                fitReady=needNative && points.Fit(basis,wideProjection);
            }
            var mode=project?lightMode:worldMode;
            var result=project?points.light:points.world;
            if(mode==PathMode.Native && fitReady)return result;
            if(mode==PathMode.Scalar)return ScalarFit(seed,basis,project);
            var reference=seed;
            for(int i=project?0:1;i<points.Count;++i)
            {
                var v=points[i];
                reference.Encapsulate(project?basis.MultiplyPoint3x4(v):v);
            }
            if(mode!=PathMode.Reference)
            {
                bool same=fitReady && Identical(result,reference);
                // A second projection candidate retains double-width intermediate
                // sums and converts at the Vector3 write. Bounds still round at
                // every vertex. Keep the default single-precision path on success.
                if(project && mode==PathMode.Check && fitReady && !same)
                {
                    var narrow=result;
                    fitReady=points.Fit(basis,true);
                    result=points.light;
                    same=fitReady && Identical(result,reference);
                    wideProjection=same;
                    Debug.Log($"[ProjectionCheck] narrow={narrow.center:R} wide={result.center:R} managed={reference.center:R} exactWide={same}");
                }
                if(same)mode=PathMode.Native;
                else
                {
                    mode=Identical(ScalarFit(seed,basis,project),reference)?PathMode.Scalar:PathMode.Reference;
                    Debug.Log($"[ShadowCompare] projected={project} ready={fitReady} nativeCenter={result.center:R} referenceCenter={reference.center:R} nativeExtents={result.extents:R} referenceExtents={reference.extents:R}");
                }
                if(project)lightMode=mode;else worldMode=mode;
                Debug.Log($"[ShadowBounds] projected={project} points={points.Count} bitExact={same} native={same} mode={mode} wide={wideProjection} checkedRenderers={points.checkedMeshes.Count} transformFallbacks={points.fallbackMeshes.Count}");
            }
            return reference;
        }
#endif
        Vector4 ReceiverParameters(Camera camera)
        {
            // VLActorShadowGroup aggregates renderer AABBs. Our culling boxes are
            // deliberately enlarged; use the current skinned vertices before expansion.
            var world=new Bounds(points[0],Vector3.zero);
#if !UNITY_EDITOR
            CpuPassCost.Mark("ShadowWorldBounds",1);
            world=FitPoints(world,default,false);
            CpuPassCost.Mark("ShadowWorldBounds",-1);
#else
            for(int i=1;i<points.Count;i++)world.Encapsulate(points[i]);
#endif
            var m=camera.transform.worldToLocalMatrix;
            float z=m.MultiplyPoint3x4(world.center).z;
            var e=world.extents;
            float radius=Mathf.Abs(m.m20)*e.x+Mathf.Abs(m.m21)*e.y+Mathf.Abs(m.m22)*e.z;
            // ActorShadowPass.UpdateShadowData and SetupActorShadowReceiverConstants.
            float start=Mathf.Max(0,z-radius),end=Mathf.Min(z+radius,start+ActorFar);
            if(end<=start)return Vector4.zero;
            float end2=end*end;
            float edge=Mathf.Lerp(start*start,end2,ActorFade);
            float inverse=1f/(end2-edge);
            if(trace && !GenericDeferredFeature.MonitorCapture)
                Debug.Log($"[ActorShadowRange] start={start:R} end={end:R} scale={inverse:R} bias={-edge*inverse:R}");
            return new Vector4(Strength,Offset,inverse,-edge*inverse);
        }
        readonly List<Material> slots=new List<Material>();
#if !UNITY_EDITOR
        readonly List<Vector3> vertices=new List<Vector3>();
#else
        readonly List<Vector3> vertices=new List<Vector3>(), points=new List<Vector3>();
#endif
        RenderTexture actor,stage;
        Mesh baked;
        public ShadowPass(){renderPassEvent=(RenderPassEvent)((int)RenderPassEvent.BeforeRenderingOpaques-1);}
#if !UNITY_EDITOR
        public void Release()
        {
            points.checkedMeshes.Clear();points.fallbackMeshes.Clear();slots.Clear();
            if(actor)StudioResources.Free("Shadow.Actor");
            if(stage)StudioResources.Free("Shadow.Stage");
            CoreUtils.Destroy(actor);CoreUtils.Destroy(stage);CoreUtils.Destroy(baked);
        }
#else
        public void Release(){CoreUtils.Destroy(actor);CoreUtils.Destroy(stage);CoreUtils.Destroy(baked);}
#endif
#if !UNITY_EDITOR
        public static void ReserveSpot(SpotSource s)
        {
            if(s.map)return;
            s.map=Map(s.resolution,s.resolution);
            if(!s.map.IsCreated())throw new System.InvalidOperationException("Spot shadow allocation failed");
            StudioResources.Rt("Shadow.Spot",s.map);
        }
#endif
        static RenderTexture Map(int w,int h)
        {
            var rt=new RenderTexture(w,h,16,RenderTextureFormat.Shadowmap){wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
            if(!rt.Create())throw new System.InvalidOperationException("Actor D16");
            return rt;
        }
        static bool Visible(Renderer r)=>r && r.enabled && !r.forceRenderingOff && r.gameObject.activeInHierarchy;
        void Collect(Renderer r)
        {
            if(!Visible(r))return;
            Mesh mesh;
            if(r is SkinnedMeshRenderer sk)
            {
                if(!sk.sharedMesh)return;
#if !UNITY_EDITOR
                mesh=TrueLive.All001.GenericTemporalAA.BakeShadowMesh(sk);
                if(!mesh)
                {
                    if(!baked)baked=new Mesh();
                    sk.BakeMesh(baked);mesh=baked;
                }
#else
                if(!baked)baked=new Mesh();
                sk.BakeMesh(baked);mesh=baked;
#endif
            }
            else mesh=r.GetComponent<MeshFilter>()?.sharedMesh;
            if(!mesh)return;
            var m=r.localToWorldMatrix;
            if(!mesh.isReadable)
            {
                var b=r.bounds;
                for(int i=0;i<8;i++)points.Add(b.center+Vector3.Scale(b.extents,new Vector3((i&1)==0?1:-1,(i&2)==0?1:-1,(i&4)==0?1:-1)));
                return;
            }
            mesh.GetVertices(vertices);
#if !UNITY_EDITOR
            points.Transform(vertices,m,r);
#else
            foreach(var v in vertices)points.Add(m.MultiplyPoint3x4(v));
#endif
        }
        void Draw(CommandBuffer cmd,Renderer r,bool ground)
        {
            if(!Visible(r))return;
            r.GetSharedMaterials(slots);
            for(int i=0;i<slots.Count;i++)
            {
                var mat=slots[i]; if(!mat)continue;
                // GPA ShadowCaster D16 actor pass omits the entire facial renderer. Stage keeps opaque face parts.
                if(!mat.GetShaderPassEnabled("SHADOWCASTER") || !mat.GetShaderPassEnabled("ShadowCaster"))continue;
                int type=mat.HasProperty("_ShaderType")?(int)mat.GetFloat("_ShaderType"):-1;
                if(type==4 || type==5 || (!ground && (type==3 || type==6 || type==9)))continue;
                int p=mat.FindPass("ActorDepth");
                if(p>=0)cmd.DrawRenderer(r,mat,i,p);
            }
        }
        // P2594 and P5261 b25a5a54 CB1: two square tiles, ten guard texels,
        // orthographic depth span 2.2*r+2 and texel-snapped light-space centers.
        readonly Vector3[] corners=new Vector3[4];
        const int Tile=Size/2;
        const float ShadowDistance=20f;
        readonly Vector4[] splitSpheres=new Vector4[2];
        // CampusRenderPipelineUltimateAsset: two cascades, conservative
        // enclosing spheres. VLSRPRenderer.SetupCullingParameters passes
        // the iteration count through to the engine unchanged.
        const float StageSplit=0.25f;
        bool ResolveSplits(ScriptableRenderContext context,Camera camera)
        {
            Light lamp=ScenicLight;
            if(!lamp || !lamp.isActiveAndEnabled || lamp.type!=LightType.Directional)return false;
            ScriptableCullingParameters cp;
            if(camera==preparedCamera)cp=preparedParameters;
            else if(!camera.TryGetCullingParameters(false,out cp))return false;
            cp.cullingOptions|=CullingOptions.ShadowCasters|CullingOptions.NeedsLighting;
            cp.shadowDistance=Mathf.Min(ShadowDistance,camera.farClipPlane);
            cp.conservativeEnclosingSphere=true;
            cp.numIterationsEnclosingSphere=64;
            // The stock renderer does not draw this light's map. Only request
            // caster information for the local cull and restore the light.
            var saved=lamp.shadows;
            try
            {
                lamp.shadows=LightShadows.Soft;
                var result=context.Cull(ref cp);
                var lights=result.visibleLights;
                int index=-1;
                for(int i=0;i<lights.Length;i++)if(lights[i].light==lamp){index=i;break;}
                if(index<0 || !result.GetShadowCasterBounds(index,out _))return false;
                for(int i=0;i<splitSpheres.Length;i++)
                {
                    if(!result.ComputeDirectionalShadowMatricesAndCullingPrimitives(index,i,splitSpheres.Length,
                        new Vector3(StageSplit,0,0),Tile,lamp.shadowNearPlane,out _,out _,out var split))return false;
                    var sphere=split.cullingSphere;
                    if(!(sphere.w>0) || float.IsInfinity(sphere.w))return false;
                    splitSpheres[i]=sphere;
                }
                return true;
            }
            finally { lamp.shadows=saved; }
        }
        void ProjectStage(CommandBuffer cmd,Vector3 light,Camera camera,bool nativeSplits)
        {
#if !UNITY_EDITOR
            GpuCost.Begin(cmd,"StageShadow");
#endif
            cmd.SetRenderTarget(stage);cmd.ClearRenderTarget(true,false,Color.clear);
            var d=light.normalized;
            var axis=Vector3.Cross(d,Vector3.up);
            if(axis.sqrMagnitude<=Mathf.Epsilon)axis=Vector3.right;
            axis.Normalize();
            var up=Vector3.Cross(axis,d);
            float near=camera.nearClipPlane,far=Mathf.Min(ShadowDistance,camera.farClipPlane);
            float slope=0;
            if(!nativeSplits)
            {
                camera.CalculateFrustumCorners(new Rect(0,0,1,1),1,Camera.MonoOrStereoscopicEye.Mono,corners);
                foreach(var corner in corners)slope=Mathf.Max(slope,corner.x*corner.x+corner.y*corner.y);
            }
            for(int i=0;i<2;i++)
            {
                float end=i==0?Mathf.Lerp(near,far,StageSplit):far;
                float radius;
                Vector3 center;
                if(nativeSplits)
                {
                    radius=splitSpheres[i].w;
                    center=splitSpheres[i];
                }
                else
                {
                    float distance=Mathf.Min(end,(near+end)*(1+slope)*0.5f);
                    radius=Mathf.Sqrt((distance-end)*(distance-end)+slope*end*end);
                    center=camera.transform.position+camera.transform.forward*distance;
                }
                float extent=2*radius*(Tile+10f)/Tile;
                float span=2.2f*radius+2;
                float tx=(int)(-Vector3.Dot(center,axis)*Tile/extent)/(float)Tile;
                float ty=(int)(-Vector3.Dot(center,up)*Tile/extent)/(float)Tile;
                var vp=Matrix4x4.identity;
                Vector4 Row(Vector3 n,float shift)=>new Vector4(n.x,n.y,n.z,shift);
                vp.SetRow(0,Row(axis*(2/extent),2*tx));
                vp.SetRow(1,Row(up*(-2/extent),-2*ty));
                vp.SetRow(2,Row(d/span,0.5f-(Vector3.Dot(center,d)+1)/span));
                cmd.SetGlobalMatrix("_GenericCasterVP",vp);
                cmd.SetGlobalVector("_LightDirection",d);
                float texel=extent/Tile;
                cmd.SetGlobalVector("_ShadowBias",new Vector4(-texel,-texel*0.1f,0,0));
                cmd.SetViewport(new Rect(i*Tile,0,Tile,Tile));
                foreach(var r in Actors)Draw(cmd,r,true);
                Draw(cmd,Microphone,true);
                var atlas=Matrix4x4.Translate(new Vector3(0.25f+i*0.5f,0.5f,0))*Matrix4x4.Scale(new Vector3(0.25f,-0.5f,1))*vp;
                cmd.SetGlobalMatrix(i==0?"_WorldToStageShadow":"_WorldToStageShadowFar",atlas);
                cmd.SetGlobalVector(i==0?"_StageNearSphere":"_StageFarSphere",Row(center,radius*radius));
                near=end;
            }
            cmd.SetGlobalTexture("_StageShadowmapTexture",stage);
#if !UNITY_EDITOR
        GpuCost.End(cmd,"StageShadow");
#endif
        }
        void ProjectSpots(CommandBuffer cmd)
        {
            foreach(var pair in spots)
            {
                var l=pair.Key;var s=pair.Value;
                if(s.mode<=0 || !(s.strength>0) || !l || !l.isActiveAndEnabled || l.range<=s.near || l.spotAngle<=0)continue;
#if !UNITY_EDITOR
                if(!s.map)ReserveSpot(s);
#else
                if(!s.map)s.map=Map(s.resolution,s.resolution);
#endif
                var p=Matrix4x4.Perspective(l.spotAngle,1,s.near,l.range);
                var view=Matrix4x4.Scale(new Vector3(1,1,-1))*l.transform.worldToLocalMatrix;
                var vp=GL.GetGPUProjectionMatrix(p,true)*view;
                s.receiver=Matrix4x4.Translate(new Vector3(.5f,.5f,0))*Matrix4x4.Scale(new Vector3(.5f,-.5f,1))*vp;
                // URP GetShadowBias: projected cone radius at the end of the range.
                float unit=Mathf.Tan(Mathf.Deg2Rad*l.spotAngle*.5f)*l.range/s.resolution;
                if(s.mode==2)unit*=2.5f;
                cmd.SetRenderTarget(s.map);
                cmd.SetViewport(new Rect(0,0,s.resolution,s.resolution));
                cmd.ClearRenderTarget(true,false,Color.clear);
                cmd.SetGlobalMatrix("_GenericCasterVP",vp);
                cmd.SetGlobalVector("_LightPosition",l.transform.position);
                cmd.SetGlobalVector("_ShadowBias",new Vector4(-unit*s.bias,-unit*s.normal,0,0));
                cmd.EnableShaderKeyword("_CASTING_PUNCTUAL_LIGHT_SHADOW");
                foreach(var r in Actors)Draw(cmd,r,true);
                Draw(cmd,Microphone,true);
                cmd.DisableShaderKeyword("_CASTING_PUNCTUAL_LIGHT_SHADOW");
                s.rendered=true;
                if(trace)Debug.Log($"[StageSpotShadow] id={s.id} position={l.transform.position} forward={l.transform.forward} range={l.range} size={s.resolution}");
            }
        }
        void Project(CommandBuffer cmd,RenderTexture target,Vector3 light)
        {
#if !UNITY_EDITOR
            GpuCost.Begin(cmd,"ActorShadow");
#endif
            var basis=Matrix4x4.Rotate(Quaternion.Inverse(Quaternion.LookRotation(light)));
            var b=new Bounds(basis.MultiplyPoint3x4(points[0]),Vector3.zero);
#if !UNITY_EDITOR
            CpuPassCost.Mark("ShadowLightBounds",1);
            b=FitPoints(b,basis,true);
            CpuPassCost.Mark("ShadowLightBounds",-1);
#else
            foreach(var v in points)b.Encapsulate(basis.MultiplyPoint3x4(v));
#endif
            float texel=Mathf.Max(b.size.x/target.width,b.size.y/target.height);
            // A guard band for the comparison taps and caster bias.
            texel=Mathf.Max(texel,Mathf.Epsilon);
            b.Expand(4*texel);
            var s=b.size;
            var center=b.center;center.z=b.max.z-s.z*0.5f;
            var uv=Matrix4x4.Translate(Vector3.one*0.5f)*Matrix4x4.Scale(new Vector3(1/s.x,1/s.y,1/s.z))*Matrix4x4.Translate(-center)*basis;
            var clip=Matrix4x4.Translate(new Vector3(-1,1,0))*Matrix4x4.Scale(new Vector3(2,-2,1))*uv;
            cmd.SetGlobalMatrix("_GenericCasterVP",clip);
            cmd.SetGlobalVector("_LightDirection",light);
            // GetShadowBias 0x81681c0, orthographic width / resolution times the PCF kernel.
            float kernel=2.5f*s.x/target.width;
            cmd.SetGlobalVector("_ShadowBias",new Vector4(-kernel*ActorDepthBias,-kernel*ActorNormalBias,0,0));
            cmd.SetRenderTarget(target);cmd.SetViewport(new Rect(0,0,target.width,target.height));cmd.ClearRenderTarget(true,false,Color.clear);
            foreach(var r in Actors)Draw(cmd,r,false);
            Draw(cmd,Microphone,false);
            cmd.SetGlobalMatrix("_WorldToActorShadow",uv);
            cmd.SetGlobalTexture("_ActorShadowmapTexture",target);
#if !UNITY_EDITOR
        GpuCost.End(cmd,"ActorShadow");
#endif
        }
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
#if !UNITY_EDITOR
            CpuPassCost.Mark("ShadowCollect",1);
#endif
            foreach(var s in spots.Values)s.rendered=false;
            points.Clear();foreach(var r in Actors)Collect(r);Collect(Microphone);
#if !UNITY_EDITOR
            CpuPassCost.Mark("ShadowCollect",-1);
#endif
            if(points.Count==0){Shader.DisableKeyword("_ACTOR_SHADOWS");return;}
#if !UNITY_EDITOR
            if(!actor){actor=Map(Size,Size);StudioResources.Rt("Shadow.Actor",actor);}
            if(!stage){stage=Map(Size,Size/2);StudioResources.Rt("Shadow.Stage",stage);}
#else
            if(!actor)actor=Map(Size,Size);
            if(!stage)stage=Map(Size,Size/2);
#endif
            Vector3 fixedDir=View.cameraToWorldMatrix.MultiplyVector(Quaternion.Euler(-Angles.y,Angles.x,0)*Vector3.forward);
            Vector3 ground=Scenic.sqrMagnitude>0?Scenic:Matcap;
            Vector3 light=DirectionalType==0?fixedDir:DirectionalType==1?Matcap:ground;
            var cmd=CommandBufferPool.Get("DrawActorShadowPass");
            try
            {
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"Shadowmap");
#endif
                cmd.SetGlobalVector("_StageShadowTexel",new Vector4(1f/stage.width,1f/stage.height,stage.width,stage.height));
                var camera=data.cameraData.camera;
#if !UNITY_EDITOR
                CpuPassCost.Mark("ShadowCull",1);
#endif
                bool nativeSplits=ResolveSplits(context,camera);
#if !UNITY_EDITOR
                CpuPassCost.Mark("ShadowCull",-1);
#endif
                if(trace)Debug.Log($"[StageSplits] native={nativeSplits} feed={GenericDeferredFeature.MonitorCapture} near={splitSpheres[0].w:R} far={splitSpheres[1].w:R}");
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"SpotShadow");
#endif
                ProjectSpots(cmd);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"SpotShadow");
#endif
                ProjectStage(cmd,ground,camera,nativeSplits);Project(cmd,actor,light);
                cmd.SetGlobalVector("_ActorShadowParams",ReceiverParameters(data.cameraData.camera));
                cmd.SetGlobalVector("_ActorShadowParams2",new Vector4(FaceParts,DirectionalType,Angles.x,Angles.y));
                float h=0.5f/Size;
                cmd.SetGlobalVector("_ActorShadowOffset0",new Vector4(-h,-h,h,-h));
                cmd.SetGlobalVector("_ActorShadowOffset1",new Vector4(-h,h,h,h));
                cmd.SetGlobalVector("_ActorShadowmapSize",new Vector4(1f/Size,1f/Size,Size,Size));
                cmd.EnableShaderKeyword("_ACTOR_SHADOWS");
                CoreUtils.SetRenderTarget(cmd,data.cameraData.renderer.cameraColorTargetHandle,data.cameraData.renderer.cameraDepthTargetHandle);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"Shadowmap");
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("ShadowCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("ShadowCommands",-1);
#endif
            }
            finally {CommandBufferPool.Release(cmd);}
        }
    }
}

