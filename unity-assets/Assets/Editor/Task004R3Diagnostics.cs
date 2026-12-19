using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TrueLive.All001;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// 只在专用四帧入口装配。正常保存帧取证后，分开重放灰阶与后期开关。
public sealed class Task004R3Diagnostics : ScriptableRendererFeature
{
    const string R3Root = @"D:\uma\render-out\task004_actor_r3";
    const string R4Root = @"D:\uma\render-out\task004_actor_r4";
    const string R5Root = @"D:\uma\render-out\task004_actor_r5";
    static bool r4, r5, capturePostProcess;
    static Task004R4PostProcessEvidence.Observation postProcess;
    static string arm, directory, phase;
    static Camera camera;
    static Capture capture;
    static RenderTexture raw, cbTarget;
    static Material utility;
    static readonly List<Material> clones = new List<Material>();
    static readonly List<Draw> draws = new List<Draw>();
    static readonly List<string> errors = new List<string>();
    static int requests, saveOrder, previousEvaluation=-1;
    static readonly List<BoundsTrace> boundsTrace=new List<BoundsTrace>();
    static bool closeup;
    sealed class Draw { public Renderer renderer; public Material material; public int index, slot; }
    [Serializable] sealed class Blob { public string file, sha256; public int width, height; }
    [Serializable] sealed class Controls
    {
        public int frame; public double time; public Matrix4x4 view, projection;
        public string actorCbNumericSha256, shot, bonesSha256, actorLights, tone, dof, colorSpace, graphicsApi, targetFormat;
        public Vector4 main, lightColor, colorScale, globalLight, rim, rimColor;
        public string stageEnvAoProbe;
        public Vector4 vlLightmapColorRaw;
        public Vector4[] sh; public Bounds[] bounds;
        public string[] environmentOverrides;
        public float ev, bloom, bloomThreshold, bloomScatter, focusDistance, focalLength, aperture;
        public float nearClip, farClip; public int cullingMask;
    }
    [Serializable] sealed class StageEnvAoRow
    {
        public string renderer, material, defMap;
        public bool defMapReadable;
        public float defMapB, defScaleB, defValueB, occlusionStrength;
    }
    [Serializable] sealed class StageEnvAoProbe
    {
        public int frame;
        public List<StageEnvAoRow> rows = new List<StageEnvAoRow>();
    }
    [Serializable] sealed class BoundsTrace
    {
        public string phase, lightSelection; public int priorFrame;
        public Vector3 point10926; public float radius, intensity, squaredDistance;
        public Bounds combined; public Bounds[] rendererBounds;
    }
    #pragma warning disable 0649 // JsonUtility 从已验证的点灯契约填写。
    [Serializable] sealed class PointManifest { public PointInputs inputs; public PointLight[] lights; }
    [Serializable] sealed class PointInputs { public string file; public int slotCount, floatsPerSlot; }
    [Serializable] sealed class PointLight { public int sourceLightID; public bool headRelative; }
    #pragma warning restore 0649
    internal static void RecordEvaluation(LiveContext ctx,int frame,string evaluation)
    {
        if(arm==null) return;
        if(frame==555)
        {
            var atlas=JsonUtility.FromJson<PointManifest>(File.ReadAllText(Path.Combine(ctx.RootDir,"manifest/task004-r2-point-lighting.json")));
            int slot=Array.FindIndex(atlas.lights,l=>l.sourceLightID==10926);
            if(slot<0 || atlas.inputs.floatsPerSlot!=8) throw new InvalidDataException("R3 缺点灯10926源槽");
            using(var file=new BinaryReader(File.OpenRead(Path.Combine(ctx.RootDir,atlas.inputs.file))))
            {
                file.BaseStream.Position=((long)frame*atlas.inputs.slotCount+slot)*8*sizeof(float);
                var position=new Vector3(file.ReadSingle(),file.ReadSingle(),file.ReadSingle());
                if(atlas.lights[slot].headRelative) position+=ctx.Rig.Nodes.Single(t=>t && t.name=="Head").position;
                file.BaseStream.Position+=3*sizeof(float);
                float intensity=file.ReadSingle(),radius=file.ReadSingle();
                var boxes=ctx.ActorRenderers.Where(r=>r && r.enabled && r.gameObject.activeInHierarchy).Select(r=>r.bounds).ToArray();
                Bounds combined=boxes[0];
                foreach(var box in boxes.Skip(1)) combined.Encapsulate(box);
                boundsTrace.Add(new BoundsTrace {phase=evaluation,priorFrame=previousEvaluation,point10926=position,radius=radius,intensity=intensity,
                    squaredDistance=combined.SqrDistance(position),combined=combined,rendererBounds=boxes,
                    lightSelection=(string)ctx.ModuleMetrics["M2.actorLighting."+frame]});
            }
        }
        previousEvaluation=frame;
    }
    [Serializable] sealed class Slot
    {
        public int id, rendererSlot, pass, expectedMask, coveredPixels, queue;
        public string renderer, material, shader; public string[] keywords, textures;
        public string[] cloneInitialKeywords, cloneKeywordsAfterCopy;
        public float sourceShadowToggle, probeShadowToggle;
        public int gpuMaskObserved=-1;
        public float materialWeight, effectiveWeight; public string weightSource;
        public bool gpuMaskChecked;
    }
    [Serializable] sealed class Geometry { public int id, submesh; public string path, material; }
    [Serializable] class Capture
    {
        public string schema="task004-r3-saved-frame/1", arm, productionPngSha256, grayExportSha256;
        public string productionGpuCaptureStatus, productionGpuCaptureFile, productionGpuCaptureSha256;
        public int frame, saveOrder, productionAttempts=1;
        public Controls controls;
        public BoundsTrace[] f555PostEvaluationBounds;
        public string rawFormat="gzip/little-endian/RGBA32F; ReadPixels bottom-left for final RT; native D3D11 texture row order for render-pass readbacks";
        public List<Blob> files=new List<Blob>();
        public List<Slot> slots=new List<Slot>();
        public List<Geometry> geometry=new List<Geometry>();
    }
    [Serializable] class R4Capture : Capture
    {
        public string revision="task004-r4";
        public string postProcessEvidenceFile, postProcessEvidenceSha256;
        public Task004DisplayPngExporter.Receipt productionExport, grayExport;
    }
    [Serializable] sealed class R5Capture : R4Capture { public float skinSaturationGlobal; }
    static readonly string[] keys = {
        "_VERTEXCOLOR_ON","_CULL_OFF","_ALPHATEST_ON","_ALPHAPREMULTIPLY_ON","_ACTOR_SHADOWS_OFF",
        "_LAYERMAP_ON","_RAMPADD_ON","_USE_REFLECTION_TEXTURE","_USE_EYE_REFLECTION_TEXTURE",
        "_USE_REFLECTION_SPHERE","_DEFMAP_OFF","_SHADEMAP_OFF","_ADDITIONAL_ACTOR_LIGHTS","_SHADOW_ON"
    };
    static readonly string[] channels = {
        "", "id-depth-alpha-facing","uv0-uv1","biased-sampler-lod","base","def","shade","effective-ramp","ramp-add",
        "layer-color","layer-def","weight-effective-metal-index","lit-albedo","D","F0","env-spec","direct-spec",
        "main","SH","rim","shade-add","lights-total","before-scale","scale-alpha","fragment-hdr","keyword-mask",
        "world","normal","ramp-inputs","SH-irradiance","light0","light1","light2","light3","light4","light5","light6","light7"
    };
    public static void Run() => RunChecked(false);
    public static void RunR4() => RunChecked(true);
    public static void RunR4Volume() => RunChecked(true,true);
    public static void RunR5() => RunChecked(true,true,true);
    static void RunChecked(bool displayExport,bool observeVolume=false,bool observeSkin=false)
    {
        r4=displayExport; r5=observeSkin; capturePostProcess=observeVolume;
        string root=r5 ? R5Root : r4 ? R4Root : R3Root;
        string output=Path.GetFullPath(Environment.GetEnvironmentVariable("M9_OUT_DIR") ?? "").TrimEnd('\\','/');
        arm=Path.GetFileName(output);
        string runDirectory=Path.GetDirectoryName(output);
        string run=Path.GetFileName(runDirectory);
        if ((arm!="fixed" && (r4 || arm!="legacy")) || run==null ||
            !System.Text.RegularExpressions.Regex.IsMatch(run,@"\Arun-[A-Za-z0-9_-]+\z") ||
            !String.Equals(Path.GetDirectoryName(runDirectory),root,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("输出路径需要 "+root+"/run-<id>/"+(r4 ? "fixed" : "legacy 或 fixed"));
        if (Directory.Exists(Path.Combine(output,"diagnostics")) || File.Exists(Path.Combine(output,"render-manifest.json"))
            || Directory.Exists(Path.Combine(output,"frames")))
            throw new IOException("R3 输出含先前运行数据，需要全新的运行目录");
        Environment.SetEnvironmentVariable("GAKUMAS_TASK004_R3_ARM",arm);
        LiveAll001Orchestrator.RunMod2V2R4();
    }
    internal static void Install(UniversalRendererData data)
    {
        if (arm!=null) data.rendererFeatures.Add(CreateInstance<Task004R3Diagnostics>());
    }
    public override void Create() {}
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
    {
        if (capture==null || data.cameraData.camera!=camera || GenericDeferredFeature.MonitorCapture) return;
        if (phase=="normal")
            renderer.EnqueuePass(new Inspect((RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing-1),true));
        if (phase=="normal" || phase=="gray" || phase=="probes" || phase.StartsWith("without-",StringComparison.Ordinal))
            renderer.EnqueuePass(new Inspect(RenderPassEvent.BeforeRenderingPostProcessing,false));
    }
    static string Hash(byte[] bytes)
    {
        using (var hash=SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
    }
    static string BoneHash(LiveContext ctx)
    {
        using (var bytes=new MemoryStream())
        using (var w=new BinaryWriter(bytes))
        {
            foreach (var bone in ctx.Rig.Nodes)
            {
                w.Write((bool)bone);
                if (bone) for(int j=0;j<16;j++) w.Write(bone.localToWorldMatrix[j]);
            }
            w.Flush();
            return Hash(bytes.ToArray());
        }
    }
    internal static void Begin(LiveContext ctx,int frame,double time)
    {
        if (arm==null) return;
        camera=ctx.MainCamera; phase="normal"; closeup=frame==2375 || frame==2100;
        directory=Path.Combine(ctx.OutDir,"diagnostics","f"+frame.ToString("D4"));
        Directory.CreateDirectory(directory);
        raw=new RenderTexture(ctx.RenderWidth,ctx.RenderHeight,24,RenderTextureFormat.ARGBFloat,RenderTextureReadWrite.Linear);
        if (!raw.Create()) throw new InvalidOperationException("R3 浮点诊断目标创建失败");
        cbTarget=new RenderTexture(33,1,0,RenderTextureFormat.ARGBFloat,RenderTextureReadWrite.Linear);
        if(!cbTarget.Create()) throw new InvalidOperationException("R3 灯常量目标创建失败");
        utility=new Material(Shader.Find("Gakumas/Actor/DefaultSpec"));
        var vol=VolumeManager.instance.stack;
        var bloom=vol.GetComponent<Bloom>(); var dof=vol.GetComponent<DepthOfField>();
        if (r5)
            capture=new R5Capture {schema="task004-r5-saved-frame/1",revision="task004-r5",skinSaturationGlobal=Shader.GetGlobalFloat("_SkinSaturation")};
        else
            capture=r4 ? (Capture)new R4Capture {schema="task004-r4-saved-frame/1"} : new Capture();
        capture.arm=arm; capture.frame=frame; capture.saveOrder=++saveOrder;
        capture.controls=new Controls {
            frame=frame,time=time,view=camera.worldToCameraMatrix,projection=camera.projectionMatrix,
            environmentOverrides=Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k=>k.StartsWith("M9_",StringComparison.OrdinalIgnoreCase)
                && !k.Equals("M9_OUT_DIR",StringComparison.OrdinalIgnoreCase)).OrderBy(k=>k,StringComparer.Ordinal).Select(k=>k+"="+Environment.GetEnvironmentVariable(k)).ToArray(),
            bonesSha256=BoneHash(ctx),shot=ctx.CurrentShotName,nearClip=camera.nearClipPlane,farClip=camera.farClipPlane,cullingMask=camera.cullingMask,
            actorLights=ctx.ModuleMetrics.TryGetValue("M2.actorLighting."+frame,out var reportedLighting) ? reportedLighting as string : null,sh=Shader.GetGlobalVectorArray("_Task004VenueSH"),
            bounds=ctx.ActorRenderers.Where(r=>r).Select(r=>r.bounds).ToArray(), main=Shader.GetGlobalVector("_MatCapMainLight"),
            lightColor=Shader.GetGlobalColor("_MatCapLightColor"),colorScale=Shader.GetGlobalVector("_ColorScale"),
            vlLightmapColorRaw=Shader.GetGlobalVector("_VLLightmapColor"),
            globalLight=Shader.GetGlobalVector("_GlobalLightParameter"),rim=Shader.GetGlobalVector("_MatCapRimLight"),rimColor=Shader.GetGlobalColor("_MatCapRimColor"),
            ev=vol.GetComponent<ColorAdjustments>().postExposure.value,tone=vol.GetComponent<Tonemapping>().mode.value.ToString(),
            bloom=bloom.intensity.value,bloomThreshold=bloom.threshold.value,bloomScatter=bloom.scatter.value,dof=dof.mode.value.ToString(),
            focusDistance=dof.focusDistance.value,focalLength=camera.focalLength,aperture=dof.aperture.value,
            colorSpace=QualitySettings.activeColorSpace.ToString(),graphicsApi=SystemInfo.graphicsDeviceType.ToString(),targetFormat=camera.targetTexture.graphicsFormat.ToString()
        };
        var stageRoot = ctx.ModuleMetrics != null && ctx.ModuleMetrics.TryGetValue("M5.stageRoot", out var stage)
            ? stage as GameObject : null;
        var aoProbe = new StageEnvAoProbe { frame = frame };
        if (stageRoot != null)
        {
            foreach (var renderer in stageRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.gameObject.activeInHierarchy || !renderer.enabled) continue;
                foreach (var material in renderer.sharedMaterials)
                {
                    if (!material || !material.shader || !material.shader.name.Contains("Environment")) continue;
                    var defMap = material.HasProperty("_DefMap") ? material.GetTexture("_DefMap") as Texture2D : null;
                    bool readable = defMap != null && defMap.isReadable;
                    aoProbe.rows.Add(new StageEnvAoRow {
                        renderer = renderer.name, material = material.name, defMap = defMap ? defMap.name : null,
                        defMapReadable = readable,
                        defMapB = readable ? defMap.GetPixel(defMap.width / 2, defMap.height / 2).b : -1f,
                        defScaleB = material.HasProperty("_DefScale") ? material.GetVector("_DefScale").z : -1f,
                        defValueB = material.HasProperty("_DefValue") ? material.GetVector("_DefValue").z : -1f,
                        occlusionStrength = material.HasProperty("_OcclusionStrength") ? material.GetFloat("_OcclusionStrength") : 1f
                    });
                }
            }
        }
        capture.controls.stageEnvAoProbe = JsonUtility.ToJson(aoProbe);
        if(frame==555) capture.f555PostEvaluationBounds=boundsTrace.ToArray();
        foreach(var r in ctx.ActorRenderers.Cast<Renderer>().Concat(new Renderer[]{ctx.MicRenderer}).Where(x=>x).Distinct())
        {
            var mats=r.sharedMaterials;
            for(int i=0;i<mats.Length;i++)
            {
                var m=mats[i]; int id=ctx.ManagedActorMaterials.IndexOf(m)+1;
                if(id==0) throw new InvalidDataException("R3 未登记的材质槽 "+r.name+"/"+i);
                var clone=new Material(m);
                var initial=clone.enabledKeywords.Select(k=>k.name).OrderBy(n=>n,StringComparer.Ordinal).ToArray();
                clone.SetFloat("_SrcBlend",1); clone.SetFloat("_DstBlend",0);
                clone.SetFloat("_SrcAlphaBlend",1); clone.SetFloat("_DstAlphaBlend",0);
                clone.SetFloat("_ColorMask",15); clone.SetFloat("_ZWrite",1);
                // 使用源材质完整本地词状态覆盖克隆构造时的默认值。额外灯等全局词由本次 draw 继承。
                var probe=m.shader.keywordSpace.FindKeyword("TASK004_R3_PROBE");
                if(!probe.isValid || m.IsKeywordEnabled(probe)) throw new InvalidDataException("R3 探针关键词状态无效 "+m.name);
                var sourceKeywords=m.enabledKeywords;
                clone.enabledKeywords=sourceKeywords.Concat(new[]{probe}).ToArray();
                var requested=sourceKeywords.Select(k=>k.name).Append(probe.name).OrderBy(n=>n,StringComparer.Ordinal);
                var actual=clone.enabledKeywords.Select(k=>k.name).OrderBy(n=>n,StringComparer.Ordinal).ToArray();
                if(!requested.SequenceEqual(actual))
                    throw new InvalidDataException("R3 克隆读回不符 "+m.name+" source+probe="+String.Join(",",requested)+" clone="+String.Join(",",actual));
                clones.Add(clone);
                var props=new MaterialPropertyBlock(); r.GetPropertyBlock(props,i);
                if(props.isEmpty) r.GetPropertyBlock(props);
                int mask=0; for(int k=0;k<keys.Length;k++)
                    if(m.IsKeywordEnabled(keys[k]) || Shader.IsKeywordEnabled(keys[k])) mask|=1<<k;
                var slot=new Slot {id=id, rendererSlot=i, renderer=r.name, material=m.name, shader=m.shader.name, queue=m.renderQueue,
                    pass=m.FindPass("MAINRENDER"),expectedMask=mask,keywords=m.shaderKeywords.OrderBy(k=>k).ToArray(),
                    cloneInitialKeywords=initial,cloneKeywordsAfterCopy=actual,
                    sourceShadowToggle=m.GetFloat("_ShadowOn"),probeShadowToggle=clone.GetFloat("_ShadowOn"),
                    materialWeight=m.GetFloat("_LayerWeight"),effectiveWeight=props.HasFloat("_LayerWeight")?props.GetFloat("_LayerWeight"):m.GetFloat("_LayerWeight"),
                    weightSource=props.HasFloat("_LayerWeight")?"renderer-property-block":"material",
                    textures=m.GetTexturePropertyNames().OrderBy(n=>n).Select(n=>{
                        Texture t=props.HasTexture(n)?props.GetTexture(n):m.GetTexture(n);
                        return t?n+"="+t.name+"|"+t.graphicsFormat+"|"+t.width+"x"+t.height+"|mips="+t.mipmapCount+"|bias="+t.mipMapBias+"|hash="+t.imageContentsHash:n+"=<null>";
                    }).ToArray() };
                if(slot.pass<0) throw new InvalidDataException("MainRender 不存在 "+m.shader.name);
                capture.slots.Add(slot); draws.Add(new Draw{renderer=r,material=clone,index=i,slot=id});
            }
        }
        if (capture.slots.Select(s=>s.id).Distinct().Count()!=14) throw new InvalidDataException("R3 要求 14 槽");
        capture.productionGpuCaptureStatus=closeup ? NativeCapture.Begin(directory) : "not-requested-wide-frame";
    }
    // 使用已在本次受控队列进程中加载的 RenderDoc 公开应用 API。该入口只检查当前进程。
    static class NativeCapture
    {
        [DllImport("kernel32", CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32", CharSet=CharSet.Ansi, ExactSpelling=true)] static extern IntPtr GetProcAddress(IntPtr module,string name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetApi(int version,out IntPtr api);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint Status();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr GetTemplate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetTemplate([MarshalAs(UnmanagedType.LPUTF8Str)]string path);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void StartFrame(IntPtr device,IntPtr window);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint EndFrame(IntPtr device,IntPtr window);
        static IntPtr api;
        static string previousTemplate;
        internal static bool OwnsCapture { get; private set; }
        // renderdoc_app.h 的 RENDERDOC_API_1_0_0 ABI；前 22 个函数指针顺序固定。
        static T Entry<T>(int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(api,index*IntPtr.Size));
        internal static string Begin(string path)
        {
            var module=GetModuleHandle("renderdoc.dll");
            if(module==IntPtr.Zero) return "renderdoc-not-loaded";
            var fn=GetProcAddress(module,"RENDERDOC_GetAPI");
            if(fn==IntPtr.Zero || Marshal.GetDelegateForFunctionPointer<GetApi>(fn)(10000,out api)!=1)
                return "renderdoc-api-unavailable";
            if(Entry<Status>(20)()!=0) return "existing-capture-active";
            previousTemplate=Marshal.PtrToStringUTF8(Entry<GetTemplate>(12)());
            Entry<SetTemplate>(11)(Path.Combine(path,"normal-production"));
            Entry<StartFrame>(19)(IntPtr.Zero,IntPtr.Zero);
            OwnsCapture=Entry<Status>(20)()!=0;
            if(!OwnsCapture) Entry<SetTemplate>(11)(previousTemplate);
            return OwnsCapture?"capturing":"renderdoc-no-active-device";
        }
        internal static string End(string path)
        {
            if(!OwnsCapture) return null;
            try
            {
                if(Entry<EndFrame>(21)(IntPtr.Zero,IntPtr.Zero)==0) return null;
                return Directory.GetFiles(path,"normal-production*.rdc").SingleOrDefault();
            }
            finally {OwnsCapture=false; Entry<SetTemplate>(11)(previousTemplate);}
        }
    }
    static void SaveBytes(string name,byte[] data,int width,int height)
    {
        string file=name+".rgba32f.gz";
        using(var stream=new FileStream(Path.Combine(directory,file),FileMode.CreateNew,FileAccess.Write))
        using(var gzip=new GZipStream(stream,System.IO.Compression.CompressionLevel.Fastest)) gzip.Write(data,0,data.Length);
        capture.files.Add(new Blob {file=file,sha256=Hash(File.ReadAllBytes(Path.Combine(directory,file))),width=width,height=height});
    }
    static void ReadGPU(CommandBuffer cmd,string name,Slot slot=null)
    {
        requests++;
        cmd.RequestAsyncReadback(raw,0,TextureFormat.RGBAFloat,request=>{
            try
            {
                if(request.hasError) throw new IOException("GPU 读回失败 "+name);
                var bytes=request.GetData<byte>().ToArray();
                if(bytes.Length!=raw.width*raw.height*16) throw new InvalidDataException("GPU 输出长度 "+name);
                if(slot!=null)
                {
                    var values=request.GetData<float>();
                    bool mismatch=false;
                    for(int i=0;i<values.Length;i+=4)
                    {
                        if(values[i+2]==0) continue;
                        if(slot.coveredPixels==0) slot.gpuMaskObserved=(int)values[i];
                        mismatch |= values[i+2]!=slot.id || values[i]!=slot.expectedMask;
                        slot.coveredPixels++;
                    }
                    slot.gpuMaskChecked=slot.coveredPixels>0 && !mismatch;
                    if(mismatch) errors.Add("GPU关键词位不同 "+slot.id+" expected="+slot.expectedMask+" first="+slot.gpuMaskObserved);
                }
                SaveBytes(name,bytes,raw.width,raw.height);
            } catch(Exception e){errors.Add(name+" "+e.Message);} finally {requests--;}
        });
    }
    sealed class Inspect : ScriptableRenderPass
    {
        readonly bool beforeFlare;
        internal Inspect(RenderPassEvent stage,bool before)
        {renderPassEvent=stage;beforeFlare=before;if(phase=="probes") ConfigureInput(ScriptableRenderPassInput.Depth);}
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
            if (capturePostProcess && phase=="normal" && !beforeFlare)
                postProcess=Task004R4PostProcessEvidence.ObserveStack(ref data);
            var renderer=data.cameraData.renderer;
            var color=renderer.cameraColorTargetHandle.nameID;
            var depth=renderer.cameraDepthTargetHandle.nameID;
            var cmd=CommandBufferPool.Get("Task004 R3 "+phase);
            try
            {
                if(phase=="gray")
                {
                    cmd.SetRenderTarget(color,depth);
                    cmd.SetGlobalInt("_Task004R3Calibration",1);
                    cmd.DrawProcedural(Matrix4x4.identity,utility,utility.FindPass("R3CALIBRATION"),MeshTopology.Triangles,3);
                }
                cmd.Blit(color,raw);
                string stage=beforeFlare?"scene-before-paraffin":"scene-before-post";
                if(phase=="normal") stage="attempt-"+capture.productionAttempts+"-"+stage;
                else if(phase=="gray") stage="gray-before-post";
                else if(phase=="probes") stage="probe-before-post";
                else stage=phase+"-before-post";
                ReadGPU(cmd,stage);
                if(!beforeFlare && phase=="probes")
                {
                    cmd.SetRenderTarget(raw);
                    cmd.SetGlobalInt("_Task004R3Calibration",0);
                    cmd.DrawProcedural(Matrix4x4.identity,utility,utility.FindPass("R3CALIBRATION"),MeshTopology.Triangles,3);
                    ReadGPU(cmd,"scene-depth");
                    cmd.SetRenderTarget(cbTarget);
                    cmd.SetViewport(new Rect(0,0,33,1));
                    cmd.SetGlobalInt("_Task004R3Calibration",2);
                    cmd.DrawProcedural(Matrix4x4.identity,utility,utility.FindPass("R3CALIBRATION"),MeshTopology.Triangles,3);
                    requests++;
                    cmd.RequestAsyncReadback(cbTarget,0,TextureFormat.RGBAFloat,request=>{
                        try
                        {
                            if(request.hasError) throw new IOException("R3 灯 CB 读回失败");
                            var bytes=request.GetData<byte>().ToArray();
                            if(bytes.Length!=528) throw new InvalidDataException("R3 灯 CB 长度错误");
                            capture.controls.actorCbNumericSha256=Hash(bytes);
                            SaveBytes("actor-cb-numeric",bytes,33,1);
                        } catch(Exception e){errors.Add(e.Message);} finally {requests--;}
                    });
                    cmd.SetRenderTarget(raw);
                    cmd.SetViewport(camera.pixelRect);
                    DrawGeometry(cmd);
                    for(int mode=1;mode<channels.Length;mode++)
                    {
                        if(!closeup && mode!=1 && mode!=24 && mode!=25) continue;
                        DrawProbe(cmd,mode,draws,channels[mode],null);
                    }
                    if (r5 && !closeup)
                    {
                        DrawProbe(cmd,12,draws,channels[12],null);
                        DrawProbe(cmd,13,draws,channels[13],null);
                    }
                    if (r5) DrawProbe(cmd,38,draws,"skin-saturation",null);
                    foreach(var d in draws)
                    {
                        Slot slot=capture.slots.Single(s=>s.id==d.slot);
                        DrawProbe(cmd,25,new[]{d},"slot-"+d.slot+"-mask",slot);
                        if(closeup && (slot.material=="m_eye" || slot.material=="m_ehl" || slot.material=="m_ebs"))
                        {
                            DrawProbe(cmd,1,new[]{d},"slot-"+d.slot+"-depth-alpha",null);
                            DrawProbe(cmd,24,new[]{d},"slot-"+d.slot+"-fragment",null);
                        }
                    }
                }
                cmd.SetRenderTarget(color,depth);
                context.ExecuteCommandBuffer(cmd);
            }
            finally { CommandBufferPool.Release(cmd); }
        }
    }
    static void DrawProbe(CommandBuffer cmd,int mode,IEnumerable<Draw> selected,string name,Slot slot)
    {
        cmd.SetRenderTarget(raw); cmd.ClearRenderTarget(true,true,Color.clear);
        cmd.SetGlobalInt("_Task004R3Mode",mode);
        foreach(var d in selected)
        {
            if(!d.renderer.enabled || d.renderer.forceRenderingOff || !d.renderer.gameObject.activeInHierarchy) continue;
            cmd.SetGlobalFloat("_Task004R3Slot",d.slot);
            cmd.DrawRenderer(d.renderer,d.material,d.index,d.material.FindPass("MAINRENDER"));
        }
        ReadGPU(cmd,name,slot);
    }
    static string Hierarchy(Transform t)
    {return (t.parent ? Hierarchy(t.parent)+"/":"")+t.name+"["+t.GetSiblingIndex()+"]";}
    static void DrawGeometry(CommandBuffer cmd)
    {
        cmd.SetRenderTarget(raw); cmd.ClearRenderTarget(true,true,Color.clear);
        var planes=GeometryUtility.CalculateFrustumPlanes(camera);
        int pass=utility.FindPass("R3GEOMETRY");
        foreach(var r in UnityEngine.Object.FindObjectsOfType<Renderer>().OrderBy(x=>Hierarchy(x.transform),StringComparer.Ordinal))
        {
            if(!r.enabled || r.forceRenderingOff || (camera.cullingMask & (1<<r.gameObject.layer))==0 ||
                !GeometryUtility.TestPlanesAABB(planes,r.bounds)) continue;
            var mesh=r is SkinnedMeshRenderer sk?sk.sharedMesh:r.GetComponent<MeshFilter>()?.sharedMesh;
            if(!mesh) continue;
            var materials=r.sharedMaterials;
            for(int i=0;i<Math.Min(mesh.subMeshCount,materials.Length);i++)
            {
                int id=capture.geometry.Count+1;
                capture.geometry.Add(new Geometry{id=id,path=Hierarchy(r.transform),submesh=i,material=materials[i]?materials[i].name:null});
                cmd.SetGlobalFloat("_Task004R3GeometryId",id);
                cmd.DrawRenderer(r,utility,i,pass);
            }
        }
        ReadGPU(cmd,"mesh-id-depth");
    }
    static Task004DisplayPngExporter.Receipt WritePair(RenderTexture target,string path,Texture2D rawRgb,string name)
    {
        return Task004DisplayPngExporter.Write(target,path,rawRgb,Path.Combine(directory,name+"-raw.png"),(before,after)=>{
            SaveBytes(name,before,target.width,target.height);
            SaveBytes(name+"-after-export",after,target.width,target.height);
        });
    }

    internal static void WriteProduction(RenderTexture target,string path,Texture2D rawRgb,bool failed=false)
    {
        if (r4)
        {
            var r4Capture=(R4Capture)capture;
            r4Capture.productionExport=WritePair(target,path,rawRgb,"post-rt");
            if (failed)
                File.WriteAllText(Path.Combine(directory,"capture-incomplete.json"),JsonUtility.ToJson(r4Capture,true));
        }
        else if (arm!=null)
            File.WriteAllBytes(path,rawRgb.EncodeToPNG()); // R3 历史入口保留原输出契约。
        else
            Task004DisplayPngExporter.Write(target,path,rawRgb);
    }

    static void SaveTarget(RenderTexture target,string name,bool png)
    {
        var previous=RenderTexture.active; RenderTexture.active=target;
        if (r4 && png)
        {
            var rawRgb=new Texture2D(target.width,target.height,TextureFormat.RGB24,false);
            try
            {
                rawRgb.ReadPixels(new Rect(0,0,target.width,target.height),0,0);
                rawRgb.Apply();
                ((R4Capture)capture).grayExport=WritePair(target,Path.Combine(directory,name+".png"),rawRgb,name);
            }
            finally {RenderTexture.active=previous; DestroyImmediate(rawRgb);}
            return;
        }
        var texture=new Texture2D(target.width,target.height,TextureFormat.RGBAFloat,false,true);
        try
        {
            texture.ReadPixels(new Rect(0,0,target.width,target.height),0,0); texture.Apply();
            SaveBytes(name,texture.GetRawTextureData<byte>().ToArray(),target.width,target.height);
            if(png)
            {
                var rgb=new Texture2D(target.width,target.height,TextureFormat.RGB24,false);
                try {rgb.ReadPixels(new Rect(0,0,target.width,target.height),0,0);rgb.Apply();File.WriteAllBytes(Path.Combine(directory,name+".png"),rgb.EncodeToPNG());}
                finally {DestroyImmediate(rgb);}
            }
        } finally {RenderTexture.active=previous;DestroyImmediate(texture);}
    }
    internal static void Retry()
    {
        if(arm==null) return;
        AsyncGPUReadback.WaitAllRequests();
        capture.productionAttempts++;
    }
    internal static void End(LiveContext ctx,int frame,RenderTexture target,string pngPath)
    {
        if(arm==null) return;
        try
        {
            if (!r4) SaveTarget(target,"post-rt",false);
            capture.productionPngSha256=Hash(File.ReadAllBytes(pngPath));
            if (NativeCapture.OwnsCapture)
            {
                string archive=NativeCapture.End(directory);
                capture.productionGpuCaptureStatus=archive==null?"capture-returned-no-archive":"archived-pending-draw-inspection";
                if(archive!=null)
                {
                    capture.productionGpuCaptureFile=Path.GetFileName(archive);
                    using (var stream=File.OpenRead(archive))
                    using (var hash=SHA256.Create())
                        capture.productionGpuCaptureSha256=BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
                }
            }
            AsyncGPUReadback.WaitAllRequests();
            foreach(string stage in new[]{"scene-before-paraffin","scene-before-post"})
            {
                string file=stage+".rgba32f.gz";
                var attempt=capture.files.Single(b=>b.file=="attempt-"+capture.productionAttempts+"-"+file);
                File.Copy(Path.Combine(directory,attempt.file),Path.Combine(directory,file));
                capture.files.Add(new Blob{file=file,sha256=attempt.sha256,width=attempt.width,height=attempt.height});
            }
            if (capturePostProcess)
            {
                var r4Capture=(R4Capture)capture;
                r4Capture.postProcessEvidenceFile="post-processing/evidence.json";
                string evidencePath=Path.Combine(directory,r4Capture.postProcessEvidenceFile);
                r4Capture.postProcessEvidenceSha256=Task004R4PostProcessEvidence.Save(postProcess,camera,frame,evidencePath);
                postProcess=null;
            }
            phase="probes"; camera.Render();
            // 先结束该批读回，避免下一轮重复占用整帧资源。
            AsyncGPUReadback.WaitAllRequests();
            if(closeup)
            {
                phase="gray"; camera.Render(); SaveTarget(target,"gray-post-rt",true);
                capture.grayExportSha256=Hash(File.ReadAllBytes(Path.Combine(directory,"gray-post-rt.png")));

                // GenericPost owns these passes outside the legacy VolumeProfile.
                if(LiveSongConfig.Enabled)
                    Debug.Log("[GenericStage] R3 legacy profile ablations not applicable, GPU slot diagnostics retained");
                else
                {
                var profile=ctx.GlobalVolumeProfile;
                if(!profile || !profile.TryGet<Bloom>(out var bloom) || !profile.TryGet<DepthOfField>(out var dof))
                    throw new InvalidDataException("R3 找不到当前 Bloom/DoF 配置");
                foreach(var component in new VolumeComponent[]{bloom,dof})
                {
                    bool enabled=component.active;
                    try
                    {
                        component.active=false;
                        phase=component==bloom?"without-bloom":"without-dof";
                        camera.Render(); SaveTarget(target,phase,false);
                    }
                    finally {component.active=enabled;}
                }
                }
            }
            AsyncGPUReadback.WaitAllRequests();
            if(requests!=0 || errors.Count!=0) throw new IOException("R3 GPU取证未完成 "+requests+" "+String.Join("; ",errors));
            if(!capture.files.Any(b=>b.file=="scene-before-post.rgba32f.gz") || !capture.files.Any(b=>b.file=="scene-before-paraffin.rgba32f.gz")
                || !capture.files.Any(b=>b.file=="slot-14-mask.rgba32f.gz")) throw new InvalidDataException("R3 渲染功能缺少必要目标");
            capture.files.Sort((a,b)=>String.CompareOrdinal(a.file,b.file));
            File.WriteAllText(Path.Combine(directory,"capture.json"),JsonUtility.ToJson(capture,true));
            Debug.Log((r5 ? "[Task004 R5] arm=" : r4 ? "[Task004 R4] arm=" : "[Task004 R3] arm=")+arm+" frame="+frame+" slots="+capture.slots.Count+" gpuCovered="+capture.slots.Count(s=>s.gpuMaskChecked));
        }
        catch(Exception)
        {
            AsyncGPUReadback.WaitAllRequests();
            if(capture!=null) File.WriteAllText(Path.Combine(directory,"capture-incomplete.json"),JsonUtility.ToJson(capture,true));
            throw;
        }
        finally
        {
            AsyncGPUReadback.WaitAllRequests();
            if (NativeCapture.OwnsCapture) NativeCapture.End(directory);
            capture=null;phase=null;camera=null;
            foreach(var m in clones) DestroyImmediate(m);
            clones.Clear();draws.Clear();errors.Clear();raw.Release();DestroyImmediate(raw);cbTarget.Release();DestroyImmediate(cbTarget);DestroyImmediate(utility);
        }
    }
}
