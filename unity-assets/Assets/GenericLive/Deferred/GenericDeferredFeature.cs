using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// 仅持有本 Feature 创建的缓冲和合成材质。场馆纹理、Renderer、探针和材质实例归调用方。
public sealed class GenericDeferredFeature : ScriptableRendererFeature
{
    static readonly int LightmapId = Shader.PropertyToID("_GenericLightmap");
    static readonly int LightmapST = Shader.PropertyToID("_GenericLightmapST");
    static readonly int IndirectId = Shader.PropertyToID("_GenericIndirect");
    static Camera cameraForFrame;
    static Cubemap sky;
    static ReflectionProbe[] probes = Array.Empty<ReflectionProbe>();
    static Renderer[] actors;
    static Renderer microphone;
    static Light actorShadow;
    static int frame, revision, historyRevision;
    static int historyIndex;
    static double? sampledSeconds;
    // URP sets the active camera clock twice. Bind the same evaluated Director
    // sample before shadows and again after URP restores camera properties.
    sealed class DirectorClockPass : ScriptableRenderPass
    {
        static readonly int TimeId = Shader.PropertyToID("_Time");
        public DirectorClockPass(RenderPassEvent point) { renderPassEvent=point; }
        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            if(!sampledSeconds.HasValue)return;
            float t=(float)sampledSeconds.Value;
            var cmd=CommandBufferPool.Get("GenericLive Director shader time");
            try
            {
                // Same layout as ScriptableRenderer.SetShaderTimeValues.
                cmd.SetGlobalVector(TimeId,t*new Vector4(1f/20f,1f,2f,3f));
                context.ExecuteCommandBuffer(cmd);
            }
            finally { CommandBufferPool.Release(cmd); }
        }
    }
    readonly DirectorClockPass initialClock=new DirectorClockPass(RenderPassEvent.BeforeRendering);
    readonly DirectorClockPass cameraClock=new DirectorClockPass(RenderPassEvent.BeforeRenderingPrePasses);
    static bool engineClock;
    static Color indirect;
    public static bool UseSSR=true,UseGTAO=true;
    static Texture screenAO;
    static readonly HashSet<int> requestedQA = new HashSet<int>();
    static Vector4[] emissionPositions;
    static int emissionCount;
    public static int RenderedFrames { get; private set; }
    public static int ContinuousFrames { get; private set; }
    public static int AtlasTiles { get; private set; }
    static bool aoRendered;
    public static bool HasScreenAO => screenAO != null || aoRendered;

    public static void Bind(Cubemap sky, ReflectionProbe[] probes)
    {
        sampledSeconds=null;
        GenericDeferredFeature.sky = sky;
        var items = new List<ReflectionProbe>();
        if (probes != null)
            foreach (var p in probes)
                if (p && p.enabled && (p.bakedTexture || p.customBakedTexture))
                    items.Add(p);
        items.Sort((x,y) =>
        {
            int order = y.importance.CompareTo(x.importance);
            return order != 0 ? order : x.size.sqrMagnitude.CompareTo(y.size.sqrMagnitude);
        });
        GenericDeferredFeature.probes = items.ToArray();
        emissionPositions = null;
        emissionCount = 0;
        screenAO = null;
        aoRendered = false;
        RenderedFrames = ContinuousFrames = AtlasTiles = 0;
        requestedQA.Clear();
        string qa = Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_DEFERRED_QA");
        if (!string.IsNullOrEmpty(qa))
            foreach (var value in qa.Split(','))
                if (int.TryParse(value, out int f)) requestedQA.Add(f);
        ++revision;
        InvalidateHistory();
    }

    public static void Frame(Camera camera, int frame, Color indirect, int engineSample=-1, double? directorSeconds=null)
    {
        if(directorSeconds.HasValue && (double.IsNaN(directorSeconds.Value)||double.IsInfinity(directorSeconds.Value)))
            throw new ArgumentOutOfRangeException(nameof(directorSeconds));
        sampledSeconds=directorSeconds;
        cameraForFrame = camera;
        GenericDeferredFeature.frame = frame;
        engineClock=engineSample>=0;
        historyIndex=engineClock ? engineSample : frame;
        GenericDeferredFeature.indirect = indirect;
    }

    public static void Actors(Renderer[] actors, Renderer microphone)
    {
        GenericDeferredFeature.actors = actors;
        GenericDeferredFeature.microphone = microphone;
    }

    public static void ActorShadow(Light lamp) { actorShadow = lamp; }

    // 用两个 16 位整数传递整组掩码，避免 float 尾数丢失和 URP 全局设置截断。
    static Vector4 LayerWords(uint mask) => new Vector4(mask & 0xffffu, mask >> 16, 0, 0);

    public static void SetLayers(Renderer r)
    {
        var block = new MaterialPropertyBlock();
        r.GetPropertyBlock(block);
        block.SetVector("_GenericLayerWords", LayerWords(r.renderingLayerMask));
        r.SetPropertyBlock(block);
    }

    internal static int HistoryRevision => historyRevision;
    public static void InvalidateHistory() { ++historyRevision; }

    // 仅在显式申请的 Director 帧读回原生格式。只记计数，不复制纹理到磁盘。
    static void Observe(CommandBuffer cmd, RTHandle handle, int number, string channel, int mode)
    {
        cmd.RequestAsyncReadback(handle.rt, 0, request =>
        {
            if (request.hasError)
            {
                Debug.LogWarning($"[GenericDeferredQA] frame={number} channel={channel} readback=failed");
                return;
            }
            int count = 0, invalid = 0, pixels;
            if (mode < 2)
            {
                // mode 0 表示 R11G11B10 的非零 RGB，mode 1 表示 RGBA8 的 alpha 标志。
                var bytes = request.GetData<uint>();
                pixels = bytes.Length;
                for (int i = 0; i < pixels; i++)
                    if ((bytes[i] & (mode == 0 ? uint.MaxValue : 0xff000000u)) != 0) ++count;
            }
            else
            {
                // FP16 图集记录非零 RGB，Trace 记录 z 置信度，TAA 记录 alpha。
                var data = request.GetData<ushort>();
                pixels = data.Length / 4;
                for (int i = 0; i < data.Length; i += 4)
                {
                    int bits = mode == 4 ? data[i] | data[i+1] | data[i+2] : data[i+mode];
                    if ((bits & 0x7fff) != 0) ++count;
                    for (int c = 0; c < 4; ++c)
                        if ((data[i+c] & 0x7c00) == 0x7c00) { ++invalid; break; }
                }
            }
            Debug.Log($"[GenericDeferredQA] frame={number} channel={channel} nonzero={count} pixels={pixels} fp16Invalid={invalid}");
        });
    }

    // 原版 Apply ShadowAndOcclusion 输出的 G 通道。无此生产器时不人为降低间接光。
    public static void AmbientOcclusion(Texture shadowAndOcclusion) { screenAO = shadowAndOcclusion; }

    public static void EmissionCookies(Vector4[] positions, int count)
    {
        if (count < 0 || count > (positions?.Length ?? 0) || count > 256)
            throw new ArgumentOutOfRangeException(nameof(count), "超过 URP Forward+ 可见附加光上限");
        emissionPositions = positions;
        emissionCount = count;
    }

    static Shader RequireShader(string name)
    {
        var shader = Shader.Find(name);
        if (!shader || !shader.isSupported) throw new InvalidOperationException("Shader 不可用 " + name);
        return shader;
    }

    public static Material CreateMaterial(string name, string[] keywords, bool baked, bool local)
    {
        var mat = CoreUtils.CreateEngineMaterial(RequireShader("Hidden/GenericLive/GBuffer"));
        mat.name = name;
        if (keywords != null)
            foreach (string k in keywords)
            {
                if (k == "_LOCAL_REFLECTION") local = true;
                if (k == "_ALPHATEST_ON" || k == "_SPECULAR_AA") mat.EnableKeyword(k);
            }
        if (baked) mat.EnableKeyword("GENERIC_LIGHTMAP");
        if (local) mat.EnableKeyword("_LOCAL_REFLECTION");
        mat.SetFloat("_StencilRef", local ? 0x22 : 0x20);
#if !UNITY_EDITOR
        StudioResources.Mat("DeferredSurface",mat);
#endif
        return mat;
    }

