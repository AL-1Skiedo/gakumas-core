#if !UNITY_EDITOR
using System;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using System.Collections.Generic;

// Procedural rounded panels and icons share the stock uGUI material.
sealed class StudioPanel : MaskableGraphic
{
    public Color first, last;
    public float radius;
    public bool vertical, disc;
    public Texture art;
    public override Texture mainTexture => art ? art : Texture2D.whiteTexture;
    public void Tint(Color a,Color b){first=a;last=b;SetVerticesDirty();}
    public void SetArt(Texture t){art=t;SetAllDirty();}
    protected override void OnPopulateMesh(VertexHelper vh){
        vh.Clear();
        var r=rectTransform.rect;
        if(r.width<=0||r.height<=0)return;
        float cr=Mathf.Min(Mathf.Min(r.width,r.height)*.5f,radius);
        int steps=disc?36:cr<1?1:10;
        float texRatio=art?(float)art.width/art.height:1;
        float scale=(r.width/r.height)/texRatio;
        void V(float x,float y){
            var uv=new Vector2((x-r.xMin)/r.width,(y-r.yMin)/r.height);
            var c=Color.Lerp(first,last,vertical?1-uv.y:uv.x);
            if(art){if(scale<1)uv.x=.5f+(uv.x-.5f)*scale;else uv.y=.5f+(uv.y-.5f)/scale;}
            vh.AddVert(new Vector3(x,y,0),c*color,uv);
        }
        V(r.center.x,r.center.y);
        for(int j=0;j<4;++j){
            float cx=j==0||j==3?r.xMax-cr:r.xMin+cr;
            float cy=j<2?r.yMax-cr:r.yMin+cr;
            for(int k=0;k<=steps;++k){
                float ang=Mathf.PI*.5f*(j+(float)k/steps);
                V(cx+cr*Mathf.Cos(ang),cy+cr*Mathf.Sin(ang));
            }
        }
        for(int a=1;a<vh.currentVertCount;a++)vh.AddTriangle(0,a==vh.currentVertCount-1?1:a+1,a);
    }
}

sealed class StudioTap : MonoBehaviour, IPointerClickHandler,IPointerEnterHandler,IPointerExitHandler {
    internal Action<int> click;
    internal Action<bool> hover;
    public void OnPointerClick(PointerEventData e){if(e.button==PointerEventData.InputButton.Left)click?.Invoke(e.clickCount);}
    public void OnPointerEnter(PointerEventData e)=>hover?.Invoke(true);
    public void OnPointerExit(PointerEventData e)=>hover?.Invoke(false);
}

sealed class StudioBar : MonoBehaviour,IPointerDownHandler,IDragHandler,IPointerUpHandler {
    internal RectTransform fill,dot;
    internal Action<float,bool> changed;
    internal bool dragging;
    internal void Display(float f){
        f=Mathf.Clamp01(f);
        var p=fill.anchorMax; p.x=f;fill.anchorMax=p;
        dot.anchorMin=dot.anchorMax=new Vector2(f,.5f);
    }
    void Move(PointerEventData e,bool end){
        var r=(RectTransform)transform;
        if(!RectTransformUtility.ScreenPointToLocalPointInRectangle(r,e.position,e.pressEventCamera,out var pt))return;
        float f=Mathf.InverseLerp(r.rect.xMin,r.rect.xMax,pt.x);
        Display(f);changed(f,end);
    }
    public void OnPointerDown(PointerEventData e){if(e.button==PointerEventData.InputButton.Left){dragging=true;Move(e,false);}}
    public void OnDrag(PointerEventData e){if(dragging)Move(e,false);}
    public void OnPointerUp(PointerEventData e){if(dragging){dragging=false;Move(e,true);}}
    void OnDisable(){dragging=false;}
}

