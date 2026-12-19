#if !UNITY_EDITOR
using System;
using System.IO;
using UnityEngine;

[Serializable]
public sealed class LiveSongConfig
{
    public string venue,timeline,atlasPath,motionPath,postPath,outputPath,dataDir,crowdBundle,crowdPath,crowdTextures;
    public string lightingPath,probeSHA256,programDir,programId,performancePath,venueFxPath,stageStream,physicsPath,materialPath;
    public string actorHairPath,titanPath;
    public int[] canvasSize;
    public string castProgram,faceBindings,actorWindPath,propsPath;
    public string masterPath,videoSourcePath,directorPath,actorRoot,cameraPath,swingPath,rimPath,actorPostPath,faceMesh,body,hair,face;
    public int width,height,totalFrames;
    // Optional integer integration clock. Unset configurations keep the original solver step.
    public int fixedStepRate;
    [Serializable] public sealed class MotionCuts { public string motion,routeSHA; public int[] first; }
    public MotionCuts[] actorCuts;
    internal readonly struct IntegrationClock
    {
        internal readonly int rate;
        internal readonly double step;
        internal IntegrationClock(double defaultStep)
        {
            rate=Enabled ? Current.fixedStepRate : 0;
            step=rate>0 ? 1d/rate : defaultStep;
        }
        internal double TimeAt(int tick) => rate>0 ? tick/(double)rate : tick*step;
        internal double TickAt(double seconds)
        {
            if(rate==0)return seconds/step;
            double tick=seconds*rate,nearest=Math.Round(tick);
            // Invert i / fps exactly before SwingPlayback applies Ceiling, even when
            // (i / fps) * fps is a fraction of one ULP above the authored tick.
            return seconds==nearest/rate ? nearest : tick;
        }
    }
    // 原始不透明阶段视口，缺省时使用实际 RT 的隐式纹理导数。
    public int sourceRasterWidth,sourceRasterHeight;
    public double fps;
    public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_PIPELINE")=="1";
    public static string FileName => Path.GetFullPath(Environment.GetEnvironmentVariable("GAKUMAS_LIVE_CONFIG") ??
        throw new InvalidDataException("Select an external song.json via GAKUMAS_LIVE_CONFIG"));
    static LiveSongConfig current;
    public static LiveSongConfig Current => current ?? (current=Read());
    static int sampleFrame=-1;
    static double sampleTime;
    static int engineSample=-1;
    static float engineDelta;
    static double unscaledDelta=double.NaN;
    public static void SetSample(int frame,double time) { sampleFrame=frame;sampleTime=time;engineSample=-1; }
    // Use actual engine time only when paired with its own sample sequence.
    // Director seconds can hold or jump and are not a substitute for deltaTime.
    public static void SetSample(int frame,double time,int index,float deltaTime,double unscaledSeconds=double.NaN)
    {
        if(index<0 || !(deltaTime>=0) || float.IsInfinity(deltaTime))throw new ArgumentOutOfRangeException();
        SetSample(frame,time);engineSample=index;engineDelta=deltaTime;unscaledDelta=unscaledSeconds;
    }
    // A sequence is optional. Multiple engine ticks can map to one pose index.
    public static int EngineSample(int frame) => frame==sampleFrame ? engineSample : -1;
    public static double UnscaledDelta => engineSample>=0 ? unscaledDelta : double.NaN;
    public static double EngineDelta => engineSample>=0 ? engineDelta : double.NaN;
    public static void FlareFrame(int frame,string shot,double rate,double time)
    {
        if(frame==sampleFrame && engineSample>=0)
            GenericFlares.Frame(frame,shot,rate,time,engineSample,engineDelta);
        else GenericFlares.Frame(frame,shot,rate,time);
    }
    public static double Seconds(int frame) => frame==sampleFrame ? sampleTime : frame/Current.fps;
#if UNITY_EDITOR
    internal static bool HasSample(int frame) => frame==sampleFrame;
#endif
    public static void Reset() { current=null;sampleFrame=-1;engineSample=-1; }
    static LiveSongConfig Read()
    {
        var file=FileName;
        var root=Path.GetDirectoryName(file);
        string Resolve(string path) => string.IsNullOrWhiteSpace(path)?null:Path.GetFullPath(Path.Combine(root,path));
        var v=JsonUtility.FromJson<LiveSongConfig>(File.ReadAllText(file));
        if(v==null || !(v.fps>0) || v.width<=0 || v.height<=0 || v.totalFrames<=0 ||
           string.IsNullOrEmpty(v.venue) || string.IsNullOrEmpty(v.timeline)) throw new InvalidDataException(file);
        if(v.fixedStepRate!=0 && (v.fixedStepRate!=v.fps || v.fixedStepRate<1 || v.fixedStepRate>240))
            throw new InvalidDataException("Physics step rate must match the output clock");
        if(v.sourceRasterWidth<0 || v.sourceRasterHeight<0 || (v.sourceRasterWidth==0)!=(v.sourceRasterHeight==0))
            throw new InvalidDataException("sourceRasterWidth 与 sourceRasterHeight 必须成对提供正值或同时省略");
        var requested=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_RES");
        if(Enabled && !string.IsNullOrWhiteSpace(requested))
        {
            var parts=requested.Trim().Split('x','X','×');
            if(parts.Length!=2 || !int.TryParse(parts[0],out v.width) || !int.TryParse(parts[1],out v.height) ||
               v.width<=0 || v.height<=0 || ((v.width|v.height)&1)!=0 ||
               v.width>SystemInfo.maxTextureSize || v.height>SystemInfo.maxTextureSize)
                throw new InvalidDataException("GAKUMAS_GENERIC_RES 要求 GPU 支持的正偶数宽高，例如 1920x816");
        }
        v.faceBindings=Resolve(v.faceBindings);
        v.actorHairPath=Resolve(v.actorHairPath);
        if(!string.IsNullOrEmpty(v.titanPath))
            throw new NotSupportedException("Standalone does not support Titan overlays");
        if(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_CRI_PLAN")) ||
           !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_CRI_SHA")))
            throw new NotSupportedException("Standalone does not support CRI overlays");
        v.propsPath=Resolve(v.propsPath);
        v.actorWindPath=Resolve(v.actorWindPath);
        v.castProgram=Resolve(v.castProgram);
        v.programDir=Resolve(v.programDir);
        v.performancePath=Resolve(v.performancePath);
        v.venueFxPath=Resolve(v.venueFxPath);
        v.stageStream=Resolve(v.stageStream);
        if(!File.Exists(v.stageStream))throw new FileNotFoundException("Missing packaged stageStream",v.stageStream);
        v.physicsPath=Resolve(v.physicsPath);
        v.materialPath=Resolve(v.materialPath);
        v.actorRoot=Resolve(v.actorRoot);
        v.cameraPath=Resolve(v.cameraPath);
        v.directorPath=Resolve(v.directorPath);
        v.masterPath=Resolve(v.masterPath);
        v.videoSourcePath=Resolve(v.videoSourcePath);
        v.swingPath=Resolve(v.swingPath);
        v.rimPath=Resolve(v.rimPath);
        v.actorPostPath=Resolve(v.actorPostPath);
        v.dataDir=Resolve(v.dataDir);
        v.atlasPath=Resolve(v.atlasPath);
        v.motionPath=Resolve(v.motionPath);
        v.lightingPath=Resolve(v.lightingPath) ?? Path.Combine(root,"lighting");
        v.postPath=Resolve(v.postPath);
        v.outputPath=Resolve(Environment.GetEnvironmentVariable("M9_OUT_DIR")??v.outputPath);
        v.crowdPath=Resolve(v.crowdPath);
        v.crowdTextures=Resolve(v.crowdTextures);
        Directory.CreateDirectory(v.outputPath);
        return v;
    }
}
#endif
