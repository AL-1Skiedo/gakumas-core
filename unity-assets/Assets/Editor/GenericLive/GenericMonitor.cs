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
        string qa=Environment.GetEnvironmentVariable("GAKUMAS_CANVAS_QA");
        if(!string.IsNullOrEmpty(qa))
        {
            var srgb=RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
            var image=new Texture2D(width,height,TextureFormat.RGB24,false);
            try
            {
                Graphics.Blit(target,srgb);
                RenderTexture.active=srgb;
                image.ReadPixels(new Rect(0,0,width,height),0,0);
                File.WriteAllBytes(Path.Combine(qa,(LiveAll001Orchestrator.EngineCaptureId>=0 ?
                    "canvas-sample-"+LiveAll001Orchestrator.EngineCaptureId.ToString("D5") :
                    "canvas-"+Math.Round(t*LiveSongConfig.Current.fps))+".png"),image.EncodeToPNG());
            }
            finally{RenderTexture.active=prior;Object.DestroyImmediate(image);RenderTexture.ReleaseTemporary(srgb);}
        }
        Debug.Log($"[TargetImage] t={t:R} layers={targets.Count(x=>x.On(t))} source={feed.width}x{feed.height} director={cam.GetInstanceID()} feed={feedCamera.GetInstanceID()} rt={feed.GetInstanceID()} screen={screen.GetInstanceID()}");
    }
    public int width,height;
    public double start,duration,clipIn,scale;
    public float[] movieRect,tint;
    public Band[] spriteBands;
    public bool bandsOnly;
    RenderTexture target;
    Material repeat,video;
    Texture2D frame;
    int last=-1;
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
        timeline=new ScreenVideoTimeline(LiveSongConfig.Current.videoSourcePath,Application.isPlaying);
        var bound=timeline.Binding;
        if(Math.Abs(start-bound.start)>1e-6 || Math.Abs(duration-bound.duration)>1e-5 || scale!=1 || clipIn!=0)
            throw new InvalidDataException("Monitor and bound VideoClip differ");
        if(!timeline.Player)
        {
            movie=new MovieSource();
            var src=movie.info;
            if(src.width!=bound.width || src.height!=bound.height || src.count!=bound.frames ||
                src.loop!=bound.loop || Math.Abs(src.rate-bound.rate)>1e-6 ||
                Math.Abs(src.seconds-timeline.Source.length)>1.0/src.rate)
                throw new InvalidDataException("Offline decoder and native VideoClip differ");
            if(Math.Abs(start-src.start)>1e-6 || Math.Abs(duration-src.duration)>1e-5 ||
               Math.Abs(clipIn-src.clipIn)>1e-6 || Math.Abs(scale-src.scale)>1e-6)
                throw new InvalidDataException("Monitor and source Timeline clips differ");
            frame=new Texture2D(src.width,src.height,TextureFormat.RGB24,false,!src.srgb)
                {wrapMode=TextureWrapMode.Clamp, filterMode=FilterMode.Bilinear};
            video.SetTexture("_AtlasA",frame);
        }
        GenericStage.BindCanvas(target);
    }
    [Serializable] sealed class MovieInfo
    {
        public int width,height,count,timeMode;
        public double rate,start,duration,clipIn,scale,seconds;
        public bool loop,srgb;
        public string sha256,clip,track;
    }
    // A binary stream is private to this player. Only decoded presentation samples cross it.
    sealed class MovieSource : IDisposable
    {
        System.Diagnostics.Process process;
        BinaryReader input;
        BinaryWriter output;
        byte[] pixels;
        public readonly MovieInfo info;
        public MovieSource()
        {
            var tool=Path.GetFullPath(Path.Combine(Application.dataPath,"../../tools/generic_movie.py"));
            var si=new System.Diagnostics.ProcessStartInfo("D:/uma/audit/tools/python312/python.exe","-B -X utf8 D:/uma/unity-live/tools/live_python6.py \""+tool+"\" \""+LiveSongConfig.FileName+"\"")
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,RedirectStandardError=true};
            var temp=Directory.CreateDirectory(Path.Combine(LiveSongConfig.Current.outputPath,"tmp")).FullName;
            si.EnvironmentVariables["TEMP"]=si.EnvironmentVariables["TMP"]=si.EnvironmentVariables["XDG_CACHE_HOME"]=temp;
            try
            {
                process=System.Diagnostics.Process.Start(si);
                process.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)Debug.Log("[Movie source] "+e.Data);};
                process.BeginErrorReadLine();
                input=new BinaryReader(process.StandardOutput.BaseStream);
                output=new BinaryWriter(process.StandardInput.BaseStream);
                int size=input.ReadInt32();
                if(size<1||size>65536)throw new InvalidDataException("Movie header");
                var header=input.ReadBytes(size);
                if(header.Length!=size)throw new EndOfStreamException();
                info=JsonUtility.FromJson<MovieInfo>(System.Text.Encoding.UTF8.GetString(header));
                if(info.width<=0 || info.height<=0 || Math.Max(info.width,info.height)>SystemInfo.maxTextureSize ||
                   !(info.rate>0) || !(info.seconds>0) || info.count<=0) throw new InvalidDataException("VideoClip metadata");
                pixels=new byte[checked(info.width*info.height*3)];
                Debug.Log("[VideoClip] "+JsonUtility.ToJson(info));
            }
            catch { Dispose(); throw; }
        }
        public void Read(int n,Texture2D texture)
        {
            output.Write(n);output.Flush();
            if(input.ReadInt32()!=n || input.ReadInt32()!=pixels.Length)throw new InvalidDataException("Video sample mismatch");
            int at=0;
            while(at<pixels.Length)
            {
                int count=input.Read(pixels,at,pixels.Length-at);
                if(count<=0)throw new EndOfStreamException();
                at+=count;
            }
            texture.LoadRawTextureData(pixels);
            texture.Apply(false,false);
        }
        public void Dispose()
        {
            if(process==null)return;
            try
            {
                try { output?.Close(); } catch(IOException) {}
                input?.Close();
                if(!process.WaitForExit(5000)){process.Kill();process.WaitForExit();}
            }
            finally { process.Dispose();process=null; }
        }
    }
    MovieSource movie;
    int previousSample=-1;
    double previousTime,playerTime;
    // Sample once per rendered engine frame. Use Seek for explicit transport jumps.
    public void Seek(double t)
    {
        previousSample=-1;running=false;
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
        if(timeline.Player)
        {
            if(!running || t<previousTime)timeline.Seek(t);
            else if(!paused && Time.frameCount!=lastEngineFrame)timeline.Tick(Time.deltaTime);
            running=true;lastEngineFrame=Time.frameCount;previousTime=t;
            var image=timeline.Texture;
            hasMovie=image && !double.IsNaN(timeline.LocalTime);
            video.SetTexture("_AtlasA",image);
            Compose(t,hasMovie,null);
            return;
        }
        timeline.Seek(t);
        double clipLocal=timeline.LocalTime;
        hasMovie=!double.IsNaN(clipLocal);
        if(!hasMovie){previousSample=-1;Compose(t,false,null);return;}
        var src=movie.info;
        int sample=LiveAll001Orchestrator.EngineCaptureId;
        // Keep legacy schedules unchanged when the unscaled time lane is absent.
        double unscaled=LiveSongConfig.UnscaledDelta;
        double delta=src.timeMode==2 && double.IsFinite(unscaled) ? unscaled : LiveSongConfig.EngineDelta;
        // Offline seeks use clip-local time. Unscaled continuous playback uses the
        // engine clock, including repeated poses. A repeated evaluation is idempotent.
        bool same=sample>=0 && sample==previousSample && t==previousTime;
        bool advance=src.timeMode==2 && previousSample>=0 && sample==previousSample+1 &&
            delta>=0 && t>=previousTime;
        if(!same)playerTime=advance ? playerTime+delta : clipLocal;
        previousTime=t;previousSample=sample;
        double local=playerTime;
        if(src.loop){local%=src.seconds;if(local<0)local+=src.seconds;}
        double at=local*src.rate;
        int n=(int)Math.Min(src.count-1,Math.Max(0,advance ? Math.Floor(at) : Math.Round(at,MidpointRounding.ToEven)));
        if(same)n=last;
        if(n!=last){movie.Read(n,frame);last=n;}
        Compose(t,true,null);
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
        last=previousSample=lastEngineFrame=-1;
        hasMovie=running=paused=false;
        if(video)video.SetTexture("_AtlasA",null);
        try { timeline?.Dispose(); }
        finally
        {
            timeline=null;
            try { movie?.Dispose(); }
            finally {movie=null;ReleaseResources();}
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
        if(frame)Object.DestroyImmediate(frame);
    }
}
#pragma warning restore 0649

