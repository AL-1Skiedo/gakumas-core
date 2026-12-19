#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object=UnityEngine.Object;

// 父轨 Recorded 片段按秒重建 _time 和两个 PPtr，子轨只负责当前属性。
#pragma warning disable 0649
[Serializable]
internal sealed class GenericMonitor : IDisposable
{
    [Serializable] internal class CurveKey
    {
        public float time,value,inSlope,outSlope,inWeight,outWeight;
        public int weightedMode;
        public Keyframe Convert()=>new Keyframe(time,value,inSlope,outSlope,inWeight,outWeight){weightedMode=(WeightedMode)weightedMode};
    }
    [Serializable] internal class Blend
    {
        public double duration;
        public CurveKey[] keys;
        AnimationCurve curve;
        public float Sample(double x,bool outgoing)
        {
            if(duration<=0||x>=duration)return 1;
            if(curve==null)curve=keys.Length>0?new AnimationCurve(keys.Select(k=>k.Convert()).ToArray()):
                AnimationCurve.EaseInOut(0,outgoing?1:0,1,outgoing?0:1);
            float u=(float)(x/duration);
            return Mathf.Clamp01(curve.Evaluate(outgoing?1-u:u));
        }
    }
    [Serializable] internal class Clip
    {
        public int index;
        public float value;
        public double start,end;
        public Blend fadeIn,fadeOut;
        public Segment[] keys;
        public double speed,clipIn;
        public float Value(double seconds)
        {
            float t=(float)((seconds-start)*speed+clipIn);
            Segment k=null;
            if(keys!=null)foreach(var x in keys){if(x.time>t)break;k=x;}
            if(k==null)return value;
            float dt=t-k.time;var q=k.coeff;
            return ((q[0]*dt+q[1])*dt+q[2])*dt+q[3];
        }
    }
    [Serializable] internal class SpriteRef {public string id;public float[] uv;}
    [Serializable] internal class Switch {public float time;public SpriteRef sprite;}
    [Serializable] internal class Segment {public float time;public float[] coeff;}
    [Serializable] internal class Recorded
    {
        public double offset;
        public Segment[] clock;
        public Switch[] first,second;
        public float At(double seconds,float fallback,ref SpriteRef a,ref SpriteRef b)
        {
            float t=(float)(seconds+offset);
            if(first!=null)foreach(var s in first){if(s.time>t)break;a=s.sprite;}
            if(second!=null)foreach(var s in second){if(s.time>t)break;b=s.sprite;}
            Segment key=null;
            if(clock!=null)foreach(var k in clock){if(k.time>t)break;key=k;}
            if(key==null)return fallback;
            var c=key.coeff;
            float dt=t-key.time;
            return ((c[0]*dt+c[1])*dt+c[2])*dt+c[3];
        }
    }
    [Serializable] internal class Band
    {
        public SpriteRef a,b;
        public Recorded animation;
        public float time;
        public float[] rect,values,emission;
        public Clip[] clips;
        readonly double[] sum=new double[10],weight=new double[10];
        public void Draw(Material mat,double t)
        {
            Array.Clear(sum,0,sum.Length);Array.Clear(weight,0,weight.Length);
            foreach(var c in clips)
            {
                if(c.start>t)break;
                if(t<c.end)
                {
                    double w=c.fadeIn.Sample(t-c.start,false)*c.fadeOut.Sample(c.end-t,true);
                    sum[c.index]+=w*c.Value(t);weight[c.index]+=w;
                }
            }
            float Value(int k)=>(float)((sum[k]+Math.Max(0,1-weight[k])*values[k])/Math.Max(1,weight[k]));
            var one=a;var two=b;
            float clock=animation==null?time:animation.At(t,time,ref one,ref two);
            // MonitorRepeatImage.OnPopulateMesh 0x2adef58..7c: scale the current clock, then add the offset.
            float Scroll(int k)=>Value(k)*clock+Value(k+2);
            var ta=GenericStage.Texture(one?.id);var tb=GenericStage.Texture(two?.id);
            mat.SetTexture("_AtlasA",ta?ta:tb);mat.SetTexture("_AtlasB",tb?tb:ta);
            mat.SetVector("_A",one?.uv==null?Vector4.zero:V(one.uv));mat.SetVector("_B",two?.uv==null?Vector4.zero:V(two.uv));
            mat.SetVector("_Pan",new Vector4(Value(4),Value(5),Scroll(6),Scroll(7)));
            mat.SetVector("_Tint",new Vector4(Value(0),Value(1),Value(2),Value(3)));
            mat.SetVector("_Emission",V(emission));
            Quad(mat,rect);
        }
    }
    [Serializable] internal class Target
    {
        public double start,end;
        public float[] corners,center,tint,originalUV;
        public float aspect,alpha,scale;
        public bool active;
        public bool On(double t)=>active && t>=start && t<end && alpha*tint[3]>0;
        public void Draw(Material material,RenderTexture source)
        {
            float ratio=aspect*source.height/source.width;
            float zoom=scale>0.001f?scale:1;
            float w=Mathf.Min(1,Mathf.Min(1,ratio)/zoom), h=Mathf.Min(1,Mathf.Min(1,1/ratio)/zoom);
            float x=Mathf.Clamp((center[0]+1-w)/2,0,1-w),y=Mathf.Clamp((center[1]+1-h)/2,0,1-h);
            material.SetTexture("_AtlasA",source);
            material.SetVector("_Tint",new Vector4(tint[0],tint[1],tint[2],alpha*tint[3]));
            material.SetPass(0);GL.Begin(GL.QUADS);
            for(int i=0;i<4;i++)
            {
                GL.TexCoord2(x+(i==1||i==2?w:0),y+(i>=2?h:0));
                GL.Vertex3(corners[2*i],corners[2*i+1],0);
            }
            GL.End();
        }
    }
    public Target[] targets;
    RenderTexture feed;
    Camera feedCamera;
    Material live;
    // Called after pose, lights and post state are final, before main TAA starts.
    public void Capture(Camera cam,double t)
    {
        if(targets==null || !targets.Any(x=>x.On(t)) || GenericDeferredFeature.MonitorCapture)return;
        if(TrueLive.All001.GenericTemporalAA.HasHeldOutput(cam,t))return;
        var screen=cam.targetTexture;
        if(!feed || feed.width!=screen.width || feed.height!=screen.height)
        {
            if(feed){if(feedCamera)feedCamera.targetTexture=null;feed.Release();Object.DestroyImmediate(feed);}
            feed=new RenderTexture(screen.descriptor){name="TargetImage",wrapMode=TextureWrapMode.Clamp};
            if(!feed.Create())throw new InvalidOperationException("TargetImage RT");
        }
        if(!feedCamera)
        {
            var node=new GameObject("TargetImage Camera"){hideFlags=HideFlags.HideAndDontSave};
            feedCamera=node.AddComponent<Camera>();
            feedCamera.enabled=false;
        }
        // The target tracks sample the live director. Keep the optical transform, never
        // redirect the director output or advance its temporal state during this draw.
        feedCamera.CopyFrom(cam);
        feedCamera.enabled=false;
        feedCamera.transform.SetPositionAndRotation(cam.transform.position,cam.transform.rotation);
        feedCamera.targetTexture=feed;
        feedCamera.projectionMatrix=cam.nonJitteredProjectionMatrix;
        var sourceData=cam.GetUniversalAdditionalCameraData();
        var feedData=feedCamera.GetUniversalAdditionalCameraData();
        feedData.renderShadows=sourceData.renderShadows;
        feedData.renderPostProcessing=false;
        feedData.volumeLayerMask=sourceData.volumeLayerMask;
        feedData.volumeTrigger=sourceData.volumeTrigger;
        var prior=RenderTexture.active;
        try { GenericDeferredFeature.RenderMonitor(cam,feedCamera); }
        finally { RenderTexture.active=prior; }
        if(cam.targetTexture!=screen)throw new InvalidOperationException("Director output changed during monitor draw");
        Compose(t,hasMovie,feed);
    }
    public int width,height;
    public double start,duration,clipIn,scale;
    public float[] movieRect,tint;
    public Band[] spriteBands;
    public bool bandsOnly;
    RenderTexture target;
    Material repeat,video;
    static Vector4 V(float[] v)=>new Vector4(v[0],v[1],v[2],v[3]);
    static void Quad(Material material,float[] r)
    {
        material.SetPass(0);
        GL.Begin(GL.QUADS);
        GL.TexCoord2(0,0);GL.Vertex3(r[0],r[1],0);
        GL.TexCoord2(1,0);GL.Vertex3(r[0]+r[2],r[1],0);
        GL.TexCoord2(1,1);GL.Vertex3(r[0]+r[2],r[1]+r[3],0);
        GL.TexCoord2(0,1);GL.Vertex3(r[0],r[1]+r[3],0);
        GL.End();
    }
    ScreenVideoTimeline timeline;
    bool hasMovie,running,paused;
    int lastEngineFrame=-1;
    public void Initialize()
    {
        try { InitializeCore(); }
        catch { Dispose();throw; }
    }
    void InitializeCore()
    {
        // UI/Default writes this canvas, Environment/CanvasMonitor reads the same resource at t4.
        // Both views are DXGI 26. Source alpha is a blend factor, not a stored canvas channel.
        const UnityEngine.Experimental.Rendering.GraphicsFormat canvasFormat =
            UnityEngine.Experimental.Rendering.GraphicsFormat.B10G11R11_UFloatPack32;
        target=new RenderTexture(width,height,0,canvasFormat){name="M8_CanvasRT0",wrapMode=TextureWrapMode.Clamp};
        if(!target.Create())throw new InvalidOperationException("无法创建屏幕画布");
        if(target.graphicsFormat!=canvasFormat)throw new InvalidOperationException("Unexpected monitor target format: "+target.graphicsFormat);
        Debug.Log($"[GenericMonitor] canvas={target.width}x{target.height} format={target.graphicsFormat} levels={target.mipmapCount}");
        var shader=Shader.Find("Hidden/GenericLive/Panel");
        repeat=CoreUtils.CreateEngineMaterial(shader);
        if(bandsOnly){GenericStage.BindCanvas(target);return;}
        live=CoreUtils.CreateEngineMaterial(shader);live.EnableKeyword("GENERIC_TARGET");
        video=CoreUtils.CreateEngineMaterial(shader);
        video.EnableKeyword("GENERIC_MOVIE");
        video.SetVector("_Tint",V(tint));
        timeline=new ScreenVideoTimeline(LiveSongConfig.Current.videoSourcePath,true);
        var bound=timeline.Binding;
        if(Math.Abs(start-bound.start)>1e-6 || Math.Abs(duration-bound.duration)>1e-5 || scale!=1 || clipIn!=0)
            throw new InvalidDataException("Monitor and bound VideoClip differ");
        GenericStage.BindCanvas(target);
    }
    public bool Ready=>timeline?.Player==null || double.IsNaN(timeline.LocalTime) || timeline.Player.isPrepared;
    public long MovieFrame=>timeline?.Player!=null && timeline.Player.isPrepared ? timeline.Player.frame : -1;
    public double MovieTime=>timeline?.LocalTime??double.NaN;
    public double MovieRate=>timeline?.Source?.frameRate??double.NaN;
    public long MovieExpectedFrame=>timeline?.Source && !double.IsNaN(MovieTime)
        ? (long)Math.Floor((MovieTime%timeline.Source.length)*MovieRate+1e-5) : -1;
    // Prepared metadata does not guarantee a decoded surface. Leave a clip
    // whose timeline weight is zero alone until its authored entrance.
    public bool FirstImageReady=>timeline?.Player==null || double.IsNaN(MovieTime) ||
        (!priming && MovieFrame>=0 && timeline.Texture!=null);
    bool priming,followTimeline;
    public void PrimeFirstImage(){
        if(FirstImageReady)return;
        var player=timeline.Player;
        priming=true;
        player.frameReady+=HoldFirstImage;
        player.sendFrameReadyEvents=true;
        player.Play();
    }
    void HoldFirstImage(UnityEngine.Video.VideoPlayer player,long index){
        if(index<0 || !priming)return;
        player.Pause();
        player.frameReady-=HoldFirstImage;
        player.sendFrameReadyEvents=false;
        priming=false;
        Debug.Log($"[ScreenVideo] first decoded frame={index} local={MovieTime:R} time={player.time:R}");
    }
    public void StartClock(double t){
        if(timeline?.Player==null || double.IsNaN(MovieTime))return;
        if(!FirstImageReady)throw new InvalidOperationException("Video surface is not ready");
        // Publish the prepared image before starting the audio and video clocks.
        // Cache this engine frame so that Sample(0) cannot pause the decoder again.
        lastEngineFrame=Time.frameCount;
        followTimeline=true;
        var player=timeline.Player;
        rateControl=player.canSetPlaybackSpeed;
        player.clockResyncOccurred+=OnResync;
        // Only one controller is active. Supported players use measured
        // presentation-window error. Otherwise Unity owns ExternalTime.
        player.timeReference=rateControl?UnityEngine.Video.VideoTimeReference.Freerun:
            UnityEngine.Video.VideoTimeReference.ExternalTime;
        timeline.BindClock();
        firstPts=player.time;
        lastDecoderTime=t;
        Debug.Log($"[ScreenVideo] PreUpdate clock={player.timeReference} rateControl={rateControl} firstPts={firstPts:R}");
        Sample(t);
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool QueryPerformanceCounter(out ulong ticks);
    public long TextureFrame {get;private set;}=-1;
    public long TextureExpectedFrame {get;private set;}=-1;
    public double TexturePts {get;private set;}=double.NaN;
    public double TextureLocal {get;private set;}=double.NaN;
    public double TextureClock {get;private set;}=double.NaN;
    public int TextureEngineFrame {get;private set;}=-1;
    public int TextureId {get;private set;}
    public ulong TextureTicks {get;private set;}
    public double DecoderTime=>timeline?.Player!=null && timeline.Player.isPrepared?timeline.Player.time:double.NaN;
    bool rateControl,startedDecoder;
    double firstPts,lastDecoderTime,frameSince;
    long trackedFrame=-1;
    bool requestedRecovery;
    public double MediaClock {get;private set;}
    public double DecoderReference {get;private set;}
    public double Speed {get;private set;}=1;
    public int Resyncs {get;private set;}
    void OnResync(UnityEngine.Video.VideoPlayer p,double seconds){Resyncs++;}
    public void UpdateDecoder(double seconds){
        if(!followTimeline || paused || !timeline.Player)return;
        var player=timeline.Player;
        var local=(seconds-start)*scale+clipIn;
        if(local<0 || seconds>=start+duration)return;
        var dt=seconds-lastDecoderTime;
        lastDecoderTime=seconds;
        DecoderReference=local;
        if(!rateControl)player.externalReferenceTime=local;
        if(local<firstPts || !(dt>0))return;
        if(startedDecoder && rateControl && TextureFrame>=0 && MovieRate>0 && !double.IsNaN(TextureLocal)){
            // A decoded frame is current for [PTS, PTS + one source frame).
            // Slow down only while ahead, catch up only while behind. Use
            // the actual cadence and residual as the correction horizon.
            double period=1.0/MovieRate;
            double error=TextureLocal-Math.Max(TexturePts,Math.Min(TextureLocal,TexturePts+period));
            // Never pause the decoder to correct an early sample. Stretch
            // its next interval instead. Pausing while decode is in flight
            // can leave a running media clock attached to a stale surface.
            double interval=Math.Max(dt,period);
            float rate=(float)(error<0 ? interval/(interval-error) : 1+error/(interval+error));
            if(TextureFrame!=trackedFrame || TextureLocal<frameSince){
                trackedFrame=TextureFrame;
                frameSince=TextureLocal;
                requestedRecovery=false;
            }
            // A missed draw is not a stall. Require the *same decoded frame*
            // for more than a source interval and a late presentation window.
            // One seek per stuck surface, never queue seeks while it catches up.
            if(!requestedRecovery && player.canSetTime && TextureLocal-frameSince>interval &&
               error>interval && TextureExpectedFrame>TextureFrame){
                requestedRecovery=true;
                player.time=local%timeline.Source.length;
                rate=1;
                Resyncs++;
                Debug.Log($"[ScreenVideo] recover held={TextureFrame} from={frameSince:R} at={local:R}");
            }
            if(player.playbackSpeed!=rate)player.playbackSpeed=rate;
            Speed=player.playbackSpeed;
        }
        if(!player.isPlaying)player.Play();
        startedDecoder=true;
    }
    double previousTime;
    // Sample once per rendered engine frame. Use Seek for explicit transport jumps.
    public void Seek(double t)
    {
        running=false;
        Sample(t);
    }
    public void SetPaused(bool pause)
    {
        if(!timeline.Player || pause==paused)return;
        paused=pause;
        if(pause)timeline.Pause();else timeline.Resume();
    }
    public void Sample(double t)
    {
        if(bandsOnly){Compose(t,false,null);return;}
        if(!running || t<previousTime)timeline.Seek(t);
        else if(!paused && Time.frameCount!=lastEngineFrame)timeline.Tick((float)(t-previousTime));
        running=true;lastEngineFrame=Time.frameCount;previousTime=t;
        var image=timeline.Texture;
        TextureFrame=MovieFrame;
        TexturePts=DecoderTime;
        if(!QueryPerformanceCounter(out var ticks))throw new InvalidOperationException("Movie QPC");
        TextureTicks=ticks;
        TextureLocal=timeline.LocalTime;
        TextureExpectedFrame=MovieExpectedFrame;
        TextureClock=followTimeline && !rateControl && timeline.Player ? timeline.Player.externalReferenceTime:double.NaN;
        MediaClock=timeline.Player ? timeline.Player.clockTime : double.NaN;
        TextureId=image?image.GetInstanceID():0;
        TextureEngineFrame=Time.frameCount;
        hasMovie=image && !double.IsNaN(TextureLocal);
        video.SetTexture("_AtlasA",image);
        Compose(t,hasMovie,null);
    }
    void Compose(double t,bool play,RenderTexture source)
    {
        var old=RenderTexture.active;
        GL.PushMatrix();
        try
        {
            RenderTexture.active=target;GL.Clear(false,true,Color.black);
            GL.LoadPixelMatrix(0,width,0,height);
            if(play)Quad(video,movieRect);
            if(source)foreach(var layer in targets)if(layer.On(t))layer.Draw(live,source);
            foreach(var band in spriteBands)band.Draw(repeat,t);
        }
        finally {GL.PopMatrix();RenderTexture.active=old;}
    }
    public void Dispose()
    {
        lastEngineFrame=-1;
        if(followTimeline && timeline?.Player!=null)timeline.Player.clockResyncOccurred-=OnResync;
        followTimeline=hasMovie=running=paused=false;
        if(priming && timeline?.Player!=null){
            timeline.Player.frameReady-=HoldFirstImage;
            timeline.Player.sendFrameReadyEvents=false;
            priming=false;
        }
        if(video)video.SetTexture("_AtlasA",null);
        try { timeline?.Dispose(); }
        finally
        {
            timeline=null;
            ReleaseResources();
        }
    }
    void ReleaseResources()
    {
        if(feedCamera){feedCamera.targetTexture=null;Object.DestroyImmediate(feedCamera.gameObject);}
        if(feed){feed.Release();Object.DestroyImmediate(feed);}
        if(live)Object.DestroyImmediate(live);
        if(target){target.Release();Object.DestroyImmediate(target);}
        if(repeat)Object.DestroyImmediate(repeat);
        if(video)Object.DestroyImmediate(video);
    }
}
#pragma warning restore 0649
#endif
