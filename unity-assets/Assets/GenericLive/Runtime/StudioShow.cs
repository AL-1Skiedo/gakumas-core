#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.All001;
using TrueLive.Replay;
using Obj=UnityEngine.Object;

// Main thread only. Nested intervals are inclusive. No formatting, file writes
// or marker-name lookups while a benchmark draw is being timed.
enum SamplePart {
    Sample, Modules, Director, Wind, Actor, Dynamics, Advance, PoseInput, Restore, Motion, Body,
    Publish, Probe, Face, Surface, Props, View, Rig, LightProgram, Animate, Devices, Planars,
    StageDevices, Lamps, Forward, Beams, Monitor, Crowd, Stage, Tracks, Emitters, SH, Post, Count
}
static class SampleCost
{
    struct Cell { internal long ticks,bytes; internal int calls; }
    const int width=(int)SamplePart.Count;
    static Cell[] values;
    static string path;
    static int offset=-1,rows;
    static Func<long> allocated;
    static Span total;
    internal static void Start(string dir,int expectedDraws) {
        Stop();
#if !ENABLE_IL2CPP
        var method=typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread",Type.EmptyTypes);
        if(method!=null)allocated=(Func<long>)Delegate.CreateDelegate(typeof(Func<long>),method);
#endif
        long initial=allocated?.Invoke()??0;
        values=new Cell[checked(expectedDraws*width)];
        Array.Clear(values,0,values.Length);
        if(allocated!=null && allocated()<=initial)allocated=null;
        path=Path.Combine(dir,"sample-cost.csv");
        rows=0;
    }
    internal readonly struct Span : IDisposable
    {
        readonly long started,initial;
        readonly int slot;
        internal Span(int index){
            slot=index+1;
            initial=allocated?.Invoke()??0;
            started=System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public void Dispose(){
            if(slot==0)return;
            long elapsed=System.Diagnostics.Stopwatch.GetTimestamp()-started;
            ref var cell=ref values[slot-1];
            cell.ticks+=elapsed;
            cell.bytes+=(allocated?.Invoke()??0)-initial;
            ++cell.calls;
        }
    }
    internal static Span Track(SamplePart part)=>offset<0?default:new Span(offset+(int)part);
    internal static void Begin(int draw){
        if(values==null)return;
        offset=checked(draw*width);
        if(offset>=values.Length)Array.Resize(ref values,checked(offset*2+width));
        total=Track(SamplePart.Sample);
    }
    internal static void End(){
        if(offset<0)return;
        total.Dispose();
        rows=offset/width+1;
        offset=-1;
    }
    static void Number(char[] line,ref int length,long n){
        if(length!=0)line[length++]=',';
        if(n<0){line[length++]='-';n=-n;}
        int begin=length;
        do {line[length++]=(char)('0'+n%10);n/=10;}while(n!=0);
        for(int end=length-1;begin<end;begin++,end--){
            char c=line[begin];line[begin]=line[end];line[end]=c;
        }
    }
    internal static void Stop(){
        if(values==null)return;
        offset=-1;
        var raw=values;values=null;
        using var f=new StreamWriter(path);
        f.Write("draw,ticksPerSecond");
        for(int k=0;k<width;++k){
            string label=((SamplePart)k).ToString();
            f.Write(","+label+"Ticks,"+label+"Bytes,"+label+"Calls");
        }
        f.WriteLine();
        var line=new char[(width*3+2)*22];
        for(int i=0;i<rows;++i){
            int length=0;
            Number(line,ref length,i);Number(line,ref length,System.Diagnostics.Stopwatch.Frequency);
            for(int k=0;k<width;++k){
                ref var c=ref raw[i*width+k];
                Number(line,ref length,c.ticks);
                Number(line,ref length,allocated!=null?c.bytes:-1);
                Number(line,ref length,c.calls);
            }
            f.WriteLine(line,0,length);
        }
    }
}

sealed class SongCard
{
    public string id,dir;
    public double duration,fps;
    public static SongCard Read(string folder){
        var cfg=JsonUtility.FromJson<LiveSongConfig>(File.ReadAllText(Path.Combine(folder,"song.json")));
        if(cfg==null || string.IsNullOrWhiteSpace(cfg.programId) || !(cfg.fps>0) || cfg.totalFrames<=0)
            throw new InvalidDataException("Invalid show manifest in "+folder);
        // The cast catalog describes its own authored sample rate. Only the
        // show clock specifies the output ticks and the physics integration rate.
        return new SongCard {id=cfg.programId,dir=folder,duration=cfg.totalFrames/cfg.fps,fps=cfg.fps};
    }
}
// ComputeBuffer and GraphicsBuffer are not UnityEngine.Object. Track all
// program allocations until their native handle is no longer valid.
static class StudioBufferOwners
{
    static readonly List<ComputeBuffer> compute=new List<ComputeBuffer>();
    static readonly List<GraphicsBuffer> graphics=new List<GraphicsBuffer>();
    public static ComputeBuffer Record(ComputeBuffer b){compute.Add(b);return b;}
    public static GraphicsBuffer Record(GraphicsBuffer b){graphics.Add(b);return b;}
    public static string State(){
        compute.RemoveAll(b=>!b.IsValid());
        graphics.RemoveAll(b=>!b.IsValid());
        return $"computeBuffers={compute.Count} graphicsBuffers={graphics.Count} computeBytes={compute.Sum(b=>(long)b.count*b.stride)} graphicsBytes={graphics.Sum(b=>(long)b.count*b.stride)}";
    }
    public static void ReleaseRemaining(){
        var status=State();
        if(compute.Count>0 || graphics.Count>0)Debug.LogWarning("[BufferOwner] disposed orphaned song buffers "+status);
        foreach(var b in compute)b.Dispose();
        foreach(var b in graphics)b.Dispose();
        compute.Clear();graphics.Clear();
    }
}
sealed class StudioShow:IDisposable
{
    public readonly SongCard card;
    public readonly LiveConsoleEffects fx=new LiveConsoleEffects();
    public LiveConsoleCamera views;
    public Camera camera;
    public RenderTexture screen;
    public bool native=>true;
    GenericCastModule ensemble;
    public GenericLiveCast cast=>ensemble?.cast;
    public StudioShow venue=>this;
    public int LiveParticles=>GenericStage.LiveParticles;
    public GenericGpuCrowd crowd;
    public int frameCount;
    public string shot;
    public int frame;
    public bool stageFX=true;
    public double time;
    public int SlotCount=>ctx.CastNodes?.Length??(ctx.Rig==null?0:1);
    public int Lights=>ctx.StageLitLights;
    public int ActiveSystems=>ctx.ModuleMetrics.TryGetValue("emitters",out var value)?(int)value:0;
    public bool SlotEnabled(int i)=>cast?.IsVisible(i)??ctx.Rig.Root.activeSelf;
    public void Enable(int i,bool v){if(cast!=null)cast.SetVisible(i,v);else ctx.Rig.Root.SetActive(v);}
    readonly List<ILiveModule> modules=new List<ILiveModule>();
    LiveContext ctx;
    M4_ActorSwingModule swing;
    GenericLightRig lights;
    LivePresentation presentation;
    readonly bool benchmark;
    int initialized;
    Stage4bLightConsumer beams;
    GameObject stage;
    int prior=-1;
    int sampleIndex=-1,sampledUpdate=-1;
    double lastSampleWall;
    UniversalRenderPipelineAsset pipeline;

