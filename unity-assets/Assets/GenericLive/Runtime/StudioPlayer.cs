#if !UNITY_EDITOR
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.EventSystems;
using MemStats=UnityEngine.Profiling.Profiler;
using TrueLive.All001;
using Object=UnityEngine.Object;

// Process-level counters. Unity's graphics allocator is not a measure of WDDM residency.
// The decoder consumes its reference in PreUpdate. Publish the current song
// clock before that point without changing the engine's other loop systems.
sealed class StudioVideoPhase:IDisposable
{
    readonly UnityEngine.LowLevel.PlayerLoopSystem.UpdateFunction update;
    public StudioVideoPhase(UnityEngine.LowLevel.PlayerLoopSystem.UpdateFunction tick){
        update=tick;
        Change(true);
    }
    void Change(bool add){
        var root=UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
        for(int i=0;i<root.subSystemList.Length;i++){
            var group=root.subSystemList[i];
            if(group.type!=typeof(UnityEngine.PlayerLoop.PreUpdate))continue;
            var systems=new List<UnityEngine.LowLevel.PlayerLoopSystem>(group.subSystemList);
            systems.RemoveAll(x=>x.type==typeof(StudioVideoPhase));
            if(add){
                int at=systems.FindIndex(x=>x.type==typeof(UnityEngine.PlayerLoop.PreUpdate.UpdateVideo));
                if(at<0)throw new InvalidOperationException("Missing PreUpdate video decoder");
                systems.Insert(at,new UnityEngine.LowLevel.PlayerLoopSystem{type=typeof(StudioVideoPhase),updateDelegate=update});
            }
            group.subSystemList=systems.ToArray();
            root.subSystemList[i]=group;
            UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(root);
            return;
        }
        if(add)throw new InvalidOperationException("Missing PreUpdate");
    }
    public void Dispose()=>Change(false);
}

sealed class StudioRow
{
    readonly char[] buf=new char[2048];
    int n;
    void Next(){if(n>0)buf[n++]=',';}
    public StudioRow Number(double number,string format="R"){
        Next();
        if(!number.TryFormat(buf.AsSpan(n),out int used,format.AsSpan(),CultureInfo.InvariantCulture))
            throw new InvalidDataException("CSV row overflow");
        n+=used;return this;
    }
    public StudioRow Int(long number){
        Next();
        if(!number.TryFormat(buf.AsSpan(n),out int used,default,CultureInfo.InvariantCulture))
            throw new InvalidDataException("CSV row overflow");
        n+=used;return this;
    }
    public StudioRow UInt(ulong number)=>Int(checked((long)number));
    public StudioRow Text(string s){
        Next();buf[n++]='"';
        foreach(char c in s){if(c=='"')buf[n++]=c;buf[n++]=c;}
        buf[n++]='"';return this;
    }
    public void End(StreamWriter writer){
        writer.WriteLine(buf,0,n);n=0;
    }
}

// Same WDDM counter as Get-Counter. Query only at release boundaries,
// synchronously after the boundary UTC marker and before loading another song.
static class StudioDedicatedMemory
{
    [DllImport("pdh.dll",CharSet=CharSet.Unicode)] static extern uint PdhOpenQueryW(string source,IntPtr user,out IntPtr query);
    [DllImport("pdh.dll",CharSet=CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query,string path,IntPtr user,out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter,uint format,ref uint bytes,out uint count,IntPtr output);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
    public static long Measure(){
        if(PdhOpenQueryW(null,IntPtr.Zero,out var q)!=0)return -1;
        IntPtr block=IntPtr.Zero;
        try{
            if(PdhAddEnglishCounterW(q,@"\GPU Process Memory(*)\Dedicated Usage",IntPtr.Zero,out var c)!=0 || PdhCollectQueryData(q)!=0)return -1;
            uint bytes=0,count=0;
            PdhGetFormattedCounterArrayW(c,0x400,ref bytes,out count,IntPtr.Zero);
            if(bytes==0)return -1;
            block=Marshal.AllocHGlobal(checked((int)bytes));
            if(PdhGetFormattedCounterArrayW(c,0x400,ref bytes,out count,block)!=0)return -1;
            using var process=System.Diagnostics.Process.GetCurrentProcess();
            string prefix="pid_"+process.Id+"_luid_";
            long total=0;
            // x64 PDH_FMT_COUNTERVALUE_ITEM_W: LPWSTR, DWORD, alignment, LARGE.
            for(int i=0;i<count;i++){
                var row=IntPtr.Add(block,i*24);
                if(Marshal.ReadInt32(row,8)>1)continue;
                var id=Marshal.PtrToStringUni(Marshal.ReadIntPtr(row));
                if(id!=null && id.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                    total+=Marshal.ReadInt64(row,16);
            }
            return total>0?total:-1;
        }finally{if(block!=IntPtr.Zero)Marshal.FreeHGlobal(block);PdhCloseQuery(q);}
    }
}
sealed class StudioMemory:IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Counters
    {
        internal uint size,faults;
        internal ulong peakWorking,workingSet,peakPaged,paged,peakNonPaged,nonPaged,pagefile,peakPagefile,privateBytes;
    }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr process,ref Counters counters,uint size);
    [DllImport("StudioGpuCost",CallingConvention=CallingConvention.Cdecl)]
    static extern ulong StudioLocalMemory(IntPtr nativeTexture);
    readonly IntPtr nativeTexture;
    readonly StreamWriter writer;
    double next;
    readonly bool gcCounter=CpuPassCost.ThreadAllocationBytes()>0;
    public int Samples {get;private set;}
    public StudioMemory(string dir)
    {
        nativeTexture=Texture2D.whiteTexture.GetNativeTexturePtr();
        writer=new StreamWriter(Path.Combine(dir,"memory.csv")){AutoFlush=true};
        writer.WriteLine("draw,seconds,workingSetBytes,privateBytes,managedBytes,utcTicks,dxgiLocalCurrentUsageBytes,monoHeapBytes,monoUsedBytes,unityAllocatedBytes,unityReservedBytes,unityUnusedReservedBytes,driverAllocatedBytes,collectionCount,mainAllocatedBytes,pdhDedicatedBytes,pdhTicks");
    }
    public static ulong Local()=>StudioLocalMemory(Texture2D.whiteTexture.GetNativeTexturePtr());
    public static string Boundary(){
        var values=new Counters{size=(uint)Marshal.SizeOf<Counters>()};
        if(!GetProcessMemoryInfo(GetCurrentProcess(),ref values,values.size))throw new IOException("Process memory counters");
        return $"privateBytes={values.privateBytes} dxgiBytes={StudioLocalMemory(Texture2D.whiteTexture.GetNativeTexturePtr())} monoBytes={GC.GetTotalMemory(false)} allocatedBytes={MemStats.GetTotalAllocatedMemoryLong()}";
    }
    public void EndDraw(double elapsed,int lights)
    {
        var values=new Counters{size=(uint)Marshal.SizeOf<Counters>()};
        if(!GetProcessMemoryInfo(GetCurrentProcess(),ref values,values.size))throw new IOException("Process memory counters");
        StudioResources.End(elapsed,lights,values.privateBytes,StudioLocalMemory(nativeTexture));
    }
    public void Sample(int draw,double elapsed,bool last=false)
    {
        if(!last && elapsed<next)return;
        next=Math.Floor(elapsed)+1;
        var values=new Counters {size=(uint)Marshal.SizeOf<Counters>()};
        if(!GetProcessMemoryInfo(GetCurrentProcess(),ref values,values.size))throw new IOException("Process memory counters");
        var pdh=StudioDedicatedMemory.Measure();
        long now=DateTime.UtcNow.Ticks;
        writer.WriteLine($"{draw},{elapsed:F6},{values.workingSet},{values.privateBytes},{GC.GetTotalMemory(false)},{DateTime.UtcNow.Ticks},{StudioLocalMemory(nativeTexture)},{MemStats.GetMonoHeapSizeLong()},{MemStats.GetMonoUsedSizeLong()},{MemStats.GetTotalAllocatedMemoryLong()},{MemStats.GetTotalReservedMemoryLong()},{MemStats.GetTotalUnusedReservedMemoryLong()},{MemStats.GetAllocatedMemoryForGraphicsDriver()},{GC.CollectionCount(0)},{(gcCounter?CpuPassCost.ThreadAllocationBytes():-1)},{pdh},{now}");
        Samples++;
    }
    public void Dispose()
    {
        writer.Dispose();
    }
}

