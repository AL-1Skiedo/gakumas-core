#if !UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

public sealed partial class StudioPlayer {
#pragma warning disable CS0649
    [Serializable] sealed class ArtInfo {
        public string title,artist,subtitle,category,accentColor;
        public string[] aliases,characters;
    }
    [Serializable] sealed class SongFiles { public string castProgram,directorPath,title,artist; }
    [Serializable] sealed class ActorList { public ActorName[] actors; public CastEntry[] programs; }
    [Serializable] sealed class CastEntry {public string id,stage;}
    [Serializable] sealed class ActorName {public string character;}
    [Serializable] sealed class CueList { public Cue[] shots; }
    [Serializable] sealed class Cue {public float start;}
#pragma warning restore CS0649
    sealed class Entry {
        public string title,artist,search,director,cover;
        public int count,cuts=-1;
        public Color tint;
        public Texture2D jacket,haze;
    }
    sealed class Tile {
        public int id;
        public StudioPanel outline,bg,cover;
        public RectTransform active;
        public bool over;
    }
    readonly List<Tile> tiles=new List<Tile>();
    readonly List<int> results=new List<int>();
    Entry[] entries;
    Canvas lobby;
    CanvasGroup lobbyFade;
    RectTransform wall,detail,libraryPage;
    ScrollRect listScroll;
    InputField search;
    StudioPanel[] filters;
    Text countText;
    StudioPanel backdrop;
    Texture2D record;
    string term="";
    int filter,chosen,columns,uiWidth,uiHeight;
    float W,H,margin,bodyTop,leftWidth,detailWidth;
    bool inLibrary,busy;
    static string First(params string[] strings)=>strings.FirstOrDefault(v=>!string.IsNullOrWhiteSpace(v))??"";
    T Metadata<T>(string path) where T:class {
        try{return File.Exists(path)?JsonUtility.FromJson<T>(File.ReadAllText(path)):null;}
        catch(Exception){Log("OPTIONAL_SKIPPED "+Path.GetFileName(path));return null;}
    }
    SongCard[] Catalog(string dir){
        var valid=new List<SongCard>();
        if(Directory.Exists(dir))foreach(var folder in Directory.GetDirectories(dir).OrderBy(v=>v)){
            if(!File.Exists(Path.Combine(folder,"song.json")))continue;
            try{valid.Add(SongCard.Read(folder));}
            catch(Exception e){Log($"SKIP invalid song.json {Path.GetFileName(folder)} {e.Message}");}
        }
        return valid.ToArray();
    }
    Entry Describe(SongCard s){
        string Local(string path)=>Path.Combine(s.dir,path);
        var a=Metadata<ArtInfo>(Local("meta.json"))??new ArtInfo();
        var cfg=Metadata<SongFiles>(Local("song.json"))??new SongFiles();
        string manifest=Local(First(cfg.castProgram,"cast/actors-only.json"));
        var list=Metadata<ActorList>(manifest);
        var stage=list?.programs?.FirstOrDefault(p=>p.id==s.id)??list?.programs?.FirstOrDefault();
        if(!string.IsNullOrWhiteSpace(stage?.stage))
            list=Metadata<ActorList>(Path.Combine(Path.GetDirectoryName(manifest),stage.stage))??list;
        var people=list?.actors?.Select(v=>v.character).ToArray()??Array.Empty<string>();
        int count=people.Length>0?people.Length:a.characters?.Length??0;
        if(count==0 && a.category=="solo")count=1;
        var e=new Entry{title=First(a.title,cfg.title,s.id),artist=First(a.artist,a.subtitle,cfg.artist,string.Join("、",a.characters??people),s.id),
            count=count,director=Local(First(cfg.directorPath,"tln_live_"+s.id+"-camera.json")),
            cover=new[]{"jacket.png","jacket.jpg","jacket.jpeg"}.Select(Local).FirstOrDefault(File.Exists)};
        if(!ColorUtility.TryParseHtmlString(a.accentColor??"",out e.tint))e.tint=coral;
        e.search=string.Join(" ",s.id,e.title,e.artist,a.subtitle,string.Join(" ",a.aliases??Array.Empty<string>()),
            string.Join(" ",a.characters??Array.Empty<string>()),string.Join(" ",people));
        return e;
    }
    static Texture2D MakeTexture(int n,Func<float,float,Color> fn){
        var t=new Texture2D(n,n,TextureFormat.RGBA32,false){wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
        var px=new Color32[n*n];
        for(int y=0;y<n;y++)for(int x=0;x<n;x++)px[y*n+x]=fn((x+.5f)/n,(y+.5f)/n);
        t.SetPixels32(px);t.Apply(false,false);return t;
    }
    static Texture2D Vinyl(){
        return MakeTexture(512,(x,y)=>{
            x-=.5f;y-=.5f;
            float dist=Mathf.Sqrt(x*x+y*y)*2;
            float ripple=.5f+.5f*Mathf.Cos(dist*294);
            float shine=Mathf.Pow(Mathf.Abs(Mathf.Cos(Mathf.Atan2(y,x)-.98f)),13);
            float l=.066f+.022f*ripple+.17f*shine*(.68f+.32f*ripple);
            if(dist>.983f)l=.18f+shine*.15f;
            if(dist<.955f&&dist>.938f||dist>.49f&&dist<.505f)l*=.43f;
            return new Color(l,l+.005f,l+.032f,Mathf.Clamp01((1-dist)*220));
        });
    }
    void LoadArt(Entry e){
        if(e.jacket)return;
        if(e.cover!=null){
            var image=new Texture2D(2,2,TextureFormat.RGBA32,true){wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Trilinear};
            try{if(ImageConversion.LoadImage(image,File.ReadAllBytes(e.cover)))e.jacket=image;}
            catch(Exception){Log("OPTIONAL_ART_SKIPPED "+e.title);}
            if(!e.jacket)Destroy(image);
        }
        if(!e.jacket){
            e.jacket=MakeTexture(256,(x,y)=>Color.Lerp(C("252340"),e.tint,
                .32f+.15f*Mathf.Sin(10*x+3*y)+.34f*Mathf.Pow(Mathf.Abs(Mathf.Sin(4*x-3*y)),20)));
            e.cover=null;
        }
    }
    static Texture2D Blur(Entry e){
        if(!e.haze)e.haze=MakeTexture(24,(x,y)=>{
            Color c=Color.black;
            for(int j=-3;j<=3;j++)for(int i=-3;i<=3;i++)c+=e.jacket.GetPixelBilinear(x+i*.066f,y+j*.066f);
            c=Color.Lerp(c/49,e.tint,.18f);c.a=1;return c;
        });
        return e.haze;
    }
    void SizeUI(){
        uiWidth=Screen.width;uiHeight=Screen.height;
        float scale=Mathf.Sqrt(uiWidth*uiHeight/(1920f*1080));
        W=uiWidth/scale;H=uiHeight/scale;
        margin=Mathf.Min(W*.041f,98);
    }
    void InitUi(){
        typeface=Font.CreateDynamicFontFromOSFont(new[]{"Microsoft YaHei UI","Microsoft YaHei","Yu Gothic UI","Meiryo UI","Segoe UI"},32);
        if(!typeface)typeface=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if(!EventSystem.current){
            var go=new GameObject("交互",typeof(EventSystem),typeof(StandaloneInputModule));
            go.GetComponent<EventSystem>().sendNavigationEvents=true;
        }
        entries=songs.Select(Describe).ToArray();
        record=Vinyl();lobby=UiLayer("选曲大厅",5);
        lobbyFade=lobby.gameObject.AddComponent<CanvasGroup>();
        SizeUI();InitPlayerLayers();
        Log($"UI_FONT {typeface.name}  tracks={entries.Length}");
    }
    void EnterLobby(){
        ready=loading=busy=false;inLibrary=true;playing=false;failure=null;
        SetDisplay(false);lobby.gameObject.SetActive(true);lobbyFade.alpha=1;
        LayoutLibrary();
        Log("UI_LOBBY songs="+songs.Length);
    }
    void LayoutLibrary(){
        Remove(libraryPage);
        libraryPage=Area(lobby.transform,"曲库",0,0,W,H);
        var p=libraryPage;
        backdrop=Panel(p,0,0,W,H,C("45334C"));
        Panel(p,0,0,W,H,C("111423F8"),0,C("16122699"));
        Panel(p,0,0,W,H,C("0F0F2100"),0,C("0C0D1CDA"),true);
        float nav=H*.125f,cy=nav*.5f;
        Panel(p,margin,nav,W-2*margin,2,A(white,.09f));
        var mark=Area(p,"声纹",margin,cy-33,64,66);
        mark.localRotation=Quaternion.Euler(0,0,-11);
        for(int i=0;i<4;i++){
            float h=i==0?28:i==1?56:i==2?44:23;
            Panel(mark,3+16*i,33-h/2,11,h,i<2?coral:C("FF8398"),6);
        }
        Words(p,"演出剧场",margin+87,cy-37,234,69,43,white,true);
        float right=W-margin, sw=Mathf.Clamp(W*.224f,358,492);
        float sx=right-sw-235;
        var searchBg=Panel(p,sx,cy-34,sw,68,A(white,.095f),34);
        searchBg.raycastTarget=true;Magnifier(searchBg.transform,36,32,muted);
        search=searchBg.gameObject.AddComponent<InputField>();
        search.targetGraphic=searchBg;search.transition=Selectable.Transition.None;
        var input=Words(searchBg.transform,"",69,6,sw-121,54,26,white);
        input.alignment=TextAnchor.MiddleLeft;
        search.textComponent=input;search.characterLimit=64;search.customCaretColor=true;search.caretColor=white;
        search.placeholder=Words(searchBg.transform,"搜索曲名或角色",69,6,sw-121,54,25,muted);
        search.text=term;
        var clearBtn=Key(searchBg.transform,"×",sw-54,9,46,48,31,clear,()=>{search.text="";},muted);
        clearBtn.gameObject.SetActive(term.Length>0);
        search.onValueChanged.AddListener(v=>{term=v;clearBtn.gameObject.SetActive(v.Length>0);BuildWall();});
        Key(p,Screen.fullScreen?"窗口":"全屏",right-213,cy-31,100,62,25,A(white,.09f),ToggleScreen,white,31);
        Key(p,"退出",right-102,cy-31,102,62,25,A(white,.09f),Finish,white,31);
        float gap=W*.039f;
        leftWidth=(W-2*margin-gap)*.574f; detailWidth=W-2*margin-gap-leftWidth;
        float headingY=nav+H*.05f;
        Words(p,"选择曲目",margin,headingY,245,72,48,white,true);
        countText=Words(p,"",margin+228,headingY+9,138,60,27,muted);
        float bw=Mathf.Min(122,leftWidth*.157f);
        filters=new StudioPanel[3];
        for(int j=0;j<3;j++){
            int k=j;
            filters[j]=Key(p,new[]{"全部","单人","多人"}[j],margin+leftWidth-(3-j)*(bw+10)+10,
                headingY+6,bw,60,27,clear,()=>{filter=k;BuildWall();},white,30);
        }
        bodyTop=headingY+H*.119f;
        wall=Scroller(p,margin,bodyTop,leftWidth,H-bodyTop-115,out listScroll);
        float fx=margin;
        foreach(var v in new[]{"方向键","回车","双击"}){
            float kw=v=="方向键"?94:72;
            var key=Panel(p,fx,H-81,kw,42,A(white,.09f),10);
            Center(key.transform,v,0,-1,kw,42,21,muted,true);
            Words(p,v=="方向键"?"选曲":"播放",fx+kw+12,H-80,90,40,22,dim);
            fx+=kw+103;
        }
        BuildWall();
    }
    void BuildWall(){
        foreach(var old in tiles)Remove(old.outline.transform);
        if(emptyHint)Remove(emptyHint);
        tiles.Clear();results.Clear();
        for(int j=0;j<3;j++){
            LabelColor(filters[j],j==filter?C("FF785B"):A(white,.065f));
            filters[j].GetComponentInChildren<Text>().color=j==filter?white:muted;
        }
        for(int i=0;i<entries.Length;i++){
            var e=entries[i];
            if(filter==1&&e.count!=1||filter==2&&e.count<=1)continue;
            if(e.search.IndexOf(term.Trim(),StringComparison.OrdinalIgnoreCase)>=0)results.Add(i);
        }
        countText.text=results.Count+" 首";
        if(!results.Contains(chosen))chosen=results.Count>0?results[0]:-1;
        columns=leftWidth>=850?2:1;
        float gutter=24,wh=(leftWidth-(columns-1)*gutter)/columns;
        float space=H-bodyTop-115;
        float ht=Mathf.Min((space-gutter)/2,Mathf.Min(308,wh*.57f));
        ht=Mathf.Max(178,ht);
        wall.sizeDelta=new Vector2(leftWidth,Mathf.Max(space,Mathf.CeilToInt(results.Count/(float)columns)*(ht+gutter)-gutter));
        wall.anchoredPosition=Vector2.zero;listScroll.StopMovement();
        for(int k=0;k<results.Count;k++){
            int id=results[k];var e=entries[id];
            var tile=new Tile{id=id};
            tile.outline=Panel(wall,k%columns*(wh+gutter),k/columns*(ht+gutter),wh,ht,clear,26);
            var root=tile.outline.transform;
            tile.bg=Panel(root,3,3,wh-6,ht-6,clear,24);
            float side=Mathf.Min(ht-42,wh*.405f),textX=side+44,tw=wh-textX-19;
            tile.cover=Panel(root,21,(ht-side)/2,side,side,e.tint,15);
            if(e.cover==null)Equalizer(root,21+side/2,ht/2,54,A(white,.9f));
            Words(root,e.title,textX,ht*.14f,tw,ht*.34f,33,white,true,TextAnchor.MiddleLeft,true);
            string byline=e.count>1 && e.artist.Length>10 && e.artist.Contains("、")?e.artist.Split('、')[0]+" 等":e.artist;
            Words(root,byline,textX,ht*.465f,tw,ht*.22f,24,muted,false,TextAnchor.MiddleLeft,true);
            Words(root,Clock(songs[id].duration),textX,ht*.74f,97,38,23,muted);
            if(e.count>0){
                var badge=Panel(root,textX+91,ht*.74f,76,38,A(white,.095f),11);
                Center(badge.transform,People(e.count),0,-1,76,38,20,C("DFDDEA"),true);
            }
            tile.active=Area(root,"已选择",wh-54,16,38,38);
            Circle(tile.active,19,19,18,coral);TickMark(tile.active,19,19,21,white);
            Press(tile.outline,n=>{bool repeat=chosen==id;SelectCard(id);if(n>1&&repeat)StartSelected();},
                on=>{tile.over=on;Highlight(tile);});
            tiles.Add(tile);
        }
        if(chosen<0)emptyHint=Words(wall,entries.Length==0?"曲库为空，请在 shows 目录放入曲包":"没有找到匹配的曲目",0,40,leftWidth,82,32,muted).rectTransform;
        SelectCard(chosen);
    }
    RectTransform emptyHint;
    static string People(int n)=>n==1?"单人":n>1?n+" 人":"演出";
    void Highlight(Tile tile){
        bool selected=tile.id==chosen;
        tile.active.gameObject.SetActive(selected);
        tile.outline.Tint(selected?peach:A(white,tile.over?.34f:.11f),selected?C("FF637E"):A(white,.07f));
        tile.bg.Tint(selected?C("463041"):tile.over?C("35354A"):C("222437"),selected?C("372638"):C("1E1F32"));
    }
    void ArtFor(Tile tile){
        var e=entries[tile.id];LoadArt(e);
        if(tile.cover.art!=e.jacket){LabelColor(tile.cover,white);tile.cover.SetArt(e.jacket);}
    }
    void SelectCard(int id){
        chosen=id;foreach(var tile in tiles)Highlight(tile);
        Remove(detail);
        if(id<0){backdrop.SetArt(null);LabelColor(backdrop,C("2C2544"));return;}
        var entry=entries[id];var card=songs[id];
        var picked=tiles.Find(t=>t.id==id);
        ArtFor(picked);
        if(entry.cuts<0)entry.cuts=Metadata<CueList>(entry.director)?.shots?.Length??0;
        backdrop.SetArt(Blur(entry));LabelColor(backdrop,C("C3BCE7"));
        var pos=pickY(picked);float offset=wall.anchoredPosition.y;
        if(pos.x<offset)offset=pos.x;
        else if(pos.y>offset+listScroll.viewport.rect.height)offset=pos.y-listScroll.viewport.rect.height;
        wall.anchoredPosition=new Vector2(0,Mathf.Max(0,offset));
        float width=detailWidth,height=H*.765f,top=H*.176f;
        detail=Area(libraryPage,"曲目详情",W-margin-width,top,width,height);
        Panel(detail,0,0,width,height,A(white,.17f),38,A(white,.065f),true);
        Panel(detail,2,2,width-4,height-4,C("302F45"),37,C("181827"),true);
        var wash=Cover(detail,entry.haze,2,2,width-4,height-4,37);
        wash.Tint(A(white,.34f),clear);
        float side=Mathf.Min(height*.46f,width*.55f),cx=width/2,cy=height*.294f;
        var sleeve=Area(detail,"唱片",cx-side*.658f,cy-side*.5f,side*1.316f,side);
        Cover(sleeve,record,side*.34f,side*.018f,side*.964f,side*.964f,0);
        Circle(sleeve,side*.823f,side*.5f,side*.173f,entry.tint);
        for(int i=4;i>=1;--i)Panel(sleeve,-i*3,9-i*2,side+i*6,side+i*5,A(Color.black,.075f),18+i*3);
        Cover(sleeve,entry.jacket,0,0,side,side,16);
        if(entry.cover==null)Equalizer(sleeve,side/2,side/2,101,white);
        Center(detail,entry.title,24,height*.562f,width-48,height*.09f,49,white,true,true);
        Center(detail,entry.artist,20,height*.658f,width-40,height*.061f,29,C("E2DFEA"),false,true);
        string spec=People(entry.count)+"   ·   "+Clock(card.duration);
        if(entry.cuts>0)spec+="   ·   "+entry.cuts+" 个镜头";
        spec+="   ·   "+card.fps.ToString("0")+" 帧/秒";
        Center(detail,spec,15,height*.731f,width-30,45,23,muted,false,true);
        float playW=Mathf.Min(width-96,620),playH=Mathf.Min(94,height*.123f),y=height*.825f;
        var button=Panel(detail,cx-playW*.5f,y,playW,playH,C("FF824D"),playH/2,C("FF546F"));
        Press(button,_=>StartSelected());
        Center(button.transform,"开始演出",23,-1,playW,playH,34,white,true);
        PlayMark(button.transform,playW/2-91,playH/2,31,white);
        selectionTime=Time.unscaledTime;
        album=sleeve;
    }
    static Vector2 pickY(Tile t){
        var r=t.outline.rectTransform;
        return new Vector2(-r.anchoredPosition.y-r.sizeDelta.y/2,-r.anchoredPosition.y+r.sizeDelta.y/2);
    }
    float selectionTime;
    RectTransform album;
    void LibraryInput(){
        if(album){
            float f=Mathf.Clamp01((Time.unscaledTime-selectionTime)*5);
            album.localScale=Vector3.one*(1-.04f*(1-f)*(1-f));
        }
        foreach(var tile in tiles){
            if(tile.cover.art)continue;
            var p=pickY(tile);var top=wall.anchoredPosition.y;
            if(p.y>=top && p.x<=top+listScroll.viewport.rect.height){ArtFor(tile);break;}
        }
        if(search.isFocused){
            if(Input.GetKeyDown(KeyCode.Escape))search.DeactivateInputField();
            return;
        }
        int k=results.IndexOf(chosen);if(k<0)return;
        int delta=Input.GetKeyDown(KeyCode.RightArrow)?1:Input.GetKeyDown(KeyCode.LeftArrow)?-1:
            Input.GetKeyDown(KeyCode.DownArrow)?columns:Input.GetKeyDown(KeyCode.UpArrow)?-columns:0;
        if(delta!=0){listScroll.StopMovement();SelectCard(results[Mathf.Clamp(k+delta,0,results.Count-1)]);}
        if(Input.GetKeyDown(KeyCode.Return)||Input.GetKeyDown(KeyCode.KeypadEnter))StartSelected();
    }
    void StartSelected(){
        if(chosen<0||busy||!inLibrary)return;
        StartCoroutine(OpenShow(chosen));
    }
    void FreeArt(){
        if(entries!=null)foreach(var e in entries){if(e.jacket)Destroy(e.jacket);if(e.haze)Destroy(e.haze);}
        if(record)Destroy(record);
        if(typeface&&typeface.dynamic)Destroy(typeface);
    }
}
#endif