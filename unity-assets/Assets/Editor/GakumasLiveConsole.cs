using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using TrueLive.All001;

public sealed partial class GakumasLiveInspectorWindow
{
    internal LiveConsoleCamera Views {get; private set;}
    internal LiveConsoleEffects Effects {get; private set;}
    internal LiveWaveTransport Music {get; private set;}
    public LiveActorSlots ActorSlots {get; private set;}
    internal int TimelineSamples {get; private set;}
    internal int CleanupFailures {get; private set;}
    internal bool PhysicsActive => swing!=null && swing.Enabled;
    internal int PropCount => props.Count;
    internal bool PropsVisible => props.All(p=>p.Key && p.Key.enabled==p.Value);
    internal bool PropsHidden => props.All(p=>p.Key && !p.Key.enabled);
    internal int Frame => currentFrame;
    internal LiveContext Context => ctx;
    internal string Status => statusMessage;
    internal bool IsBound => generic && initialized;
    internal UnityEngine.Rendering.Universal.UniversalRendererData RendererData => rendererData;
    internal UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset Pipeline => urpAsset;
    internal void StartConsole() => InitializeLiveScene(true);
    internal void Shutdown() => CleanupAll();
    M4_ActorSwingModule swing;
    readonly Dictionary<Renderer,bool> props=new Dictionary<Renderer,bool>();
    readonly HashSet<KeyCode> held=new HashSet<KeyCode>();
    bool accelerate,oldTemporal,savedConsole,dragging,audioMuted;
    float oldWeight,oldVariance,cachedRoll;
    Texture oldSpec,oldEye;
    Vector4 oldCamera,oldLight,cachedLight;
    Vector2 panelScroll;
    int tab;
    double controlTime,timeOrigin;
    string audioStatus;
    GameObject extra;
    string slot="Actor_01";
    Vector3 actorLocal;
    static readonly string[] tabs={"镜头","效果","舞台"};
    static readonly string[] modes={"导播","自由","环绕","巡检"};
    static readonly string[] cameras={"正前全景","左侧翼","右侧翼","高空俯瞰","舞台近景"};
    static readonly string[] focusNames={"原版轨道","自动跟焦","手动"};
    static readonly string[] targets={"头部","胸部"};

    void SavePreviewState()
    {
        CleanupFailures=0;
        oldTemporal=GenericTemporalAA.Enabled;
        oldWeight=GenericTemporalAA.FrameInfluence;
        oldVariance=GenericTemporalAA.VarianceClampScale;
        oldSpec=Shader.GetGlobalTexture("_VLSpecCube");
        oldEye=Shader.GetGlobalTexture("_VLEyeSpecCube");
        oldCamera=Shader.GetGlobalVector("_CameraPos");
        oldLight=Shader.GetGlobalVector("_MatCapMainLight");
        savedConsole=true;
    }

    internal IEnumerable<GameObject> PreviewRoots
    {
        get
        {
            yield return ctx.MainCamera.gameObject;
            yield return ctx.Rig.Root;
            yield return (GameObject)ctx.ModuleMetrics["M5.stageRoot"];
            yield return GenericLightRig.For(ctx).PreviewRoot;
            if(ctx.MainShadowLight) yield return ctx.MainShadowLight.gameObject;
            foreach(var module in modules.OfType<M7_CrowdAndBeamsModule>()) yield return module.PreviewRoot;
        }
    }
    internal int RecoveredFrames => swing?.RecoveredFrames ?? 0;
    internal bool IsPlaying => isPlaying;
    internal bool Muted
    {
        get=>audioMuted;
        set
        {
            if(value==audioMuted)return;
            bool resume=isPlaying;
            PauseConsole();audioMuted=value;
            if(resume && currentFrame<TotalFrames-1)PlayConsole();
        }
    }

