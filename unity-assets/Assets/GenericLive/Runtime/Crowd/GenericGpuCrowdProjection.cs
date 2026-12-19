// Projected pen colors for authored tracks. Same mixed-clip normalization as live-scenery.mjs.
using System;
using System.IO;
using UnityEngine;

public sealed partial class GenericGpuCrowd
{
#pragma warning disable 0649
    [Serializable] sealed class WeightKnot
    {
        public double time, value, inSlope, outSlope;
    }
    [Serializable] sealed class ImageKey
    {
        public double start, end, mixIn, mixOut;
        public float[] value;
        public WeightKnot[] curveIn, curveOut;
    }
    [Serializable] sealed class ImageLayers { public ImageKey[] img, col,scale,spd,offset; }
    [Serializable] sealed class Atlas
    {
        public string file,name;
        public int width,height,format,mips,space,filter,u,v,aniso,bytes;
    }
    [Serializable] sealed class SwitchKey { public float time;public int index; }
    [Serializable] sealed class ClockKey { public float time;public float[] coeff; }
    [Serializable] sealed class RectSlot { public string id;public float[] uv;public bool empty; }
    [Serializable] sealed class ProjectionImage
    {
        public float[] rect, bounds, emission;
        public string[] sprites;
        public ImageLayers channels;
        public string mode,shader;
        public float[] defaults;
        public float time;
        public SwitchKey[] first,second;
        public ClockKey[] clock;
        public RectSlot[] slices;
        public Atlas atlas;
    }
#pragma warning restore 0649
    ProjectionImage penImage;
    Texture2D imageOne, imageTwo;

    Texture2D LoadPenImage(string file)
    {
        Check(Path.GetExtension(file)==".png" && Path.GetFileNameWithoutExtension(file).Length==64,"projection PNG");
        if(maps.TryGetValue(file,out var cached))return cached;
        var raw=Read(file);
        var tex=new Texture2D(2,2,TextureFormat.RGBA32,false,false);
        maps.Add(file,tex);
        Check(tex.LoadImage(raw,true),"projection decode");
        tex.name=file;
        tex.filterMode=FilterMode.Bilinear;
        tex.wrapMode=TextureWrapMode.Clamp;
        return tex;
    }

