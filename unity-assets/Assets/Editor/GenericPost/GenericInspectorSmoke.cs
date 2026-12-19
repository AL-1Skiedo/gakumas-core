using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using TrueLive.All001;
using Object=UnityEngine.Object;

// 显式批处理入口。复用窗口初始化、实际控制器、相机、GPU 读回及卸载方法，不注册菜单、静态初始化器或持久资源。
public static class GenericInspectorSmoke
{
    [Serializable] sealed class Sample
    {
        public Vector3 position;
        public Quaternion rotation;
        public int rendered,nonblack;
        public string rgbaHalfSHA;
        public float peak;
    }
    // 仅批处理验收时导出预览，和窗口共用颜色目标，不再重绘或推进时钟。
    static void ExportView(RenderTexture rt,string dir,string name)
    {
        var request=AsyncGPUReadback.Request(rt,0);
        request.WaitForCompletion();
        if(request.hasError)throw new IOException(name);
        var data=request.GetData<ushort>();
        var pixels=new Color32[rt.width*rt.height];
        for(int i=0;i<pixels.Length;i++)
            pixels[i]=new Color(Mathf.HalfToFloat(data[i*4]),Mathf.HalfToFloat(data[i*4+1]),Mathf.HalfToFloat(data[i*4+2]),1).gamma;
        var image=new Texture2D(rt.width,rt.height,TextureFormat.RGB24,false);
        try
        {
            image.SetPixels32(pixels);
            image.Apply(false);
            File.WriteAllBytes(Path.Combine(dir,name+".png"),image.EncodeToPNG());
        }
        finally { Object.DestroyImmediate(image); }
    }
    static Sample Read(Camera camera,RenderTexture rt)
    {
        if (!rt || !rt.IsCreated() || camera.targetTexture!=rt || rt.format!=RenderTextureFormat.ARGBHalf)
            throw new InvalidDataException("预览目标无效");
        var request=AsyncGPUReadback.Request(rt,0);
        request.WaitForCompletion();
        if (request.hasError) throw new IOException("无法回读预览 RT");
        var bytes=request.GetData<byte>().ToArray();
        if (bytes.Length!=rt.width*rt.height*8) throw new InvalidDataException("预览像素格式不符");
        var row=new Sample {position=camera.transform.position,rotation=camera.transform.rotation,rendered=GenericDeferredFeature.RenderedFrames};
        using (var sha=SHA256.Create())
            row.rgbaHalfSHA=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        for (int i=0;i<bytes.Length;i+=8)
        {
            float peak=0;
            for (int c=0;c<3;c++)
            {
                float value=Mathf.HalfToFloat(BitConverter.ToUInt16(bytes,i+2*c));
                if (!float.IsFinite(value)) throw new InvalidDataException("预览存在非有限数");
                peak=Mathf.Max(peak,value);
            }
            if (peak>0) row.nonblack++;
            row.peak=Mathf.Max(row.peak,peak);
        }
        return row;
    }