public sealed partial class StudioPlayer {
    static readonly Color white=Color.white, clear=Color.clear, muted=C("BABACC"), dim=C("9094AD"), coral=C("FF805E"), peach=C("FFA780");
    static Color C(string hex){ColorUtility.TryParseHtmlString("#"+hex,out var c);return c;}
    static Color A(Color c,float a){c.a=a;return c;}
    static RectTransform Rect(Transform t)=>(RectTransform)t;
    static RectTransform Area(Transform parent,string name,float x,float y,float w,float h){
        var r=(RectTransform)new GameObject(name,typeof(RectTransform)).transform;
        r.SetParent(parent,false);r.anchorMax=r.anchorMin=new Vector2(0,1);
        Place(r,x,y,w,h);return r;
    }
    static void Place(RectTransform r,float x,float y,float w,float h){
        r.sizeDelta=new Vector2(w,h);r.anchoredPosition=new Vector2(x+w/2,-y-h/2);
    }
    static void Stretch(RectTransform r){
        r.anchorMin=Vector2.zero;r.anchorMax=Vector2.one;r.offsetMin=r.offsetMax=Vector2.zero;
    }
    static void Remove(Transform p){
        if(!p)return;
        p.gameObject.SetActive(false);Destroy(p.gameObject);
    }
    static StudioPanel Panel(Transform parent,float x,float y,float w,float h,Color c,float radius=0,Color? end=null,bool vert=false){
        var g=Area(parent,"面板",x,y,w,h).gameObject.AddComponent<StudioPanel>();
        g.radius=radius;g.raycastTarget=false;g.vertical=vert;g.Tint(c,end??c);return g;
    }
    static StudioPanel Cover(Transform p,Texture tex,float x,float y,float w,float h,float radius){
        var a=Panel(p,x,y,w,h,white,radius);a.SetArt(tex);return a;
    }
    static void Press(Graphic g,Action<int> click,Action<bool> hover=null){
        g.raycastTarget=true;
        var t=g.gameObject.AddComponent<StudioTap>();t.click=click;
        t.hover=on=>{if(g)g.canvasRenderer.SetAlpha(on?.81f:1);hover?.Invoke(on);};
    }
    static void LabelColor(StudioPanel g,Color col){g.Tint(col,col);}
    Font typeface;
    Text Words(Transform p,string value,float x,float y,float w,float h,int size,Color c,
        bool bold=false,TextAnchor align=TextAnchor.MiddleLeft,bool fit=false){
        var t=Area(p,"文字",x,y,w,h).gameObject.AddComponent<Text>();
        t.raycastTarget=false;t.font=typeface;t.color=c;t.text=value??"";
        t.supportRichText=false;t.alignment=align;t.fontSize=size;t.fontStyle=bold?FontStyle.Bold:FontStyle.Normal;
        t.horizontalOverflow=fit?HorizontalWrapMode.Wrap:HorizontalWrapMode.Overflow;
        t.verticalOverflow=fit?VerticalWrapMode.Truncate:VerticalWrapMode.Overflow;
        if(fit){t.resizeTextMinSize=Mathf.Min(size,16);t.resizeTextMaxSize=size;t.resizeTextForBestFit=true;}
        return t;
    }
    Text Center(Transform p,string v,float x,float y,float w,float h,int fs,Color c,bool bold=false,bool fit=false)
        =>Words(p,v,x,y,w,h,fs,c,bold,TextAnchor.MiddleCenter,fit);
    StudioPanel Key(Transform p,string title,float x,float y,float w,float h,int fs,Color bg,Action click,Color? fg=null,float radius=16){
        var b=Panel(p,x,y,w,h,bg,radius);
        if(!string.IsNullOrEmpty(title))Center(b.transform,title,0,-1,w,h,fs,fg??white,true);
        b.name=title;Press(b,_=>click());return b;
    }
    static void Line(Transform p,float x,float y,float xx,float yy,float thickness,Color col){
        float dx=xx-x,dy=yy-y,len=Mathf.Sqrt(dx*dx+dy*dy);
        var r=Panel(p,(xx+x-len)/2,(yy+y-thickness)/2,len,thickness,col,thickness/2);
        r.rectTransform.localRotation=Quaternion.Euler(0,0,-Mathf.Atan2(dy,dx)*Mathf.Rad2Deg);
    }
    static StudioPanel Circle(Transform p,float x,float y,float r,Color c){
        var q=Panel(p,x-r,y-r,r*2,r*2,c,r);q.disc=true;return q;
    }
    static void PlayMark(Transform p,float x,float y,float s,Color col){
        for(int i=0;i<14;i++){
            float h=(14-i)*s/14;
            Panel(p,x-s*.36f+i*s*.065f,y-h*.5f,s*.075f,h,col);
        }
    }
    static void TickMark(Transform p,float x,float y,float s,Color col){
        Line(p,x-s*.44f,y,x-s*.12f,y+s*.29f,4,col);
        Line(p,x-s*.12f,y+s*.29f,x+s*.46f,y-s*.33f,4,col);
    }
    static void Equalizer(Transform p,float x,float y,float size,Color col){
        for(int j=0;j<5;j++){
            float h=size*(j==0?.38f:j==1?.76f:j==2?1:j==3?.54f:.29f);
            Panel(p,x+(j-2)*size*.21f-size*.07f,y-h*.5f,size*.14f,h,col,size*.07f);
        }
    }
    static void Magnifier(Transform p,float x,float y,Color col){
        for(int i=0;i<20;i++){
            float a=i*.3141593f,b=a+.3141593f;
            Line(p,x+11*Mathf.Cos(a),y+11*Mathf.Sin(a),x+11*Mathf.Cos(b),y+11*Mathf.Sin(b),3.2f,col);
        }
        Line(p,x+7,y+7,x+18,y+18,3.8f,col);
    }
    static RectTransform Scroller(Transform p,float x,float y,float w,float h,out ScrollRect scroll) {
        var clip=Panel(p,x,y,w,h,clear);
        clip.raycastTarget=true;clip.gameObject.AddComponent<RectMask2D>();
        scroll=clip.gameObject.AddComponent<ScrollRect>();scroll.viewport=clip.rectTransform;
        scroll.horizontal=false;scroll.vertical=true;scroll.movementType=ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity=85;
        var list=Area(clip.transform,"内容",0,0,w,h);list.pivot=new Vector2(0,1);list.anchoredPosition=Vector2.zero;
        scroll.content=list;return list;
    }
    StudioBar Track(Transform p,float x,float y,float w,float h,Action<float,bool> set){
        var root=Panel(p,x,y,w,h,clear);root.raycastTarget=true;
        Panel(root.transform,0,h*.5f-4,w,8,A(white,.28f),4);
        var bar=root.gameObject.AddComponent<StudioBar>();
        bar.fill=Panel(root.transform,0,0,w,8,coral,4,C("FF6282")).rectTransform;
        bar.fill.anchorMin=new Vector2(0,.5f);bar.fill.anchorMax=new Vector2(1,.5f);
        bar.fill.anchoredPosition=Vector2.zero;bar.fill.sizeDelta=new Vector2(0,8);
        bar.dot=Circle(root.transform,0,0,10,white).rectTransform;
        bar.dot.anchoredPosition=Vector2.zero;bar.changed=set;
        bar.Display(0);return bar;
    }
    static Canvas UiLayer(string name,int order,bool input=true){
        var obj=new GameObject(name,typeof(RectTransform),typeof(Canvas));
        var c=obj.GetComponent<Canvas>();c.renderMode=RenderMode.ScreenSpaceOverlay;c.sortingOrder=order;
        if(input){
            var fit=obj.AddComponent<CanvasScaler>();
            fit.uiScaleMode=CanvasScaler.ScaleMode.ScaleWithScreenSize;
            fit.referenceResolution=new Vector2(1920,1080);
            fit.matchWidthOrHeight=.5f;
            obj.AddComponent<GraphicRaycaster>();
        }
        return c;
    }
    static string Clock(double t){
        int sec=Math.Max(0,(int)t);return $"{sec/60:00}:{sec%60:00}";
    }
}
#endif