#if !UNITY_EDITOR
    // Lightmap textures stay per-renderer. Only the opaque, unbaked path has
    // exactly the layer and SH vectors carried by the instancing buffer.
    public static Material CreateMaterial(string name, string[] keywords, bool baked, bool local, bool surface)
    {
        var mat = CreateMaterial(name, keywords, baked, local);
        if (surface && !baked && SystemInfo.supportsInstancing)
        {
            var variants = mat.shaderKeywords;
            mat.shader = RequireShader("Hidden/GenericLive/StudioInstancedSurface");
            mat.shaderKeywords = variants;
            mat.enableInstancing = true;
            mat.SetFloat("_StencilRef", local ? 0x22 : 0x20);
        }
        return mat;
    }
#endif

    public static void SetLightmap(Renderer r, Texture2D tex, Vector4 st)
    {
        if (!r || !tex) throw new ArgumentNullException(!r ? nameof(r) : nameof(tex));
        var block = new MaterialPropertyBlock();
        r.GetPropertyBlock(block);
        block.SetTexture(LightmapId, tex);
        block.SetVector(LightmapST, st);
        r.SetPropertyBlock(block);
    }

    // Procedural meshes are absent from CullResults. Submit them on the same attachments
    // as scene meshes for both the director and the monitor view.
    public static event Action<CommandBuffer,Camera,bool> DrawProceduralGeometry;
    static void Procedural(CommandBuffer cmd,Camera view,bool depthId)
        => DrawProceduralGeometry?.Invoke(cmd,view,depthId);
    GeometryPass geometry;
    LightingPass lighting,auxiliary;
    static Camera feedDirector,feedCamera;
    public static bool MonitorCapture => feedCamera != null;
    public static bool IsView(Camera view,Camera director) =>
        director && (view==director || (feedCamera && view==feedCamera && director==feedDirector));

    // Only redirect passes belonging to this director during the synchronous feed render.
    public static void RenderMonitor(Camera director,Camera feed)
    {
        if (MonitorCapture || !director || !feed || director==feed || !feed.targetTexture ||
            feed.targetTexture==director.targetTexture)
            throw new InvalidOperationException("Invalid nested monitor or shared target");
        feedDirector=director;
        feedCamera=feed;
        try { feed.Render(); }
        finally { feedCamera=null; feedDirector=null; }
    }
    Material composite;
    static Shader virtualSurface;
    static Material virtualComposite;
    static TrueLive.All001.GenericVolumeProgram virtualVolume;
    static int virtualFrame;
    VirtualPass virtualPass;
    static VirtualPass pendingVirtual;
    public static void CompositeVirtual(CommandBuffer cmd,Camera camera,RTHandle color,Texture bloom)
    {
        if(!virtualSurface || virtualVolume==null || virtualVolume.GradeOr("virtualEffect.isEnabled",0)<=0)return;
        var pass=pendingVirtual;
        if(pass==null || pass.preparedCamera!=camera || pass.preparedFrame!=virtualFrame)
            throw new InvalidOperationException("Virtual surface unavailable on this camera/frame");
        pass.Composite(cmd,color,bloom);
        pendingVirtual=null;
    }
    static Action validateVirtual;
    public static void BindVirtual(Shader surface,Material post,Action validate=null)
    {
        if(surface && (!post || validate==null))
            throw new InvalidOperationException("Virtual surface requires native post and pass validation");
        validateVirtual=validate;
        pendingVirtual=null;
        virtualSurface=surface;
        virtualComposite=post;
        virtualVolume=null;
    }
    public static void VirtualFrame(TrueLive.All001.GenericVolumeProgram program,int frame)
    {
        if(!virtualSurface)return;
        virtualVolume=program;
        virtualFrame=frame;
    }
    // The original DX11 fragment program writes flag bits and velocity to RT2,
    // and its blended radiance directly to RT4. The stage GBuffer has a different layout.
    sealed class VirtualPass : ScriptableRenderPass
    {
        readonly RTHandle[] auxiliary=new RTHandle[4];
        readonly RenderTargetIdentifier[] targets=new RenderTargetIdentifier[5];
        public Camera preparedCamera;
        public int preparedFrame;
        readonly RTHandle[] down=new RTHandle[7],up=new RTHandle[7];
        readonly MaterialPropertyBlock properties=new MaterialPropertyBlock();
        RTHandle temp;
        Material pyramid;
        int levels;
        Vector4 settings;
        // Read-only diagnostics. No texture or binding in this probe feeds a production draw.
        readonly bool auditClock=Environment.GetEnvironmentVariable("GENERIC_TIME_AUDIT")=="1";
        ComputeShader clockProbe;
        ComputeBuffer sampledClock;
        int probeKernel;
        static string Hash(byte[] bytes)
        {
            using var h=System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(h.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
        static void TraceBones(Camera camera)
        {
            using var buf=new System.IO.MemoryStream();
            using var w=new System.IO.BinaryWriter(buf);
            void Matrix(Matrix4x4 m){for(int i=0;i<16;i++)w.Write(m[i]);}
            Matrix(camera.worldToCameraMatrix);Matrix(camera.projectionMatrix);
            string cameraHash=Hash(buf.ToArray());
            buf.SetLength(0);buf.Position=0;
            int meshes=0,bones=0,missing=0;
            foreach(var r in actors)
            {
                if(!r || !r.enabled || !r.gameObject.activeInHierarchy || !(r is SkinnedMeshRenderer sk))continue;
                bool candidate=false;
                foreach(var m in sk.sharedMaterials)if(m && m.shader==virtualSurface)candidate=true;
                if(!candidate)continue;
                meshes++;
                w.Write(sk.name);Matrix(sk.localToWorldMatrix);
                foreach(var bone in sk.bones)
                {
                    w.Write(bone!=null);
                    if(!bone){missing++;continue;}
                    w.Write(bone.name);Matrix(bone.localToWorldMatrix);bones++;
                }
                if(sk.sharedMesh)
                    for(int i=0;i<sk.sharedMesh.blendShapeCount;i++) w.Write(sk.GetBlendShapeWeight(i));
            }
            Debug.Log($"[VirtualBones] frame={virtualFrame} meshes={meshes} bones={bones} missing={missing} sha={Hash(buf.ToArray())} camera={cameraHash}");
        }
        void TraceClock(CommandBuffer cmd,string step)
        {
#if UNITY_EDITOR
            if(!auditClock)return;
            if(!clockProbe)
            {
                clockProbe=UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Editor/GenericLive/GenericClockProbe.compute");
                if(!clockProbe || !SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback)
                    throw new InvalidOperationException("GPU clock probe unavailable");
                probeKernel=clockProbe.FindKernel("Capture");
#if !UNITY_EDITOR
                sampledClock=StudioBufferOwners.Record(new ComputeBuffer(1,16));
#else
                sampledClock=new ComputeBuffer(1,16);
#endif
#if !UNITY_EDITOR
            StudioResources.Buffer("VirtualClock",sampledClock.count,sampledClock.stride);
#endif
            }
            int frameId=virtualFrame;
            double timeline=virtualVolume.Time;
            float wall=Time.realtimeSinceStartup;
            var cpu=Shader.GetGlobalVector("_Time");
            cmd.SetComputeBufferParam(clockProbe,probeKernel,"_ClockReadback",sampledClock);
            cmd.DispatchCompute(clockProbe,probeKernel,1,1,1);
            cmd.RequestAsyncReadback(sampledClock,request=>{
                if(request.hasError){ Debug.LogError($"[VirtualClock] frame={frameId} step={step} readback=failed");return; }
                var time=request.GetData<Vector4>()[0];
                Debug.Log($"[VirtualClock] frame={frameId} step={step} timeline={timeline:R} wall={wall:R} cpuY={cpu.y:R} x={time.x:R} y={time.y:R} z={time.z:R} w={time.w:R}");
            });
#endif
        }
        void TraceImage(CommandBuffer cmd,RTHandle rt,string step)
        {
            if(!auditClock)return;
            int frameId=virtualFrame;
            if(rt==null || !rt.rt){Debug.LogWarning($"[VirtualImage] frame={frameId} step={step} missing=1");return;}
            cmd.RequestAsyncReadback(rt.rt,0,request=>{
                if(request.hasError){Debug.LogError($"[VirtualImage] frame={frameId} step={step} readback=failed");return;}
                var bytes=request.GetData<byte>().ToArray();
                Debug.Log($"[VirtualImage] frame={frameId} step={step} bytes={bytes.Length} sha={Hash(bytes)}");
            });
        }
        static int Post(string name)
        {
            for(int i=0;i<virtualComposite.passCount;i++)
                if(string.Equals(virtualComposite.GetPassName(i),name,StringComparison.OrdinalIgnoreCase))return i;
            throw new InvalidOperationException("Missing native virtual composite "+name);
        }
        public VirtualPass(){renderPassEvent=RenderPassEvent.AfterRenderingOpaques;}
        public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
        {
            var desc=data.cameraData.cameraTargetDescriptor;
            for(int i=0;i<auxiliary.Length;i++)
            {
                Allocate(ref auxiliary[i],desc,Half,"_GenericVirtual"+i);
                targets[i]=auxiliary[i].nameID;
            }
            Allocate(ref temp,desc,desc.graphicsFormat,"_GenericVirtualColor",FilterMode.Bilinear);
            // SetupVLVirtualEffect uses the same radius decomposition as VLBloom,
            // but all levels (including the subtracted mask) use R8_UNorm.
            desc.width=Math.Max(desc.width>>1,1);desc.height=Math.Max(desc.height>>1,1);
            float diffusion=Field("auraDiffusion");
            float radius=(float)Math.Log(Math.Max(desc.width,desc.height),2)+Mathf.Min(diffusion,10f)-10f;
            int whole=Mathf.FloorToInt(radius);
            levels=diffusion>0?Mathf.Clamp(whole,2,down.Length):1;
            settings=new Vector4(0f,radius+0.5f-whole,0f,0f);
            if(levels>1 && !pyramid)
            {
                var filter=Resources.Load<Shader>("GakumasVLBloom");
                if(!filter)throw new InvalidOperationException("Missing source bloom filters");
                pyramid=CoreUtils.CreateEngineMaterial(filter);
#if !UNITY_EDITOR
            StudioResources.Mat("VirtualPyramid",pyramid);
#endif
                if(pyramid.FindPass("Downsample")!=1 || pyramid.FindPass("Upsample")!=2)
                    throw new InvalidOperationException("Unexpected bloom filter layout");
            }
            for(int i=0;i<levels;i++)
            {
                Allocate(ref down[i],desc,GraphicsFormat.R8_UNorm,"_VirtualDown"+i,FilterMode.Bilinear);
                if(i<levels-1)Allocate(ref up[i],desc,GraphicsFormat.R8_UNorm,"_VirtualUp"+i,FilterMode.Bilinear);
                desc.width=Math.Max(desc.width>>1,1);desc.height=Math.Max(desc.height>>1,1);
            }
        }
        static float Field(string key)=>virtualVolume["virtualEffect."+key];
        static Color ColorField(string key) => new Color(Field(key+".0"),Field(key+".1"),Field(key+".2"),Field(key+".3")).linear;
        // VLVirtualEffectGBuffer.ctor and RenderVirtualActor: filtering uses rendering
        // layer bits from the source renderer. The tag selects the native material pass.
        const uint BaseMask=0xb000, HairMask=0x4000;
        const string SurfaceTag="UniversalGBufferVirtualEffect", OutlineTag="UniversalGBufferVirtualOutline";
        void DrawNative(ScriptableRenderContext context,ref RenderingData data,string tag,
            uint layers,RenderQueueRange queue,SortingCriteria sort,bool hairOutline=false)
        {
            var filter=new FilteringSettings(queue,-1,layers);
            var draw=CreateDrawingSettings(new ShaderTagId(tag),ref data,sort);
            if(!hairOutline)
            {
                context.DrawRenderers(data.cullResults,ref draw,ref filter);
                return;
            }
            // VLVirtualEffectGBuffer.renderStateActor only overrides the final hair outline.
            var stencil=new StencilState(true,0x6c,0x6c,CompareFunction.Always,StencilOp.Replace,
                StencilOp.Keep,StencilOp.Keep,CompareFunction.Always,StencilOp.Replace,StencilOp.Keep,StencilOp.Keep);
            var block=new RenderStateBlock(RenderStateMask.Stencil){stencilReference=0x40,stencilState=stencil};
            context.DrawRenderers(data.cullResults,ref draw,ref filter,ref block);
        }
        static float RandomFrequency(float seconds,float maximum)
        {
            // DoVLVirtualEffectNoise seeds an xorshift from the current shader time bits.
            uint word=unchecked((uint)BitConverter.SingleToInt32Bits(seconds));
            if(word==0)word=0x6e624eb7u;
            word^=word<<13;word^=word>>17;word^=word<<5;
            return (BitConverter.Int32BitsToSingle((int)((word>>9)|0x3f800000u))-1f)*maximum;
        }
        static void Noise(float intensity)
        {
            float interval=Field("intervalType"),noise=Field("noiseType"),frequency=Field("frequency");
            if(interval!=0 && interval!=1 && interval!=2)throw new InvalidOperationException("Unknown noise interval");
            if(noise!=0 && noise!=1)throw new InvalidOperationException("Unknown noise shape");
            if(interval==2)frequency=RandomFrequency((float)virtualVolume.Time,frequency);
            if(interval==0)virtualComposite.EnableKeyword("USING_FREQUENCY_INFINITE");
            else virtualComposite.DisableKeyword("USING_FREQUENCY_INFINITE");
            if(noise==0)virtualComposite.EnableKeyword("NOISE_SIMPLE");
            else virtualComposite.DisableKeyword("NOISE_SIMPLE");
            var parameters=noise==0
                ?new Vector4(Mathf.Pow(intensity,3f)*0.1f,Mathf.Clamp01(1f-1.2f*intensity),frequency,0f)
                :new Vector4(intensity,0f,frequency,Field("speed"));
            virtualComposite.SetVector("_NoiseParams",parameters);
            if(noise==1)
            {
                virtualComposite.SetFloat("_Granularity",Field("granularity"));
                virtualComposite.SetFloat("_RGBSplit",Field("rgbSplit"));
            }
        }
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
            var renderer=data.cameraData.renderer;
            var color=renderer.cameraColorTargetHandle;
            var depth=renderer.cameraDepthTargetHandle;
            var cmd=CommandBufferPool.Get("Native Virtual Effect");
            try
            {
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"VirtualSurface");
#endif
                if(auditClock)TraceBones(data.cameraData.camera);
                TraceClock(cmd,"surface");
                TraceImage(cmd,color,"before-surface");
                cmd.SetGlobalColor("_VirtualColor",ColorField("virtualColor"));
                cmd.SetGlobalColor("_EmissiveScanlineColor",ColorField("emissiveScanlineColor"));
                cmd.SetGlobalFloat("_EmissiveScanlinePower",Field("emissiveScanlinePower"));
                cmd.SetGlobalFloat("_EmissiveScanlineSpeed",Field("emissiveScanlineSpeed"));
                cmd.SetGlobalFloat("_ScanlineDensity",Field("scanLineDensity"));
                cmd.SetGlobalFloat("_ScanlineRange",Field("scanlineRange"));
                cmd.SetGlobalFloat("_ScanlineAlpha",Field("scanLineAlpha"));
                int body=0,hair=0;
                foreach(var r in actors)
                {
                    if(!r || !r.enabled || !r.gameObject.activeInHierarchy)continue;
                    foreach(var m in r.sharedMaterials)
                    {
                        if(!m || m.shader!=virtualSurface)continue;
                        if((r.renderingLayerMask&BaseMask)!=0)body++;
                        if((r.renderingLayerMask&HairMask)!=0)hair++;
                    }
                }
                foreach(var rt in auxiliary)CoreUtils.SetRenderTarget(cmd,rt,ClearFlag.Color,Color.clear);
                targets[4]=color.nameID;
                CoreUtils.SetRenderTarget(cmd,color,depth);
                context.ExecuteCommandBuffer(cmd);cmd.Clear();
                var opaque=data.cameraData.defaultOpaqueSortFlags;
                const string pre="UniversalGBufferPreDepth";
                DrawNative(context,ref data,pre,uint.MaxValue,new RenderQueueRange(0,2001),opaque);
                DrawNative(context,ref data,pre,uint.MaxValue,new RenderQueueRange(2003,2003),opaque);
                DrawNative(context,ref data,pre,uint.MaxValue,new RenderQueueRange(2301,2500),opaque);
                cmd.SetRenderTarget(targets,depth.nameID);
                context.ExecuteCommandBuffer(cmd);cmd.Clear();
                var queue=RenderQueueRange.opaque;
                DrawNative(context,ref data,SurfaceTag,BaseMask,queue,opaque);
                DrawNative(context,ref data,OutlineTag,BaseMask,queue,SortingCriteria.OptimizeStateChanges);
                DrawNative(context,ref data,SurfaceTag,HairMask,queue,opaque);
                DrawNative(context,ref data,"UniversalGBufferVirtualHair",HairMask,queue,SortingCriteria.QuantizedFrontToBack);
                DrawNative(context,ref data,OutlineTag,HairMask,queue,SortingCriteria.OptimizeStateChanges,true);
                TraceImage(cmd,auxiliary[2],"surface-mask");
                TraceImage(cmd,color,"after-surface");
                CoreUtils.SetRenderTarget(cmd,color,depth);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"VirtualSurface");
#endif
                context.ExecuteCommandBuffer(cmd);
                preparedFrame=virtualFrame;
                preparedCamera=data.cameraData.camera;
                pendingVirtual=this;
                Debug.Log($"[VirtualMRT] frame={virtualFrame} t={virtualVolume.Time:R} preRanges=3 baseMaterials={body} hairMaterials={hair}");
            }
            finally{CommandBufferPool.Release(cmd);}
        }
        void Filter(CommandBuffer cmd,RTHandle source,RTHandle destination,RTHandle skip=null)
        {
            properties.Clear();
            properties.SetTexture("_BloomSource",source.rt);
            if(skip!=null)properties.SetTexture("_BloomSkip",skip.rt);
            properties.SetVector("_BloomTexel",new Vector4(1f/source.rt.width,1f/source.rt.height,source.rt.width,source.rt.height));
            properties.SetVector("_BloomSettings",settings);
            CoreUtils.SetRenderTarget(cmd,destination);
            cmd.DrawProcedural(Matrix4x4.identity,pyramid,skip==null?1:2,MeshTopology.Triangles,3,1,properties);
        }
        public void Composite(CommandBuffer cmd,RTHandle color,Texture bloom)
        {
            cmd.SetGlobalTexture("_AdditionalInfoTexture",targets[2]);
            Blitter.BlitCameraTexture(cmd,auxiliary[2],down[0],virtualComposite,Post("Virtual Effect (Virtual Effect Mask)"));
            cmd.SetGlobalTexture("_VirtualEffect_Mask",down[0].nameID);
            if(levels>1)
            {
                if(!(bloom is RenderTexture destination) || destination.width!=down[0].rt.width || destination.height!=down[0].rt.height)
                    throw new InvalidOperationException("Virtual aura requires the half-size additive buffer");
                for(int i=1;i<levels;i++)Filter(cmd,down[i-1],down[i]);
                var src=down[levels-1];
                for(int i=levels-2;i>0;i--){Filter(cmd,src,up[i],down[i]);src=up[i];}
                cmd.SetGlobalVector("_Bloom_Settings",settings);
                Blitter.BlitCameraTexture(cmd,src,up[0],virtualComposite,Post("Virtual Effect (Final Pass)"));
                virtualComposite.SetColor("_AuraColor",new Color(Field("auraColor.0"),Field("auraColor.1"),Field("auraColor.2"),Field("auraColor.3")));
                // The native additive pass uses Blend One One, so preserve existing bloom.
                cmd.SetRenderTarget(new RenderTargetIdentifier(destination),RenderBufferLoadAction.Load,RenderBufferStoreAction.Store);
                cmd.SetViewport(new Rect(0,0,destination.width,destination.height));
                Blitter.BlitTexture(cmd,up[0],new Vector4(1,1,0,0),virtualComposite,Post("Virtual Effect (Additive Texture Add)"));
            }
            float noise=Field("intensity");
            if(noise>0)
            {
                TraceClock(cmd,"noise");
                TraceImage(cmd,color,"before-noise");
                Noise(noise);
                Blitter.BlitCameraTexture(cmd,color,temp,virtualComposite,Post("Virtual Effect (Noise)"));
                Blitter.BlitCameraTexture(cmd,temp,color);
            }
            float chromatic=Field("chromaticAberrationIntensity");
            if(chromatic>0)
            {
                TraceClock(cmd,"chromatic");
                TraceImage(cmd,color,"before-chromatic");
                virtualComposite.SetFloat("_ChromaticAberrationIntensity",chromatic);
                Blitter.BlitCameraTexture(cmd,color,temp,virtualComposite,Post("Virtual Effect (Chromatic Aberration)"));
                Blitter.BlitCameraTexture(cmd,temp,color);
            }
            TraceImage(cmd,color,"final");
            Debug.Log($"[VirtualPost] frame={virtualFrame} levels={levels} radius={settings.y:R} noise={noise:R} chromatic={chromatic:R}");
        }
        public void Release()
        {
            if(sampledClock!=null)
            {
                AsyncGPUReadback.WaitAllRequests();
                sampledClock.Release();sampledClock=null;
            }
            if(pendingVirtual==this)pendingVirtual=null;
            foreach(var rt in auxiliary)rt?.Release();
            foreach(var rt in down)rt?.Release();
            foreach(var rt in up)rt?.Release();
            temp?.Release();
            CoreUtils.Destroy(pyramid);
        }
    }
    static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_PIPELINE") == "1";

    public override void Create()
    {
        if (!Enabled || composite) return;
        composite = CoreUtils.CreateEngineMaterial(RequireShader("Hidden/GenericLive/Deferred"));
#if !UNITY_EDITOR
            StudioResources.Mat("DeferredComposite",composite);
#endif
        geometry = new GeometryPass(composite);
        lighting = new LightingPass(geometry, composite);
    }

