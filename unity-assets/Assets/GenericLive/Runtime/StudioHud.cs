#if !UNITY_EDITOR
using System;
using System.Collections;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using TrueLive.All001;

public sealed partial class StudioPlayer {
    Canvas picture,controls,loadingLayer;
    RawImage stageImage;
    CanvasGroup opacity;
    RectTransform controlPage,popover,presets;
    StudioPanel[] angles;
    StudioBar progress,volume;
    Text playControl,clockLabel,fpsLabel,muteText;
    Vector3 priorMouse;
    float awakeTime,nextRefresh,drawerAt;
    bool panelOpen,shotList;
    int lastAngle=-1;
    float popoverX;
    int windowW=1920,windowH=816;
    void ToggleScreen(){
        if(Screen.fullScreen)Screen.SetResolution(windowW,windowH,FullScreenMode.Windowed);
        else{
            windowW=Screen.width;windowH=Screen.height;
            Screen.SetResolution(Display.main.systemWidth,Display.main.systemHeight,FullScreenMode.FullScreenWindow);
        }
    }
    void InitPlayerLayers(){
        picture=UiLayer("舞台",0,false);
        var back=Panel(picture.transform,0,0,1,1,Color.black);Stretch(back.rectTransform);
        stageImage=Area(picture.transform,"演出画面",0,0,1,1).gameObject.AddComponent<RawImage>();
        stageImage.raycastTarget=false;
        controls=UiLayer("播放控件",10);
        opacity=controls.gameObject.AddComponent<CanvasGroup>();
        loadingLayer=UiLayer("切换",20);
        loadingLayer.gameObject.SetActive(false);
        lobby.gameObject.SetActive(false);SetDisplay(false);
    }
    void SetDisplay(bool on){
        if(!on)stageImage.texture=null;
        else if(show!=null)stageImage.texture=show.screen;
        picture.enabled=on;
        controls.enabled=on;
        controls.GetComponent<GraphicRaycaster>().enabled=on;
    }
    void ResizeStage(){
        if(show==null||!show.screen)return;
        float scale=Mathf.Min((float)Screen.width/show.screen.width,(float)Screen.height/show.screen.height);
        float w=show.screen.width*scale,h=show.screen.height*scale;
        Place(stageImage.rectTransform,(Screen.width-w)*.5f,(Screen.height-h)*.5f,w,h);
    }
    void Splash(string title,string subtitle,bool canReturn=false){
        var p=loadingLayer.transform;
        for(int i=p.childCount-1;i>=0;--i)Remove(p.GetChild(i));
        loadingLayer.gameObject.SetActive(true);
        var bg=Panel(p,0,0,W,H,C("111427"),0,C("362034"));
        bg.raycastTarget=true;Stretch(bg.rectTransform);
        Equalizer(p,W/2,H/2-87,61,coral);
        Center(p,title,55,H/2-30,W-110,77,43,white,true,true);
        Center(p,subtitle,70,H/2+52,W-140,50,27,muted,false,true);
        if(canReturn)Key(p,"返回选曲",W/2-125,H/2+150,250,74,31,coral,BackToLibrary,white,37);
    }
    IEnumerator OpenShow(int id){
        busy=true;inLibrary=false;chosen=id;failure=null;
        if(lobby.gameObject.activeSelf){
            EventSystem.current.SetSelectedGameObject(null);
            lobbyFade.blocksRaycasts=false;
            float t=Time.realtimeSinceStartup;
            do{lobbyFade.alpha=1-Mathf.Clamp01((Time.realtimeSinceStartup-t)/.15f);yield return null;}while(lobbyFade.alpha>0);
            lobby.gameObject.SetActive(false);lobbyFade.blocksRaycasts=true;
        }
        Splash(entries[id].title,"正在载入演出…");
        yield return null;yield return new WaitForEndOfFrame();
        yield return Load(id);
        busy=false;
        if(!ready){Splash("载入失败","请检查曲包文件是否完整",true);yield break;}
        SizeUI();BuildControls();
        loadingLayer.gameObject.SetActive(false);
        Wake();
        Log("UI_PLAY "+songs[index].id);
    }
    void BackToLibrary(){if(busy||inLibrary||quit)return;StartCoroutine(ReturnToLibrary());}
    IEnumerator ReturnToLibrary(){
        busy=true;ready=playing=panelOpen=false;
        SetDisplay(false);Remove(controlPage);controlPage=null;popover=null;
        Splash("返回选曲","正在关闭当前演出…");
        yield return ReleaseShow();
        int audio=0;foreach(var source in Resources.FindObjectsOfTypeAll<AudioSource>())
            if(source&&source.gameObject.scene.IsValid()&&source.isPlaying)audio++;
        Log($"UI_RELEASE audio={audio} clip={(speaker&&speaker.clip?1:0)} show={(show!=null?1:0)}");
        loadingLayer.gameObject.SetActive(false);
        SizeUI();EnterLobby();
    }
    void BuildControls(){
        Remove(controlPage);lastAngle=-1;panelOpen=false;popover=null;
        ResizeStage();
        var root=controlPage=Area(controls.transform,"播放栏",0,0,W,H);
        float pad=50;
        Panel(root,0,0,W,196,C("060812EE"),0,clear,true);
        Panel(root,0,0,W,144,C("060812A8"),0,clear,true);
        Panel(root,0,H-225,W,225,clear,0,C("080916FA"),true);
        var back=Key(root,"    返回选曲",pad,34,205,66,27,C("292938E6"),BackToLibrary,white,33);
        Line(back.transform,39,22,27,33,4,white);Line(back.transform,27,33,39,44,4,white);
        var e=entries[index];float titleW=W-2*pad-815;
        Words(root,e.title,pad+238,22,titleW,52,35,white,true,TextAnchor.MiddleLeft,true);
        Words(root,People(show.SlotCount)+"   ·   "+e.artist,pad+238,75,titleW,36,23,C("E3DEE7"),false,TextAnchor.MiddleLeft,true);
        fpsLabel=Center(root,"",W-pad-542,33,150,68,23,muted);
        Key(root,"特效与镜头",W-pad-367,34,206,66,27,C("292938E6"),()=>Drawer(!panelOpen),white,33);
        Key(root,Screen.fullScreen?"窗口":"全屏",W-pad-144,34,144,66,27,C("292938E6"),ToggleScreen,white,33);
        progress=Track(root,pad,H-151,W-2*pad,42,(f,end)=>{
            clockLabel.text=Clock(f*show.card.duration)+"  /  "+Clock(show.card.duration);
            if(end){Seek(f*show.card.duration);Log($"UI_SEEK seconds={playhead:F3}");}
        });
        float y=H-94;
        var start=Key(root,"",pad,y,112,64,26,coral,()=>{if(playing)Pause();else Play();},white,32);
        playControl=Center(start.transform,"暂停",0,-1,112,64,26,white,true);
        Key(root,"−10秒",pad+123,y,109,64,24,A(white,.12f),()=>Seek(playhead-10),white,29);
        Key(root,"+10秒",pad+242,y,109,64,24,A(white,.12f),()=>Seek(playhead+10),white,29);
        clockLabel=Words(root,"",pad+372,y,240,64,26,white);
        float aw=Mathf.Min(131,(W-1020)/4);
        float ax=Mathf.Max(pad+596,W*.5f-aw*2);
        angles=new StudioPanel[4];
        for(int i=0;i<4;++i){
            int v=i;
            angles[i]=Key(root,new[]{"导演","自由","环绕","全景"}[i],ax+i*aw,y,aw-7,64,25,clear,()=>View((ConsoleView)v),white,25);
        }
        presets=Area(root,"全景机位",ax,H-219,aw*4,56);
        for(int k=0;k<5;k++){
            int v=k;Key(presets,new[]{"正面","左侧","右侧","俯视","近景"}[k],k*aw*.8f,0,aw*.8f-6,55,22,C("232538EB"),()=>show.views.SetPreset((ConsolePreset)v));
        }
        var mute=Key(root,"",W-pad-328,y,112,64,23,A(white,.13f),Mute,white,26);
        muteText=Center(mute.transform,"静音",0,0,112,64,23,white,true);
        volume=Track(root,W-pad-193,y+12,184,40,(f,end)=>{speaker.volume=f;speaker.mute=f<=0;});
        volume.Display(speaker.mute?0:speaker.volume);
        priorMouse=Input.mousePosition;nextRefresh=0;
        UpdateHud();
    }
    void Mute(){
        speaker.mute=!speaker.mute;
        if(!speaker.mute&&speaker.volume<=0)speaker.volume=1;
        volume.Display(speaker.mute?0:speaker.volume);
    }
    void Drawer(bool open,bool shots=false){
        float now=Time.realtimeSinceStartup;
        bool wasOpen=panelOpen;
        panelOpen=open;shotList=shots;Remove(popover);popover=null;Wake();
        if(!open)return;
        drawerAt=wasOpen?now-1:now;
        float w=490,h=H-290,x=W-46-w;
        popoverX=x+w*.5f;
        var p=popover=Area(controlPage,"设置",x,122,w,h);
        Panel(p,0,0,w,h,C("171927FC"),26).raycastTarget=true;
        Key(p,"特效",20,19,174,59,26,!shots?coral:A(white,.08f),()=>Drawer(true),white,26);
        Key(p,"镜头",203,19,174,59,26,shots?coral:A(white,.08f),()=>Drawer(true,true),white,26);
        Key(p,"×",403,17,62,60,36,clear,()=>Drawer(false));
        float sy=95;
        var list=Scroller(p,17,sy,w-34,h-sy-18,out var sc);
        float row=0;
        if(shots){
            int current=0;
            for(int i=0;i<show.views.Shots.Length;i++){
                int pos=i;
                var time=show.views.Shots[i].start;
                if(time<=playhead)current=i;
                var b=Key(list,"",1,row,w-39,57,25,A(white,.065f),()=>{
                    View(ConsoleView.Director);Seek(show.views.FirstFrame(pos)/show.card.fps);Drawer(false);
                    Log($"UI_SHOT n={pos+1} seconds={playhead:F3}");
                });
                Words(b.transform,$"镜头  {i+1:000}",22,0,215,57,25,white);
                Words(b.transform,Clock(time),241,0,173,57,25,muted,false,TextAnchor.MiddleRight);
                row+=64;
            }
            list.sizeDelta=new Vector2(w-34,row);
            list.anchoredPosition=new Vector2(0,Mathf.Min(current*64,Mathf.Max(0,row-(h-sy-18))));
            return;
        }
        void Toggle(string title,Func<bool> read,Action<bool> set){
            var item=Panel(list,0,row,w-36,59,A(white,.038f),14);
            Words(item.transform,title,18,0,w-146,59,25,white);
            var sw=Panel(item.transform,w-129,11,72,37,clear,19);
            var dot=Circle(sw.transform,19,18.5f,13,white);
            void Sync(){
                bool v=read();LabelColor(sw,v?coral:C("555567"));
                dot.rectTransform.anchoredPosition=new Vector2(v?53:19,-18.5f);
            }
            Sync();Press(item,_=>{set(!read());Sync();show.Invalidate();});
            row+=65;
        }
        var e=show.fx;
        Toggle("景深",()=>e.DoF,v=>e.DoF=v);
        Toggle("辉光",()=>e.Bloom,v=>e.Bloom=v);
        Toggle("色彩分级",()=>e.Lut,v=>e.Lut=v);
        Toggle("时间抗锯齿",()=>GenericTemporalAA.Enabled,v=>GenericTemporalAA.Enabled=v);
        Toggle("屏幕空间反射",()=>GenericDeferredFeature.UseSSR,v=>GenericDeferredFeature.UseSSR=v);
        Toggle("环境光遮蔽",()=>GenericDeferredFeature.UseGTAO,v=>GenericDeferredFeature.UseGTAO=v);
        Toggle("镜头光晕",()=>e.Flares,v=>e.Flares=v);
        Toggle("雾效",()=>e.Fog,v=>e.Fog=v);
        Toggle("舞台灯光",()=>e.Lights,v=>e.Lights=v);
        Toggle("光束",()=>e.Beams,v=>e.Beams=v);
        Toggle("观众动作",()=>e.Crowd,v=>e.Crowd=v);
        Toggle("舞台特效",()=>show.stageFX,v=>e.Props=show.stageFX=v);
        Toggle("角色物理",()=>e.Physics,v=>e.Physics=v);
        var rp=QualitySettings.renderPipeline as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
        if(rp){
            var panel=Panel(list,0,row,w-36,59,A(white,.05f),14);
            var label=Words(panel.transform,"阴影分辨率     "+rp.mainLightShadowmapResolution,18,0,w-66,59,25,white);
            Press(panel,_=>{
                rp.mainLightShadowmapResolution=rp.mainLightShadowmapResolution>=4096?512:rp.mainLightShadowmapResolution*2;
                label.text="阴影分辨率     "+rp.mainLightShadowmapResolution;
            });
            row+=65;
        }
        for(int k=0;k<show.SlotCount;k++){
            int v=k;
            Toggle("演员 "+(v+1),()=>show.SlotEnabled(v),b=>show.Enable(v,b));
        }
        list.sizeDelta=new Vector2(w-34,row);
    }
    void Wake(){
        awakeTime=Time.realtimeSinceStartup;
        if(!controls.enabled){
            SetDisplay(true);Log($"UI_HUD visible=1 engine={Time.frameCount} frame={show.frame} time={playhead:F3}");
        }
        opacity.alpha=1;
    }
    void UpdateHud(){
        if(!progress.dragging){
            progress.Display((float)(playhead/show.card.duration));
            if(Time.realtimeSinceStartup>=nextRefresh){
                clockLabel.text=Clock(playhead)+"  /  "+Clock(show.card.duration);
                fpsLabel.text=$"{1/Math.Max(.0001f,Time.smoothDeltaTime):F0} 帧/秒";
                nextRefresh=Time.realtimeSinceStartup+.2f;
            }
        }
        playControl.text=playing?"暂停":"播放";muteText.text=speaker.mute?"取消静音":"静音";
        int v=(int)show.views.View;
        if(lastAngle!=v){
            for(int i=0;i<angles.Length;i++)LabelColor(angles[i],i==v?C("D25B52"):C("282A39D9"));
            presets.gameObject.SetActive(v==3);lastAngle=v;
        }
        if(popover){
            var p=popover.anchoredPosition;
            p.x=popoverX+65*Mathf.Pow(1-Mathf.Clamp01((Time.realtimeSinceStartup-drawerAt)*6),2);
            popover.anchoredPosition=p;
        }
    }
    bool UiInput(){
        if(quit||busy)return true;
        if(Input.GetKeyDown(KeyCode.F11))ToggleScreen();
        if(uiWidth!=Screen.width||uiHeight!=Screen.height){
            SizeUI();
            if(inLibrary)LayoutLibrary();
            else if(ready){BuildControls();Wake();}
        }
        if(inLibrary){
            Pace();
            if(!Input.GetKey(KeyCode.LeftAlt)&&!Input.GetKey(KeyCode.RightAlt))LibraryInput();
            return true;
        }
        if(!ready)return true;
        if(Input.GetKeyDown(KeyCode.Escape)){
            if(panelOpen)Drawer(false);else BackToLibrary();
            return true;
        }
        if(Input.GetKeyDown(KeyCode.M))Mute();
        if(Input.GetKeyDown(KeyCode.H)){
            if(panelOpen)Drawer(false);
            if(controls.enabled)awakeTime=Time.realtimeSinceStartup-4;else Wake();
        }else if((Input.mousePosition-priorMouse).sqrMagnitude>0||Input.anyKeyDown||Input.GetMouseButton(0)||Input.mouseScrollDelta.y!=0||panelOpen||!playing)
            Wake();
        priorMouse=Input.mousePosition;
        if(controls.enabled){
            float alpha=1-Mathf.Clamp01((Time.realtimeSinceStartup-awakeTime-3)/.24f);
            opacity.alpha=alpha;
            if(alpha<=0){
                SetDisplay(false);
                Log($"UI_HUD visible=0 canvas={controls.enabled} engine={Time.frameCount} frame={show.frame} time={playhead:F3}");
            }else UpdateHud();
        }
        return false;
    }
}
#endif