    [Serializable] sealed class Toggle
    {
        public string name;
        public bool ranBefore,disabled,restored;
        public int offPixels,repeatPixels;
    }
    [Serializable] sealed class Report
    {
        public string timeline,venue,error,audioPath,audioSHA,track,clip,deviceError,taaStatus;
        public bool initialized,generic,freeCameraMoved,outputChanged,treeStable,released,restored,pass;
        public bool directorRestored,orbitFollows,stepAndSeek,shotJump,autoFocus,manualFocus,fovOverride;
        public bool audioBound,deviceProgress,audioReleased,taaOff,accumulation,sameFrameCache,actorSlotReleased;
        public int width,height,frame,transforms,renderers,loadedBundlesBefore,loadedBundlesAfter,postRTBefore,postRTAfter;
        public int shots,shotFramesChecked,propCount,frequency,sourceSamples,clipInSample,startSample,deviceSamples;
        public int directorSamples,audioCursor,frameSamples,drawnFrames,remainingRefs,cleanupErrors,ownedRefs;
        public float orbitErrorPixels;
        public bool endSeek,axisFocus,rootsExcluded,clockTick;
        public int recovered,previewRoots;
        public Vector3 anchorA,anchorB;
        public Sample director,free;
        public List<Vector3> overview=new List<Vector3>();
        public List<Toggle> controls=new List<Toggle>();
        public List<string> leaks=new List<string>(),engineErrors=new List<string>();
    }
    static IEnumerable<RenderTexture> Targets() => Resources.FindObjectsOfTypeAll<RenderTexture>().Where(t=>t && t.IsCreated() &&
        (t.name.TrimStart('_').StartsWith("Generic",StringComparison.Ordinal) ||
         t.name.StartsWith("M8_Canvas",StringComparison.Ordinal) || t.name.StartsWith("VLBloom",StringComparison.Ordinal)));
    static byte[] Preview(RenderTexture rt)
    {
        var r=AsyncGPUReadback.Request(rt,0);
        r.WaitForCompletion();
        if(r.hasError)throw new IOException("控制台预览回读失败");
        return r.GetData<byte>().ToArray();
    }
    static int CountChanged(byte[] baseline,byte[] current)
    {
        if(current.Length!=baseline.Length)throw new InvalidDataException("预览尺寸变化");
        int count=0;
        for(int i=0;i<current.Length;i+=8)
            for(int c=0;c<6;c++)if(baseline[i+c]!=current[i+c]){count++;break;}
        return count;
    }
    static float ScreenError(Camera c,Vector3 target)
    {
        Vector3 p=c.WorldToScreenPoint(target);
        if(p.z<=c.nearClipPlane)return float.PositiveInfinity;
        return Vector2.Distance((Vector2)p,new Vector2(c.pixelWidth/2f,c.pixelHeight/2f));
    }
    static void CheckAudio(GakumasLiveInspectorWindow w,Report r)
    {
        var m=w.Music;
        if(m==null)throw new InvalidDataException("烟测歌曲缺少 audioCalibrationPath");
        r.frequency=LiveWaveTransport.Hz;r.audioSHA=m.Hash;r.audioPath=m.FilePath;
        r.track=m.TrackID;r.clip=m.ClipID;r.startSample=m.StartSample;r.clipInSample=m.ClipInSample;
        r.sourceSamples=m.SourceSamples;r.directorSamples=m.SampleCount;
        bool signal=false;
        for(int i=0;i<m.SampleCount;i++)
        {
            if(m.StereoSample(i)==0)continue;
            if(i<m.StartSample)throw new InvalidDataException("BGM 前导静音错误");
            signal=true;break;
        }
        r.audioBound=signal && r.frequency==48000 && m.AtFrame(w.Context.TotalFrames-1)<m.SampleCount;
        if(m.StartSample>0)
        {
            try
            {
                m.Seek(0);
                m.PlaySilentLead();
                var timeout=System.Diagnostics.Stopwatch.StartNew();
                while(m.Playing && timeout.ElapsedMilliseconds<1000 && m.Cursor==0)
                {
                    System.Threading.Thread.Sleep(10);
                    m.Poll();
                }
                m.Pause();
                r.deviceSamples=m.Cursor;
                r.deviceProgress=m.Cursor>0 && m.Cursor<=m.StartSample && !m.DeviceOpen;
                if(!r.deviceProgress)r.deviceError="未观察到静音前导采样时钟推进";
            }
            catch(Exception e){r.deviceError=e.Message;}
            finally {m.Seek(0);}
        }
    }

