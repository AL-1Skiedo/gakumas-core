using System;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // 编辑器只绑定一次，运行时每台相机只保留当前帧，无逐帧纹理字典。
    public sealed class GenericPostFeature : ScriptableRendererFeature
    {
        public Action<CommandBuffer,RenderTexture,GenericPostFrame> Observe;
#if UNITY_EDITOR
        // A diagnostic owner may request a second Uber draw on the same immutable
        // scene, bloom and LUT. The draw has its own constants and never writes display.
        public static Action<CommandBuffer,Material,GenericPostFrame,RenderTexture> InspectUber;
#endif
        GenericPostFrame current;
        Camera camera;
        Renderer[] actors;
        Renderer mic;
        ComputeShader shader;
        int kernel;
        FogPass fog;
        LensPass lens;
        MotionPass motion;
        GakumasVLBloomPass bloom;
        GenericBloomPass variableBloom;
        NativePost4 post4;
        public void BindDof(AssetBundle bundle)
        {
            if(lens==null)lens=new LensPass(this);
            lens.BindMrt(bundle);
        }
        public void BindPost4(GenericVolumeProgram program,AssetBundle bundle)
        {
            if(post4!=null)throw new InvalidOperationException("Duplicate native post binding");
            post4=new NativePost4(program,bundle);
        }
        public void Post4Time(double seconds)
        {
            if(post4!=null)post4.SampleSeconds=(float)seconds;
        }
        bool Streak => post4!=null && post4.StarType!=0;
        bool UseVariableBloom => Streak || current.BloomIterations!=GenericBloomPass.LegacyIterations;
        Texture BloomOutput => UseVariableBloom ? variableBloom.Output : (Texture)bloom.Output;
        GradePass grade;

        public void Bind(ComputeShader source)
        {
            if (!source || !SystemInfo.supportsComputeShaders || !SystemInfo.supports3DTextures)
                throw new NotSupportedException("KBuild 需要 Compute 和 Texture3D");
            shader=source;
            kernel=shader.FindKernel("KBuild");
            shader.GetKernelThreadGroupSizes(kernel,out uint x,out uint y,out uint z);
            if (x!=4 || y!=4 || z!=4) throw new InvalidDataException("KBuild 线程组不匹配");
        }

        public void Select(Camera main, Renderer[] renderers, Renderer microphone, GenericPostFrame frame)
        {
            camera=main; actors=renderers; mic=microphone; current=frame;
            GenericPlanarReflection.SetFog(frame.Fog,frame.ColorFog,frame.Sphere,frame.ColorSphere);
        }

        public override void Create()
        {
            // Unity 在创建 ScriptableObject 及建立实际管线时都可能调用 Create。
            if (fog==null) fog=new FogPass(this);
            if (lens==null) lens=new LensPass(this);
            if (bloom==null) bloom=new GakumasVLBloomPass();
            if (grade==null) grade=new GradePass(this);
        }

#if !UNITY_EDITOR
        // The legacy pass is frozen. Bracket it at the same render event.
        GenericDeferredFeature.GpuBoundaryPass legacyBegin,legacyEnd;
#endif
        public override void AddRenderPasses(ScriptableRenderer renderer,ref RenderingData data)
        {
            if (current==null || !GenericDeferredFeature.IsView(data.cameraData.camera,camera)) return;
            if (data.cameraData.postProcessEnabled || data.cameraData.cameraTargetDescriptor.msaaSamples!=1)
                throw new InvalidOperationException("VL 后期与内置后期、MSAA 互斥");
            var target=data.cameraData.cameraTargetDescriptor;
            current.SetBloomRaster(target.width,target.height);
            renderer.EnqueuePass(fog);
            if (current.DoF) renderer.EnqueuePass(lens);
            if(current.MotionActive && GenericTemporalAA.HasMotion(data.cameraData.camera,current.Number))
            {
                if(motion==null)motion=new MotionPass(this);
                renderer.EnqueuePass(motion);
            }
            if(current.Preview?.Bloom!=false)
            {
                if(UseVariableBloom)
                {
                    if(variableBloom==null) variableBloom=new GenericBloomPass();
                    variableBloom.Select(current.bloom,current.BloomIterations,Streak?post4:null);
                    renderer.EnqueuePass(variableBloom);
                }
                else
                {
                    bloom.Select(current.bloom);
#if !UNITY_EDITOR
                    if(GpuCost.Active)
                    {
                        if(legacyBegin==null)
                        {
                            legacyBegin=new GenericDeferredFeature.GpuBoundaryPass("VLBloom",true,bloom.renderPassEvent);
                            legacyEnd=new GenericDeferredFeature.GpuBoundaryPass("VLBloom",false,bloom.renderPassEvent);
                        }
                        renderer.EnqueuePass(legacyBegin);
                    }
#endif
                    renderer.EnqueuePass(bloom);
#if !UNITY_EDITOR
                if(GpuCost.Active) renderer.EnqueuePass(legacyEnd);
#endif
                }
            }
            renderer.EnqueuePass(grade);
        }

        protected override void Dispose(bool disposing)
        {
            grade?.Dispose(); grade=null;
            variableBloom?.Dispose(); variableBloom=null;
            post4?.Dispose(); post4=null;
            bloom?.Dispose(); bloom=null;
            motion?.Dispose(); motion=null;
            lens?.Dispose(); lens=null;
            fog?.Dispose(); fog=null;
            GenericTemporalAA.Dispose();
            current=null; camera=null; actors=null; mic=null; Observe=null;
        }

        abstract class Pass : ScriptableRenderPass, IDisposable
        {
            protected readonly GenericPostFeature owner;
            protected readonly Material material;
            protected GenericPostFrame Frame => owner.current;
            protected Pass(GenericPostFeature feature,string name,int offset,ScriptableRenderPassInput input)
            {
                owner=feature;
                var source=Shader.Find(name);
                if (!source || !source.isSupported) throw new InvalidOperationException("后期着色器不可用 " + name);
                material=CoreUtils.CreateEngineMaterial(source);
#if !UNITY_EDITOR
                StudioResources.Mat(name,material);
#endif
                renderPassEvent=(RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing+offset);
                ConfigureInput(input);
            }
            protected static RenderTextureDescriptor ColorOnly(RenderTextureDescriptor desc)
            {
                desc.depthBufferBits=0;
                desc.depthStencilFormat=GraphicsFormat.None;
                desc.msaaSamples=1;
                desc.useMipMap=desc.autoGenerateMips=desc.bindMS=desc.useDynamicScale=false;
                return desc;
            }
            protected static void Allocate(ref RTHandle rt,RenderTextureDescriptor desc,string name,
                FilterMode filter=FilterMode.Bilinear)
            {
#if !UNITY_EDITOR
                if(RenderingUtils.ReAllocateIfNeeded(ref rt,desc,filter,TextureWrapMode.Clamp,name:name))StudioResources.Rt(name,rt.rt);
#else
                RenderingUtils.ReAllocateIfNeeded(ref rt,desc,filter,TextureWrapMode.Clamp,name:name);
#endif
            }
            public virtual void Dispose() { CoreUtils.Destroy(material); }
        }

        sealed class FogPass : Pass
        {
            RTHandle mask, transparent, halfDepth, sampledDepth, opaque, composite, distortion;
            readonly Material apply;
            readonly string qa = Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_LAYER_QA");
            readonly System.Collections.Generic.HashSet<int> captured = new System.Collections.Generic.HashSet<int>();

            // 仅验收时读回同一个 HDR 目标相邻绘制的实际写入，不参与实时求值。
            void ReadLayer(CommandBuffer cmd, RenderTexture color, string stage, int frame)
            {
                var path = Path.Combine(qa, $"f{frame:D4}-{stage}.rgba16f");
                cmd.RequestAsyncReadback(color, 0, GraphicsFormat.R16G16B16A16_SFloat, request =>
                {
                    if (request.hasError) { Debug.LogError("[GenericLayerQA] " + path); return; }
                    File.WriteAllBytes(path, request.GetData<byte>().ToArray());
                });
            }
            internal FogPass(GenericPostFeature owner) :
                base(owner,"Hidden/Gakumas/DeferredFog",-2,ScriptableRenderPassInput.Depth)
            {
                apply=CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Transparent"));
#if !UNITY_EDITOR
                StudioResources.Mat("Post.Transparent",apply);
#endif
            }
            public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
            {
                var desc=ColorOnly(data.cameraData.cameraTargetDescriptor);
                // GPA P5261 pass 254、258、269 的全分辨率颜色均为 DXGI 26。
                desc.graphicsFormat=GraphicsFormat.B10G11R11_UFloatPack32;
                Allocate(ref opaque,desc,"GenericOpaqueHDR");
                Allocate(ref composite,desc,"GenericCompositeHDR");
                desc.graphicsFormat=GraphicsFormat.R8_UNorm;
                Allocate(ref mask,desc,"GenericActorCoverage",FilterMode.Point);
                desc.width=Math.Max(1,desc.width >> 1);
                desc.height=Math.Max(1,desc.height >> 1);
                desc.graphicsFormat=GraphicsFormat.R16G16B16A16_SFloat;
                Allocate(ref transparent,desc,"GenericTransparent");
                if(GenericTransparentDraw.HasOffsets)
                {
                    desc.graphicsFormat=GraphicsFormat.R16G16_SFloat;
                    Allocate(ref distortion,desc,"GenericDistortion");
                }
                desc.graphicsFormat=GraphicsFormat.R32_SFloat;
                Allocate(ref sampledDepth,desc,"GenericTransparentDepthCopy",FilterMode.Point);
                desc.graphicsFormat=GraphicsFormat.None;
                desc.depthStencilFormat=GraphicsFormat.D32_SFloat;
                Allocate(ref halfDepth,desc,"GenericTransparentDepth",FilterMode.Point);
            }
            void Cover(CommandBuffer cmd,Renderer renderer)
            {
                if (!renderer || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy) return;
                var slots=renderer.sharedMaterials;
                for (int i=0;i<slots.Length;++i)
                {
                    if (!slots[i]) continue;
                    cmd.DrawRenderer(renderer,material,i,1);
                    if (slots[i].FindPass("Outline")>=0 && slots[i].GetShaderPassEnabled("Outline"))
                        cmd.DrawRenderer(renderer,material,i,2);
                }
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data)
            {
                var renderer=data.cameraData.renderer;
                var cmd=CommandBufferPool.Get("Generic Deferred Fog");
                try
                {
                    // 只清单通道覆盖掩码，自始至终保留相机深度和模板。
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"Fog");
#endif
                    CoreUtils.SetRenderTarget(cmd,mask,renderer.cameraDepthTargetHandle,ClearFlag.Color,Color.clear);
                    if (owner.actors!=null) foreach (Renderer actor in owner.actors) Cover(cmd,actor);
                    Cover(cmd,owner.mic);
                    Blitter.BlitCameraTexture(cmd,renderer.cameraColorTargetHandle,opaque);
                    bool inspect = !string.IsNullOrEmpty(qa) && !GenericDeferredFeature.MonitorCapture && captured.Add(Frame.Number);
                    if (inspect) ReadLayer(cmd,opaque.rt,"beforeFog",Frame.Number);
                    CoreUtils.SetRenderTarget(cmd,opaque,renderer.cameraDepthTargetHandle);
                    material.SetVector("_GakumasNativeFogParams",Frame.Fog);
                    material.SetVector("_GakumasNativeFogColor",Frame.ColorFog);
                    material.SetVector("_GakumasNativeFogSphere",Frame.Sphere);
                    material.SetVector("_GakumasNativeFogSphereColor",Frame.ColorSphere);
                    cmd.SetGlobalTexture("_GakumasNativeFogActorMask",mask.nameID);
                    if(Frame.Preview?.Fog!=false)
                    {
                        cmd.DrawProcedural(Matrix4x4.identity,material,0,MeshTopology.Triangles,3);
                        if(Frame.Preview!=null)Frame.Preview.DrewFog=true;
                    }
                    // P2594 / P5261。冻结的雾着色器合成后按源顺序绘制，深度仍绑定本机位。
                    var camera = data.cameraData.camera;
                    var target = opaque.rt;
                    if (inspect) ReadLayer(cmd,target,"fog",Frame.Number);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"Fog");
                    GpuCost.Begin(cmd,"Transparent");
#endif
                    GenericTransparentDraw.Arches(cmd,camera,Frame);
                    if (inspect) ReadLayer(cmd,target,"arches",Frame.Number);
                    // 823361897 的 ClearRTV 为 (0,0,0,1)，alpha 保留背景透射率。
                    // 透明合成和 PS73 共用与 DSV 同一采样位置的深度，不复用反射的最大深度。
                    CoreUtils.SetRenderTarget(cmd,sampledDepth,halfDepth);
                    cmd.DrawProcedural(Matrix4x4.identity,apply,0,MeshTopology.Triangles,3);
                    cmd.SetGlobalTexture("_GenericTransparentDepth",sampledDepth.nameID);
                    if(inspect)
                    {
                        string path=Path.Combine(qa,$"f{Frame.Number:D4}-depth.r32");
                        cmd.RequestAsyncReadback(sampledDepth.rt,0,request =>
                        {
                            if(request.hasError) { Debug.LogError("[GenericLayerQA] "+path); return; }
                            File.WriteAllBytes(path,request.GetData<byte>().ToArray());
                        });
                    }
                    bool refract=GenericTransparentDraw.HasOffsets;
                    cmd.SetGlobalInt("_GenericHasDistortion",refract?1:0);
                    if(refract)
                    {
                        CoreUtils.SetRenderTarget(cmd,distortion,halfDepth,ClearFlag.Color,Color.clear);
                        GenericTransparentDraw.Distortion(cmd,camera,Frame.Number);
                        cmd.SetGlobalTexture("_GenericDistortion",distortion.nameID);
                    }
                    else cmd.SetGlobalTexture("_GenericDistortion",Texture2D.blackTexture);
                    CoreUtils.SetRenderTarget(cmd,transparent,halfDepth,ClearFlag.Color,Color.black);
                    target=transparent.rt;
                    GenericTransparentDraw.Particles(cmd,camera);
                    if (inspect) ReadLayer(cmd,target,"particles",Frame.Number);
                    if(Frame.Preview?.Beams!=false)
                    {
#if !UNITY_EDITOR
                        GpuCost.Begin(cmd,"Beams");
#endif
                        GenericBeams.Draw(cmd,camera);
#if !UNITY_EDITOR
                        GpuCost.End(cmd,"Beams");
#endif
                        if(Frame.Preview!=null)Frame.Preview.DrewBeams=true;
                    }
                    if (inspect) ReadLayer(cmd,target,"beam",Frame.Number);
                    // 计算阶段以 SRV 读取当前深度，暂时解除 DSV，绘制后还原。
                    CoreUtils.SetRenderTarget(cmd,transparent);
                    if(Frame.Preview?.Flares!=false)
                    {
#if !UNITY_EDITOR
                        GpuCost.Begin(cmd,"Flares");
#endif
                        GenericFlares.Draw(cmd,camera,renderer.cameraDepthTargetHandle.rt,Frame.Preview?.FlareOpacity ?? 1);
#if !UNITY_EDITOR
                        GpuCost.End(cmd,"Flares");
#endif
                        if(Frame.Preview!=null)Frame.Preview.DrewFlares=true;
                    }
                    if (inspect) ReadLayer(cmd,target,"flare",Frame.Number);
                    CoreUtils.SetRenderTarget(cmd,composite);
                    cmd.SetGlobalTexture("_GenericTransparent",transparent.nameID);
                    cmd.SetGlobalTexture("_GenericOpaqueHDR",opaque.nameID);
                    cmd.DrawProcedural(Matrix4x4.identity,apply,1,MeshTopology.Triangles,3);
                    if (inspect) ReadLayer(cmd,composite.rt,"composite",Frame.Number);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"Transparent");
                    GpuCost.Begin(cmd,"TAA");
#endif
                    var antialiased=GenericTemporalAA.Resolve(cmd,camera,Frame.Number,composite,opaque,
                        renderer.cameraDepthTargetHandle,owner.actors,owner.mic);
                    if (inspect) ReadLayer(cmd,antialiased.rt,"taa",Frame.Number);
                    Blitter.BlitCameraTexture(cmd,antialiased,renderer.cameraColorTargetHandle);
                    CoreUtils.SetRenderTarget(cmd,renderer.cameraColorTargetHandle,renderer.cameraDepthTargetHandle);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"TAA");