    void BindConsole()
    {
        var cfg=LiveSongConfig.Current;
        // 只标记本次创建的根对象，窗口开启时保存场景也不会把预览写进场景文件。
        foreach(var go in PreviewRoots)
            if(go)go.hideFlags|=HideFlags.DontSaveInEditor|HideFlags.DontSaveInBuild;
        Views=new LiveConsoleCamera(ctx.MainCamera,cfg.cameraPath,ctx.Rig.Nodes,cfg.fps,cfg.totalFrames);
        Effects=new LiveConsoleEffects();
        ctx.ModuleMetrics["LiveConsole"]=Effects;
        ActorSlots=new LiveActorSlots();
        swing=modules.OfType<M4_ActorSwingModule>().SingleOrDefault();
        Effects.Physics=PhysicsActive;
        var stage=(GameObject)ctx.ModuleMetrics["M5.stageRoot"];
        // 仅收集场景中实际存在的摄影设备与工作人员，不改变演员话筒及建筑本身。
        foreach(var t in stage.GetComponentsInChildren<Transform>(true))
        {
            var name=t.name;
            if(!name.StartsWith("mdl_mob_staff",StringComparison.OrdinalIgnoreCase) &&
               name.IndexOf("live-camera-",StringComparison.OrdinalIgnoreCase)<0 &&
               name.IndexOf("_crane",StringComparison.OrdinalIgnoreCase)<0 &&
               name.IndexOf("_dolly",StringComparison.OrdinalIgnoreCase)<0) continue;
            foreach(var r in t.GetComponentsInChildren<Renderer>(true)) props[r]=r.enabled;
        }
        if(LiveWaveTransport.Configured(LiveSongConfig.FileName))
            Music=new LiveWaveTransport(LiveSongConfig.FileName,cfg.atlasPath,cfg.fps,cfg.totalFrames);
        audioMuted=Music==null;
        audioStatus=Music==null ? "此配置未绑定母带" : "48 kHz · 立体声";
        TimelineSamples=0; tab=0; panelScroll=Vector2.zero;
        controlTime=EditorApplication.timeSinceStartup;
    }

