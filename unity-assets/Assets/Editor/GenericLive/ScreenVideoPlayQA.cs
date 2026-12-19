using System;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Video;
using UnityEditor;
using Object=UnityEngine.Object;

// -batchmode -force-d3d11 -executeMethod ScreenVideoPlayQA.Run
// No -quit. Entering and exiting play mode can each reload the scripting domain.
[InitializeOnLoad]
public static class ScreenVideoPlayQA
{
    const string Key="ScreenVideoPlayQA.";
    const string DefaultRoot="D:/uma/render-out/unity_live_core/run-001/migration6/media-work";
    static string Get(string k)=>SessionState.GetString(Key+k,"");
    static void Set(string k,string v)=>SessionState.SetString(Key+k,v);
    static string FileAt(string name)=>Path.Combine(Get("out"),name);
    static double Now=>EditorApplication.timeSinceStartup;
    static void Mark(string s)=>File.AppendAllText(FileAt("session.log"),DateTime.UtcNow.ToString("O")+" "+s+"\n");
    static string phase {get=>Get("phase");set=>Set("phase",value);}
    static Trial trial;
    static int lastFrame=-1;
    static bool closing;
    static ScreenVideoPlayQA(){if(phase!="")Watch();}
    static void Watch()
    {
        EditorApplication.update-=Update;
        EditorApplication.update+=Update;
        EditorApplication.playModeStateChanged-=Changed;
        EditorApplication.playModeStateChanged+=Changed;
        AssemblyReloadEvents.beforeAssemblyReload-=Release;
        AssemblyReloadEvents.beforeAssemblyReload+=Release;
    }
    public static void Run()
    {
        try
        {
            if(!Application.isBatchMode || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Start in batch edit mode");
            var output=Environment.GetEnvironmentVariable("M9_OUT_DIR");
            if(string.IsNullOrWhiteSpace(output))throw new ArgumentException("M9_OUT_DIR required");
            Directory.CreateDirectory(output);
            Set("out",Path.GetFullPath(output));
            Set("root",Environment.GetEnvironmentVariable("SCREEN_VIDEO_QA_ROOT")??DefaultRoot);
            Set("index","0");Set("code","99");
            Deadline(125);phase="enter";Watch();
            Mark("enter-request version="+Application.unityVersion+" GPU="+SystemInfo.graphicsDeviceType);
            EditorApplication.EnterPlaymode();
        }
        catch(Exception e){Debug.LogException(e);EditorApplication.Exit(31);}
    }
    static void Deadline(int sec)=>Set("until",DateTime.UtcNow.AddSeconds(sec).Ticks.ToString());
    static void Changed(PlayModeStateChange state)
    {
        if(phase=="")return;
        Mark(state.ToString());
        if(state==PlayModeStateChange.EnteredPlayMode && phase=="enter")phase="run";
        if(state==PlayModeStateChange.EnteredEditMode && phase!="exit")
            Finish(35,"Unexpectedly left Play Mode");
    }
    static void Release(){var v=trial;trial=null;v?.Dispose();}
    static void Finish(int code,string detail)
    {
        if(phase=="exit" || closing)return;
        phase="exit";Deadline(25);
        try{Release();}catch(Exception e){code=36;detail+="\n"+e;}
        Set("code",code.ToString());
        Mark("finish "+code+" "+detail);
        if(code!=0)File.WriteAllText(FileAt("failure.txt"),detail);
        if(EditorApplication.isPlaying)EditorApplication.ExitPlaymode();
    }
    static void End(int code)
    {
        closing=true;phase="";
        EditorApplication.update-=Update;
        EditorApplication.playModeStateChanged-=Changed;
        AssemblyReloadEvents.beforeAssemblyReload-=Release;
        try
        {
            Mark("exit "+code);
            if(code==0)File.WriteAllText(FileAt("done.txt"),"Play Mode solo and trio passed\n");
            else if(!File.Exists(FileAt("failure.txt")))File.WriteAllText(FileAt("failure.txt"),"Exit "+code);
        }
        finally{EditorApplication.Exit(code);}
    }
    static void Update()
    {
        if(closing || phase=="")return;
        try
        {
            bool expired=DateTime.UtcNow.Ticks>long.Parse(Get("until"));
            if(phase=="exit")
            {
                if(expired)End(37);
                else if(!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying)End(int.Parse(Get("code")));
                return;
            }
            if(expired){Finish(32,"Play Mode deadline at "+phase);return;}
            if(!EditorApplication.isPlaying || !Application.isPlaying || EditorApplication.isCompiling)return;
            if(phase=="enter"){Mark("play mode active");phase="run";}
            EditorApplication.QueuePlayerLoopUpdate();
            if(Time.frameCount==lastFrame)return;
            lastFrame=Time.frameCount;
            int i=int.Parse(Get("index"));
            if(trial==null)
            {
                trial=new Trial();
                trial.Open(i==0?"solo":"trio");
                return;
            }
            if(!trial.Step())return;
            Release();
            if(i==0){Set("index","1");return;}
            Finish(0,"both clips passed");
        }
        catch(Exception e)
        {
            Debug.LogException(e);
            if(phase=="exit"){End(38);return;}
            Finish(e is TimeoutException?33:34,e.ToString());
        }
    }

    sealed class Trial : IDisposable
    {
        string song,stage="open",error,firstHash,pauseHash;
        StreamWriter log;
        ScreenVideoTimeline video;
        VideoPlayer p;
        Texture2D read;
        int prepared,seeks,callbacks,beforeSeek,readyBeforeResume;
        long firstFrame=-1,pauseFrame=-1,target;
        double since,stable,pausedClock;
        bool sawProcess,changed;
        void Row(string action,string detail="")
        {
            log.WriteLine(FormattableString.Invariant($"{Now:F6}\t{Time.frameCount}\t{stage}\t{action}\t{video.Clock:R}\t{video.LocalTime:R}\t{p.isPrepared}\t{p.isPlaying}\t{p.isPaused}\t{p.frame}\t{p.time:R}\t{(p.texture?p.texture.GetInstanceID():0)}\t{p.targetCameraAlpha:R}\t{detail}"));
        }
        void State(string next){stage=next;since=Now;Mark(song+" "+stage);Row("stage");}
        void Prepared(VideoPlayer v){prepared++;Row("prepareCompleted");}
        void Sought(VideoPlayer v){seeks++;Row("seekCompleted");}
        void Ready(VideoPlayer v,long f){callbacks++;Row("frameReady",f.ToString());}
        void Loop(VideoPlayer v){Row("loopPointReached");}
        void Error(VideoPlayer v,string reason){error=reason;Row("errorReceived",reason);}
        public void Open(string name)
        {
            song=name;
            log=new StreamWriter(FileAt(name+".tsv"),false){AutoFlush=true};
            log.WriteLine("wall\tengineFrame\tstage\tevent\tgraphTime\tinputTime\tprepared\tplaying\tpaused\tframe\tvideoTime\ttextureId\talpha\tdetail");
            video=new ScreenVideoTimeline(Path.Combine(Get("root"),song+"-movie.json"),true);
            p=video.Player;
            p.prepareCompleted+=Prepared;p.seekCompleted+=Sought;p.frameReady+=Ready;
            p.loopPointReached+=Loop;p.errorReceived+=Error;p.sendFrameReadyEvents=true;
            if(p.clip!=video.Source || p.source!=VideoSource.VideoClip || p.renderMode!=VideoRenderMode.APIOnly ||
               p.timeUpdateMode!=VideoTimeUpdateMode.UnscaledGameTime || !p.isLooping)
                throw new InvalidOperationException("Player binding or clock mismatch");
            read=new Texture2D((int)p.clip.width,(int)p.clip.height,TextureFormat.RGB24,false);
            Mark(song+" "+p.clip.name+" frames="+p.clip.frameCount+" sha256="+video.Binding.sha256);
            Row("bound",p.clip.name);
            // ProcessFrame writes info.weight. APIOnly does not use targetCameraAlpha for drawing.
            p.targetCameraAlpha=.375f;
            Row("probeSentinel");
            video.Seek(video.Binding.start);
            Row("initialSeek");
            State("play");
        }
        string Pixels(Texture texture,string tag,bool save=true)
        {
            var prev=RenderTexture.active;
            var rt=RenderTexture.GetTemporary(read.width,read.height,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
            try
            {
                Graphics.Blit(texture,rt);
                RenderTexture.active=rt;
                read.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0,false);
                read.Apply(false,false);
                string hash;
                using(var sha=SHA256.Create())hash=BitConverter.ToString(sha.ComputeHash(read.GetRawTextureData())).Replace("-","");
                Row("pixels",tag+" "+hash);
                if(save)Save(tag);
                return hash;
            }
            finally{RenderTexture.active=prev;RenderTexture.ReleaseTemporary(rt);}
        }
        void Save(string tag)=>File.WriteAllBytes(FileAt(song+"-"+tag+".png"),read.EncodeToPNG());
        public bool Step()
        {
            if(error!=null)throw new InvalidOperationException(error);
            if(Now-since>18)throw new TimeoutException($"{song}/{stage} prepare={prepared} seek={seeks} frameReady={callbacks} frame={p.frame} process={sawProcess}");
            if(stage!="pause")video.Tick(Time.deltaTime);
            Row("tick");
            if(!sawProcess && Mathf.Approximately(p.targetCameraAlpha,1)){sawProcess=true;Row("processWeightRestored");}
            var tex=video.Texture;
            if(!tex || !p.isPrepared || p.frame<0)return false;
            switch(stage)
            {
                case "play":
                    if(!p.isPlaying || callbacks<2)return false;
                    if(firstFrame<0){firstFrame=p.frame;firstHash=Pixels(tex,"first");break;}
                    if(p.frame<firstFrame+5 || !sawProcess || prepared==0)break;
                    if(!changed && (p.frame-firstFrame)%3==0)
                    {
                        changed=Pixels(tex,"advance",false)!=firstHash;
                        if(changed)Save("advance");
                    }
                    if(!changed && p.frame-firstFrame<60)break;
                    beforeSeek=seeks;
                    target=(long)(video.Source.frameCount/2);
                    State("seek");Row("seekRequest",target.ToString());
                    video.Seek(video.Binding.start+target/video.Source.frameRate);
                    Row("seekReturned");
                    break;
                case "seek":
                    if(seeks<=beforeSeek || !p.isPlaying || p.frame<target-2 || p.frame>target+2*video.Source.frameRate)break;
                    if(Pixels(tex,"seek")==firstHash && !changed)break;
                    State("pause");video.Pause();Row("pauseRequest");
                    stable=Now;pausedClock=video.Clock;
                    break;
                case "pause":
                    if(p.isPlaying || !p.isPaused){stable=Now;pauseFrame=-1;break;}
                    if(video.Clock!=pausedClock)throw new InvalidOperationException("Graph advanced while paused");
                    if(p.frame!=pauseFrame){pauseFrame=p.frame;stable=Now;pauseHash=Pixels(tex,"paused");break;}
                    if(Now-stable<.40)break;
                    if(Pixels(tex,"held")!=pauseHash)throw new InvalidOperationException("Paused texture changed");
                    readyBeforeResume=callbacks;
                    State("resume");video.Resume();Row("resumeRequest");
                    break;
                case "resume":
                    if(!p.isPlaying || p.frame<pauseFrame+6 || callbacks<=readyBeforeResume || video.Clock<=pausedClock)break;
                    if(Pixels(tex,"resume",false)==pauseHash)break;
                    Save("resume");
                    Row("pass",$"prepare={prepared} seek={seeks} frameReady={callbacks} process={sawProcess} advanceChanged={changed}");
                    Mark($"{song} PASS prepare={prepared} seek={seeks} frameReady={callbacks} process={sawProcess} resumed={p.frame} paused={pauseFrame}");
                    return true;
            }
            return false;
        }
        public void Dispose()
        {
            if(p)
            {
                p.prepareCompleted-=Prepared;p.seekCompleted-=Sought;p.frameReady-=Ready;
                p.loopPointReached-=Loop;p.errorReceived-=Error;p.sendFrameReadyEvents=false;
            }
            try{video?.Dispose();}
            finally{log?.Dispose();if(read)Object.DestroyImmediate(read);}
        }
    }
}