#if !UNITY_EDITOR
    // Insert only while collecting GPU timestamps. Equal-event passes are stably ordered by URP.
    internal sealed class GpuBoundaryPass : ScriptableRenderPass
    {
        readonly string label;
        readonly bool open;
        internal GpuBoundaryPass(string label,bool open,RenderPassEvent point,int offset=0)
        {
            this.label=label;
            this.open=open;
            renderPassEvent=(RenderPassEvent)((int)point+offset);
        }
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
            var cmd=CommandBufferPool.Get();
            try
            {
                if(open) GpuCost.Begin(cmd,label);
                else GpuCost.End(cmd,label);
                context.ExecuteCommandBuffer(cmd);
            }
            finally { CommandBufferPool.Release(cmd); }
        }
    }
    readonly GpuBoundaryPass shadowBegin=new GpuBoundaryPass("URPShadowmap",true,RenderPassEvent.BeforeRenderingShadows,-1);
    readonly GpuBoundaryPass shadowEnd=new GpuBoundaryPass("URPShadowmap",false,RenderPassEvent.BeforeRenderingShadows,1);
    readonly GpuBoundaryPass opaqueBegin=new GpuBoundaryPass("ForwardOpaque",true,RenderPassEvent.BeforeRenderingOpaques);
    readonly GpuBoundaryPass opaqueEnd=new GpuBoundaryPass("ForwardOpaque",false,RenderPassEvent.BeforeRenderingOpaques,1);
    readonly GpuBoundaryPass transparentBegin=new GpuBoundaryPass("ForwardTransparent",true,RenderPassEvent.BeforeRenderingTransparents,-1);
    readonly GpuBoundaryPass transparentEnd=new GpuBoundaryPass("ForwardTransparent",false,RenderPassEvent.BeforeRenderingTransparents,1);