    public StudioShow(SongCard selected,string logDir,bool benchmark){
        this.benchmark=benchmark;
        card=selected;
        try{Load(logDir);}catch{Dispose();throw;}
    }
    void Load(string logDir){
        string path=Path.Combine(card.dir,"song.json");
        if(!File.Exists(path))throw new FileNotFoundException("GenericLive song manifest",path);
        Environment.SetEnvironmentVariable("GAKUMAS_LIVE_CONFIG",path);
        Environment.SetEnvironmentVariable("GAKUMAS_GENERIC_PIPELINE","1");
        Environment.SetEnvironmentVariable("M9_OUT_DIR",logDir);
        LiveSongConfig.Reset();
        var bindings=StudioBindings.Current;
        var c=LiveSongConfig.Current;
        if(!File.Exists(c.stageStream))throw new InvalidDataException("Standalone playback requires an offline stage stream");
        if(!string.IsNullOrEmpty(c.titanPath))throw new NotSupportedException("UI overlay requires a later player");
        if(benchmark && (c.fixedStepRate!=60 || c.fps!=60 || c.width!=1920 || c.height!=816))
            throw new InvalidDataException("Benchmark requires 1920x816 and a 60 Hz show and integration clock");
        presentation=new LivePresentation(c);
        QualitySettings.shadowDistance=25f;
        pipeline=Obj.Instantiate(bindings.pipeline);
        // Renderer data is shared by the cloned asset. Install on that source before the first render.
        GenericStage.Install(bindings.rendererData);
        GraphicsSettings.defaultRenderPipeline=pipeline;QualitySettings.renderPipeline=pipeline;
        string cameraTable;
        Transform[] bones;
        {
            frameCount=c.totalFrames;cameraTable=c.cameraPath;
            ctx=new LiveContext{RootDir=c.actorRoot,DataDir=c.dataDir,OutDir=logDir,RenderWidth=c.width,RenderHeight=c.height,Fps=c.fps,TotalFrames=c.totalFrames};
            if(!string.IsNullOrEmpty(c.castProgram))
            {
                modules.Add(ensemble=new GenericCastModule());
                cameraTable=c.directorPath;
            }
            else
            {
                modules.Add(new M1_RigCameraSyncModule());
                modules.Add(swing=new M4_ActorSwingModule(c.physicsPath){Playing=true});
                modules.Add(new M3_MicrophoneModule());modules.Add(new M2_ActorMaterialModule());
            }
            modules.Sort((a,b)=>a.Order.CompareTo(b.Order));
            foreach(var m in modules){m.Initialize(ctx);initialized++;}
            camera=ctx.MainCamera;bones=ctx.Rig?.Nodes??ctx.CastNodes[0];
            foreach(var r in ctx.ActorRenderers)if(r){
                r.updateWhenOffscreen=true;
                r.forceMatrixRecalculationPerRender=true;
                if(r.sharedMesh){var b=r.sharedMesh.bounds;r.localBounds=new Bounds(b.center,b.size*1.5f);}
            }
            Task004ActorProbeSource.Disable();
            stage=GenericStage.Build(ctx);ctx.ModuleMetrics["M5.stageRoot"]=stage;
            lights=new GenericLightRig(ctx);beams=new Stage4bLightConsumer(ctx);
            GenericStage.Canvas?.Initialize();
            if(!string.IsNullOrEmpty(c.programDir)){
                crowd=GenericGpuCrowd.Open(camera,c.programDir,c.programId,c.crowdTextures);
                if(crowd!=null)crowd.CanDraw=()=>{crowd.Bake=(Color)Shader.GetGlobalVector("_VLLightmapColor");return fx.Crowd;};
            }
        }
        camera.enabled=false;camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=Color.black;
        camera.allowHDR=true;camera.allowMSAA=false;camera.aspect=(float)c.width/c.height;
        var old=camera.targetTexture;
        if(old){StudioResources.Free("Show.Screen");old.Release();Obj.DestroyImmediate(old);}
        screen=new RenderTexture(c.width,c.height,24,RenderTextureFormat.ARGBHalf);
        if(!screen.Create()||screen.width!=c.width||screen.height!=c.height)throw new InvalidOperationException("HDR render target mismatch");
        StudioResources.Rt("Show.Screen",screen);
        camera.targetTexture=screen;
        var data=camera.GetUniversalAdditionalCameraData();data.renderShadows=true;data.renderPostProcessing=false;
        views=new LiveConsoleCamera(camera,cameraTable,bones,card.fps,frameCount);
        Debug.Log($"[Song] {card.id} fps={card.fps} fixedStepRate={c.fixedStepRate} shots={views.Shots.Length} seats={crowd?.SeatCount} stageStream={c.stageStream} director={c.directorPath} wind={c.actorWindPath} props={c.propsPath} venueFx={c.venueFxPath} post={c.postPath}");
        Sample(0);
    }
    internal readonly double[] cost=new double[12];
    double tick;
    void Mark(int index){
        double now=Time.realtimeSinceStartupAsDouble;cost[index]=(now-tick)*1000;tick=now;
    }
    public void Sample(double t){
        Array.Clear(cost,0,cost.Length);tick=Time.realtimeSinceStartupAsDouble;
        time=Math.Min(card.duration,Math.Max(0,t));frame=Math.Min(frameCount-1,(int)Math.Floor(time*card.fps+1e-9));
        {
            double stamp=frame/card.fps;
            // Director ticks can be skipped when a draw is late. Temporal AA,
            // deferred history and flares follow consecutive engine submissions.
            // The cast and its integration clock still sample the authored tick.
            if(sampledUpdate!=Time.frameCount && (benchmark || frame!=prior)){
                double now=Time.realtimeSinceStartupAsDouble;
                double delta=sampleIndex<0?0:Math.Max(0,now-lastSampleWall);
                lastSampleWall=now;
                sampledUpdate=Time.frameCount;
                LiveSongConfig.SetSample(frame,stamp,++sampleIndex,(float)delta,delta);
            }
            if(swing!=null)swing.Enabled=fx.Physics;
            if(ensemble!=null)ensemble.PhysicsEnabled=fx.Physics;
            if(frame!=prior){
                using(SampleCost.Track(SamplePart.Modules))
                    for(int i=0;i<modules.Count;i++){modules[i].EvaluateFrame(ctx,frame,stamp);Mark(i);}
                shot=ctx.CurrentShotName;
                using(SampleCost.Track(SamplePart.View))views.CaptureDirector(ctx.ActorRenderers);
                using(SampleCost.Track(SamplePart.Rig))lights.Evaluate(frame);
                using(SampleCost.Track(SamplePart.Beams))beams.Apply(frame);
                Mark(4);
                using(SampleCost.Track(SamplePart.Monitor))GenericStage.Canvas?.Sample(stamp);
                Mark(5);
            }
            if(!benchmark)views.Apply();
            Shader.SetGlobalVector("_CameraPos",camera.transform.position);
            fx.Target=views.Target;
            using(SampleCost.Track(SamplePart.Crowd))
                if(crowd!=null){crowd.Animated=fx.Crowd;crowd.Apply(stamp);}
            Mark(6);GenericStage.ShowStageFx=stageFX;
            using(SampleCost.Track(SamplePart.Stage))
                GenericStage.Evaluate(ctx,frame,fx.DoF,benchmark?null:fx,frame!=prior,views.ShotKey(shot));
            if(crowd!=null)crowd.Bake=(Color)GenericPostBridge.Indirect;
        }
        Mark(7);prior=frame;
    }
    public void Invalidate(){prior=-1;sampleIndex=sampledUpdate=-1;GenericTemporalAA.Reset();GenericDeferredFeature.InvalidateHistory();}
    public void Render(){
        double stamp=LiveSongConfig.Seconds(frame);
        var begin=tick;
        GpuCost.Begin("monitorCapture");
        GenericStage.Canvas?.Capture(camera,stamp);
        GpuCost.End("monitorCapture");
        Mark(9);
        GpuCost.Begin("cameraRenderTAA");
        GenericTemporalAA.Render(camera,frame,views.ShotKey(shot));
        GpuCost.End("cameraRenderTAA");
        Mark(10);
        GpuCost.Begin("presentationComposite");
        presentation.Composite(screen,frame,stamp,camera);
        GpuCost.End("presentationComposite");
        Mark(11);
        cost[8]=(tick-begin)*1000;
    }
    public void Dispose(){
        if(camera)camera.targetTexture=null;
        if(RenderTexture.active==screen)RenderTexture.active=null;
        presentation?.Dispose();crowd?.Dispose();beams?.Dispose();lights?.Dispose();
        if(pipeline){
            GenericStage.Canvas?.Dispose();GenericStage.Cleanup();GenericTemporalAA.Dispose();Task004ActorProbeSource.Disable();
            for(int i=initialized-1;i>=0;i--)modules[i].Cleanup(ctx);
            if(ctx?.Rig!=null && ctx.Rig.Root)Obj.DestroyImmediate(ctx.Rig.Root);
        }
        if(ctx!=null)ctx.ModuleMetrics.Clear();
        if(screen){StudioResources.Free("Show.Screen");screen.Release();Obj.DestroyImmediate(screen);}
        GraphicsSettings.defaultRenderPipeline=StudioBindings.Current.pipeline;
        QualitySettings.renderPipeline=StudioBindings.Current.pipeline;
        if(pipeline)Obj.DestroyImmediate(pipeline);
        StudioBufferOwners.ReleaseRemaining();
        modules.Clear();initialized=0;
        camera=null;screen=null;views=null;ctx=null;
        presentation=null;crowd=null;lights=null;beams=null;ensemble=null;swing=null;stage=null;
        pipeline=null;

        GenericDeferredFeature.UseSSR=GenericDeferredFeature.UseGTAO=true;
    }
}
#endif