    void CaptureView()
    {
        Views.CaptureDirector(ctx.ActorRenderers);
        Views.Apply();
    }
    void CacheLighting()
    {
        cachedRoll=ctx.MainCamera.transform.eulerAngles.z;
        cachedLight=Shader.GetGlobalVector("_MatCapMainLight");
    }
    void PrepareView()
    {
        Views.Apply();
        Effects.Target=Views.Target;
        // 与 M2 的相机空间分支一致。固定帧切换视角只更新相对滚转，世界空间光保持不变。
        if(cachedLight.w==0)
        {
            var axis=Quaternion.AngleAxis(cachedRoll-ctx.MainCamera.transform.eulerAngles.z,Vector3.forward)*(Vector3)cachedLight;
            Shader.SetGlobalVector("_MatCapMainLight",new Vector4(axis.x,axis.y,axis.z,0));
            if(ctx.MainShadowLight && axis!=Vector3.zero)ctx.MainShadowLight.transform.rotation=Quaternion.LookRotation(-axis);
        }
        Effects.DrewCrowd=Effects.DrewBeams=Effects.DrewFlares=false;
        Effects.DrewDoF=Effects.DrewBloom=Effects.DrewLut=Effects.DrewFog=false;
    }
    void ReportCleanup(Exception error)
    {
        CleanupFailures++;
        Debug.LogException(error);
    }
    void ReleaseConsole()
    {
        OnLostFocus();
        try {Music?.Dispose();} catch(Exception e){ReportCleanup(e);}
        try {ActorSlots?.Dispose();} catch(Exception e){ReportCleanup(e);}
        Music=null; ActorSlots=null; Views=null; Effects=null; swing=null; extra=null;
        props.Clear();
        ctx?.ModuleMetrics.Remove("LiveConsole");
    }
    void RestorePreviewState()
    {
        if(!savedConsole)return;
        Shader.SetGlobalTexture("_VLSpecCube",oldSpec);
        Shader.SetGlobalTexture("_VLEyeSpecCube",oldEye);
        oldSpec=oldEye=null;
        Shader.SetGlobalVector("_CameraPos",oldCamera);
        Shader.SetGlobalVector("_MatCapMainLight",oldLight);
        GenericTemporalAA.Enabled=oldTemporal;
        GenericTemporalAA.FrameInfluence=oldWeight;
        GenericTemporalAA.VarianceClampScale=oldVariance;
        savedConsole=false;
    }
    internal void RefreshView(bool resetHistory=true)
    {
        if(resetHistory) { GenericTemporalAA.Reset(); GenericDeferredFeature.InvalidateHistory(); }
        bool resample=swing!=null && Effects.Physics!=swing.Enabled;
        if(resample)swing.Enabled=Effects.Physics;
        foreach(var p in props)
            if(p.Key && p.Key.enabled!=(Effects.Props && p.Value))p.Key.enabled=Effects.Props && p.Value;
        EvaluateAndRender(currentFrame,resample);
        Repaint();
    }
    internal void ChangeView(ConsoleView next)
    {
        if(next==Views.View)return;
        held.Clear(); accelerate=false;
        Views.Switch(next);
        RefreshView();
    }
    internal void ShowPreset(ConsolePreset which)
    {
        Views.Switch(ConsoleView.Overview);
        Views.SetPreset(which);
        RefreshView();
    }
    internal void ShowShot(int index)
    {
        Views.Switch(ConsoleView.Director);
        Views.VerticalFov=null;
        Seek(Views.FirstFrame(index));
    }
    internal void Seek(int frame)
    {
        frame=Mathf.Clamp(frame,0,TotalFrames-1);
        bool resume=isPlaying;
        PauseConsole();
        currentFrame=frame;
        try {Music?.Seek(frame);} catch(Exception e){FailAudio(e);}
        RefreshView();
        if(resume && frame<TotalFrames-1)PlayConsole();
    }
    internal void Nudge(int amount)
    {
        PauseConsole();
        Seek(currentFrame+amount);
    }
    void FailAudio(Exception e)
    {
        audioMuted=true;
        try { Music?.Stop(); } catch(Exception cleanup) { ReportCleanup(cleanup); }
        audioStatus=e.Message;
        timeOrigin=EditorApplication.timeSinceStartup-Seconds(currentFrame);
        Debug.LogWarning("[LiveConsole] "+e.Message);
    }
    internal void PlayConsole()
    {
        if(currentFrame>=TotalFrames-1)Seek(0);
        if(!audioMuted && Music!=null)
        {
            try { if(Music.Frame!=currentFrame)Music.Seek(currentFrame); Music.Play(); }
            catch(Exception e){FailAudio(e);}
        }
        isPlaying=true;
        timeOrigin=EditorApplication.timeSinceStartup-Seconds(currentFrame);
    }
    void PauseConsole()
    {
        isPlaying=false;
        try {Music?.Pause();} catch(Exception e){FailAudio(e);}
    }
    void OnLostFocus()
    {
        held.Clear(); accelerate=false; dragging=false;
    }
    int Key(KeyCode k)=>held.Contains(k)?1:0;
    internal void UpdateConsole()
    {
        double now=EditorApplication.timeSinceStartup;
        float dt=(float)Math.Min(.1,Math.Max(0,now-controlTime));
        controlTime=now;
        int previous=currentFrame;
        if(isPlaying)
        {
            if(!audioMuted && Music!=null)
            {
                try
                {
                    Music.Poll();
                    currentFrame=Music.Frame;
                    if(!Music.Playing)isPlaying=false;
                }
                catch(Exception e){FailAudio(e);}
            }
            else
            {
                currentFrame=Math.Min(TotalFrames-1,(int)Math.Floor((now-timeOrigin)*ctx.Fps));
                if(currentFrame==TotalFrames-1)isPlaying=false;
            }
        }
        var axes=new Vector3(Key(KeyCode.D)-Key(KeyCode.A),Key(KeyCode.E)-Key(KeyCode.Q),Key(KeyCode.W)-Key(KeyCode.S));
        bool fly=Views.View==ConsoleView.FreeCam && axes!=Vector3.zero;
        if(fly)Views.Move(axes,dt,accelerate);
        if(fly || currentFrame!=previous)DisplayPlaybackFrame(currentFrame);
    }
    internal void DisplayPlaybackFrame(int frame)
    {
        currentFrame=frame;
        if(swing!=null)swing.Playing=true;
        try {RefreshView(false);}
        finally {if(swing!=null)swing.Playing=false;}
    }
    void HandlePreviewInput(Rect area)
    {
        var e=Event.current;
        bool free=Views.View==ConsoleView.FreeCam;
        bool orbit=Views.View==ConsoleView.Orbit;
        if(!free && !orbit)return;
        if(free && (e.type==EventType.KeyDown || e.type==EventType.KeyUp))
        {
            if(EditorGUIUtility.editingTextField && e.type==EventType.KeyDown)return;
            accelerate=e.shift;
            var key=e.keyCode;
            if(key==KeyCode.W || key==KeyCode.A || key==KeyCode.S || key==KeyCode.D || key==KeyCode.Q || key==KeyCode.E)
            {
                if(e.type==EventType.KeyDown)held.Add(key);else held.Remove(key);
                e.Use();
            }
        }
        int hot=GUIUtility.GetControlID(FocusType.Passive,area);
        if(area.Contains(e.mousePosition))
        {
            if(e.type==EventType.ScrollWheel)
            {
                Views.Wheel(e.delta.y);
                RefreshView();
                e.Use();
            }
            if(e.type==EventType.MouseDown && (e.button==1 || orbit && e.button==0))
            {
                GUI.FocusControl(null);
                GUIUtility.hotControl=hot;
                dragging=true;
                e.Use();
            }
        }
        if(GUIUtility.hotControl!=hot)return;
        if(e.type==EventType.MouseDrag && dragging)
        {
            Views.Rotate(e.delta*(180f/Mathf.Max(1,area.height)));
            RefreshView(false);
            e.Use();
        }
        if(e.rawType==EventType.MouseUp || !dragging)
        {
            GUIUtility.hotControl=0;dragging=false;
            e.Use();
        }
    }