#endif
#if !UNITY_EDITOR
    public override void OnCameraPreCull(ScriptableRenderer renderer,in CameraData cameraData)
    {
        CpuPassCost.Mark("PreCull");
    }
#endif
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
    {
#if !UNITY_EDITOR
        CpuPassCost.Mark("AddRenderPasses");
#endif
        if (!Enabled || !IsView(data.cameraData.camera,cameraForFrame)) return;
        if (geometry == null) Create();
        if (SystemInfo.supportedRenderTargetCount < 5 || data.cameraData.cameraTargetDescriptor.msaaSamples != 1)
            throw new NotSupportedException("通用 GBuffer 要求 5 个 MRT 和单采样相机");
        if(sampledSeconds.HasValue)
        {
            renderer.EnqueuePass(initialClock);
            renderer.EnqueuePass(cameraClock);
        }
#if !UNITY_EDITOR
        if(GpuCost.Active)
        {
            renderer.EnqueuePass(shadowBegin);
            renderer.EnqueuePass(shadowEnd);
            renderer.EnqueuePass(opaqueBegin);
            renderer.EnqueuePass(opaqueEnd);
            renderer.EnqueuePass(transparentBegin);
            renderer.EnqueuePass(transparentEnd);
        }
#endif
        renderer.EnqueuePass(geometry);
        if(MonitorCapture && auxiliary==null)auxiliary=new LightingPass(geometry,composite);
        var selected=MonitorCapture?auxiliary:lighting;
        renderer.EnqueuePass(selected);
        if(virtualSurface)
        {
            // Validate the active URP SubShader only after the render pipeline has started.
            validateVirtual?.Invoke();
            validateVirtual=null;
            if(!virtualComposite || virtualVolume==null || actors==null)
                throw new InvalidOperationException("Unbound virtual actor inputs");
            if(virtualVolume.GradeOr("virtualEffect.isEnabled",0)>0)
            {
                if(virtualPass==null)virtualPass=new VirtualPass();
                renderer.EnqueuePass(virtualPass);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        geometry?.Dispose();
        virtualPass?.Release();virtualPass=null;
        lighting?.Dispose();auxiliary?.Dispose();auxiliary=null;
        geometry = null;
        lighting = null;
        CoreUtils.Destroy(composite);
        composite = null;
    }

    // 切换场馆时调用。Feature 重建本身不应在加载中途清空外部绑定。
    public static void Unbind()
    {
        cameraForFrame = null;
        GenericPlanarReflection.ClearStage();
        actors = null;
        microphone = null;
        actorShadow = null;
        sky = null;
        probes = Array.Empty<ReflectionProbe>();
        screenAO = null;
        aoRendered = false;
        emissionPositions = null;
        emissionCount = 0;
        ++revision;
        InvalidateHistory();
    }

    const GraphicsFormat Half = GraphicsFormat.R16G16B16A16_SFloat;
    const GraphicsFormat HDR = GraphicsFormat.B10G11R11_UFloatPack32;
    static bool Allocate(ref RTHandle rt, RenderTextureDescriptor desc, GraphicsFormat format,
                         string name, FilterMode filter = FilterMode.Point, int mips = 1)
    {
        desc.msaaSamples = 1;
        desc.bindMS = false;
        desc.depthBufferBits = 0;
        desc.depthStencilFormat = GraphicsFormat.None;
        desc.graphicsFormat = format;
        desc.enableRandomWrite = false;
        desc.useMipMap = mips > 1;
        desc.autoGenerateMips = false;
        desc.mipCount = mips;
#if !UNITY_EDITOR
        bool replaced = RenderingUtils.ReAllocateIfNeeded(ref rt, desc, filter, TextureWrapMode.Clamp, name: name);
        if (replaced) StudioResources.Rt(name, rt.rt);
        return replaced;
#else
        return RenderingUtils.ReAllocateIfNeeded(ref rt, desc, filter, TextureWrapMode.Clamp, name: name);
#endif
    }

    sealed class GeometryPass : ScriptableRenderPass
    {
        static readonly ShaderTagId GBufferTag = new ShaderTagId("GenericGBuffer");
        static readonly ShaderTagId NormalTag = new ShaderTagId("GenericNormal");
        static readonly GraphicsFormat[] Formats = {
            GraphicsFormat.R8G8B8A8_SRGB, GraphicsFormat.R8G8B8A8_UNorm, Half, HDR, HDR
        };
        static readonly string[] Names = { "_GenericA", "_GenericMOS", "_GenericN", "_GenericL", "_GenericE" };
        readonly RTHandle[] mrt = new RTHandle[5];
        readonly List<Material> slots = new List<Material>();
        readonly Material material;
        RTHandle normals, layers;
        public RTHandle stageDepth;
        readonly RenderTargetIdentifier[] normalTargets = new RenderTargetIdentifier[2];

        public GeometryPass(Material material)
        {
            this.material = material;
            renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingOpaques + 1);
        }

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
            var desc = data.cameraData.cameraTargetDescriptor;
            for (int i = 0; i < mrt.Length; i++) Allocate(ref mrt[i], desc, Formats[i], Names[i]);
            Allocate(ref normals, desc, GraphicsFormat.R8G8B8A8_UNorm, "_GenericGeometry");
            Allocate(ref layers, desc, GraphicsFormat.R32_UInt, "_GenericLayers");
            normalTargets[0] = normals.nameID;
            normalTargets[1] = layers.nameID;
            var depthDesc=desc;
            depthDesc.graphicsFormat=GraphicsFormat.None;
            depthDesc.depthStencilFormat=GraphicsFormat.D24_UNorm_S8_UInt;
            depthDesc.msaaSamples=1;
#if !UNITY_EDITOR
            if (RenderingUtils.ReAllocateIfNeeded(ref stageDepth,depthDesc,FilterMode.Point,TextureWrapMode.Clamp,name:"_StageAttachment"))
                StudioResources.Rt("_StageAttachment",stageDepth.rt);
#else
            RenderingUtils.ReAllocateIfNeeded(ref stageDepth,depthDesc,FilterMode.Point,TextureWrapMode.Clamp,name:"_StageAttachment");
#endif
            ConfigureTarget(mrt,stageDepth);
            ConfigureClear(ClearFlag.All, Color.clear);
        }

        public void BindBuffers(CommandBuffer cmd)
        {
            for (int i = 0; i < mrt.Length; i++) cmd.SetGlobalTexture(Names[i], mrt[i].nameID);
            cmd.SetGlobalTexture("_GenericGeometry", normals.nameID);
            cmd.SetGlobalTexture("_GenericLayers", layers.nameID);
        }

        public void Capture(CommandBuffer cmd, int number)
        {
            Observe(cmd, mrt[1], number, "materialAlpha", 1);
            Observe(cmd, mrt[3], number, "lightmapOrSH", 0);
            Observe(cmd, mrt[4], number, "emissionOrLocal", 0);
            Observe(cmd, normals, number, "globalReflectionMask", 1);
            Observe(cmd, layers, number, "renderingLayers", 0);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var cmd = CommandBufferPool.Get();
            try
            {
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"DeferredGeometry");
                GpuCost.Begin(cmd,"StageGBuffer");
#endif
                cmd.SetGlobalVector(IndirectId, (Vector4)indirect);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferCommands",-1);
#endif
                cmd.Clear();
                var filter = new FilteringSettings(RenderQueueRange.opaque);
                var draw = CreateDrawingSettings(GBufferTag, ref data, data.cameraData.defaultOpaqueSortFlags);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferDrawRenderers",1);
#endif
                context.DrawRenderers(data.cullResults, ref draw, ref filter);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferDrawRenderers",-1);
#endif
#if !UNITY_EDITOR
                GpuCost.End(cmd,"StageGBuffer");
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferProcedural",1);
#endif
                Procedural(cmd,data.cameraData.camera,false);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GBufferProcedural",-1);
#endif
                // DepthID excludes forward performers. Their coverage stays on camera depth.
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"StageDepthID");
#endif
                cmd.SetRenderTarget(normalTargets,stageDepth.nameID);
                cmd.ClearRenderTarget(false,true,Color.clear);
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthCommands",-1);
#endif
                cmd.Clear();
                draw = CreateDrawingSettings(NormalTag, ref data, data.cameraData.defaultOpaqueSortFlags);
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthDrawRenderers",1);
#endif
                context.DrawRenderers(data.cullResults, ref draw, ref filter);
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthDrawRenderers",-1);
#endif
#if !UNITY_EDITOR
                GpuCost.End(cmd,"StageDepthID");
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthProcedural",1);
#endif
                Procedural(cmd,data.cameraData.camera,true);
#if !UNITY_EDITOR
                CpuPassCost.Mark("DepthProcedural",-1);
#endif
#if !UNITY_EDITOR
                GpuCost.End(cmd,"DeferredGeometry");
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("GeometryCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("GeometryCommands",-1);
#endif
            }
            finally { CommandBufferPool.Release(cmd); }
        }

