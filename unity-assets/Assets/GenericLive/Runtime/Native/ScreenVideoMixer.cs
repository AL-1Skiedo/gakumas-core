#if !UNITY_EDITOR
using System;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Video;

// Runtime candidate. Owned by a single graph. The caller owns the VideoPlayer
// and destroys its PlayableGraph before disposing the loaded video bundle.
#pragma warning disable CS0649
[Serializable]
internal sealed class ScreenVideoAsset : IDisposable
{
    public string path,prefix,sha256,asset;
    public int frames,width,height;
    public double rate,start,duration;
    public bool loop;
    AssetBundle bundle;
    public VideoClip Load()
    {
        if(bundle)throw new InvalidOperationException("Already loaded");
        var bytes=File.ReadAllBytes(path);
        var restored=Convert.FromBase64String(prefix??"");
        Buffer.BlockCopy(restored,0,bytes,0,restored.Length);
        using(var hash=SHA256.Create())
        {
            var actual=BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-","");
            if(!actual.Equals(sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Bound video bundle hash mismatch");
        }
        bundle=AssetBundle.LoadFromMemory(bytes);
        if(!bundle)throw new InvalidDataException("Cannot load video bundle: "+asset);
        try
        {
            var clip=bundle.LoadAsset<VideoClip>(asset);
            if(!clip || clip.width!=width || clip.height!=height || clip.frameCount!=(ulong)frames ||
                Math.Abs(clip.frameRate-rate)>1e-6 || !(clip.length>0) || clip.audioTrackCount!=0)
                throw new InvalidDataException("Bound video clip mismatch: "+asset);
            return clip;
        }
        catch { Dispose();throw; }
    }
    public void Dispose(){if(bundle)bundle.Unload(true);bundle=null;}
}
#pragma warning restore CS0649

// Connect the Timeline input Playables to this mixer. Let Timeline set the
// input weights and local times. A repeated actor pose is not a pause.
internal sealed class ScreenVideoMixer : PlayableBehaviour
{
    public VideoPlayer player;
    public bool loop,recording,clockBound;
    bool waiting,drifted,visible,ended,run,failed;
    public string LastError {get;private set;}
    double seekStart=double.NaN,elapsed;
    public Texture Current => visible && player && player.isPrepared ? player.texture : null;

    public static ScriptPlayable<ScreenVideoMixer> Create(PlayableGraph graph,VideoPlayer bound,VideoClip clip,
        bool loop,int inputCount,bool recording=false)
    {
        if(!bound || !clip || clip.audioTrackCount!=0 || !(clip.length>0))
            throw new ArgumentException("Expected a bound, silent VideoClip");
        bound.playOnAwake=false;
        bound.waitForFirstFrame=false;
        bound.skipOnDrop=true;
        bound.isLooping=loop;
        bound.renderMode=VideoRenderMode.APIOnly;
        bound.source=VideoSource.VideoClip;
        bound.clip=clip;
        bound.audioOutputMode=VideoAudioOutputMode.Direct;
        bound.controlledAudioTrackCount=0;
        bound.timeUpdateMode=VideoTimeUpdateMode.UnscaledGameTime;
        bound.playbackSpeed=1;
        return ScriptPlayable<ScreenVideoMixer>.Create(graph,new ScreenVideoMixer
            {player=bound,loop=loop,recording=recording},inputCount);
    }
    public override void OnPlayableCreate(Playable playable)
    {
        run=Application.isPlaying && !recording;
        player.prepareCompleted+=Ready;
        player.seekCompleted+=SeekDone;
        player.loopPointReached+=LoopPoint;
        player.errorReceived+=Failure;
        if(run)Prepare();
    }
    void Prepare()
    {
        if(failed || waiting || player.isPrepared)return;
        waiting=true;
        player.Prepare();
    }
    void Ready(VideoPlayer p){waiting=false;visible=true;}
    void Failure(VideoPlayer p,string error)
    {
        failed=true;waiting=visible=false;LastError=error;
        Debug.LogError("Screen video: "+error,p);
    }
    void SeekDone(VideoPlayer p)
    {
        if(!double.IsNaN(seekStart))elapsed=Time.realtimeSinceStartupAsDouble-seekStart;
        seekStart=double.NaN;
    }
    void LoopPoint(VideoPlayer p)
    {
        ended=!loop;
        if(ended){p.Pause();return;}
        if(drifted)Sync(0,false);
        if(run)Play();
        drifted=true;
    }
    static bool First(Playable mixer,out double t)
    {
        for(int i=0;i<mixer.GetInputCount();++i)
            if(mixer.GetInputWeight(i)>0){t=mixer.GetInput(i).GetTime();return true;}
        t=0;return false;
    }
    double Wrap(double time)
    {
        var length=player.clip.length;
        var t=time%length;
        return t<0?t+length:t;
    }
    void Sync(double local,bool hard)
    {
        double t=Wrap(local+(run&&!hard?elapsed:0));
        if(hard && player.frameRate>0 && player.frameCount>0)
        {
            var n=(long)Math.Round(t*player.frameRate,MidpointRounding.ToEven);
            player.frame=Math.Max(0,Math.Min(n,checked((long)player.frameCount)-1));
        }
        else player.time=t;
        seekStart=Time.realtimeSinceStartupAsDouble;
        player.StepForward();
        drifted=false;elapsed=0;
    }
    void Play()
    {
        if(ended)return;
        visible=true;
        player.renderMode=VideoRenderMode.APIOnly;
        player.Play();
    }
    public override void OnBehaviourPlay(Playable mixer,FrameData info)
    {
        player.timeReference=VideoTimeReference.Freerun;
        elapsed=0;drifted=true;
        if(!waiting && player.isPrepared && First(mixer,out var t))Sync(t,true);
    }
    public override void OnBehaviourPause(Playable mixer,FrameData info)
    {
        if(!player)return;
        elapsed=0;
        if(!waiting && player.isPrepared && First(mixer,out var t))Sync(t,true);
        player.Pause();
    }
    public override void PrepareFrame(Playable mixer,FrameData info)
    {
        if(clockBound || failed || !First(mixer,out var t))return;
        if(!run || info.seekOccurred)drifted=true;
        if(waiting || !player.isPrepared)return;
        if(run && !Mathf.Approximately(info.deltaTime,0) && info.effectivePlayState!=PlayState.Paused)
        {
            if(drifted)Sync(t,false);
            Play();return;
        }
        double distance=Math.Abs(Wrap(player.time)-Wrap(t));
        double threshold=player.frameRate>0 ? 3.0/player.frameRate : .1;
        if(drifted || player.isPlaying || Math.Min(distance,player.clip.length-distance)>threshold)
            Sync(t,true);
        player.Pause();
    }
    public override void ProcessFrame(Playable mixer,FrameData info,object playerData)
    {
        if(!First(mixer,out _)){Stop();return;}
        Prepare();
        player.targetCameraAlpha=info.weight;
    }
    void Stop()
    {
        waiting=visible=ended=false;
        elapsed=0;seekStart=double.NaN;drifted=true;
        player.targetCameraAlpha=0;
        player.Stop();
    }
    public override void OnPlayableDestroy(Playable mixer)
    {
        if(!player)return;
        player.prepareCompleted-=Ready;
        player.seekCompleted-=SeekDone;
        player.loopPointReached-=LoopPoint;
        player.errorReceived-=Failure;
        Stop();player.clip=null;
    }
}
#endif
