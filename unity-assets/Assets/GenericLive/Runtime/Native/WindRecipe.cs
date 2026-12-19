#if !UNITY_EDITOR
using System;
using Unity.Mathematics;

// Unit-independent, directional, global, single-input spans only.
// The caller owns the render-pass/animation handoff and advances the job clock once per stream.
[Serializable]
public sealed class WindRecipe
{
    [Serializable] public sealed class Rotation
    {
        public float[] parent,x,y,z;
        public int order;
        public double start,end,length,rate,clipIn;
        public bool loop;
        static bool Finite(double x) => !double.IsNaN(x) && !double.IsInfinity(x);
        static bool Curve(float[] a)
        {
            if(a==null || a.Length<5 || a.Length%5!=0 || a[0]!=0)return false;
            for(int i=0;i<a.Length;i++)
                if(!Finite(a[i]) || (i>=5 && i%5==0 && a[i]<=a[i-5]))return false;
            return true;
        }
        public bool Supports(double from,double to)
        {
            if(parent==null || parent.Length!=4 || (uint)order>5u ||
               !Finite(start) || !Finite(end) || !Finite(length) || !Finite(rate) || !Finite(clipIn) ||
               length<=0 || rate<=0 || clipIn<0 || Tick(from)<Tick(start) || Tick(to)>Tick(end))return false;
            double n=0;
            foreach(float v in parent)n+=v*v;
            return Math.Abs(n-1)<0.0001 && Curve(x) && Curve(y) && Curve(z);
        }
        static float Value(float[] a,float t)
        {
            int lo=0,hi=a.Length/5;
            while(lo+1<hi)
            {
                int m=(lo+hi)/2;
                if(a[5*m]<=t)lo=m;else hi=m;
            }
            int j=5*lo;
            float dt=Math.Max(0f,t-a[j]);
            return ((a[j+1]*dt+a[j+2])*dt+a[j+3])*dt+a[j+4];
        }
        public float[] Direction(double t)
        {
            double local=Math.Max(0,t-start)*rate+clipIn;
            float u=(float)(loop ? local%length : Math.Min(local,length));
            var euler=new float3(Value(x,u),Value(y,u),Value(z,u));
            var q=quaternion.Euler(math.radians(euler),(math.RotationOrder)order);
            var basis=new quaternion(parent[0],parent[1],parent[2],parent[3]);
            var v=math.rotate(math.normalize(math.mul(basis,q)),new float3(1,0,0));
            return new[]{v.x,v.y,v.z};
        }
    }
    [Serializable] public class Layer
    {
        public string id,asset;
        public double start,end;
        public float weight,priority;
        public float[] direction;
        public bool animated;
        public Rotation rotation;
        public bool ValidBase() => animated ? rotation!=null && rotation.Supports(start,end)
                                            : direction!=null && direction.Length==3;
        public float constantPower,wavePower,waveFrequency,windWaveAmplitude,windWaveFrequency,windWavePhase;
        public float windRangeMax,windRangeMin,windRangeFrequency,windRangePhase,randomPower,randomFrequency;
        public float[] At(double time) => animated ? rotation.Direction(time) : direction;
    }
    [Serializable] public sealed class Clip : Layer
    {
        public bool mixed;
        public Layer outgoing,incoming;
        public bool ValidDirection() => !mixed ? ValidBase() :
            outgoing!=null && outgoing.ValidBase() && outgoing.start<start && outgoing.end==end &&
            outgoing.id==id && outgoing.asset==asset && outgoing.weight==1 && outgoing.priority==priority &&
            incoming!=null && incoming.ValidBase() && incoming.start==start && incoming.end>end &&
            incoming.priority+1>priority && incoming.id!=id && incoming.weight==1 && incoming.windRangeMin<=incoming.windRangeMax;
        public Clip Snapshot(double time)
        {
            if(!animated && !mixed)return this;
            var copy=(Clip)MemberwiseClone();
            copy.direction=mixed ? outgoing.At(time) : At(time);
            if(!mixed)return copy;
            // CampusVolumeTimelineMixer gives the earlier clip full weight.
            // The higher-priority entering Volume overrides each scalar separately.
            double u=Math.Max(0.0,Math.Min(1.0,(time-start)/(end-start)));
            float weight=(float)(u*u*(3.0-2.0*u));
            float Mix(float a,float b)=>a+(b-a)*weight;
            float[] a=copy.direction,b=incoming.At(time);
            copy.direction=new[]{Mix(a[0],b[0]),Mix(a[1],b[1]),Mix(a[2],b[2])};
            copy.constantPower=Mix(outgoing.constantPower,incoming.constantPower);
            copy.wavePower=Mix(outgoing.wavePower,incoming.wavePower);
            copy.waveFrequency=Mix(outgoing.waveFrequency,incoming.waveFrequency);
            copy.windWaveAmplitude=Mix(outgoing.windWaveAmplitude,incoming.windWaveAmplitude);
            copy.windWaveFrequency=Mix(outgoing.windWaveFrequency,incoming.windWaveFrequency);
            copy.windWavePhase=Mix(outgoing.windWavePhase,incoming.windWavePhase);
            copy.windRangeMax=Mix(outgoing.windRangeMax,incoming.windRangeMax);
            copy.windRangeMin=Mix(outgoing.windRangeMin,incoming.windRangeMin);
            copy.windRangeFrequency=Mix(outgoing.windRangeFrequency,incoming.windRangeFrequency);
            copy.windRangePhase=Mix(outgoing.windRangePhase,incoming.windRangePhase);
            copy.randomPower=Mix(outgoing.randomPower,incoming.randomPower);
            copy.randomFrequency=Mix(outgoing.randomFrequency,incoming.randomFrequency);
            return copy;
        }
    }