#if !UNITY_EDITOR
        public override void OnCameraCleanup(CommandBuffer cmd)
        {
            CpuPassCost.Mark("CameraCleanup");
        }
#endif
        public void Dispose()
        {
            foreach (var handle in mrt) handle?.Release();
            normals?.Release();
            layers?.Release();stageDepth?.Release();
        }
    }

    sealed class LightingPass : ScriptableRenderPass
    {
        // 与 GenericDeferred.shader Pass 顺序一致。0 为演员标记。
        const int Base = 1, Diffuse = 2, Direct = 3, HalfDepth = 4, Reduce = 5,
                  Trace = 6, Resolve = 7, Taa = 8, Blur = 9, Specular = 10;
        readonly GeometryPass geometry;
        readonly Material material;
        readonly GenericProbeAtlas atlas = new GenericProbeAtlas();
        readonly RTHandle[] history = new RTHandle[2], radiance = new RTHandle[2], blur = new RTHandle[2];
        readonly Vector4[] cookies = new Vector4[256];
        readonly Vector4[] lightMasks = new Vector4[256];
        RTHandle sceneDepth,depth, pyramidTemp, trace, resolved, lighting;
        readonly GenericPlanarReflection planar = new GenericPlanarReflection();
        RTHandle aoRaw, aoTemp, aoResult;
        readonly RTHandle[] aoHistory = new RTHandle[2];
        // cef1718b cb0[140].yz。P4910..4920 连续样本，P2594、P5261 补全分组。
        static readonly int[] rotation = {1,5,3,4,2,0}, offsets = {0,2,1,3};
        int phase;
        bool aoReadbackQueued;
        readonly string layerQA = Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_LAYER_QA");

        void CaptureLight(CommandBuffer cmd, RTHandle color, string name)
        {
            if (string.IsNullOrEmpty(layerQA) || !requestedQA.Contains(frame)) return;
            string file = System.IO.Path.Combine(layerQA, $"f{frame:D4}-{name}.rgba16f");
            cmd.RequestAsyncReadback(color.rt, 0, Half, request =>
            {
                if (request.hasError) { Debug.LogError("[GenericLayerQA] " + file); return; }
                System.IO.File.WriteAllBytes(file, request.GetData<byte>().ToArray());
            });
        }
        int index, lastRevision = -1, lastIndex, depthLevels;
        bool lastEngineClock;
        Camera lastCamera;
        Matrix4x4 lastVP,lastStableVP;
        Vector2 lastJitter;
        Vector4 halfSize;

        public LightingPass(GeometryPass geometry, Material material)
        {
            this.geometry = geometry;
            this.material = material;
            renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingOpaques + 3);
            ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
            var desc = data.cameraData.cameraTargetDescriptor;
            atlas.Setup(desc, probes, revision);
            // P5261 pass 252 在同一 DXGI 26 目标逐灯累加，不能只在雾前转换一次。
            Allocate(ref sceneDepth,desc,GraphicsFormat.R32_SFloat,"_GenericStageDepth");
            Allocate(ref lighting,desc,HDR,"_GenericLighting");
            var sceneDescriptor=desc;
            desc.width = Math.Max(1, desc.width >> 1);
            desc.height = Math.Max(1, desc.height >> 1);
            halfSize = new Vector4(desc.width, desc.height, 1f / desc.width, 1f / desc.height);
            // B 1573aef CB1[18].x = 10；每级尺寸按记录的方式向下取整。
            depthLevels = Math.Min(11, 1 + Mathf.FloorToInt(Mathf.Log(Math.Max(desc.width,desc.height), 2)));
            bool changed = Allocate(ref depth, desc, GraphicsFormat.R32_SFloat, "_GenericHiZ", FilterMode.Point, depthLevels);
            Allocate(ref pyramidTemp, desc, GraphicsFormat.R32_SFloat, "_GenericHiZTemp", FilterMode.Point, depthLevels);
            Allocate(ref trace, desc, Half, "_GenericTrace");
            planar.Setup(desc);
            Allocate(ref resolved, desc, Half, "_GenericResolved", FilterMode.Bilinear);
            changed |= Allocate(ref aoRaw, desc, GraphicsFormat.R16G16_SFloat, "_GenericAORaw", FilterMode.Bilinear);
            Allocate(ref aoTemp, desc, GraphicsFormat.R16G16_SFloat, "_GenericAOTemp", FilterMode.Bilinear);
            Allocate(ref aoResult, desc, GraphicsFormat.R8G8_UNorm, "_GenericAO", FilterMode.Bilinear);
            for (int i = 0; i < 2; i++)
            {
                changed |= Allocate(ref aoHistory[i], desc, GraphicsFormat.R8G8B8A8_UNorm,
                    i == 0 ? "_GenericAOHistory0" : "_GenericAOHistory1", FilterMode.Bilinear);
                changed |= Allocate(ref history[i], desc, Half, i == 0 ? "_GenericTaa0" : "_GenericTaa1",
                    FilterMode.Trilinear, Math.Min(3, depthLevels));
                changed |= Allocate(ref radiance[i], sceneDescriptor, HDR, i == 0 ? "_GenericColor0" : "_GenericColor1",
                    FilterMode.Bilinear);
                var small = desc;
                small.width = Math.Max(1, desc.width >> (i + 1));
                small.height = Math.Max(1, desc.height >> (i + 1));
                Allocate(ref blur[i], small, Half, i == 0 ? "_GenericBlur0" : "_GenericBlur1", FilterMode.Bilinear);
            }
            if (changed) lastCamera = null;
            ConfigureTarget(data.cameraData.renderer.cameraColorTargetHandle, data.cameraData.renderer.cameraDepthTargetHandle);
        }

        void Draw(CommandBuffer cmd, int pass)
        {
            cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3);
        }

        // URP 14 ForwardLights.SetupAdditionalLightConstants 按可见光顺序写数组并跳过主灯。
        // 只移除重建工程专用于角色投影的光源。原生主灯与所有附加光都按逐像素交集筛选。
        void BindLightMasks(CommandBuffer cmd, ref RenderingData data)
        {
            var lights = data.lightData.visibleLights;
            Vector4 main = Vector4.zero;
            int indexInBuffer = 0;
            uint attached = 0;
            for (int i = 0; i < lights.Length; ++i)
            {
                var light = lights[i].light;
                uint mask = !light || light == actorShadow ? 0u : unchecked((uint)light.renderingLayerMask);
                if (i == data.lightData.mainLightIndex)
                    main = LayerWords(mask);
                else if (indexInBuffer < lightMasks.Length)
                {
                    // 原始点光和聚光已交由独立模板体积绘制，不能再走 Forward+。
                    if (GenericPunctual.Owns(light) && (light.type == LightType.Spot || light.type == LightType.Point))
                        mask = 0;
                    lightMasks[indexInBuffer++] = LayerWords(mask);
                    attached |= mask;
                }
#if UNITY_EDITOR
                if(light && GenericSubmitTrace.Active!=null)
                {
                    bool isMain=i==data.lightData.mainLightIndex;
                    int slot=i-(data.lightData.mainLightIndex>=0 && i>data.lightData.mainLightIndex?1:0);
                    GenericSubmitTrace.Active.Mask(data.cameraData.camera,light,isMain,isMain?-1:slot,isMain||slot<lightMasks.Length?mask:0u);
                }
#endif
            }
            cmd.SetGlobalVector("_GenericMainMask", main);
            cmd.SetGlobalVectorArray("_GenericLightMasks", lightMasks);
            if (requestedQA.Contains(frame))
                Debug.Log($"[GenericDeferredQA] frame={frame} mainMaskLow={main.x} lights={indexInBuffer} combinedMask={attached}");
        }

        void Target(CommandBuffer cmd, RTHandle rt, int pass, int mip = 0)
        {
            CoreUtils.SetRenderTarget(cmd, rt, ClearFlag.None, mip);
            cmd.SetViewport(new Rect(0, 0, Math.Max(1, rt.rt.width >> mip), Math.Max(1, rt.rt.height >> mip)));
            Draw(cmd, pass);
        }

        void HiZ(CommandBuffer cmd)
        {
            cmd.SetGlobalVector("_GenericHalf", halfSize);
            cmd.SetGlobalInt("_GenericMaxDepthMip", depthLevels - 1);
            Target(cmd, depth, HalfDepth);
            cmd.SetGlobalTexture("_GenericHiZ", depth.nameID);
            for (int level = 1; level < depthLevels; ++level)
            {
                cmd.SetGlobalInt("_GenericSrcMip", level - 1);
                Target(cmd, pyramidTemp, Reduce, level);
                cmd.CopyTexture(pyramidTemp.nameID, 0, level, depth.nameID, 0, level);
            }
        }

        void Occlusion(CommandBuffer cmd, bool continuous)
        {
            if(!UseGTAO)
            {
                // Direct lights still need main shadow R even with occlusion disabled.
                cmd.SetGlobalInt("_GenericHasAO",0);
                cmd.SetGlobalTexture("_GenericAOPrev",aoHistory[index].nameID);
                Target(cmd,aoResult,15);
                cmd.SetGlobalTexture("_GenericAO",aoResult.nameID);
                aoRendered=false;return;
            }
            cmd.SetGlobalInt("_GenericHasAO", 1);
            if (screenAO)
            {
                cmd.SetGlobalTexture("_GenericAO", screenAO);
                aoRendered = false;
                return;
            }
            bool valid = continuous && aoRendered;
            phase = valid ? (phase + 1) % (rotation.Length * offsets.Length) : 0;
            cmd.SetGlobalVector("_GenericAOPhase", new Vector4(rotation[phase % rotation.Length] / 6f,
                offsets[phase / rotation.Length] / 4f, 0, 0));
            cmd.SetGlobalInt("_GenericHasHistory", valid ? 1 : 0);
            cmd.SetGlobalMatrix("_GenericPreviousVP", lastVP);
            Target(cmd, aoRaw, 11);
            cmd.SetGlobalTexture("_GenericAOInput", aoRaw.nameID);
            Target(cmd, aoTemp, 12);
            cmd.SetGlobalTexture("_GenericAOInput", aoTemp.nameID);
            Target(cmd, aoRaw, 13);
            cmd.SetGlobalTexture("_GenericAOInput", aoRaw.nameID);
            cmd.SetGlobalTexture("_GenericAOPrev", aoHistory[index ^ 1].nameID);
            Target(cmd, aoHistory[index], 14);
            cmd.SetGlobalTexture("_GenericAOPrev", aoHistory[index].nameID);
            Target(cmd, aoResult, 15);
            cmd.SetGlobalTexture("_GenericAO", aoResult.nameID);
            aoRendered = true;
            if (!requestedQA.Contains(frame)) return;
            int number = frame;
            aoReadbackQueued = true;
            cmd.RequestAsyncReadback(aoResult.rt, 0, request =>
            {
                if (request.hasError) { Debug.LogWarning("[GenericAO] 读回失败"); return; }
                var bytes = request.GetData<byte>();
                if (!string.IsNullOrEmpty(layerQA))
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(layerQA, $"f{number:D4}-ao.rg8"), bytes.ToArray());
                int affected = 0, minimum = 255, sum = 0;
                for (int i = 1; i < bytes.Length; i += 2)
                {
                    int g = bytes[i];
                    if (g < 255) ++affected;
                    minimum = Math.Min(minimum, g);
                    sum += 255 - g;
                }
                Debug.Log($"[GenericDeferredQA] frame={number} channel=AO pixels={bytes.Length/2} affected={affected} minG={minimum} deficit={sum}");
            });
        }

        void Reflection(CommandBuffer cmd, RTHandle color, bool continuous, Camera camera)
        {
            if(!UseSSR){cmd.SetGlobalTexture("_GenericReflection",Texture2D.blackTexture);return;}
            int prev = index ^ 1;
            if (!continuous) Blitter.BlitCameraTexture(cmd, color, radiance[index], 0, true);
            cmd.SetGlobalInt("_GenericHasHistory", continuous ? 1 : 0);
            cmd.SetGlobalMatrix("_GenericPreviousVP", lastVP);
            cmd.SetGlobalTexture("_GenericRadiance", radiance[continuous ? prev : index].nameID);
            cmd.SetGlobalTexture("_GenericHistory", history[prev].nameID);
            if(!planar.Draw(cmd,camera,trace,material,actors,microphone,frame))
                Target(cmd, trace, Trace);
            cmd.SetGlobalTexture("_GenericTrace", trace.nameID);
            CaptureLight(cmd,trace,"trace");
            CaptureLight(cmd,radiance[continuous?prev:index],"source");
            Target(cmd, resolved, Resolve);
            CaptureLight(cmd,resolved,"resolved");
            cmd.SetGlobalTexture("_GenericResolved", resolved.nameID);
            Target(cmd, history[index], Taa);
            for (int i = 0; i < 2 && i + 1 < depthLevels; ++i)
            {
                // B 78ed1b3e CB0[134]，以目标像素为单位的 18/13、42/13 两对采样偏移。
                float dx = 1f / blur[i].rt.width, dy = 1f / blur[i].rt.height;
                cmd.SetGlobalVector("_GenericTaps", new Vector4(0, dy * (18f/13), 0, dy * (42f/13)));
                cmd.SetGlobalInt("_GenericSrcMip", i);
                cmd.SetGlobalTexture("_GenericBlurInput", history[index].nameID);
                Target(cmd, blur[i], Blur);
                cmd.SetGlobalVector("_GenericTaps", new Vector4(dx * (18f/13), 0, dx * (42f/13), 0));
                cmd.SetGlobalInt("_GenericSrcMip", 0);
                cmd.SetGlobalTexture("_GenericBlurInput", blur[i].nameID);
                Target(cmd, history[index], Blur, i + 1);
            }
            cmd.SetGlobalTexture("_GenericReflection", history[index].nameID);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var renderer = data.cameraData.renderer;
            var color = lighting;
            var dsv=geometry.stageDepth;
            var camera = data.cameraData.camera;
            bool continuous = lastCamera == camera && lastEngineClock == engineClock && historyIndex == lastIndex + 1 && lastRevision == historyRevision;
            var cmd = CommandBufferPool.Get();
            try
            {
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"DeferredLighting");
#endif
                geometry.BindBuffers(cmd);
                BindLightMasks(cmd, ref data);
                AtlasTiles = atlas.Apply(cmd, sky);
                // The forward camera prepass cannot see a custom GBuffer LightMode.
                // Resolve the actual DSV after both geometry paths for cold and warm traces.
                cmd.SetGlobalTexture("_GenericStageDSV",dsv.nameID);
                Target(cmd,sceneDepth,16);
                cmd.SetGlobalTexture("_CameraDepthTexture",sceneDepth.nameID);
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"HiZ");
#endif
                HiZ(cmd);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"HiZ");
                GpuCost.Begin(cmd,"GTAO");