#endif
#if !UNITY_EDITOR
                    CpuPassCost.Mark("FogTAACommands",1);
#endif
                    context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                    CpuPassCost.Mark("FogTAACommands",-1);
#endif
                }
                finally { CommandBufferPool.Release(cmd); }
            }
            public override void Dispose()
            {
                mask?.Release();
                transparent?.Release();
                distortion?.Release();
                halfDepth?.Release();
                sampledDepth?.Release();
                opaque?.Release();
                composite?.Release();
                CoreUtils.Destroy(apply);
                base.Dispose();
            }
        }

        sealed class LensPass : Pass
        {
            readonly Vector4[] kernel=new Vector4[21];
            RTHandle sharp,a,b,near,mask4,mask8,resolved;
            Material mrt;
            RTHandle coc,encoded,halfNear1,quarterFar0,quarterNear0,quarterFar1,quarterNear1;
            readonly RenderTargetIdentifier[] targets=new RenderTargetIdentifier[2];
            readonly string qa=Environment.GetEnvironmentVariable("GAKUMAS_DOF_QA");
            readonly string qaFrame=Environment.GetEnvironmentVariable("GAKUMAS_DOF_QA_FRAME");
            bool recorded,checkedMrt;
            const GraphicsFormat Wide=GraphicsFormat.R16G16B16A16_SFloat;
            static readonly string[] PassNames={
                "CalcCoc","CalcBokehCoc","Coc Reprojection","Inflate Coc First","Inflate Coc Second",
                "DownsampleMRT","Downsample2MRT","BlurFirstMRT","BlurSecondMRT","BlurFirst2MRT","UpsampleMRT","ApplyMRT",
                "Bokeh Depth Of Field Prefilter","Bokeh Depth Of Field Blur","Bokeh Depth Of Field Flood Fill",
                "Bokeh Depth Of Field Post Blur","Bokeh Depth Of Field Composite"};
            internal void BindMrt(AssetBundle bundle)
            {
                if(!bundle || mrt)throw new InvalidDataException("Invalid DOF asset binding");
                var source=bundle.LoadAsset<Shader>("native/dof.shader");
                if(!source || source.name!="Hidden/VL/PostEffect/DOF")
                    throw new InvalidDataException("DOF shader source mismatch");
                mrt=CoreUtils.CreateEngineMaterial(source);
#if !UNITY_EDITOR
                StudioResources.Mat("Post.MRT",mrt);
#endif
            }
            void SetupMrt(RenderTextureDescriptor desc)
            {
                if(!checkedMrt)
                {
                    if(!mrt || !mrt.shader.isSupported || mrt.passCount!=PassNames.Length ||
                        SystemInfo.supportedRenderTargetCount<2 || SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11)
                        throw new NotSupportedException("VLDOF native MRT requires the original D3D11 shader and two targets");
                    for(int p=0;p<PassNames.Length;p++)
                        if(!string.Equals(mrt.GetPassName(p),PassNames[p],StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("DOF pass "+p+" "+mrt.GetPassName(p));
                    if(material.passCount!=12 || !string.Equals(material.GetPassName(11),"EncodeAdditional",StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Missing VLDOF seed pass");
                    checkedMrt=true;
                    Debug.Log("[VLDOFSource] pathID=79 shader="+mrt.shader.name+" passes="+mrt.passCount+
                        " bundle="+GenericVolumeProgram.ExpectedDofDigest);
                }
                if(desc.width<4 || desc.height<4 || desc.dimension!=TextureDimension.Tex2D || desc.volumeDepth!=1)
                    throw new NotSupportedException("VLDOF 2D target dimensions");
                // These flags are diagnostic. The mandatory proof is an allocated,
                // created resource whose actual format and dimensions exactly match.
                bool audit=!string.IsNullOrEmpty(qa);
                void Target(ref RTHandle buffer,GraphicsFormat f,string label,FilterMode mode=FilterMode.Bilinear)
                {
                    bool render=SystemInfo.IsFormatSupported(f,GraphicsFormatUsage.Render);
                    bool sample=SystemInfo.IsFormatSupported(f,GraphicsFormatUsage.Sample);
                    if(audit || !render || !sample)
                        Debug.Log($"[VLDOFRequest] frame={Frame.Number} label={label} format={f} render={render} sample={sample} size={desc.width}x{desc.height}");
                    desc.graphicsFormat=f;
                    Allocate(ref buffer,desc,label,mode);
                    var actual=buffer?.rt;
                    if(!actual)throw new InvalidDataException("VLDOF missing target "+label);
                    bool ready=actual.IsCreated() || actual.Create();
                    var held=actual.descriptor;
                    bool created=ready && actual.IsCreated();
                    if(audit || !render || !sample || !created || actual.graphicsFormat!=f)
                        Debug.Log($"[VLDOFTarget] frame={Frame.Number} label={label} requested={f} render={render} sample={sample} created={created} actual={actual.graphicsFormat} descriptor={held.graphicsFormat} size={actual.width}x{actual.height} msaa={actual.antiAliasing} dimension={actual.dimension} slices={actual.volumeDepth} filter={actual.filterMode}");
                    if(!created || actual.graphicsFormat!=f || held.graphicsFormat!=f ||
                       actual.width!=desc.width || actual.height!=desc.height || held.width!=desc.width || held.height!=desc.height ||
                       actual.dimension!=TextureDimension.Tex2D || actual.volumeDepth!=1 || actual.antiAliasing!=1 ||
                       actual.filterMode!=mode || actual.wrapMode!=TextureWrapMode.Clamp || actual.useMipMap || actual.sRGB)
                        throw new InvalidDataException($"VLDOF target mismatch {label} expected={f} actual={actual.graphicsFormat} created={created}");
                }
                Target(ref resolved,GraphicsFormat.B10G11R11_UFloatPack32,"GenericDoFResolved");
                // DoVLDOF 0x7aa50f5 calls SupportsGraphicsFormat(21, FormatUsage.Blend).
                // The old ordinal 5 maps to GraphicsFormatUsage.Blend (1 << 5).
                bool blend=SystemInfo.IsFormatSupported(GraphicsFormat.R16_UNorm,GraphicsFormatUsage.Blend);
                var format=blend ? GraphicsFormat.R16_UNorm : GraphicsFormat.R8_UNorm;
                if(audit || !blend)
                    Debug.Log($"[VLDOFChoice] frame={Frame.Number} R16Blend={blend} coc={format}");
                Target(ref coc,format,"VLDOFFullCoc");
                if(!GenericTemporalAA.HasMotion(owner.camera,Frame.Number))
                    Target(ref encoded,Wide,"VLDOFSeedDepth",FilterMode.Point);
                desc.width/=2; desc.height/=2;
                Target(ref a,Wide,"GenericLensA");Target(ref near,Wide,"GenericLensNear");
                Target(ref b,Wide,"GenericLensB");Target(ref halfNear1,Wide,"VLDOFHalfNear1");
                desc.width/=2; desc.height/=2;
                Target(ref quarterFar0,Wide,"VLDOFQuarterFar0");Target(ref quarterNear0,Wide,"VLDOFQuarterNear0");
                Target(ref quarterFar1,Wide,"VLDOFQuarterFar1");Target(ref quarterNear1,Wide,"VLDOFQuarterNear1");
            }
            void ReadMrt(CommandBuffer cmd,RenderTexture src,string label)
            {
                string key=$"f{Frame.Number:D5}-{label}-{src.width}x{src.height}.rgba16f";
                string path=Path.Combine(qa,key);
                cmd.RequestAsyncReadback(src,0,Wide,r=>
                {
                    if(r.hasError){Debug.LogError("[VLDOFQA] "+path);return;}
                    using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
                    {
                        var bytes=r.GetData<byte>().ToArray();
                        stream.Write(bytes,0,bytes.Length);
                    }
                });
            }
            void DrawMrt(CommandBuffer cmd,Camera view,RTHandle src)
            {
                if(!src.rt || src.rt.width!=coc.rt.width || src.rt.height!=coc.rt.height ||
                   src.rt.antiAliasing!=1 || (src.rt.graphicsFormat!=Wide && src.rt.graphicsFormat!=GraphicsFormat.B10G11R11_UFloatPack32))
                    throw new InvalidDataException("VLDOF source target");
                var info=GenericTemporalAA.MotionSource(view,Frame.Number);
                bool seed=info==null;
                if(seed)
                {
                    if(GenericTemporalAA.HasMotion(view,Frame.Number) || encoded==null)
                        throw new InvalidOperationException("VLDOF missing the current motion attachment");
                    Draw(cmd,src,encoded,11);
                    info=encoded;
                }
                if(!info.rt || info.rt.width!=src.rt.width || info.rt.height!=src.rt.height || info.rt.graphicsFormat!=Wide)
                    throw new InvalidDataException("VLDOF additional info target");
                CoreUtils.SetKeyword(mrt,"_VLDOF_FORE",Frame.MrtFore);
                if(mrt.IsKeywordEnabled("_VLDOF_FORE")!=Frame.MrtFore ||
                   mrt.IsKeywordEnabled("_BOKEH_HIGH_QUALITY") || mrt.IsKeywordEnabled("_BOKEH_LOW_QUALITY"))
                    throw new InvalidDataException("VLDOF variant selection");
                mrt.SetFloat("_ForegroundBlurExtrude",Frame.MrtExtrude);
                cmd.SetGlobalVector("_DOFCurveParams",Frame.MrtCurve);
                cmd.SetGlobalVector("_DOFCocOffset",Frame.MrtCocOffset);
                cmd.SetGlobalTexture("_AdditionalInfoTexture",info.nameID);
                var identity=new Vector4(1,1,0,0);
                void Pass(int index,RTHandle back,RTHandle front=null,RTHandle input=null)
                {
                    if(input==back || (front!=null && (front==back || front==input)))throw new InvalidOperationException("VLDOF RT alias");
                    if(front==null)CoreUtils.SetRenderTarget(cmd,back);
                    else
                    {
                        targets[0]=back.nameID;targets[1]=front.nameID;
                        cmd.SetRenderTarget(targets,BuiltinRenderTextureType.None);
                    }
                    cmd.SetViewport(new Rect(0,0,back.rt.width,back.rt.height));
                    if(input==null)Blitter.BlitTexture(cmd,identity,mrt,index);
                    else Blitter.BlitTexture(cmd,input,identity,mrt,index);
                }
                void Down(int index,RTHandle source,RTHandle back,RTHandle front=null)
                {
                    float x=1f/back.rt.width,y=1f/back.rt.height;
                    cmd.SetGlobalVector("_InvRenderTargetSize",new Vector4(x,y,-x,-y));
                    Pass(index,back,front,source);
                }
                void BindPair(RTHandle back,RTHandle front)
                {
                    cmd.SetGlobalTexture("_DOFBackTexture",back.nameID);
                    cmd.SetGlobalTexture("_DOFFrontTexture",front.nameID);
                }
                float aspect=(float)src.rt.width/src.rt.height;
                float y=Frame.MrtSpread/512f,x=Frame.MrtSpread/aspect/512f;
                void Blur(int vertical,RTHandle fromFar,RTHandle fromNear,RTHandle tmpFar,RTHandle tmpNear,
                          RTHandle toFar,RTHandle toNear)
                {
                    BindPair(fromFar,fromNear);
                    cmd.SetGlobalVector("_DOFBlurOffsets",new Vector4(0,y,0,-y));
                    Pass(vertical,tmpFar,tmpNear);
                    BindPair(tmpFar,tmpNear);
                    cmd.SetGlobalVector("_DOFBlurOffsets",new Vector4(x,0,-x,0));
                    Pass(8,toFar,toNear);
                }
                // Native DrawVLDOFMRT uses half-near for the first vertical
                // quarter draw. Only the far side has a second downsample.
                Pass(0,coc);
                cmd.SetGlobalTexture("_FullCoCTexture",coc.nameID);
                Down(5,src,a,near);
                Blur(7,a,near,b,halfNear1,a,near);
                if(Frame.MrtBack)Down(6,a,quarterFar0);
                else CoreUtils.SetRenderTarget(cmd,quarterFar0,ClearFlag.Color,Color.clear);
                Blur(9,quarterFar0,near,quarterFar1,quarterNear1,quarterFar0,quarterNear0);
                BindPair(quarterFar0,quarterNear0);
                cmd.SetGlobalTexture("_DOFMediumRezWorkTexture",a.nameID);
                Pass(10,b,halfNear1);
                BindPair(b,halfNear1);
                cmd.SetGlobalTexture("_DOFLowNearTexture",quarterNear0.nameID);
                Pass(11,resolved,null,src);
                if(!recorded && !string.IsNullOrEmpty(qa) && qaFrame==Frame.Number.ToString() && !GenericDeferredFeature.MonitorCapture)
                {
                    recorded=true;
                    ReadMrt(cmd,src.rt,"sharp");
                    ReadMrt(cmd,info.rt,"additional");
                    ReadMrt(cmd,coc.rt,"coc");
                    ReadMrt(cmd,resolved.rt,"resolved");
                }
                if(!string.IsNullOrEmpty(qa) || Environment.GetEnvironmentVariable("GAKUMAS_POST_EVIDENCE")=="1")
                {
                    var v=Frame.MrtCurve;
                    var z=Shader.GetGlobalVector("_ZBufferParams");
                    Debug.Log($"[VLDOFMRT] frame={Frame.Number} q={Frame.LensQuality} fore={Frame.MrtFore} back={Frame.MrtBack} seed={seed} "+
                       $"source={src.rt.graphicsFormat} coc={coc.rt.graphicsFormat} work={a.rt.graphicsFormat} out={resolved.rt.graphicsFormat} "+
                       $"f={Frame.MrtFNumber:R} focus={Frame.Lens.x:R} curve={v.x:R},{v.y:R},{v.z:R},{v.w:R} "+
                       $"near={view.nearClipPlane:R} far={view.farClipPlane:R} z={z.x:R},{z.y:R} bias={Frame.MrtCocOffset.x:R} dx={x:R} dy={y:R} extrude={Frame.MrtExtrude:R}");
                }
            }

            internal LensPass(GenericPostFeature owner) :
                base(owner,"Hidden/GenericLive/DepthOfField",-1,ScriptableRenderPassInput.Depth) {}
            public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
            {
                var desc=ColorOnly(data.cameraData.cameraTargetDescriptor);
                desc.graphicsFormat=GraphicsFormat.B10G11R11_UFloatPack32;
                if(Frame.MrtLens){SetupMrt(desc);return;}
                Allocate(ref resolved,desc,"GenericDoFResolved");
                desc.graphicsFormat=GraphicsFormat.R16G16B16A16_SFloat;
                Allocate(ref sharp,desc,"GenericSharp");
                desc.width=Math.Max(1,desc.width/2); desc.height=Math.Max(1,desc.height/2);
                Allocate(ref a,desc,"GenericLensA"); Allocate(ref b,desc,"GenericLensB");
                Allocate(ref near,desc,"GenericLensNear");
                desc.graphicsFormat=GraphicsFormat.R16_SFloat;
                desc.width=Math.Max(1,desc.width/2); desc.height=Math.Max(1,desc.height/2);
                Allocate(ref mask4,desc,"GenericLensMask4");
                desc.width=Math.Max(1,desc.width/2); desc.height=Math.Max(1,desc.height/2);
                Allocate(ref mask8,desc,"GenericLensMask8");
            }
            void Aperture(int w,int h)
            {
                // VLDOF PS34 仅访问原三环核的前两环，每环 7 和 14 项。
                float sector=2*Mathf.PI/Frame.Blades, angle=Frame.Rotation*Mathf.Deg2Rad;
                int n=0;
                for (int ring=1;ring<=2;ring++)
                for (int i=0;i<7*ring;i++)
                {
                    float t=2*Mathf.PI*i/(7*ring);
                    float poly=Mathf.Cos(sector*.5f)/Mathf.Cos(t-sector*Mathf.Floor(t/sector+.5f));
                    float r=(7*ring+1)/22f*Mathf.Pow(poly,1-Frame.Curvature);
                    kernel[n++]=new Vector4(r*Mathf.Cos(t-angle)*h/w,r*Mathf.Sin(t-angle),r,0);
                }
                material.SetVectorArray("_VLKernel",kernel);
                material.SetVector("_VLSize",new Vector4(1f/w,1f/h,w,h));
                material.SetVector("_VLBias",Frame.Bias);
                material.SetVector("_VLLens",Frame.Lens);
                material.SetVector("_VLExtra",Frame.Extra);
            }
            void Draw(CommandBuffer cmd,RTHandle src,RTHandle dst,int pass)
            {
                cmd.SetGlobalTexture("_VLInput",src.nameID);
                CoreUtils.SetRenderTarget(cmd,dst,ClearFlag.None,Color.clear);
                cmd.DrawProcedural(Matrix4x4.identity,material,pass,MeshTopology.Triangles,3);
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data)
            {
                var renderer=data.cameraData.renderer;
                var color=renderer.cameraColorTargetHandle;
                if(Frame.MrtLens)
                {
                    var native=CommandBufferPool.Get("VLDOF MRT");
                    try
                    {
#if !UNITY_EDITOR
                        GpuCost.Begin(native,"VLDOF");
#endif
                        DrawMrt(native,data.cameraData.camera,color);
                        Blitter.BlitCameraTexture(native,resolved,color);
                        CoreUtils.SetRenderTarget(native,color,renderer.cameraDepthTargetHandle);
#if !UNITY_EDITOR
                        GpuCost.End(native,"VLDOF");
#endif
#if !UNITY_EDITOR
                        CpuPassCost.Mark("DofCommands",1);
#endif
                        context.ExecuteCommandBuffer(native);
#if !UNITY_EDITOR
                        CpuPassCost.Mark("DofCommands",-1);
#endif
                        if(Frame.Preview!=null)Frame.Preview.DrewDoF=true;
                    }
                    finally {CommandBufferPool.Release(native);}
                    return;
                }
                Aperture(sharp.rt.width,sharp.rt.height);
                var cmd=CommandBufferPool.Get("Generic VLDOF");
                try
                {
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"VLDOF");
#endif
                    Draw(cmd,color,sharp,0);
                    if(Frame.Preview!=null)Frame.Preview.DrewDoF=true;
                    cmd.SetGlobalTexture("_VLSharp",sharp.nameID);
                    Draw(cmd,sharp,a,1); Draw(cmd,a,b,2); Draw(cmd,b,a,3); Draw(cmd,a,b,4);
                    if (Frame.Extra.w>0)
                    {
                        Draw(cmd,sharp,a,5); Draw(cmd,a,mask4,6); Draw(cmd,mask4,mask8,7);
                        cmd.SetGlobalTexture("_VLMask",mask8.nameID);
                        Draw(cmd,a,near,8); Draw(cmd,near,a,9);
                        cmd.SetGlobalTexture("_VLNear",a.nameID);
                    }
                    else cmd.SetGlobalTexture("_VLNear",Texture2D.blackTexture);
                    Draw(cmd,b,resolved,10);
                    Blitter.BlitCameraTexture(cmd,resolved,color);
                    CoreUtils.SetRenderTarget(cmd,color,renderer.cameraDepthTargetHandle);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"VLDOF");
#endif
#if !UNITY_EDITOR
                    CpuPassCost.Mark("DofCommands",1);
#endif
                    context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                    CpuPassCost.Mark("DofCommands",-1);
#endif
                }
                finally { CommandBufferPool.Release(cmd); }
            }
            public override void Dispose()
            {
                sharp?.Release(); a?.Release(); b?.Release(); near?.Release(); resolved?.Release();
                CoreUtils.Destroy(mrt);
                encoded?.Release();coc?.Release();halfNear1?.Release();
                quarterFar0?.Release();quarterNear0?.Release();quarterFar1?.Release();quarterNear1?.Release();
                mask4?.Release(); mask8?.Release(); base.Dispose();
            }
        }

        // VL motion blur runs after the lens resolve and before bloom. The
        // previous-pose attachment belongs to this camera, never to a canvas.
        sealed class MotionPass : Pass
        {
            RTHandle packed,half,quarter,eighth,tile,neighbour,resolved;
            int width,height,radius,loops,tileW,tileH;
            static readonly int Input=Shader.PropertyToID("_MBInput"),Source=Shader.PropertyToID("_MBSource"),
                Full=Shader.PropertyToID("_MBFull"),Params=Shader.PropertyToID("_MBParams"),
                Tile=Shader.PropertyToID("_MBTile"),Packed=Shader.PropertyToID("_MBPacked"),
                Neighbour=Shader.PropertyToID("_MBNeighbour");
            internal MotionPass(GenericPostFeature owner) :
                base(owner,"Hidden/GenericLive/MotionBlur",-1,ScriptableRenderPassInput.None) {}
            public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
            {
                var desc=ColorOnly(data.cameraData.cameraTargetDescriptor);
                width=desc.width;height=desc.height;
                radius=Mathf.Max(1,height/20);
                loops=(radius+7)/8;
                tileW=Mathf.Max(1,width/(loops*8));tileH=Mathf.Max(1,height/(loops*8));
                desc.graphicsFormat=GraphicsFormat.B10G11R11_UFloatPack32;
                Allocate(ref resolved,desc,"GenericMotionColor");
                desc.graphicsFormat=GraphicsFormat.R8G8B8A8_UNorm;
                Allocate(ref packed,desc,"GenericMotionPacked",FilterMode.Point);
                desc.graphicsFormat=GraphicsFormat.R16G16_SFloat;
                desc.width=Math.Max(1,width/2);desc.height=Math.Max(1,height/2);
                Allocate(ref half,desc,"GenericMotionHalf",FilterMode.Point);
                desc.width=Math.Max(1,width/4);desc.height=Math.Max(1,height/4);
                Allocate(ref quarter,desc,"GenericMotionQuarter",FilterMode.Point);
                desc.width=Math.Max(1,width/8);desc.height=Math.Max(1,height/8);
                Allocate(ref eighth,desc,"GenericMotionEighth",FilterMode.Point);
                desc.width=tileW;desc.height=tileH;
                Allocate(ref tile,desc,"GenericMotionTile",FilterMode.Point);
                Allocate(ref neighbour,desc,"GenericMotionNeighbour",FilterMode.Point);
            }
            static Vector4 Size(int w,int h)=>new Vector4(1f/w,1f/h,w,h);
            void Draw(CommandBuffer cmd,RTHandle src,RTHandle dst,int pass)
            {
                if(pass!=0)cmd.SetGlobalTexture(Input,src.nameID);
                cmd.SetGlobalVector(Source,Size(src.rt.width,src.rt.height));
                CoreUtils.SetRenderTarget(cmd,dst);
                cmd.DrawProcedural(Matrix4x4.identity,material,pass,MeshTopology.Triangles,3);
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data)
            {
                var camera=data.cameraData.camera;
                var vectors=GenericTemporalAA.MotionSource(camera,Frame.Number);
                if(vectors==null)return;
                var renderer=data.cameraData.renderer;
                var color=renderer.cameraColorTargetHandle;
                var cmd=CommandBufferPool.Get("Generic VLMotionBlur");
                try
                {
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"VLMotionBlur");
#endif
                    cmd.SetGlobalVector(Full,Size(width,height));
                    cmd.SetGlobalVector(Params,new Vector4(Frame.ShutterAngle/360f,radius,loops,Mathf.Clamp(Frame.MotionSamples/2,1,64)));
                    cmd.SetGlobalVector(Tile,new Vector4(1f/tileW,1f/tileH,0,0));
                    cmd.SetGlobalTexture("_TaaAdditional",vectors.nameID);
                    Draw(cmd,vectors,packed,0);
                    Draw(cmd,packed,half,1);
                    Draw(cmd,half,quarter,2);
                    Draw(cmd,quarter,eighth,2);
                    Draw(cmd,eighth,tile,3);
                    Draw(cmd,tile,neighbour,4);
                    cmd.SetGlobalTexture(Packed,packed.nameID);
                    cmd.SetGlobalTexture(Neighbour,neighbour.nameID);
                    Draw(cmd,color,resolved,5);
                    Blitter.BlitCameraTexture(cmd,resolved,color);
                    CoreUtils.SetRenderTarget(cmd,color,renderer.cameraDepthTargetHandle);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"VLMotionBlur");
#endif
#if !UNITY_EDITOR
                    CpuPassCost.Mark("MotionCommands",1);
#endif
                    context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                    CpuPassCost.Mark("MotionCommands",-1);
#endif
                    if(Application.isEditor)Debug.Log($"[GenericMotionBlur] frame={Frame.Number} angle={Frame.ShutterAngle:R} samples={Frame.MotionSamples} radius={radius} loops={loops} tile={tileW}x{tileH}");
                }
                finally {CommandBufferPool.Release(cmd);}
            }
            public override void Dispose()
            {
                packed?.Release();half?.Release();quarter?.Release();eighth?.Release();
                tile?.Release();neighbour?.Release();resolved?.Release();
                base.Dispose();
            }
        }


        sealed class GradePass : Pass
        {
            readonly string qa=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_LAYER_QA");
            readonly System.Collections.Generic.HashSet<int> observed=new System.Collections.Generic.HashSet<int>();
            void ReadStage(CommandBuffer cmd, Texture rt, string name)
            {
                string path=Path.Combine(qa,$"f{Frame.Number:D4}-{name}.rgba16f");
                cmd.RequestAsyncReadback(rt,0,GraphicsFormat.R16G16B16A16_SFloat,request =>
                {
                    if(request.hasError) { Debug.LogError("[GenericPostQA] "+path); return; }
                    File.WriteAllBytes(path,request.GetData<byte>().ToArray());
                });
            }
#if UNITY_EDITOR
            // Probe the current source and LUT without writing to display or touching temporal histories.
            int splitIndex;
            void InspectBloomSplit(CommandBuffer cmd,Material shader,GenericBloomPass pass)
            {
                if (!pass.Split) return;
                Directory.CreateDirectory(pass.splitPath);
                int sequence=++splitIndex;
                // Run the same Uber pass with one changed texture. The normal draw
                // overwrites scratch after these readbacks, preserving all histories.
                void Sample(string label, Texture input)
                {
                    string file=Path.Combine(pass.splitPath,$"f{Frame.Number:D4}-{sequence:D2}-{label}.rgba16f");
                    var properties=new MaterialPropertyBlock();
                    if(input!=null) properties.SetTexture("_BloomInput",input);
                    CoreUtils.SetRenderTarget(cmd,scratch);
                    cmd.DrawProcedural(Matrix4x4.identity,shader,0,MeshTopology.Triangles,3,1,properties);
                    cmd.RequestAsyncReadback(scratch.rt,0,GraphicsFormat.R16G16B16A16_SFloat,request =>
                    {
                        if(request.hasError){Debug.LogError("[BloomSplit] readback failed "+file);return;}
                        using(var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write))
                        {
                            var bytes=request.GetData<byte>().ToArray();
                            stream.Write(bytes,0,bytes.Length);
                        }
                    });
                }
                Sample("all",null);
                Sample("bloom",pass.beforeFlare.rt);
                Sample("flare",pass.flareOnly.rt);
                Sample("none",Texture2D.blackTexture);
            }
            RTHandle[] inspectTargets;
            void InspectStages(CommandBuffer cmd,Material shader)
            {
                string list=Environment.GetEnvironmentVariable("GAKUMAS_UBER_QA");
                if(string.IsNullOrWhiteSpace(list) || Array.IndexOf(list.Split(','),Frame.Number.ToString())<0)return;
                if(Frame.Distort || SystemInfo.supportedRenderTargetCount<6)
                    throw new InvalidOperationException("Native Uber six-target probe unavailable");
                var names=new[]{"color","composed","vignette","exposure","logc","lookup"};
                if(inspectTargets==null)inspectTargets=new RTHandle[names.Length];
                var ids=new RenderTargetIdentifier[names.Length];
                var desc=scratch.rt.descriptor;
                for(int i=0;i<names.Length;++i)
                {
                    if(i==1)desc.graphicsFormat=GraphicsFormat.R16G16B16A16_SFloat;
                    Allocate(ref inspectTargets[i],desc,"UberProbe"+i);
                    ids[i]=inspectTargets[i].nameID;
                }
                for(int control=0;control<2;++control)
                {
                    var props=new MaterialPropertyBlock();
                    if(control!=0) props.SetTexture("_BloomInput",Texture2D.blackTexture);
                    cmd.SetRenderTarget(ids,BuiltinRenderTextureType.None);
                    cmd.DrawProcedural(Matrix4x4.identity,shader,0,MeshTopology.Triangles,3,1,props);
                    string prefix=control==0?"uber-":"noBloom-";
                    for(int i=0;i<names.Length;++i)ReadStage(cmd,inspectTargets[i].rt,prefix+names[i]);
                }
            }