    public Clip[] clips;
    static long Tick(double seconds) => (long)(seconds/1e-12+0.5);
    public Clip Sample(double directorSeconds)
    {
        Clip selected=null;
        foreach(var c in clips)
        {
            if(Tick(directorSeconds)<Tick(c.start) || Tick(directorSeconds)>=Tick(c.end))continue;
            if(c.weight!=1 || selected!=null)throw new InvalidOperationException("Requires Volume stack blending");
            selected=c;
        }
        return selected;
    }
    // A snapshot is immutable during one solver step. All joints see the
    // same phase and bounds. Only the spatial noise depends on joint position.
    internal readonly struct WindStep
    {
        readonly float3 direction;
        readonly float basis,lo,hi,range,jobTime;
        readonly Clip c;
        internal WindStep(Clip clip,float time){
            c=clip;jobTime=time;
            direction=new float3(c.direction[0],c.direction[1],c.direction[2]);
            float wave=(float)Math.Sin((jobTime*c.windWaveFrequency+c.windWavePhase)*(2f*math.PI));
            basis=c.constantPower+wave*(c.windWaveAmplitude*0.01f);
            lo=.01f*c.windRangeMin;hi=.01f*c.windRangeMax;
            range=(float)Math.Sin((jobTime*c.windRangeFrequency+c.windRangePhase)*(2f*math.PI));
        }
        internal float3 Power(float3 position){
            float w=basis;
            if(c.wavePower!=0f)
                w+=(noise.cnoise(position*c.waveFrequency*jobTime)*.5f+.5f)*.01f*c.wavePower;
            w=math.min(hi,lo+math.max(0f,w-lo)*(1f+range));
            if(c.randomPower!=0f)
                w+=noise.cnoise(position*c.randomFrequency*jobTime)*.01f*c.randomPower;
            return direction*w;
        }
    }
    public static float3 Power(Clip c,float3 jointWorldPosition,float jobTime)
    {
        return c==null ? default : new WindStep(c,jobTime).Power(jointWorldPosition);
    }
    public static float3 Force(Clip c,float3 jointWorldPosition,float jobTime,bool useWindGlobalForce,float childWind,quaternion rootWorldRotation)
    {
        if(!useWindGlobalForce)return new float3(0f);
        return math.rotate(math.inverse(rootWorldRotation),Power(c,jointWorldPosition,jobTime)*childWind);
    }
}
#endif