#endif
                Occlusion(cmd, continuous);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"GTAO");
#endif
                cmd.SetGlobalInt("_GenericCookieCount", emissionCount);
                if (emissionCount > 0)
                {
                    Array.Copy(emissionPositions, cookies, emissionCount);
                    cmd.SetGlobalVectorArray("_GenericCookiePositions", cookies);
                }
                CoreUtils.SetRenderTarget(cmd,color,dsv,ClearFlag.Color,Color.clear);
                Draw(cmd, Base);
                if (!TrueLive.All001.GenericTemporalAA.ActiveProjection(camera,out var stableVP,out var jitterUV))
                    stableVP=data.cameraData.GetGPUProjectionMatrix()*data.cameraData.GetViewMatrix();
                cmd.SetGlobalMatrix("_SSRStableVP",stableVP);
                cmd.SetGlobalMatrix("_SSRLastStableVP",continuous ? lastStableVP : stableVP);
                cmd.SetGlobalVector("_SSRHistoryOffset",continuous ? new Vector4(lastJitter.x,lastJitter.y,0,0) : Vector4.zero);
                if (continuous)
                {
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"SSR");
#endif
                    Reflection(cmd, color, true,camera);
                    CoreUtils.SetRenderTarget(cmd, color, dsv);
                    Draw(cmd, Specular);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"SSR");