#endif
#if !UNITY_EDITOR
            readonly GraphicsBuffer gradeCB=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Constant,28,16));
#else
            readonly GraphicsBuffer gradeCB=new GraphicsBuffer(GraphicsBuffer.Target.Constant,28,16);
#endif
#if !UNITY_EDITOR
            readonly GraphicsBuffer uberCB=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Constant,148,16));
#else
            readonly GraphicsBuffer uberCB=new GraphicsBuffer(GraphicsBuffer.Target.Constant,148,16);
#endif
            RTHandle scratch,display,lut;
            RTHandle[] previewTargets;
            RenderTargetIdentifier[] previewIds;
            Material distorted;
            Material SelectUber()
            {
                if(!Frame.Distort) return material;
                if(!distorted)
                {
                    var shader=Shader.Find("Hidden/GenericLive/DistortedUber");
                    if(!shader || !shader.isSupported) throw new InvalidOperationException("DistortedUber unavailable");
                    distorted=CoreUtils.CreateEngineMaterial(shader);
#if !UNITY_EDITOR
                    StudioResources.Mat("Post.DistortedUber",distorted);
#endif
                }
#if UNITY_EDITOR
                if(Application.isEditor && !GenericDeferredFeature.MonitorCapture)
                {
                    Vector4 lens=Frame.Uber[144];
                    Debug.Log($"[GenericLens] frame={Frame.Number} theta={lens.x:R} sigma={lens.y:R} scale={lens.z:R} amount={lens.w:R}");
                }
#endif
                return distorted;
            }
            internal GradePass(GenericPostFeature owner) :