// Entry-to-entry timings are measured on the game thread. The engine's own
// Present and render-thread samples arrive later, so preserve their raw CPU
// timestamps instead of assigning them to the draw that retrieved the data.
sealed class StudioFrameProbe:IDisposable
{
    readonly StreamWriter gaps,present;
    readonly FrameTiming[] timings=new FrameTiming[12];
    readonly StudioRow row=new StudioRow();
    readonly bool enabled=FrameTimingManager.IsFeatureEnabled();
    double submit,logEnd,guiStart,guiEnd,tail;
    int lastDraw=-1,engineFrame;
    public StudioFrameProbe(string dir){
        gaps=new StreamWriter(Path.Combine(dir,"gaps.csv"));
        gaps.WriteLine("previousDraw,engineFrame,submitToNextEntryMs,traceMs,beforeRepaintMs,guiMs,toEndOfFrameMs,endOfFrameToNextEntryMs");
        present=new StreamWriter(Path.Combine(dir,"present.csv"));
        present.WriteLine("retrievedAtDraw,cpuFrequency,frameStartTimestamp,firstSubmitTimestamp,cpuTimePresentCalled,cpuTimeFrameComplete,cpuFrameMs,cpuMainThreadMs,cpuMainThreadPresentWaitMs,cpuRenderThreadMs,gpuFrameMs,syncInterval");
    }
    public void Start(int draw,double start){
        if(lastDraw>=0){
            double Delta(double to,double from)=>to>0 && from>0?(to-from)*1000:double.NaN;
            row.Int(lastDraw).Int(engineFrame).Number(Delta(start,submit),"F6").Number(Delta(logEnd,submit),"F6")
                .Number(Delta(guiStart,logEnd),"F6").Number(Delta(guiEnd,guiStart),"F6")
                .Number(Delta(tail,guiEnd),"F6").Number(Delta(start,tail),"F6").End(gaps);
        }
        lastDraw=draw;engineFrame=Time.frameCount;
        submit=logEnd=guiStart=guiEnd=tail=0;
        ReadTimings(draw);
        if(enabled)FrameTimingManager.CaptureFrameTimings();
    }
    public ulong LatestFrame {get;private set;}
    public void ReadTimings(int draw){
        if(!enabled)return;
        var lastSeen=LatestFrame;
        uint count=FrameTimingManager.GetLatestTimings((uint)timings.Length,timings);
        for(int i=0;i<count;i++){
            var t=timings[i];
            if(t.frameStartTimestamp<=lastSeen)continue;
            LatestFrame=Math.Max(LatestFrame,t.frameStartTimestamp);
            row.Int(draw).UInt(FrameTimingManager.GetCpuTimerFrequency()).UInt(t.frameStartTimestamp)
                .UInt(t.firstSubmitTimestamp).UInt(t.cpuTimePresentCalled).UInt(t.cpuTimeFrameComplete)
                .Number(t.cpuFrameTime,"F6").Number(t.cpuMainThreadFrameTime,"F6").Number(t.cpuMainThreadPresentWaitTime,"F6")
                .Number(t.cpuRenderThreadFrameTime,"F6").Number(t.gpuFrameTime,"F6").Int(t.syncInterval).End(present);
        }
    }
    public void Submitted(double value)=>submit=value;
    public void TraceDone()=>logEnd=Time.realtimeSinceStartupAsDouble;
    public void BeginGui()=>guiStart=Time.realtimeSinceStartupAsDouble;
    public void EndGui()=>guiEnd=Time.realtimeSinceStartupAsDouble;
    public void AtTail()=>tail=Time.realtimeSinceStartupAsDouble;
    public void Dispose(){gaps.Dispose();present.Dispose();}
}