    public static void Run()
    {
        if(!Application.isBatchMode || !LiveSongConfig.Enabled)throw new InvalidOperationException("仅支持通用管线批处理");
        var cfg=LiveSongConfig.Current;
        string output=cfg.outputPath;
        var previousGraphics=GraphicsSettings.defaultRenderPipeline;
        var previousQuality=QualitySettings.renderPipeline;
        int previousMip=QualitySettings.globalTextureMipmapLimit;
        bool previousAsync=ShaderUtil.allowAsyncCompilation,previousTaa=GenericTemporalAA.Enabled;
        float previousWeight=GenericTemporalAA.FrameInfluence,previousVariance=GenericTemporalAA.VarianceClampScale;
        var report=new Report {timeline=cfg.timeline,venue=cfg.venue,width=cfg.width,height=cfg.height,
            postRTBefore=Targets().Count(),loadedBundlesBefore=AssetBundle.GetAllLoadedAssetBundles().Count()};
        GakumasLiveInspectorWindow window=null;
        LiveWaveTransport transport=null;
        var refs=new HashSet<Object>();
        GameObject slot=null,source=null;
        void RecordEngineError(string message,string trace,LogType kind)
        {
            if((kind==LogType.Error || kind==LogType.Exception || kind==LogType.Assert) && report.engineErrors.Count<20)
                report.engineErrors.Add(message);
        }
        Application.logMessageReceived+=RecordEngineError;
        try
        {
            window=ScriptableObject.CreateInstance<GakumasLiveInspectorWindow>();
            window.StartConsole();
            report.initialized=window.IsBound;
            report.generic=LiveSongConfig.Enabled && report.initialized;
            if(!report.initialized)throw new InvalidOperationException(window.Status);
            var ctx=window.Context;
            var v=window.Views;
            var fx=window.Effects;
            var camera=ctx.MainCamera;
            var preview=camera.targetTexture;
            var stage=(GameObject)ctx.ModuleMetrics["M5.stageRoot"];
            transport=window.Music;
            refs.UnionWith(new Object[]{window,window.RendererData,window.Pipeline,camera,preview,stage,ctx.Rig.Root,
                ctx.MainShadowLight,ctx.MicRenderer,Shader.GetGlobalTexture("_VLSpecCube"),Shader.GetGlobalTexture("_VLEyeSpecCube")});
            refs.UnionWith(window.RendererData.rendererFeatures);
            refs.UnionWith(ctx.ManagedActorMaterials);
            refs.UnionWith(stage.GetComponentsInChildren<Transform>(true));
            refs.UnionWith(ctx.Rig.Root.GetComponentsInChildren<Transform>(true));
            refs.UnionWith(GenericLightRig.For(ctx).Anchors);
            report.transforms=stage.GetComponentsInChildren<Transform>(true).Length;
            report.renderers=stage.GetComponentsInChildren<Renderer>(true).Length;
            report.propCount=window.PropCount;
            report.frame=window.Frame;
            var roots=window.PreviewRoots.Where(x=>x).ToArray();
            report.previewRoots=roots.Length;
            report.rootsExcluded=roots.All(x=>(x.hideFlags & HideFlags.DontSaveInEditor)!=0);
            refs.UnionWith(roots);
            report.director=Read(camera,preview);
            ExportView(preview,output,"director");
            CheckAudio(window,report);
            report.shots=v.Shots.Length;
            for(int i=0;i<v.Shots.Length;i++)
            {
                int frame=v.FirstFrame(i);
                if(v.Shots.LastOrDefault(s=>frame/cfg.fps>=s.start)==v.Shots[i])report.shotFramesChecked++;
            }
            int sampled=window.TimelineSamples;
            float fov=camera.fieldOfView;
            var shift=camera.lensShift;
            window.ChangeView(ConsoleView.FreeCam);
            v.Move(Vector3.right,camera.nearClipPlane,false);
            v.Rotate(new Vector2(1,1));
            v.Wheel(-1);
            window.RefreshView();
            report.free=Read(camera,preview);
            ExportView(preview,output,"free");
            report.freeCameraMoved=report.free.position!=report.director.position && v.Speed>1 &&
                Quaternion.Angle(report.director.rotation,report.free.rotation)>0;
            report.outputChanged=report.director.rgbaHalfSHA!=report.free.rgbaHalfSHA;
            v.VerticalFov=fov/2;
            window.RefreshView();
            report.fovOverride=Mathf.Approximately(camera.fieldOfView,fov/2);
            v.VerticalFov=null;
            window.ChangeView(ConsoleView.Director);
            report.directorRestored=camera.transform.position==report.director.position &&
                camera.transform.rotation==report.director.rotation && camera.lensShift==shift && Mathf.Approximately(fov,camera.fieldOfView);
            foreach(ConsolePreset p in Enum.GetValues(typeof(ConsolePreset)))
            {
                window.ShowPreset(p);
                ExportView(preview,output,"overview-"+p);
                var position=camera.transform.position;
                if(!float.IsFinite(position.sqrMagnitude))throw new InvalidDataException("巡检位置异常");
                report.overview.Add(position);
            }
            report.sameFrameCache=sampled==window.TimelineSamples && report.frame==window.Frame;
            report.treeStable=report.transforms==stage.GetComponentsInChildren<Transform>(true).Length &&
                report.renderers==stage.GetComponentsInChildren<Renderer>(true).Length;
            int index=v.Shots.Length/2;
            window.ShowShot(index);
            report.shotJump=ctx.CurrentShotName==v.Shots[index].name && window.Frame==v.FirstFrame(index);
            int first=window.Frame;
            report.stepAndSeek=true;
            foreach(int step in new[]{1,10,-1,-10})
            {
                first=Mathf.Clamp(first+step,0,ctx.TotalFrames-1);
                window.Nudge(step);
                report.stepAndSeek&=window.Frame==first && transport.Cursor==(int)Math.Round(first*48000.0/cfg.fps);
            }
            window.ChangeView(ConsoleView.Orbit);
            v.Offset=Vector3.up*camera.nearClipPlane;
            v.Rotate(new Vector2(360,4)); v.Wheel(-1);
            window.RefreshView();
            report.anchorA=v.Target;
            ExportView(preview,output,"orbit");
            report.orbitErrorPixels=ScreenError(camera,v.Target);
            window.Nudge(10);
            report.anchorB=v.Target;
            ExportView(preview,output,"follow");
            report.orbitErrorPixels=Mathf.Max(report.orbitErrorPixels,ScreenError(camera,v.Target));
            var head=v.Anchor;
            v.Chest=true;
            window.RefreshView();
            report.orbitErrorPixels=Mathf.Max(report.orbitErrorPixels,ScreenError(camera,v.Target));
            report.orbitFollows=head!=v.Anchor && report.anchorA!=report.anchorB && report.orbitErrorPixels<1;
            fx.Focus=ConsoleFocus.Actor;
            window.RefreshView();
            report.autoFocus=Mathf.Approximately(fx.Lens.x,Vector3.Distance(camera.transform.position,v.Target));
            fx.Focus=ConsoleFocus.Manual;
            fx.Distance=fx.Lens.x+camera.nearClipPlane;
            fx.Aperture=fx.TrackAperture;
            window.RefreshView();
            float focal=camera.focalLength/1000f;
            report.manualFocus=Mathf.Approximately(fx.Distance,fx.Lens.x) && fx.DrewDoF &&
                Mathf.Approximately(fx.Lens.y,(camera.focalLength/fx.Aperture)*focal/(fx.Distance-focal));
            window.ChangeView(ConsoleView.FreeCam);
            v.Move(Vector3.right,v.Radius,false);
            fx.Focus=ConsoleFocus.Actor;
            window.RefreshView();
            float axial=camera.WorldToViewportPoint(v.Target).z;
            report.axisFocus=Mathf.Approximately(axial,fx.Lens.x) &&
                Vector3.Distance(camera.transform.position,v.Target)>axial;
            fx.Focus=ConsoleFocus.Track;v.Offset=Vector3.zero;v.Chest=false;
            window.ChangeView(ConsoleView.Director);

            // 验收采样选已有多组星芒和活动 VLDOF 的关键帧。生产路径不引用该帧号。
            window.Seek(Math.Min(1200,ctx.TotalFrames-2));
            report.audioCursor=transport.Cursor;
            int counter=GenericTemporalAA.AccumulatedFrames;
            GenericTemporalAA.Enabled=true;
            window.RefreshView();
            window.DisplayPlaybackFrame(window.Frame+1);
            report.taaStatus=GenericTemporalAA.LastStatus;
            report.accumulation=GenericTemporalAA.AccumulatedFrames>counter;
            window.Seek(window.Frame-1);
            GenericTemporalAA.Enabled=false;
            window.RefreshView();
            report.taaOff=GenericTemporalAA.LastStatus=="off";
            var normal=Preview(preview);
            void ToggleOnce(string name,Action<bool> set,Func<bool> observed)
            {
                var row=new Toggle{name=name,ranBefore=observed()};
                report.controls.Add(row);
                set(false);window.RefreshView();
                row.disabled=!observed();
                row.offPixels=CountChanged(normal,Preview(preview));
                set(true);window.RefreshView();
                row.restored=observed();
                var restored=Preview(preview);
                row.repeatPixels=CountChanged(normal,restored);
                normal=restored;
            }
            ToggleOnce("VLDOF",x=>fx.DoF=x,()=>fx.DrewDoF);
            ToggleOnce("VLBloom",x=>fx.Bloom=x,()=>fx.DrewBloom);
            ToggleOnce("KBuild",x=>fx.Lut=x,()=>fx.DrewLut);
            ToggleOnce("DeferredFog",x=>fx.Fog=x,()=>fx.DrewFog);
            ToggleOnce("ProFlares",x=>fx.Flares=x,()=>fx.DrewFlares);
            ToggleOnce("StageLights",x=>fx.Lights=x,()=>fx.LightsActive);
            ToggleOnce("Beams",x=>fx.Beams=x,()=>fx.DrewBeams);
            ToggleOnce("Crowd",x=>fx.Crowd=x,()=>fx.DrewCrowd);
            ToggleOnce("Swing",x=>fx.Physics=x,()=>window.PhysicsActive);
            // 摄影机道具在该验证远景的右侧入镜。只在烟测切换采样点。
            window.Seek(Math.Min(3200,ctx.TotalFrames-1));
            window.RefreshView();
            normal=Preview(preview);
            ExportView(preview,output,"props");
            ToggleOnce("Props",x=>fx.Props=x,()=>window.PropsVisible && !window.PropsHidden);
            int initialRecovered=window.RecoveredFrames;
            window.DisplayPlaybackFrame(window.Frame+3);
            report.recovered=window.RecoveredFrames-initialRecovered;
            window.Muted=true;
            window.PlayConsole();
            int initialFrame=window.Frame;
            System.Threading.Thread.Sleep((int)Math.Ceiling(1000/cfg.fps));
            window.UpdateConsole();
            report.clockTick=window.IsPlaying && window.Frame>initialFrame;
            window.Seek(ctx.TotalFrames-1);
            report.endSeek=window.Frame==ctx.TotalFrames-1 && !window.IsPlaying &&
                transport.Cursor==transport.AtFrame(window.Frame);
            window.Muted=false;
            source=new GameObject("ConsoleSmokeSlotSource");
            slot=window.ActorSlots.Attach("QA",source,stage.transform,Vector3.zero,Quaternion.identity);
            refs.Add(slot);
            if(!slot || slot.transform.parent!=stage.transform)throw new InvalidDataException("附加角色挂点错误");
            report.drawnFrames=fx.DrawnFrames;
            report.frameSamples=window.TimelineSamples;
        }
        catch(Exception e){report.error=e.GetBaseException().ToString();}
        finally
        {
            try { if(window)window.Shutdown(); }
            catch(Exception e){report.error+="\n"+e.GetBaseException();}
            if(window) {report.cleanupErrors=window.CleanupFailures;Object.DestroyImmediate(window);}
            if(source)Object.DestroyImmediate(source);
            Application.logMessageReceived-=RecordEngineError;
            report.actorSlotReleased=!slot;
            report.audioReleased=transport!=null && transport.Released;
            report.loadedBundlesAfter=AssetBundle.GetAllLoadedAssetBundles().Count();
            report.postRTAfter=Targets().Count();
            report.ownedRefs=refs.Count;
            foreach(var item in refs)
            {
                if(!item)continue;
                report.remainingRefs++;
                if(report.leaks.Count<20)report.leaks.Add(item.GetType().Name+" / "+item.name);
            }
            if(report.postRTAfter>report.postRTBefore)report.leaks.AddRange(Targets().Select(t=>t.name));
            report.released=report.remainingRefs==0 && report.cleanupErrors==0 && report.postRTAfter<=report.postRTBefore &&
                report.loadedBundlesAfter==report.loadedBundlesBefore && GenericTemporalAA.HistoryWidth==0 && report.audioReleased;
            report.restored=GraphicsSettings.defaultRenderPipeline==previousGraphics &&
                QualitySettings.renderPipeline==previousQuality && QualitySettings.globalTextureMipmapLimit==previousMip &&
                ShaderUtil.allowAsyncCompilation==previousAsync && LiveSongConfig.Enabled &&
                GenericTemporalAA.Enabled==previousTaa && GenericTemporalAA.FrameInfluence==previousWeight &&
                GenericTemporalAA.VarianceClampScale==previousVariance;
            report.pass=string.IsNullOrEmpty(report.error) && report.engineErrors.Count==0 && report.initialized && report.generic &&
                report.director!=null && report.free!=null && report.director.nonblack>0 && report.free.nonblack>0 &&
                report.director.rendered>0 && report.free.rendered>report.director.rendered && report.treeStable &&
                report.transforms>0 && report.renderers>0 && report.freeCameraMoved && report.outputChanged &&
                report.directorRestored && report.orbitFollows && report.overview.Distinct().Count()==5 && report.shotJump &&
                report.shots==report.shotFramesChecked && report.stepAndSeek && report.audioBound &&
                report.sameFrameCache && report.fovOverride && report.autoFocus && report.manualFocus &&
                report.taaOff && report.accumulation && report.propCount>0 && report.actorSlotReleased &&
                report.controls.Count==10 && report.controls.All(x=>x.ranBefore && x.disabled && x.restored) &&
                report.released && report.restored && report.rootsExcluded && report.clockTick &&
                report.endSeek && report.axisFocus && report.recovered==2;
            File.WriteAllText(Path.Combine(output,"inspector-smoke.json"),JsonUtility.ToJson(report,true));
        }
        if(!report.pass)throw new InvalidOperationException("控制台烟测未通过，见 inspector-smoke.json "+report.error);
        string summary=report.deviceProgress?"PASS":"BOUNDED 音频已绑定但静音设备游标未验证";
        File.WriteAllText(Path.Combine(output,"done.txt"),summary);
        Debug.Log("[GenericInspectorSmoke] "+summary);
    }
}