#if !UNITY_EDITOR
                base(owner,"Hidden/Gakumas/NativeGradingR7b",1,ScriptableRenderPassInput.Color) {
                    StudioResources.Buffer("Post.GradeCB",gradeCB.count,gradeCB.stride);
                    StudioResources.Buffer("Post.UberCB",uberCB.count,uberCB.stride);
                }
#else
                base(owner,"Hidden/Gakumas/NativeGradingR7b",1,ScriptableRenderPassInput.Color) {}
#endif
            public override void OnCameraSetup(CommandBuffer cmd,ref RenderingData data)
            {
                var desc=ColorOnly(data.cameraData.cameraTargetDescriptor);
                // P2594 pass 67 / P5261 pass 283: UberPost -> DXGI_FORMAT_R11G11B10_FLOAT.
                desc.graphicsFormat=GraphicsFormat.B10G11R11_UFloatPack32;
                Allocate(ref scratch,desc,"GenericUberScratch");
                // P2594 823394250、P5261 2275832401 同尺寸复制到 DXGI 29。
                desc.graphicsFormat=GraphicsFormat.R8G8B8A8_SRGB;
                Allocate(ref display,desc,"GenericDisplay");
                const int size=GenericPostFrame.Size;
                var format=GraphicsFormat.B10G11R11_UFloatPack32;
                if (!SystemInfo.IsFormatSupported(format,FormatUsage.LoadStore) ||
                    !SystemInfo.IsFormatSupported(format,FormatUsage.Sample))
                    format=GraphicsFormat.R16G16B16A16_SFloat;
                var td=new RenderTextureDescriptor(size,size,format,0) {
                    dimension=TextureDimension.Tex3D,volumeDepth=size,enableRandomWrite=true,
                    msaaSamples=1,useMipMap=false,autoGenerateMips=false };
                Allocate(ref lut,td,"GenericKBuild32");
                if (lut.rt.graphicsFormat!=format || !lut.rt.IsCreated())
                    throw new InvalidOperationException("KBuild 3D UAV 创建失败");
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data)
            {
                var src=data.cameraData.renderer.cameraColorTargetHandle;
                if (!src.rt || src.rt.antiAliasing!=1) throw new InvalidOperationException("Uber 需要已解析的 HDR 中间纹理");
                var material=SelectUber();
                gradeCB.SetData(Frame.Grade);
                uberCB.SetData(Frame.Uber);
                var cmd=CommandBufferPool.Get("Generic KBuild + VL Uber");
                try
                {
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"Grading");
#endif
                    bool gradeEnabled=Frame.Preview?.Lut!=false;
                    if(gradeEnabled)
                    {
                        cmd.SetComputeConstantBufferParam(owner.shader,Shader.PropertyToID("NativeGrading"),gradeCB,0,28*16);
                        cmd.SetComputeTextureParam(owner.shader,owner.kernel,"_OutputTexture",lut.nameID);
                        cmd.DispatchCompute(owner.shader,owner.kernel,8,8,8);
                        owner.Observe?.Invoke(cmd,lut.rt,Frame);
                        if(Frame.Preview!=null) Frame.Preview.DrewLut=true;
                    }
                    CoreUtils.SetKeyword(material,"GAKUMAS_SOURCE_UV",true);
                    material.SetTexture("_NativeLut",lut.rt);
                    Texture bloomTexture=Frame.Preview?.Bloom==false ? Texture2D.blackTexture : owner.BloomOutput;
                    GenericDeferredFeature.CompositeVirtual(cmd,data.cameraData.camera,src,bloomTexture);
#if !UNITY_EDITOR
                    GpuCost.Begin(cmd,"NativePost4");
#endif
                    var gradedSource=owner.post4?.Apply(cmd,Frame.Number,src.rt) ?? src.rt;
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"NativePost4");
#endif
                    material.SetTexture("_SourceTex",gradedSource);
                    material.SetTexture("_BloomInput",bloomTexture);
                    if(Frame.Preview!=null)Frame.Preview.DrewBloom=bloomTexture!=Texture2D.blackTexture && bloomTexture;
                    material.SetConstantBuffer("NativeUber",uberCB,0,148*16);
                    // 在同一条命令流中取 549 输出、551 的 t2 和实际调色输出。
                    bool inspect=!string.IsNullOrEmpty(qa) && !GenericDeferredFeature.MonitorCapture && observed.Add(Frame.Number);
                    if(inspect)
                    {
                        ReadStage(cmd,src.rt,"dof");
                        if(Frame.Preview?.Bloom!=false)ReadStage(cmd,bloomTexture,"bloom");
                    }