#endif
                }
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"Lighting");
#endif
                Draw(cmd, Diffuse);
                CaptureLight(cmd, color, "indirect");
                Draw(cmd, Direct);
                CaptureLight(cmd, color, "sun");
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"Punctual");
#endif
                GenericPunctual.Draw(cmd, ref data);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"Punctual");
                GpuCost.End(cmd,"Lighting");
#endif
                CaptureLight(cmd, color, "punctual");
                if (!continuous)
                {
                    // 冷启动没有上一帧的受光结果。沿用当前帧非镜面颜色解析 SSR，最后加法合入 PS464。
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"SSR");
#endif
                    Reflection(cmd, color, false,camera);
                    CoreUtils.SetRenderTarget(cmd, color, dsv);
                    Draw(cmd, Specular);
#if !UNITY_EDITOR
                GpuCost.End(cmd,"SSR");
#endif
                }
                // ResolveReflection t2 is the previous lit stage, before forward actor composition.
                // Store the matching color for the stage-only depth pyramid, then advance the pair.
                Blitter.BlitCameraTexture(cmd, color, radiance[index], 0, true);
                cmd.SetGlobalTexture("_StageLit",color.nameID);
                CoreUtils.SetRenderTarget(cmd,renderer.cameraColorTargetHandle,renderer.cameraDepthTargetHandle);
                Draw(cmd,17);
                cmd.SetGlobalTexture("_GenericStageDSV",renderer.cameraDepthTargetHandle.nameID);
                Target(cmd,sceneDepth,16);
                cmd.SetGlobalTexture("_CameraDepthTexture",sceneDepth.nameID);
                CoreUtils.SetRenderTarget(cmd,renderer.cameraColorTargetHandle,renderer.cameraDepthTargetHandle);
                if (!MonitorCapture && requestedQA.Remove(frame))
                {
                    geometry.Capture(cmd, frame);
                    atlas.Capture(cmd, frame);
                    Observe(cmd, trace, frame, "traceWeight", 2);
                    Observe(cmd, history[index], frame, "reflectionAlpha", 3);
                    Debug.Log($"[GenericDeferredQA] frame={frame} history={continuous} screenAO={HasScreenAO} tiles={AtlasTiles}");
                }