    static bool AtlasMode(ProjectionImage p)=>p.mode=="monitor-atlas/1";
    static bool Finite(double x)=>!double.IsNaN(x) && !double.IsInfinity(x);
    static void ValidateSeries(ImageKey[] keys,int width)
    {
        Check(keys!=null && keys.Length!=0,"missing monitor channel");
        foreach(var k in keys)
        {
            Check(k.value?.Length==width && Finite(k.start) && Finite(k.end) && k.start<k.end &&
                Finite(k.mixIn) && Finite(k.mixOut) && k.mixIn>=0 && k.mixOut>=0,"monitor channel range");
            foreach(var x in k.value)Check(Finite(x),"monitor value");
            foreach(var curve in new[]{k.curveIn,k.curveOut})
            {
                double prior=-1;
                if(curve==null)continue;
                foreach(var key in curve)
                {
                    Check(key.time>=0 && key.time<=1 && key.time>prior && Finite(key.value) &&
                          Finite(key.inSlope) && Finite(key.outSlope),"monitor mix curve");
                    prior=key.time;
                }
            }
        }
    }
    static void ValidateProgram(ProjectionImage p)
    {
        Check(AtlasMode(p) && p.shader=="UI/UISpriteBlendEmission" && p.defaults?.Length==10 &&
              p.slices!=null && p.slices.Length>0 && Finite(p.time) && p.atlas!=null,"monitor program");
        foreach(var x in p.defaults)Check(Finite(x),"monitor defaults");
        var used=new bool[p.slices.Length];
        foreach(var sequence in new[]{p.first,p.second})
        {
            Check(sequence!=null && sequence.Length>0 && sequence[0].time==0,"missing PPtr start");
            float prior=-1;
            foreach(var k in sequence)
            {
                Check(Finite(k.time) && k.time>prior && k.index>=0 && k.index<used.Length && !used[k.index],"discrete PPtr");
                prior=k.time;used[k.index]=true;
            }
        }
        bool hasSprite=false;
        for(int i=0;i<used.Length;++i)
        {
            var item=p.slices[i];
            Check(used[i] && !string.IsNullOrEmpty(item.id) && item.empty==(item.id=="0") && item.uv?.Length==4,"atlas slot");
            if(item.empty)continue;
            hasSprite=true;
            for(int a=0;a<2;++a)Check(item.uv[a]>=0 && item.uv[a+2]>0 && item.uv[a]+item.uv[a+2]<=1,"atlas rect");
        }
        Check(hasSprite,"empty monitor");
        float last=-1;
        if(p.clock!=null)foreach(var key in p.clock)
        {
            Check(Finite(key.time) && key.time>last && key.coeff?.Length==4,"clock curve");
            foreach(var c in key.coeff)Check(Finite(c),"clock coefficient");
            last=key.time;
        }
        ValidateSeries(p.channels.img,1);ValidateSeries(p.channels.col,3);
        ValidateSeries(p.channels.scale,2);ValidateSeries(p.channels.spd,2);ValidateSeries(p.channels.offset,2);
    }
    Texture2D LoadAtlas(Atlas a)
    {
        Check(Path.GetExtension(a.file)==".bin" && Path.GetFileNameWithoutExtension(a.file).Length==64 &&
            a.format==(int)TextureFormat.BC7 && a.width>0 && a.height>0 && a.mips>0 && a.mips<=16 &&
            SystemInfo.SupportsTextureFormat(TextureFormat.BC7) && a.space==1,"native BC7 atlas");
        long bytes=0;
        for(int n=0;n<a.mips;++n)
            bytes+=16L*Math.Max(1,((a.width>>n)+3)/4)*Math.Max(1,((a.height>>n)+3)/4);
        var raw=Read(a.file);
        Check(raw.Length==a.bytes && a.bytes==bytes && !maps.ContainsKey(a.file),"atlas stream size or name collision");
        var tex=new Texture2D(a.width,a.height,TextureFormat.BC7,a.mips,false){name=a.name,
            filterMode=(FilterMode)a.filter,wrapModeU=(TextureWrapMode)a.u,wrapModeV=(TextureWrapMode)a.v,anisoLevel=a.aniso};
        maps.Add(a.file,tex);
        tex.LoadRawTextureData(raw);
        tex.Apply(false,true);
        return tex;
    }
    void InitProjection(TrackData track)
    {
        bool active=false;
        foreach(var key in track.colors)
        {
            if(!key.projection)continue;
            Check(key.uv?.Length==4,"projection UV");
            active=true;
        }
        if(!active)return;
        var p=track.projectionImage;
        Check(p?.rect?.Length==4 && p.bounds?.Length==4 && p.emission?.Length==3 &&
              p.channels?.img!=null && p.channels.col!=null &&
              p.rect[2]>0 && p.rect[3]>0 && p.bounds[2]>0 && p.bounds[3]>0,"projection image");
        if(AtlasMode(p))
        {
            ValidateProgram(p);
            imageOne=imageTwo=LoadAtlas(p.atlas);
            penImage=p;
            return;
        }
        Check(string.IsNullOrEmpty(p.mode) && p.sprites?.Length==2,"unknown monitor program");
        foreach(var k in p.channels.img)Check(k.value?.Length==1 && k.end>k.start,"blend clip");
        foreach(var k in p.channels.col)Check(k.value?.Length==3 && k.end>k.start,"color clip");
        imageOne=LoadPenImage(p.sprites[0]);
        imageTwo=LoadPenImage(p.sprites[1]);
        penImage=p;
    }