#if UNITY_EDITOR
                    if(gradeEnabled && !GenericDeferredFeature.MonitorCapture)
                        InspectUber?.Invoke(cmd,material,Frame,gradedSource);
#endif
#if UNITY_EDITOR
                    if(gradeEnabled && !GenericDeferredFeature.MonitorCapture && owner.UseVariableBloom && owner.variableBloom!=null && Frame.Preview?.Bloom!=false)
                        InspectBloomSplit(cmd,material,owner.variableBloom);
                    if(inspect && gradeEnabled) InspectStages(cmd,material);
#endif
                    if(gradeEnabled) CoreUtils.SetRenderTarget(cmd,scratch);
                    else
                    {
                        // 冻结 Uber 已提供 SV_Target3（曝光之后、LogC 与 3D LUT 之前）。
                        // 保留原版色散、Bloom、暗角及曝光，不使用上一帧的调色输出。
                        if(previewTargets==null)
                        {
                            previewTargets=new RTHandle[3];
                            previewIds=new RenderTargetIdentifier[4];
                        }
                        for(int i=0;i<3;i++)
                        {
                            Allocate(ref previewTargets[i],scratch.rt.descriptor,"GenericConsoleUber"+i);
                            previewIds[i]=previewTargets[i].nameID;
                        }
                        previewIds[3]=scratch.nameID;
                        cmd.SetRenderTarget(previewIds,BuiltinRenderTextureType.None);
                    }
                    cmd.DrawProcedural(Matrix4x4.identity,material,0,MeshTopology.Triangles,3);
                    if(Frame.Preview!=null)Frame.Preview.DrawnFrames++;
                    if(inspect) ReadStage(cmd,scratch.rt,"grade");
                    Blitter.BlitCameraTexture(cmd,scratch,display);
                    Blitter.BlitCameraTexture(cmd,display,src);
#if !UNITY_EDITOR
                    GpuCost.End(cmd,"Grading");
#endif
#if !UNITY_EDITOR
                    CpuPassCost.Mark("GradeCommands",1);
#endif
                    context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                    CpuPassCost.Mark("GradeCommands",-1);
#endif
                }
                finally { CommandBufferPool.Release(cmd); }
            }
            public override void Dispose()
            {
#if UNITY_EDITOR
                if(inspectTargets!=null)foreach(var t in inspectTargets)t?.Release();
#endif
                if(previewTargets!=null)foreach(var target in previewTargets)target?.Release();
                CoreUtils.Destroy(distorted); distorted=null;
                gradeCB.Dispose(); uberCB.Dispose();
#if !UNITY_EDITOR
                StudioResources.Free("Post.GradeCB");StudioResources.Free("Post.UberCB");
#endif
                scratch?.Release(); display?.Release(); lut?.Release(); base.Dispose();
            }
        }
    }
}