public sealed partial class StudioPlayer:MonoBehaviour
{
    StudioShow show;
    StudioFrameProbe probe;
    readonly StudioRow row=new StudioRow();
    StudioVideoPhase decoder;
    void TickDecoder(){
        if(quit||!ready||!playing||!bench||trace==null)return;
        try{GenericStage.Canvas?.UpdateDecoder(Time.realtimeSinceStartupAsDouble-started);}
        catch(Exception e){Fail(e);}
    }
    [DllImport("kernel32.dll")] static extern bool QueryPerformanceCounter(out ulong ticks);
    ulong lastQpc;
    IEnumerator ProbeFrameTail(){
        var tail=new WaitForEndOfFrame();
        while(probe!=null){yield return tail;probe?.AtTail();}
    }
    SongCard[] songs;
    int index;
    AudioSource speaker;
    AudioClip track;
    bool playing,loading,ready,quit,auto,bench;
    int errors;
    double started,previous,elapsed,playhead;
    int frames; StreamWriter profile;
    int epoch;
    long pauses;
    string logDir,failure,runDir;
    int[] playlist;
    StreamWriter segmentLog;
    int segment;
    StreamWriter trace,log;
    static string Arg(string k,string fallback=null){
        var args=Environment.GetCommandLineArgs();int i=Array.IndexOf(args,k);
        return i>=0 && i+1<args.Length?args[i+1]:fallback;
    }
    static bool Flag(string k)=>Array.IndexOf(Environment.GetCommandLineArgs(),k)>=0;
    void Log(string t){
        if(log==null)return;
        var line=DateTime.UtcNow.ToString("O")+" "+t;
        log.WriteLine(line);segmentLog?.WriteLine(line);
    }
    void Boundary(string phase){
        if(playlist==null)return;
        var rts=Resources.FindObjectsOfTypeAll<RenderTexture>().Where(x=>x && x.IsCreated()).ToArray();
        long bytes=0;
        foreach(var rt in rts)bytes+=MemStats.GetRuntimeMemorySizeLong(rt);
        var videos=Resources.FindObjectsOfTypeAll<UnityEngine.Video.VideoPlayer>().Where(v=>v && v.gameObject.scene.IsValid()).ToArray();
        int sources=Resources.FindObjectsOfTypeAll<AudioSource>().Count(x=>x && x.gameObject.scene.IsValid() && x.isPlaying);
        int mats=Resources.FindObjectsOfTypeAll<Material>().Count(x=>x);
        int cams=Resources.FindObjectsOfTypeAll<Camera>().Count(x=>x && x.gameObject.scene.IsValid());
        int bundles=AssetBundle.GetAllLoadedAssetBundles().Count();
        int actors=show?.SlotCount??0;
        var textures=Resources.FindObjectsOfTypeAll<Texture2D>();
        var meshes=Resources.FindObjectsOfTypeAll<Mesh>();
        var clips=Resources.FindObjectsOfTypeAll<AudioClip>();
        var videoClips=Resources.FindObjectsOfTypeAll<UnityEngine.Video.VideoClip>();
        int features=StudioBindings.Current.rendererData.rendererFeatures.Count;
        var state=StudioBufferOwners.State();
        long boundaryTicks=DateTime.UtcNow.Ticks;
        var videoId=GenericStage.Canvas?.TextureId??0;
        var clip=speaker && speaker.clip?speaker.clip.GetInstanceID():0;
        Log($"BOUNDARY index={segment+1} song={songs[index].id} phase={phase} frame={Time.frameCount} ticks={boundaryTicks} textures={textures.Length} meshes={meshes.Length} audioClips={clips.Length} videoClips={videoClips.Length} features={features} {state} videos={videos.Length} playingVideos={videos.Count(v=>v.isPlaying)} videoTexture={videoId} playingAudio={sources} clip={clip} cameras={cams} actors={actors} rtCount={rts.Length} rtBytes={bytes} materials={mats} bundles={bundles} {StudioMemory.Boundary()}");
        if(phase=="Released"){
            long start=DateTime.UtcNow.Ticks;
            long resident=StudioDedicatedMemory.Measure();
            Log($"RELEASE_COUNTER index={segment+1} boundary={boundaryTicks} start={start} ticks={DateTime.UtcNow.Ticks} dedicatedGpuBytes={resident}");
            using var inventory=new StreamWriter(Path.Combine(logDir,"released-assets.csv"));
            inventory.WriteLine("type,id,bytes,name");
            foreach(var o in textures.Cast<Object>().Concat(meshes).Concat(clips).Concat(videoClips).Concat(rts)){
                if(o)row.Text(o.GetType().Name).Int(o.GetInstanceID()).Int(MemStats.GetRuntimeMemorySizeLong(o)).Text(o.name).End(inventory);
            }
        }
        if(phase=="Released" && (videos.Length!=0 || clip!=0 || sources!=0 || videoId!=0 || actors!=0))errors++;
    }
    int SongIndex(string id){
        int n=Array.FindIndex(songs,s=>s.id==id);
        if(n<0)throw new FileNotFoundException("Unavailable show: "+id);
        return n;
    }
    IEnumerator Sequence(){
        runDir=logDir;
        for(segment=0;segment<playlist.Length;segment++){
            index=playlist[segment];
            logDir=Path.Combine(runDir,$"segment-{segment+1:00}");
            Directory.CreateDirectory(logDir);
            try{
                segmentLog=new StreamWriter(Path.Combine(logDir,"studio.log")){AutoFlush=true};
                Log($"SEGMENT index={segment+1} song={songs[index].id} pid={System.Diagnostics.Process.GetCurrentProcess().Id}");
                Boundary("Before");
                if(Flag("--profile"))StudioResources.Open(logDir);
            }catch(Exception e){Fail(e);yield break;}
            yield return Load(index);
            if(quit || !ready)yield break;
            yield return Verify();
            if(quit)yield break;
            yield return ReleaseShow();
            segmentLog.Dispose();segmentLog=null;
            if(errors!=0)break;
        }
        logDir=runDir;quit=true;QuitWithReceipt();
    }
    void CaptureLog(string text,string stack,LogType type){
        if(type==LogType.Error || type==LogType.Exception || type==LogType.Assert){
            errors++;if(errors<30)Log(type+" "+text+"\n"+stack);
        }else if(type==LogType.Warning||text.StartsWith("[Song]")||text.StartsWith("[Catalog]")||
            text.StartsWith("[ScreenVideo]") || text.StartsWith("[GenericRig]") || text.StartsWith("[LivePresentation]") ||
            text.StartsWith("[Post4Source]") || text.StartsWith("[VLDOFSource]") || text.StartsWith("[GenericStage] nodes="))Log(text);
    }
    IEnumerator Start(){
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        string root=Path.GetFullPath(Path.Combine(Application.dataPath,".."));
        logDir=Path.GetFullPath(Arg("--run-dir",Path.Combine(root,"logs",DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"))));
        if(!logDir.StartsWith(@"D:\",StringComparison.OrdinalIgnoreCase)){Application.Quit(2);yield break;}
        Directory.CreateDirectory(logDir);
        log=new StreamWriter(Path.Combine(logDir,"studio.log")){AutoFlush=true};
        Application.logMessageReceived+=CaptureLog;
        QualitySettings.vSyncCount=0; Application.targetFrameRate=-1;Application.runInBackground=true;
        if(Flag("--benchmark")||Flag("--verify"))Screen.SetResolution(1920,816,FullScreenMode.Windowed);
        gameObject.AddComponent<AudioListener>();
        speaker=gameObject.AddComponent<AudioSource>();speaker.playOnAwake=false;speaker.spatialBlend=0;
        bench=Flag("--benchmark");auto=bench||Flag("--verify");
        yield return null;
        Log($"DEVICE {SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} {Screen.width}x{Screen.height} outputHz={AudioSettings.outputSampleRate}");
        try{
            var directory=Arg("--songs-dir",Path.Combine(root,"shows"));
            songs=auto?Directory.GetDirectories(directory).Where(d=>File.Exists(Path.Combine(d,"song.json"))).OrderBy(x=>x).Select(SongCard.Read).ToArray():Catalog(directory);
            if(songs.Length==0&&auto)throw new FileNotFoundException("No song.json in shows folder");
            var selected=Arg("--song");
            if(selected==null && Flag("--sequence"))selected=Arg("--sequence")?.Split(',')[0].Trim();
            index=selected==null?0:SongIndex(selected);
            if(bench && Flag("--sequence")){
                playlist=Arg("--sequence","").Split(',').Select(id=>SongIndex(id.Trim())).ToArray();
                if(playlist.Length<2 || playlist[0]!=index || Flag("--gpu-cost"))throw new ArgumentException("Invalid profiling sequence");
            }
            if(index<0)throw new FileNotFoundException("Unavailable show: "+selected);
            if(bench && SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11)throw new NotSupportedException("DX11 required");
        }catch(Exception e){Fail(e);yield break;}
        if(!auto){
            InitUi();
            if(songs.Length>0&&(Flag("--song")||Flag("--profile")||Flag("--sequence")))yield return OpenShow(index);
            else EnterLobby();
            yield break;
        }
        if(bench)Log($"COUNTER_WARMUP dedicatedGpuBytes={StudioDedicatedMemory.Measure()}");
        if(playlist!=null){yield return Sequence();yield break;}
        if(bench && Flag("--profile"))StudioResources.Open(logDir);
        yield return Load(index);
        if(!ready)yield break;
        if(auto)yield return Verify();
    }
    void Fail(Exception e){failure=e.ToString();errors++;Log("FATAL "+failure);ready=false;loading=false;if(auto)Finish();else if(loadingLayer&&!busy){ready=false;SetDisplay(false);Splash("演出中断","请检查曲包与运行日志",true);}}
    static AudioClip ReadTrack(SongCard card){
        using var stream=File.OpenRead(Path.Combine(card.dir,"audio.pcm"));
        if(stream.Length%4!=0 || stream.Length<4)throw new InvalidDataException("Stereo PCM length");
        var clip=AudioClip.Create(card.id,checked((int)(stream.Length/4)),2,48000,false);
        try{
            // Unity accepts a frame offset for interleaved samples. The final block must not wrap.
            const int block=32768;
            var raw=new byte[block*4];
            var floats=new float[block*2];
            for(int frame=0;frame<clip.samples;frame+=block){
                int n=Math.Min(clip.samples-frame,block),read=0;
                while(read<n*4){
                    int count=stream.Read(raw,read,n*4-read);
                    if(count==0)throw new EndOfStreamException("PCM read");
                    read+=count;
                }
                if(n!=block)floats=new float[n*2];
                for(int j=0;j<floats.Length;j++)floats[j]=(short)(raw[j*2]|raw[j*2+1]<<8)/32768f;
                if(!clip.SetData(floats,frame))throw new IOException("PCM load");
            }
            return clip;
        }catch{Destroy(clip);throw;}
    }
    IEnumerator Load(int i){
        ready=false;loading=true;failure=null;index=i;playing=false;playhead=0;epoch++;
        Log("LOAD "+songs[i].id);
        if(show!=null || track)yield return ReleaseShow();
        else if(playlist==null || segment==0)yield return Resources.UnloadUnusedAssets();
        yield return null;
        try{
            var card=songs[i];
            show=new StudioShow(card,logDir,bench);
            track=ReadTrack(card);speaker.clip=track;
            show.Render();Log(StudioBindings.Current.Audit());ready=true;loading=false;
            Log($"FX native={show.native} TAA={show.native&&GenericTemporalAA.Enabled} SSR={GenericDeferredFeature.UseSSR} GTAO={GenericDeferredFeature.UseGTAO} DoF={show.native&&show.fx.DoF} Bloom={show.native&&show.fx.Bloom} LUT={show.native&&show.fx.Lut} flares={show.fx.Flares} fog={show.fx.Fog} lights={show.fx.Lights} beams={show.fx.Beams} crowd={show.fx.Crowd} stageFx={show.stageFX} physics={show.fx.Physics}");
            Log($"READY {card.id} duration={card.duration:R} audio={track.samples}x{track.channels}@{track.frequency} shots={show.views.Shots.Length} actors={show.SlotCount} size={show.screen.width}x{show.screen.height}");
        }catch(Exception e){Fail(e);yield break;}
        if(!auto)Play();
    }
    void Play(){
        if(playhead>=show.card.duration)Seek(0);
        speaker.timeSamples=Math.Min(track.samples-1,(int)Math.Round(playhead*track.frequency));
        GenericStage.Canvas?.SetPaused(false);
        speaker.Play();playing=true;previous=AudioSettings.dspTime;
    }
    void Pause(){playing=false;speaker.Pause();GenericStage.Canvas?.SetPaused(true);}
    void Seek(double t){
        playhead=Math.Max(0,Math.Min(show.card.duration,t));
        if(playing)speaker.timeSamples=Math.Min(track.samples-1,(int)Math.Round(playhead*track.frequency));
        GenericStage.Canvas?.Seek(playhead);
        show.Invalidate();
    }
    void Step(int n){Pause();Seek(Math.Round(playhead*show.card.fps+n)/show.card.fps);}
    void View(ConsoleView v){show.views.VerticalFov=null;show.views.Switch(v);show.Invalidate();}
    void Controls(){
        if(panelOpen||progress.dragging||volume.dragging)return;
        if(Input.GetKeyDown(KeyCode.Space)){if(playing)Pause();else Play();}
        if(Input.GetKeyDown(KeyCode.LeftArrow))Step(Input.GetKey(KeyCode.LeftShift)?-10:-1);
        if(Input.GetKeyDown(KeyCode.RightArrow))Step(Input.GetKey(KeyCode.LeftShift)?10:1);
        for(int i=0;i<4;i++)if(Input.GetKeyDown(KeyCode.Alpha1+i))View((ConsoleView)i);
        if(show.views.View==ConsoleView.Director || (controls.enabled&&EventSystem.current&&EventSystem.current.IsPointerOverGameObject()))return;
        if(Input.GetMouseButton(1))show.views.Rotate(new Vector2(Input.GetAxisRaw("Mouse X"),Input.GetAxisRaw("Mouse Y"))*3);
        float Axis(KeyCode a,KeyCode b)=>(Input.GetKey(a)?1:0)-(Input.GetKey(b)?1:0);
        show.views.Move(new Vector3(Axis(KeyCode.D,KeyCode.A),Axis(KeyCode.R,KeyCode.F),Axis(KeyCode.W,KeyCode.S)),Time.unscaledDeltaTime,Input.GetKey(KeyCode.LeftShift));
        show.views.Wheel(Input.mouseScrollDelta.y);
        float zoom=Axis(KeyCode.E,KeyCode.Q);
        if(zoom!=0)show.views.VerticalFov=Mathf.Clamp(show.camera.fieldOfView+zoom*Time.unscaledDeltaTime*30,1,170);
    }
    // Pace on a continuous presentation clock. After late work, keep the next
    // deadline instead of sleeping for an additional refresh interval.
    double deadline;
    void Pace(){
        const double step=1.0/60.0;
        double now=Time.realtimeSinceStartupAsDouble;
        if(deadline<now-step)deadline+=Math.Floor((now-deadline)/step)*step;
        if(deadline>now){
            int ms=(int)((deadline-now)*1000);
            if(ms>1)System.Threading.Thread.Sleep(ms-1);
            while(Time.realtimeSinceStartupAsDouble<deadline)System.Threading.Thread.SpinWait(32);
        }
        deadline+=step;
    }
    void Update(){
        if(!auto && (lobby==null||UiInput()))return;
        if(!ready||quit)return;
        try{
            if(bench){if(trace!=null && playing)TickBenchmark();return;}
            Pace();if(!auto)Controls();
            if(playing){
                double now=AudioSettings.dspTime;
                var pos=(double)speaker.timeSamples/track.frequency;
                if(!speaker.isPlaying && playhead>track.length-1){playhead=show.card.duration;playing=false;}
                else playhead=Math.Min(show.card.duration,Math.Max(playhead,pos));
                previous=now;
                if(playhead>=show.card.duration){Pause();}
            }
            show.Sample(playhead);show.Render();
        }catch(Exception e){Fail(e);}
    }
    readonly Queue<int> captures=new Queue<int>();
    readonly Dictionary<int,RenderTexture> captured=new Dictionary<int,RenderTexture>();
    // Copy only the requested frames during playback. Readback and PNG encoding
    // happen after timing ends. The RGB transfer matches the offline half-float LUT.
    void CaptureFrame(){
        var rt=new RenderTexture(show.screen.width,show.screen.height,0,RenderTextureFormat.ARGBHalf);
        if(!rt.Create())throw new InvalidOperationException("Snapshot RT");
        StudioResources.Rt("Capture.Output",rt);
        Graphics.CopyTexture(show.screen,rt);
        captured.Add(captures.Dequeue(),rt);
        var pos=show.camera.transform.position;
        Log($"CAPTURE frame={show.frame} seconds={show.frame/show.card.fps:R} draw={frames} shot={show.shot} fov={show.camera.fieldOfView:R} focal={show.camera.focalLength:R} position={pos.x:R},{pos.y:R},{pos.z:R} movie={GenericStage.Canvas?.MovieFrame} lights={show.Lights} emitters={show.ActiveSystems} crowd={show.crowd?.Status}");
    }
    static readonly byte[] transfer=Transfer();
    static byte[] Transfer(){
        var lut=new byte[65536];
        for(int i=0;i<lut.Length;i++){
            if((i&0x7c00)==0x7c00)continue;
            double x=Math.Max(0,Math.Min(1,Mathf.HalfToFloat((ushort)i)));
            double encoded=x<=.0031308?12.92*x:1.055*Math.Pow(x,1.0/2.4)-.055;
            lut[i]=(byte)Math.Round(encoded*255,MidpointRounding.ToEven);
        }
        return lut;
    }
    Texture2D input,output;
    void WriteSnapshot(RenderTexture source,string tag){
        var saved=RenderTexture.active;
        if(!input)input=new Texture2D(source.width,source.height,TextureFormat.RGBAHalf,false,true);
        if(!output)output=new Texture2D(source.width,source.height,TextureFormat.RGB24,false,true);
        int pink=0;
        try{
            RenderTexture.active=source;
            input.ReadPixels(new Rect(0,0,source.width,source.height),0,0,false);
            var data=input.GetRawTextureData<ushort>();
            var rgb=output.GetRawTextureData<byte>();
            for(int i=0,j=0;i<data.Length;i+=4){
                for(int k=0;k<3;k++){
                    var channel=data[i+k];
                    if((channel&0x7c00)==0x7c00)throw new InvalidDataException("Nonfinite pixel in "+tag);
                    rgb[j++]=transfer[channel];
                }
                if(rgb[j-3]>200 && rgb[j-2]<40 && rgb[j-1]>200)pink++;
            }
            File.WriteAllBytes(Path.Combine(logDir,tag+".png"),output.EncodeToPNG());
            Log($"SNAPSHOT {tag} {source.width}x{source.height} sRGB magentaCandidates={pink}");
        }finally{RenderTexture.active=saved;}
    }
    void ReleaseReadback(){
        if(input)DestroyImmediate(input);
        if(output)DestroyImmediate(output);
        input=output=null;
    }
    void Snapshot(string tag){
        WriteSnapshot(show.screen,tag);
        Log($"SHOT {tag} id={show.card.id} t={playhead:F6} shot={show.shot} mode={show.views.View} fov={show.camera.fieldOfView:R} slots={show.SlotCount} lights={show.Lights} fx={show.ActiveSystems} {show.crowd?.Status}");
    }
    StudioMemory memory;
    readonly List<double> intervals=new List<double>();
    double endAt,lastDraw;
    int previousFrame=-1,skipped,repeated,maxSample;
    void BeginBenchmark(){
        frames=skipped=repeated=maxSample=0;
        previousFrame=-1;elapsed=lastDraw=deadline=0;lastQpc=0;intervals.Clear();captures.Clear();
        Boundary("Ready");
        endAt=Math.Min(show.card.duration,double.Parse(Arg("--seconds",Flag("--sample")?"12":show.card.duration.ToString("R"))));
        if(!(endAt>0))throw new ArgumentException("Invalid benchmark duration");
        foreach(int f in Arg("--capture-frames","").Split(new[]{','},StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).Distinct().OrderBy(x=>x)){
            if(f<0 || f/show.card.fps>=endAt || captures.Count>=16)throw new ArgumentException("Invalid or excessive capture frame list");
            captures.Enqueue(f);
        }
        StudioResources.MaterialInventory("Ready");
        trace=new StreamWriter(Path.Combine(logDir,"frames.csv"));
        trace.WriteLine("draw,seconds,audioSeconds,frame,shot,lights,systems,bodies,props,sample,ms,outputSeconds,submitMs,movieFrame,engineFrame,paceMs,beforeSampleMs,sampleMs,renderMs,captureMs,movieSeconds,movieRate,movieExpected,screenVideoFrameDrift,qpcTicks,textureMovieFrame,texturePts,textureLocalTime,textureExternalTime,textureExpectedFrame,textureFrameDrift,textureQpc,textureEngineFrame,textureId,postRenderPts,postRenderQpc,decoderTarget,decoderClock,decoderRate,decoderResyncs");
        if(Flag("--profile")){
            profile=new StreamWriter(Path.Combine(logDir,"profile.csv"));
            SampleCost.Start(logDir,checked((int)Math.Ceiling(endAt*show.card.fps)+64));
            profile.WriteLine("draw,castOrRig,swing,mic,materials,lights,monitor,crowd,stage,renderAndPresentPass,monitorCapture,cameraRenderTAA,presentationComposite");
            probe=new StudioFrameProbe(logDir);
            StartCoroutine(ProbeFrameTail());
            Log($"ENGINE_TIMING enabled={FrameTimingManager.IsFeatureEnabled()} cpuFrequency={FrameTimingManager.GetCpuTimerFrequency()} qpcFrequency={System.Diagnostics.Stopwatch.Frequency}");
            memory=new StudioMemory(logDir);
            memory.Sample(-1,0);
        }
        intervals.Capacity=Math.Max(intervals.Capacity,show.frameCount+16);
        GpuCost.Start(logDir,Flag("--gpu-cost"));
        if(GenericStage.Canvas!=null)decoder=new StudioVideoPhase(TickDecoder);
        show.Invalidate();GenericTemporalAA.ClearStatistics();
        GenericStage.Canvas?.StartClock(0);
        Log($"MOVIE_START frame={GenericStage.Canvas?.MovieFrame} local={GenericStage.Canvas?.MovieTime:R} rate={GenericStage.Canvas?.MovieRate:R}");
        Play();
        started=lastDraw=deadline=Time.realtimeSinceStartupAsDouble;
        Log($"BEGIN seconds={endAt:R} clock=wall rate={show.card.fps} requested={string.Join(",",captures)}");
        TickBenchmark();
    }
    // Keep the wall-clock timeline even after a slow draw. Never substitute a
    // synthetic delta for measured wall time. A requested tick crossed by a late
    // draw is sampled exactly once; the next draw catches up to the clock.
    // Pausing a timeline can issue one last seek. A finished run only needs
    // its audio clock stopped before releasing the video graph.
    void EndClock(){playing=false;speaker.Pause();}
    void TickBenchmark(){
        var entry=Time.realtimeSinceStartupAsDouble;
        Pace();
        double now=Time.realtimeSinceStartupAsDouble;
        elapsed=now-started;
        int sample=speaker.timeSamples;
        maxSample=Math.Max(sample,maxSample);
        var f=Math.Min(show.frameCount-1,(int)Math.Floor(elapsed*show.card.fps));
        if(captures.Count>0)f=Math.Min(f,captures.Peek());
        if(elapsed>=endAt && captures.Count==0 && previousFrame>=(int)Math.Ceiling(endAt*show.card.fps)-1){
            EndClock();
            return;
        }
        if(previousFrame==f)repeated++;
        skipped+=Math.Max(0,f-previousFrame-1);
        previousFrame=f;
        playhead=f/show.card.fps;
        if(!QueryPerformanceCounter(out lastQpc))throw new InvalidOperationException("QueryPerformanceCounter failed");
        probe?.Start(frames,entry);
        StudioResources.Begin(frames,f,playhead);
        GpuCost.BeginFrame(frames,f);
        var beforeSample=Time.realtimeSinceStartupAsDouble;
        SampleCost.Begin(frames);
        show.Sample(playhead);
        SampleCost.End();
        var beforeRender=Time.realtimeSinceStartupAsDouble;
        show.Render();
        var afterRender=Time.realtimeSinceStartupAsDouble;
        GpuCost.EndFrame();
        if(captures.Count>0 && f==captures.Peek())CaptureFrame();
        var end=Time.realtimeSinceStartupAsDouble;
        double ms=(end-lastDraw)*1000;lastDraw=end;
        probe?.Submitted(end);
        intervals.Add(ms);
        var canvas=GenericStage.Canvas;
        long actual=canvas?.MovieFrame??-1,expected=canvas?.MovieExpectedFrame??-1;
        double afterPts=canvas?.DecoderTime??double.NaN;
        if(!QueryPerformanceCounter(out var postTicks))throw new InvalidOperationException("End QPC");
        long textureFrame=canvas?.TextureFrame??-1;
        double textureLocal=canvas?.TextureLocal??double.NaN;
        long textureExpected=canvas?.TextureExpectedFrame??-1;
        double textureDrift=textureFrame>=0 && textureExpected>=0 ? textureFrame-textureExpected : double.NaN;
        double drift=actual>=0 && expected>=0 ? actual-expected : double.NaN;
        row.Int(frames).Number(end-started,"F7").Number(sample/(double)track.frequency,"F7").Int(show.frame).Text(show.shot)
            .Int(show.Lights).Int(show.ActiveSystems).Int(show.crowd?.Bodies??0).Int(show.crowd?.Props??0).Int(sample)
            .Number(ms,"F5").Number(playhead,"F7").Number((end-now)*1000,"F5").Int(actual).Int(Time.frameCount)
            .Number((now-entry)*1000,"F5").Number((beforeSample-now)*1000,"F5").Number((beforeRender-beforeSample)*1000,"F5")
            .Number((afterRender-beforeRender)*1000,"F5").Number((end-afterRender)*1000,"F5")
            .Number(canvas?.MovieTime??double.NaN).Number(canvas?.MovieRate??double.NaN).Int(expected).Number(drift).UInt(lastQpc)
            .Int(textureFrame).Number(canvas?.TexturePts??double.NaN).Number(textureLocal).Number(canvas?.TextureClock??double.NaN)
            .Int(textureExpected).Number(textureDrift).UInt(canvas?.TextureTicks??0).Int(canvas?.TextureEngineFrame??-1)
            .Int(canvas?.TextureId??0).Number(afterPts).UInt(postTicks).Number(canvas?.DecoderReference??double.NaN)
            .Number(canvas?.MediaClock??double.NaN).Number(canvas?.Speed??double.NaN).Int(canvas?.Resyncs??0).End(trace);
        if(profile!=null){
            row.Int(frames);
            for(int i=0;i<show.cost.Length;i++)row.Number(show.cost[i],"F4");
            row.End(profile);
            memory.EndDraw(end-started,show.Lights);
            memory.Sample(frames,elapsed);
        }
        if((++frames&63)==0){trace.Flush();profile?.Flush();}
        probe?.TraceDone();
        if(elapsed>=endAt && captures.Count==0)EndClock();
    }
    void DetachMonitorInput(){
        int id=GenericStage.Canvas?.TextureId??0;
        if(id==0)return;
        foreach(var movie in Resources.FindObjectsOfTypeAll<UnityEngine.Video.VideoPlayer>()){
            if(!movie || !movie.gameObject.scene.IsValid() || !movie.isPrepared ||
               movie.renderMode!=UnityEngine.Video.VideoRenderMode.APIOnly)continue;
            var image=movie.texture;
            if(!image || image.GetInstanceID()!=id)continue;
            // The decoder owns this texture. Leave graph and bundle disposal to ReleaseShow.
            movie.Stop();
            movie.clip=null;
            Log($"MONITOR_DETACH frame={Time.frameCount} videoTexture={id} player={movie.GetInstanceID()}");
            return;
        }
    }
    void EndBenchmark(){
        StudioResources.Begin(-2,-2,elapsed);
        decoder?.Dispose();decoder=null;
        GpuCost.Stop();SampleCost.Stop();
        probe?.ReadTimings(frames);
        probe?.Dispose();probe=null;
        trace.Dispose();trace=null;profile?.Dispose();profile=null;
        if(memory!=null){
            memory.Sample(frames,elapsed,true);
            Log($"MEMORY samples={memory.Samples} WDDM=PDH+host");
            memory.Dispose();memory=null;
        }
        StudioResources.MaterialInventory("Complete");
        Boundary("Complete");
        intervals.Sort();
        double P(double x)=>intervals[(int)Math.Ceiling(frames*x)-1];
        double total=Math.Max(elapsed,lastDraw-started);
        Log($"BENCH draws={frames} seconds={total:F7} fps={frames/total:F5} p95Ms={P(.95):F4} p99Ms={P(.99):F4} skipped={skipped} repeated={repeated} lastFrame={previousFrame} audioMax={maxSample/(double)track.frequency:F6} complete={previousFrame==show.frameCount-1} TAA={GenericTemporalAA.AccumulatedFrames} deferred={GenericDeferredFeature.RenderedFrames}");
        // Complete has been sampled. PNG readback uses the independent CopyTexture
        // snapshots, so the decoder can retire while those copies are being encoded.
        DetachMonitorInput();
        foreach(var item in captured){
            WriteSnapshot(item.Value,$"frame-{item.Key:D5}");
            StudioResources.Free("Capture.Output");
            item.Value.Release();DestroyImmediate(item.Value);
        }
        captured.Clear();
        if(captures.Count!=0 || maxSample/(double)track.frequency<endAt-1)
            throw new InvalidOperationException("Incomplete audio or frame capture");
        Log(StudioBindings.Current.Audit());
    }
    IEnumerator Verify(){
        for(int i=0;i<6;i++)yield return null;
        if(bench){
            double waiting=Time.realtimeSinceStartupAsDouble;
            while(GenericStage.Canvas!=null && !GenericStage.Canvas.Ready){
                if(Time.realtimeSinceStartupAsDouble-waiting>20){Fail(new TimeoutException("Video ready"));yield break;}
                yield return null;
            }
            try{GenericStage.Canvas?.Seek(0);GenericStage.Canvas?.PrimeFirstImage();}catch(Exception e){Fail(e);yield break;}
            yield return null;
            if(GenericStage.Canvas!=null){
                bool decoded;
                while(true){
                    try{decoded=GenericStage.Canvas.FirstImageReady;}catch(Exception e){Fail(e);yield break;}
                    if(decoded)break;
                    if(Time.realtimeSinceStartupAsDouble-waiting>20){Fail(new TimeoutException("First decoded movie image"));yield break;}
                    yield return null;
                }
            }
            try{BeginBenchmark();}catch(Exception e){Fail(e);yield break;}
            while(ready && playing)yield return null;
            if(!ready)yield break;
            yield return null;
            // Timing results lag submission. Allow the engine to retire the
            // final draw without including collection time in the benchmark.
            if(probe!=null && FrameTimingManager.IsFeatureEnabled()){
                for(int i=0;i<8 && probe.LatestFrame<=lastQpc;i++){
                    probe.ReadTimings(frames);
                    if(probe.LatestFrame<=lastQpc)yield return null;
                }
            }
            try{EndBenchmark();}catch(Exception e){Fail(e);yield break;}
            if(playlist==null)Finish();
            yield break;
        }
        int first=index;
        for(int j=0;j<(songs.Length>1?3:1);j++){
            if(j>0)yield return Load(j==1?(first+1)%songs.Length:first);
            if(!ready)yield break;
            Seek(show.card.duration/3);
            yield return null;yield return null;
            Snapshot("song-"+j+"-director");
            var c=show.camera;
            float fov=c.fieldOfView;var vp=c.projectionMatrix*c.worldToCameraMatrix;
            foreach(ConsoleView view in new[]{ConsoleView.FreeCam,ConsoleView.Orbit,ConsoleView.Overview}){
                View(view);
                if(view==ConsoleView.FreeCam)show.views.Rotate(new Vector2(10,0));
                for(int q=0;q<(view==ConsoleView.Overview?5:1);q++){
                    if(view==ConsoleView.Overview)show.views.SetPreset((ConsolePreset)q);
                    yield return null;
                    Snapshot($"song-{j}-{view}-{q}");
                }
                View(ConsoleView.Director);yield return null;
                var after=c.projectionMatrix*c.worldToCameraMatrix;
                float error=0;
                for(int m=0;m<16;m++)error=Mathf.Max(error,Mathf.Abs(after[m]-vp[m]));
                Log($"RESTORE from={view} fovError={Mathf.Abs(c.fieldOfView-fov):R} matrixMax={error:R} pixelError={(error==0?0:float.NaN)}");
            }
            Play();double begin=playhead;
            for(int q=0;q<90 && ready;q++)yield return null;
            Pause();Log($"AUDIO start={begin:R} end={playhead:R} now={speaker.timeSamples}");
            Snapshot("song-"+j+"-moving");
            if(show.SlotCount>1){
                for(int k=0;k<show.SlotCount;k++){
                    show.Enable(k,false);yield return null;
                    Snapshot($"song-{j}-without-{k}");
                    show.Enable(k,true);
                }
                yield return null;
            }
        }
        Finish();
    }
    // The player must release the movie graph before Unity tears down its job system.
    void StopPlayback(){
        playing=false;
        if(speaker){speaker.Stop();speaker.clip=null;}
        foreach(var video in Resources.FindObjectsOfTypeAll<UnityEngine.Video.VideoPlayer>())
            if(video && video.gameObject.scene.IsValid())video.Stop();
    }
    void OnApplicationQuit(){
        if(!quit)StopPlayback();
        quit=true;
        Log("APPLICATION_QUIT");
    }
    void Finish(){
        if(quit)return;
        quit=true;
        StartCoroutine(ReleaseAndQuit());
    }
    IEnumerator ReleaseAndQuit(){
        yield return ReleaseShow();
        QuitWithReceipt();
    }
    IEnumerator ReleaseShow(){
        ready=false;decoder?.Dispose();decoder=null;
        if(show!=null)DetachMonitorInput();
        GpuCost.Stop();SampleCost.Stop();
        probe?.Dispose();probe=null;
        profile?.Dispose();profile=null;
        trace?.Dispose();trace=null;
        memory?.Dispose();memory=null;
        var movies=Resources.FindObjectsOfTypeAll<UnityEngine.Video.VideoPlayer>()
            .Where(p=>p && p.gameObject.scene.IsValid()).ToArray();
        Log($"VIDEO_STOP frame={Time.frameCount} count={movies.Length}");
        try{
            foreach(var snapshot in captured.Values)if(snapshot){
                StudioResources.Free("Capture.Output");snapshot.Release();Destroy(snapshot);
            }
            captured.Clear();captures.Clear();ReleaseReadback();
            StopPlayback();
            foreach(var movie in movies)if(movie)movie.clip=null;
            ready=false;
            if(show!=null){show.Dispose();show=null;}
            else GenericStage.Canvas?.Dispose();
            if(track){Destroy(track);track=null;}
        }catch(Exception e){errors++;Log("Cleanup error "+e);}
        // Flush deferred graph destruction and wait for native asset collection
        // while the engine is still servicing worker jobs and render commands.
        yield return null;
        yield return Resources.UnloadUnusedAssets();
        if(playlist!=null){
            // Present the replacement GUI and drain the renderer before querying
            // residency. This also drops temporary RTs from the prior camera.
            yield return new WaitForEndOfFrame();
            if(SystemInfo.supportsAsyncGPUReadback){
                var fence=AsyncGPUReadback.Request(Texture2D.whiteTexture,0);
                while(!fence.done)yield return null;
                if(fence.hasError)Log("GPU_RELEASE_FENCE error");
            }
            yield return null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            yield return Resources.UnloadUnusedAssets();
            yield return new WaitForEndOfFrame();
            yield return null;
        }
        int alive=movies.Count(p=>p);
        Log($"VIDEO_RELEASE frame={Time.frameCount} remaining={alive}");
        if(alive!=0)errors++;
        StudioResources.Close();
        try{Boundary("Released");}catch(Exception e){errors++;Log("Boundary error "+e);}
        if(playlist!=null){
            // Samples are logged in order. Wait only for the render-thread retire queue to settle.
            double start=Time.realtimeSinceStartupAsDouble;
            var first=StudioMemory.Local();
            var last=first;
            int stable=0,n=0;
            using var csv=new StreamWriter(Path.Combine(logDir,"retire.csv"));
            csv.WriteLine("frame,elapsed,utcTicks,dxgiBytes,stable");
            while(Time.realtimeSinceStartupAsDouble-start<1.5 && n<180 && stable<12){
                yield return null;
                ulong value=StudioMemory.Local();
                stable=value==last && n>=12?stable+1:0;
                csv.WriteLine($"{Time.frameCount},{Time.realtimeSinceStartupAsDouble-start:R},{DateTime.UtcNow.Ticks},{value},{stable}");
                n++;last=value;
            }
            var waited=Time.realtimeSinceStartupAsDouble-start;
            long ticks=DateTime.UtcNow.Ticks;
            var wddm=StudioDedicatedMemory.Measure();
            Log($"RETIRED index={segment+1} start={ticks} ticks={DateTime.UtcNow.Ticks} frames={n} seconds={waited:R} stable={stable} initialDxgiBytes={first} dedicatedGpuBytes={wddm} {StudioMemory.Boundary()}");
        }
    }
    void QuitWithReceipt(){
        Log($"QUIT errors={errors}");Application.Quit(errors==0?0:2);
    }
    void OnDestroy(){
        Application.logMessageReceived-=CaptureLog;
        decoder?.Dispose();decoder=null;
        StudioResources.Close();SampleCost.Stop();probe?.Dispose();profile?.Dispose();trace?.Dispose();memory?.Dispose();
        if(!quit){
            StopPlayback();
            ReleaseReadback();
            foreach(var rt in captured.Values)if(rt){rt.Release();Destroy(rt);}
            show?.Dispose();
        }
        if(!auto)FreeArt();
        Log("PLAYER_DESTROY");
        segmentLog?.Dispose();segmentLog=null;log?.Dispose();log=null;
    }
    // Keep the original direct stage presentation for automated and hidden-HUD frames.
    void OnGUI(){
        if(quit||!ready||show==null||!show.screen||Event.current.type!=EventType.Repaint)return;
        if(!auto&&picture&&picture.enabled)return;
        probe?.BeginGui();
        GUI.DrawTexture(new Rect(0,0,Screen.width,Screen.height),show.screen,ScaleMode.ScaleToFit,false);
        probe?.EndGui();
    }
}
#endif