    // Clip mix curves are in normalized forward time, including mix-out curves.
    static double ClipWeight(WeightKnot[] keys,double elapsed,double duration,bool outgoing)
    {
        if(duration<=0 || elapsed>=duration)return 1;
        if(keys==null || keys.Length==0)return Ease(elapsed,duration);
        double x=outgoing?1-elapsed/duration:elapsed/duration;
        if(x<=keys[0].time)return keys[0].value;
        for(int i=1;i<keys.Length;i++){
            var a=keys[i-1];var b=keys[i];
            if(x>b.time)continue;
            double span=b.time-a.time;
            if(span<=0)throw new InvalidDataException("non-increasing projection mix keys");
            double u=(x-a.time)/span,v=1-u;
            return (1+2*u)*v*v*a.value+u*v*v*span*a.outSlope
                  +(1+2*v)*u*u*b.value-u*u*v*span*b.inSlope;
        }
        return keys[keys.Length-1].value;
    }
    static Vector3 EvaluateImageLayer(ImageKey[] keys,double time)
    {
        double total=0,x=0,y=0,z=0;
        foreach(var k in keys)
        {
            if(time<k.start || time>=k.end)continue;
            double w=ClipWeight(k.curveIn,time-k.start,k.mixIn,false)*ClipWeight(k.curveOut,k.end-time,k.mixOut,true);
            total+=w;
            x+=w*k.value[0];
            if(k.value.Length==3){y+=w*k.value[1];z+=w*k.value[2];}
        }
        double divisor=Math.Max(1,total);
        return new Vector3((float)(x/divisor),(float)(y/divisor),(float)(z/divisor));
    }
    // Recorded object channels are step curves in float time. A backward seek
    // must work without carrying over the last sprite selected by another frame.
    static int SelectSlot(SwitchKey[] keys,float t)
    {
        int lo=0,hi=keys.Length;
        while(lo+1<hi){int mid=(lo+hi)/2;if(keys[mid].time<=t)lo=mid;else hi=mid;}
        return keys[lo].index;
    }
    static float Clock(ProjectionImage p,float t)
    {
        ClockKey pick=null;
        if(p.clock!=null)foreach(var k in p.clock){if(t<k.time)break;pick=k;}
        if(pick==null)return p.time;
        float dt=t-pick.time;var c=pick.coeff;
        return ((c[0]*dt+c[1])*dt+c[2])*dt+c[3];
    }
    static double Unit(double x)=>Math.Max(0,Math.Min(1,x));
    static float Layer(ImageKey[] keys,double time,int component,float fallback)
    {
        double total=0,sum=0;
        foreach(var k in keys)
        {
            if(time<k.start || time>=k.end)continue;
            double weight=Unit(ClipWeight(k.curveIn,time-k.start,k.mixIn,false))*
                          Unit(ClipWeight(k.curveOut,k.end-time,k.mixOut,true));
            total+=weight;sum+=weight*k.value[component];
        }
        return (float)((sum+Math.Max(0,1-total)*fallback)/Math.Max(1,total));
    }
    struct MonitorState
    {
        public int a,b;
        public float clock;
        public Vector4 pan,tint;
    }
    static MonitorState EvaluateMonitor(ProjectionImage p,double time)
    {
        var ch=p.channels;var defaults=p.defaults;
        float t=(float)time,clock=Clock(p,t);
        var pan=new Vector4(Layer(ch.scale,time,0,defaults[4]),Layer(ch.scale,time,1,defaults[5]),
            Layer(ch.spd,time,0,defaults[6])*clock+Layer(ch.offset,time,0,defaults[8]),
            Layer(ch.spd,time,1,defaults[7])*clock+Layer(ch.offset,time,1,defaults[9]));
        var tint=new Vector4(Layer(ch.col,time,0,defaults[0]),Layer(ch.col,time,1,defaults[1]),
            Layer(ch.col,time,2,defaults[2]),(float)Unit(Layer(ch.img,time,0,defaults[3])));
        int a=SelectSlot(p.first,t),b=SelectSlot(p.second,t);
        if(tint.x!=0 || tint.y!=0 || tint.z!=0)
            Check((!p.slices[a].empty || tint.w==0) && (!p.slices[b].empty || tint.w==1),"null contributing sprite");
        return new MonitorState{a=a,b=b,clock=clock,pan=pan,tint=tint};
    }
    void ApplyProjection(ColorKey key,double time)
    {
        if(penImage==null)return;
        bool active=key!=null && key.projection;
        Vector4 uv=default, mix=default;
        MonitorState image=default;
        bool dynamicImage=AtlasMode(penImage);
        if(active)
        {
            var a=key.uv;
            uv=new Vector4(Mathf.Min(a[0],a[2]),Mathf.Min(a[1],a[3]),Mathf.Max(a[0],a[2]),Mathf.Max(a[1],a[3]));
            if(dynamicImage)
            {
                image=EvaluateMonitor(penImage,time);
                mix=image.tint;
            }
            else
            {
                var col=EvaluateImageLayer(penImage.channels.col,time);
                var gain=penImage.emission;
                mix=new Vector4(col.x*gain[0],col.y*gain[1],col.z*gain[2],EvaluateImageLayer(penImage.channels.img,time).x);
            }
        }
        foreach(var b in batches)
        {
            b.material.SetFloat("_PenProjection",active?1f:0f);
            if(!active)continue;
            b.material.SetVector("_PenProjectionUV",uv);
            b.material.SetVector("_PenImageMix",mix);
            if(dynamicImage)
            {
                b.material.SetVector("_PenPan",image.pan);
                b.material.SetVector("_PenRectA",Vec(penImage.slices[image.a].uv,0));
                b.material.SetVector("_PenRectB",Vec(penImage.slices[image.b].uv,0));
            }
        }
    }
    void BindProjection(Material mat)
    {
        if(penImage==null)return;
        Check(!AtlasMode(penImage) || mat.HasProperty("_PenDynamic"),"dynamic atlas shader missing");
        mat.SetFloat("_PenDynamic",AtlasMode(penImage)?1:0);
        var power=penImage.emission;
        mat.SetVector("_PenEmission",new Vector4(power[0],power[1],power[2],0));
        mat.SetTexture("_PenImageOne",imageOne);
        mat.SetTexture("_PenImageTwo",imageTwo);
        mat.SetVector("_PenBounds",Vec(penImage.bounds,0));
        mat.SetVector("_PenImageRect",Vec(penImage.rect,0));
    }
}