#if !UNITY_EDITOR
                GpuCost.End(cmd,"DeferredLighting");
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("LightCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("LightCommands",-1);
#endif
                lastVP = data.cameraData.GetGPUProjectionMatrix() * data.cameraData.GetViewMatrix();
                lastStableVP=stableVP;
                lastJitter=jitterUV;
                lastCamera = camera;
                lastRevision = historyRevision;
                lastIndex = historyIndex;
                lastEngineClock = engineClock;
                index ^= 1;
                ++RenderedFrames;
                if (continuous) ++ContinuousFrames;
            }
            finally { CommandBufferPool.Release(cmd); }
        }

        public void Dispose()
        {
            if (aoReadbackQueued) AsyncGPUReadback.WaitAllRequests();
            atlas.Dispose();
            depth?.Release();sceneDepth?.Release();
            pyramidTemp?.Release();
            lighting?.Release();
            planar.Dispose();
            trace?.Release();
            resolved?.Release();
            aoRaw?.Release();
            aoTemp?.Release();
            aoResult?.Release();
            foreach (var rt in aoHistory) rt?.Release();
            foreach (var rt in history) rt?.Release();
            foreach (var rt in radiance) rt?.Release();
            foreach (var rt in blur) rt?.Release();
        }
    }

    // B.programs 283e162 的 b3 分为 64 组上下界、中心和 64×7 个八面体 ST。
    sealed class GenericProbeAtlas
    {
        const int W = 1024, H = 512, MaxProbes = 64, Levels = 7;
        readonly Vector4[] upper = new Vector4[MaxProbes], lower = new Vector4[MaxProbes],
                           centers = new Vector4[MaxProbes], st = new Vector4[MaxProbes * Levels];
        readonly Rect[] tiles = new Rect[MaxProbes * Levels];
        RTHandle rt;
        int count, tileCount, appliedRevision = -1;
        bool dirty;

        static Texture TextureOf(ReflectionProbe p) => p.bakedTexture ? p.bakedTexture : p.customBakedTexture;

        public void Setup(RenderTextureDescriptor desc, ReflectionProbe[] items, int rev)
        {
            desc.width = W;
            desc.height = H;
            bool allocated = Allocate(ref rt, desc, Half, "_GenericProbeAtlas", FilterMode.Bilinear);
            if (!allocated && appliedRevision == rev) return;
            count = Math.Min(MaxProbes, items.Length);
            if (items.Length > MaxProbes)
                Debug.LogWarning("场馆探针超过 PS464 的 64 个槽位，已按优先级截断");
            // 每行容纳一个探针的各级；128 面宽时首级 512，边界各留一像素。
            int row = H;
            while ((H / row) * (W / (2 * row)) < count) row >>= 1;
            int across = W / (2 * row);
            tileCount = 0;
            for (int i = 0; i < count; ++i)
            {
                var p = items[i];
                Texture cube = TextureOf(p);
                int edge = Math.Min(row, cube.width * 4);
                int levels = Math.Min(Levels, Math.Min(cube.mipmapCount, Mathf.FloorToInt(Mathf.Log(edge, 2)) - 1));
                levels = Math.Max(1, levels);
                Vector3 pos = p.transform.position;
                var bounds = new Bounds(pos + p.center, p.size);
                upper[i] = bounds.max;
                upper[i].w = p.blendDistance;
                lower[i] = bounds.min;
                centers[i] = pos;
                centers[i].w = p.boxProjection ? levels : -levels;
                int x = i % across * 2 * row, y = i / across * row;
                for (int j = 0; j < levels; ++j)
                {
                    int k = i * Levels + j;
                    tiles[k] = new Rect(x, y, edge, edge);
                    st[k] = new Vector4((edge - 2f) / W, (edge - 2f) / H, (x + 1f) / W, (y + 1f) / H);
                    x += edge;
                    edge >>= 1;
                    ++tileCount;
                }
            }
            dirty = true;
            appliedRevision = rev;
        }

        public int Apply(CommandBuffer cmd, Cubemap skybox)
        {
            if (dirty)
            {
                CoreUtils.SetRenderTarget(cmd, rt, ClearFlag.Color, Color.clear);
                for (int i = 0; i < count; ++i)
                {
                    var p = probes[i];
                    for (int j = 0; j < Mathf.Abs(centers[i].w); ++j)
                    {
                        var tile = tiles[i * Levels + j];
                        var scaleBias = new Vector4(tile.width / W, tile.height / H, tile.x / W, tile.y / H);
                        if (!SystemInfo.graphicsUVStartsAtTop) scaleBias.w = 1 - scaleBias.y - scaleBias.w;
                        var size = new Vector2(tile.width - 2, tile.height - 2);
                        // B 01497755 正是 CoreBlit 的 BLIT_DECODE_HDR 变体。
                        Blitter.BlitCubeToOctahedral2DQuadWithPadding(cmd, TextureOf(p), size,
                            scaleBias, j, true, 2, p.textureHDRDecodeValues);
                    }
                }
                dirty = false;
            }
            cmd.SetGlobalInt("_GenericProbeCount", count);
            cmd.SetGlobalVectorArray("_GenericProbeUpper", upper);
            cmd.SetGlobalVectorArray("_GenericProbeLower", lower);
            cmd.SetGlobalVectorArray("_GenericProbeCenter", centers);
            cmd.SetGlobalVectorArray("_GenericProbeST", st);
            cmd.SetGlobalTexture("_GenericProbeAtlas", rt.nameID);
            cmd.SetGlobalInt("_GenericHasSky", skybox ? 1 : 0);
            if (skybox) cmd.SetGlobalTexture("_GenericSky", skybox);
            return tileCount;
        }

        public void Capture(CommandBuffer cmd, int number) { Observe(cmd, rt, number, "atlas", 4); }
        public void Dispose() { rt?.Release(); }
    }
}