    void DrawConsole()
    {
        EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
        if(GUILayout.Button(isPlaying?"暂停":"播放",EditorStyles.toolbarButton,GUILayout.Width(48)))
        { if(isPlaying)PauseConsole();else PlayConsole(); }
        if(GUILayout.Button("−10",EditorStyles.toolbarButton,GUILayout.Width(36)))Nudge(-10);
        if(GUILayout.Button("−1",EditorStyles.toolbarButton,GUILayout.Width(32)))Nudge(-1);
        if(GUILayout.Button("+1",EditorStyles.toolbarButton,GUILayout.Width(32)))Nudge(1);
        if(GUILayout.Button("+10",EditorStyles.toolbarButton,GUILayout.Width(36)))Nudge(10);
        int frame=EditorGUILayout.IntSlider(currentFrame,0,TotalFrames-1);
        if(frame!=currentFrame)Seek(frame);
        using(new EditorGUI.DisabledScope(Music==null))
        {
            bool mute=GUILayout.Toggle(audioMuted,"静音",EditorStyles.toolbarButton,GUILayout.Width(44));
            Muted=mute;
        }
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.BeginVertical(GUILayout.ExpandWidth(true),GUILayout.ExpandHeight(true));
        var mode=(ConsoleView)GUILayout.Toolbar((int)Views.View,modes,GUILayout.Height(26));
        if(mode!=Views.View) ChangeView(mode);
        DrawLivePreview();
        EditorGUILayout.LabelField(Views.View==ConsoleView.FreeCam ?
            "WASD 移动 · Q/E 升降 · 右键旋转 · 滚轮调速 · Shift 加速" :
            Views.View==ConsoleView.Orbit ? "左键或右键拖动环绕 · 滚轮推拉" : ctx.CurrentShotName,EditorStyles.miniLabel);
        EditorGUILayout.LabelField($"{RenderW} × {RenderH}   {ctx.Fps:g} fps   {audioStatus}",EditorStyles.miniLabel);
        EditorGUILayout.EndVertical();
        EditorGUILayout.BeginVertical(EditorStyles.helpBox,GUILayout.Width(285));
        int next=GUILayout.Toolbar(tab,tabs);
        if(next!=tab){tab=next;panelScroll=Vector2.zero;}
        panelScroll=EditorGUILayout.BeginScrollView(panelScroll);
        float label=EditorGUIUtility.labelWidth;
        EditorGUIUtility.labelWidth=91;
        try
        {
            if(tab==0)DrawCameraPanel();
            else if(tab==1)DrawEffectPanel();
            else DrawStagePanel();
        }
        finally
        {
            EditorGUIUtility.labelWidth=label;
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();
        }
    }
    void DrawCameraPanel()
    {
        EditorGUI.BeginChangeCheck();
        bool zoom=EditorGUILayout.ToggleLeft("覆盖垂直 FOV",Views.VerticalFov.HasValue);
        float fov=Views.VerticalFov ?? ctx.MainCamera.fieldOfView;
        using(new EditorGUI.DisabledScope(!zoom))fov=EditorGUILayout.Slider("视角 °",fov,1,179);
        Views.VerticalFov=zoom ? (float?)fov : null;
        if(Views.View==ConsoleView.FreeCam)
            Views.Speed=Mathf.Max(.01f,EditorGUILayout.FloatField("速度 m/s",Views.Speed));
        if(Views.View==ConsoleView.Orbit || Effects.Focus==ConsoleFocus.Actor)
        {
            Views.Chest=GUILayout.Toolbar(Views.Chest?1:0,targets)==1;
            Views.Offset=EditorGUILayout.Vector3Field("世界偏移 m",Views.Offset);
            if(GUILayout.Button("重置偏移")){Views.Offset=Vector3.zero;GUI.changed=true;}
            EditorGUILayout.LabelField("绑定",Views.Anchor.name);
            if(Views.View==ConsoleView.Orbit)EditorGUILayout.LabelField("距离",Views.Radius.ToString("F3")+" m");
        }
        if(EditorGUI.EndChangeCheck())RefreshView();
        if(Views.View==ConsoleView.Overview)
        {
            for(int i=0;i<cameras.Length;i++)
            {
                var choice=(ConsolePreset)i;
                if(GUILayout.Toggle(Views.Preset==choice,cameras[i],"Button") && Views.Preset!=choice)ShowPreset(choice);
            }
        }
        if(GUILayout.Button("将 Scene 视图对齐预览"))SyncSceneViewToCamera(ctx.MainCamera);
        EditorGUILayout.Space();
        EditorGUILayout.LabelField($"导播镜头  ·  {Views.Shots.Length}",EditorStyles.boldLabel);
        for(int i=0;i<Views.Shots.Length;i++)
        {
            var shot=Views.Shots[i];
            var text=$"{i+1:D2}   f{Views.FirstFrame(i):D4}    {shot.start:F2} – {shot.end:F2} s";
            bool active=ctx.CurrentShotName==shot.name;
            if(GUILayout.Button(new GUIContent((active?"▶  ":"    ")+text,shot.name),
                active?EditorStyles.boldLabel:EditorStyles.miniButton,GUILayout.Height(22)))ShowShot(i);
        }
    }
    static float? Parameter(string name,float? value,float source,float min,float max)
    {
        EditorGUILayout.BeginHorizontal();
        var next=EditorGUILayout.FloatField(name,value ?? source);
        if(next!=(value ?? source) && float.IsFinite(next))value=Mathf.Clamp(next,min,max);
        using(new EditorGUI.DisabledScope(!value.HasValue))
            if(GUILayout.Button("轨道",GUILayout.Width(44))){value=null;GUI.changed=true;}
        EditorGUILayout.EndHorizontal();
        return value;
    }
    void DrawEffectPanel()
    {
        var v=Effects;
        EditorGUI.BeginChangeCheck();
        v.DoF=EditorGUILayout.ToggleLeft("VLDOF 景深",v.DoF,EditorStyles.boldLabel);
        using(new EditorGUI.DisabledScope(!v.DoF))
        {
            var next=(ConsoleFocus)GUILayout.Toolbar((int)v.Focus,focusNames);
            if(next!=v.Focus && next==ConsoleFocus.Manual)
            {
                v.Distance=v.Lens.x;
                v.Aperture=v.TrackAperture;
            }
            v.Focus=next;
            if(next==ConsoleFocus.Manual)
            {
                v.Distance=Mathf.Max(ctx.MainCamera.nearClipPlane,EditorGUILayout.FloatField("焦点 m",v.Distance));
                v.Aperture=Mathf.Max(.01f,EditorGUILayout.FloatField("光圈 f/",v.Aperture));
            }
            else EditorGUILayout.LabelField($"焦平面 {v.Lens.x:F3} m · {Views.Anchor.name}");
            if(!v.DrewDoF && v.DoF)EditorGUILayout.HelpBox("本帧源轨道或焦距条件未启用景深。",MessageType.Info);
        }
        v.Bloom=EditorGUILayout.ToggleLeft("VLBloom 泛光",v.Bloom,EditorStyles.boldLabel);
        v.BloomIntensity=Parameter("强度",v.BloomIntensity,v.TrackBloom,0,100);
        v.Lut=EditorGUILayout.ToggleLeft("KBuild 3D LUT",v.Lut,EditorStyles.boldLabel);
        v.Saturation=Parameter("饱和度",v.Saturation,v.TrackSaturation,-100,100);
        v.Fog=EditorGUILayout.ToggleLeft("Deferred Fog 雾",v.Fog,EditorStyles.boldLabel);
        v.DepthDensity=Parameter("深度雾密度",v.DepthDensity,v.TrackDepth,0,1);
        v.SphereDensity=Parameter("球形雾密度",v.SphereDensity,v.TrackSphere,0,1);
        v.Flares=EditorGUILayout.ToggleLeft("ProFlares 星芒",v.Flares,EditorStyles.boldLabel);
        v.FlareOpacity=EditorGUILayout.Slider("不透明度",v.FlareOpacity,0,1);
        GenericTemporalAA.Enabled=EditorGUILayout.ToggleLeft("TAA 时域抗锯齿",GenericTemporalAA.Enabled,EditorStyles.boldLabel);
        GenericTemporalAA.FrameInfluence=EditorGUILayout.Slider("当前帧权重",GenericTemporalAA.FrameInfluence,0,1);
        GenericTemporalAA.VarianceClampScale=Mathf.Max(0,EditorGUILayout.FloatField("方差夹紧 σ",GenericTemporalAA.VarianceClampScale));
        EditorGUILayout.LabelField("历史状态",GenericTemporalAA.LastStatus);
        if(GUILayout.Button("还原原始效果与镜头参数"))
        {
            v.DoF=v.Bloom=v.Flares=v.Fog=v.Lut=true;
            v.Focus=ConsoleFocus.Track;
            v.FlareOpacity=1;
            v.DepthDensity=v.SphereDensity=v.BloomIntensity=v.Saturation=null;
            Views.VerticalFov=null;
            GenericTemporalAA.RestoreDefaults();
            GenericTemporalAA.Enabled=oldTemporal;
            GUI.changed=true;
        }
        if(EditorGUI.EndChangeCheck())RefreshView();
    }
    void DrawStagePanel()
    {
        var v=Effects;
        EditorGUI.BeginChangeCheck();
        v.Lights=EditorGUILayout.ToggleLeft("舞台灯 · 直接光与投影",v.Lights);
        v.Beams=EditorGUILayout.ToggleLeft("体积光束",v.Beams);
        using(new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(LiveSongConfig.Current.crowdPath)))
            v.Crowd=EditorGUILayout.ToggleLeft("观众及荧光棒",v.Crowd);
        using(new EditorGUI.DisabledScope(props.Count==0))
            v.Props=EditorGUILayout.ToggleLeft("摄影设备和工作人员 · "+props.Count,v.Props);
        using(new EditorGUI.DisabledScope(swing==null))
            v.Physics=EditorGUILayout.ToggleLeft(swing==null?"物理 · 未绑定":"角色实时物理",v.Physics);
        if(EditorGUI.EndChangeCheck())RefreshView();
        EditorGUILayout.Space();
        if(GUILayout.Button("选中当前演员"))SelectObject(ctx.Rig.Root);
        if(GUILayout.Button("选中舞台根"))SelectMetricObject("M5.stageRoot");
        if(GUILayout.Button("选中主相机"))SelectObject(ctx.MainCamera.gameObject);
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("额外演员挂点",EditorStyles.boldLabel);
        EditorGUILayout.LabelField("挂载副本，动作需另行绑定。",EditorStyles.miniLabel);
        extra=(GameObject)EditorGUILayout.ObjectField("Prefab",extra,typeof(GameObject),false);
        slot=EditorGUILayout.TextField("槽名",slot);
        actorLocal=EditorGUILayout.Vector3Field("舞台坐标 m",actorLocal);
        using(new EditorGUI.DisabledScope(!extra || string.IsNullOrWhiteSpace(slot) || ActorSlots.Names.Contains(slot)))
            if(GUILayout.Button("添加到舞台"))
            {
                ActorSlots.Attach(slot,extra,((GameObject)ctx.ModuleMetrics["M5.stageRoot"]).transform,actorLocal,Quaternion.identity);
                RefreshView();
            }
        foreach(var key in ActorSlots.Names.ToArray())
            if(GUILayout.Button("卸载  "+key)) { ActorSlots.Detach(key); RefreshView(); }
    }
}
