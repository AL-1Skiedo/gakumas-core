using System;
using System.Collections.Generic;
using UnityEngine;

public sealed partial class GenericGpuCrowd
{
#pragma warning disable 0649
    [Serializable] sealed class Motion
    {
        public string name;
        public int frames;
        public int[] samples;
        public double duration;
        [NonSerialized] public float[] values;
    }
    [Serializable] sealed class Cue
    {
        public double start,end,speed,clipIn,skip,mixIn,mixOut;
        public double[] offsets;
        public string motion;
        public bool hidePenlight;
    }
    [Serializable] sealed class ColorKey { public double start,end;public float[] colors; public bool projection; public float[] uv; }
    [Serializable] sealed class Hole { public double start,end;public float[] sphere; }
    [Serializable] sealed class TrackData
    {
        public int[] flags,assignments,look;
        public float[] target;
        public float lookFps,sampleRate,randomLookAtWeight;
        public string seatDirections;
        public int lookFrames;
        public Motion[] motions;
        public Cue[] main,overrides;
        public ColorKey[] colors;
        public ProjectionImage projectionImage;
        public Hole[] holes;
    }
#pragma warning restore 0649
    Instance[] highSeats;
    float[] look;
    void InitTracks(List<Instance>[] lists)
    {
        var t=spec.timeline;
        InitProjection(t);
        View(data,t.assignments,4,SeatCount);View(data,t.flags,4,SeatCount);
        View(data,spec.seats,4,5*SeatCount);
        highSeats=new Instance[SeatCount];
        float[] directions=null;
        Check(!float.IsNaN(t.randomLookAtWeight) && !float.IsInfinity(t.randomLookAtWeight),"seat direction weight");
        if(t.randomLookAtWeight!=0)
        {
            Check(!string.IsNullOrEmpty(t.seatDirections),"missing seat directions");
            var raw=Read(t.seatDirections);
            Check(raw.Length==8*SeatCount,"seat direction size");
            directions=Floats(raw,new int[]{0,2*SeatCount},2*SeatCount);
            foreach(var v in directions)Check(!float.IsNaN(v) && !float.IsInfinity(v),"seat direction");
        }
        for(int i=0;i<SeatCount;++i)
        {
            int off=spec.seats[0]+20*i;
            var pos=Row(data,off);
            pos.w=Mathf.Floor(pos.w*1000)*0.001f;
            int flags=BitConverter.ToInt32(data,t.flags[0]+i*4),model=(flags>>20)&7;
            int assignment=BitConverter.ToInt32(data,t.assignments[0]+i*4);
            Check(model<spec.body.Length && assignment>=0 && assignment<48,"embedded props");
            float intensity=Mathf.Floor(Mathf.Clamp01(BitConverter.ToSingle(data,off+16)/4)*1023)*4/1023;
            var instance=new Instance {pos=pos,data=new Vector4(model,intensity,assignment,(flags>>16)&7),grip=new Vector4(0,0,0,i)};
            // Mode 3 carries its penlight assignment in data.z. grip.w remains the stable index.
            if(directions!=null)instance.grip=new Vector4(directions[i*2],directions[i*2+1],
                ((uint)flags>>30)*t.randomLookAtWeight,i);
            highSeats[i]=instance;lists[model].Add(instance);
        }
        if(t.lookFrames>0)look=Floats(data,t.look,t.lookFrames*3);
        foreach(var m in t.motions)
        {
            int n=m.frames*4*Bones*12;
            View(data,m.samples,2,n);
            m.values=new float[n];
            for(int j=0;j<n;++j)m.values[j]=Mathf.HalfToFloat(BitConverter.ToUInt16(data,m.samples[0]+j*2));
            motions.Add(m.name,m);
        }
    }
    static double Ease(double u,double d)
    {
        if(d<=0 || u>=d)return 1;
        u/=d;return u*u*(3-2*u);
    }
    static double Weight(Cue c,double time) => time<c.start || time>=c.end ? 0 : Ease(time-c.start,c.mixIn)*Ease(c.end-time,c.mixOut);
    static double Sum(Cue[] cues,double time,out Cue last)
    {
        last=null;double sum=0;
        if(cues!=null)foreach(var c in cues)
        {
            double w=Weight(c,time);
            if(w>0){sum+=w;last=c;}
        }
        return sum;
    }
    void Mix(Cue c,int group,int slot,double time,double share)
    {
        var m=motions[c.motion];
        double local=(time-c.start)*c.speed+c.clipIn+(c.offsets?.Length>slot?c.offsets[slot]:c.skip);
        double phase=m.duration>0?((local%m.duration)+m.duration)%m.duration:0;
        double sample=Math.Min(phase*spec.timeline.sampleRate,m.frames-1);
        int i=(int)sample,stride=Bones*12;
        int a=(i*4+group%4)*stride,b=(Math.Min(i+1,m.frames-1)*4+group%4)*stride;
        double f=sample-i;
        for(int j=0;j<stride;j++)
        {
            float x=m.values[a+j],y=m.values[b+j];
            rows[(group*stride+j)/4][j%4]+=(float)((x+(y-x)*f)*share);
        }
    }
    void ApplyTracks(double time)
    {
        var t=spec.timeline;
        double sum=Sum(t.main,time,out var main);
        double second=Sum(t.overrides,time,out var over);
        if(main==null)
        {
            main=t.main[0];
            foreach(var c in t.main)if(c.start<=time)main=c;
        }
        if(Animated || Frame<0)
        {
            Array.Clear(rows,0,rows.Length);
            for(int i=0;i<8;i++)
            {
                bool ov=i>=4 && second>0;
                if(!ov && sum==0)
                {
                    Mix(main,i,i,Math.Min(Math.Max(time,main.start),main.end),1);
                    continue;
                }
                foreach(var c in ov?t.overrides:t.main)
                {
                    double w=Weight(c,time);
                    if(w>0)Mix(c,i,ov?i-4:i,time,w/(ov?second:sum));
                }
            }
            boneBuffer.SetData(rows);
        }
        aim=new Vector4(t.target[0],t.target[2],0,0);
        if(look!=null)
        {
            double at=Math.Min(time*t.lookFps,t.lookFrames-1);
            int a=(int)at,b=Math.Min(a+1,t.lookFrames-1);
            aim.x=Mathf.Lerp(look[a*3],look[b*3],(float)(at-a));
            aim.y=Mathf.Lerp(look[a*3+2],look[b*3+2],(float)(at-a));
        }
        ColorKey activeColor=null;
        if(!(over??main).hidePenlight)
        foreach(var key in t.colors)
        {
            if(time<key.start || time>=key.end)continue;
            activeColor=key;
            if(key.projection && penImage!=null && AtlasMode(penImage) &&
                (key.colors==null || key.colors.Length==0))
            {
                // The image itself supplies RGB. Preserve the source's empty palette.
                aim.z=0;
                continue;
            }
            Check(key.colors!=null && key.colors.Length>0 && key.colors.Length%3==0,"RGB penlight palette");
            // Mode 3 indexes ((seat+offset)&7) % authoredCount. Retain the full
            // modulus, but upload only addresses reachable by the three-bit selector.
            aim.z=key.colors.Length/3;
            for(int i=0;i<Math.Min(colors.Length,key.colors.Length/3);++i)colors[i]=new Vector4(key.colors[3*i],key.colors[3*i+1],key.colors[3*i+2],1);
        }
        ApplyProjection(activeColor,time);
        bool changed=Frame<0;int props=0;
        for(int i=0;i<SeatCount;i++)
        {
            var seat=highSeats[i];
            bool on=true;
            foreach(var hole in t.holes)
            {
                if(time<hole.start || time>=hole.end)continue;
                var s=hole.sphere;
                float x=seat.pos.x-s[0],y=seat.pos.y-s[1],z=seat.pos.z-s[2];
                if(x*x+y*y+z*z<s[3]*s[3]){on=false;break;}
            }
            if(bodyGate[i]!=on){bodyGate[i]=on;changed=true;}
            int code=(int)seat.data.z;
            if(on && (aim.z>0 || activeColor?.projection==true))props+=((code>>4)+1)*(((code&3)!=0?1:0)+((code&12)!=0?1:0));
        }
        if(changed)Filter();
        Props=props;
    }
}
