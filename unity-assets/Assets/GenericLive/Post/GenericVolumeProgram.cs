using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace TrueLive.All001
{
    // pack_volume.py 提供原始参数、覆盖位、混合曲线和实际镜头绑定。这里不按帧索引反查。
    public sealed class GenericVolumeProgram
    {
#pragma warning disable 0649
        [Serializable] sealed class Scalar { public string name; public double initial; public bool known; public int mode; }
        [Serializable] sealed class Entry { public int field; public double value; }
        [Serializable] sealed class Profile { public string cabID; public Entry[] entries; }
        [Serializable] sealed class Key { public double time, value, inSlope, outSlope; }
        [Serializable] sealed class Clip
        {
            public int volume;
            public double start, duration, authored, priority, mixIn, mixOut;
            public Key[] keysIn, keysOut;
        }
        [Serializable] sealed class Track { public string track; public Clip[] clips; }
        [Serializable] public sealed class FocusKey
        {
            public double t,a,b,u,v;
        }
        [Serializable] public sealed class SceneFocus
        {
            public string track,clip;
            public double begin,end,clipIn;
            public bool animated;
            public float[] parentPosition,localBase;
            public FocusKey[] px,py,pz;
            static Vector3 Position(float[] v)
            {
                if(v==null || v.Length!=3)throw new InvalidDataException("Invalid scene focus position");
                return new Vector3(v[0],v[1],v[2]);
            }
            static float SampleAxis(FocusKey[] keys,double t)
            {
                if(keys==null || keys.Length==0)throw new InvalidDataException("Missing scene focus axis");
                int lo=0,hi=keys.Length;
                while(lo+1<hi)
                {
                    int mid=lo+(hi-lo)/2;
                    if(keys[mid].t<=t)lo=mid;
                    else hi=mid;
                }
                var k=keys[lo];
                double dt=Math.Max(0,t-k.t);
                return (float)(((k.a*dt+k.b)*dt+k.u)*dt+k.v);
            }
            public Vector3 WorldPosition(double seconds)
            {
                var local=Position(localBase);
                if(animated)
                {
                    if(!(end>begin) || string.IsNullOrEmpty(clip))throw new InvalidDataException("Invalid scene focus clip");
                    double t=Math.Max(begin,Math.Min(end,seconds+clipIn));
                    local+=new Vector3(SampleAxis(px,t),SampleAxis(py,t),SampleAxis(pz,t));
                }
                return Position(parentPosition)+local;
            }
        }
        [Serializable] public sealed class FocusSource { public string target; public float weight; }
        [Serializable] public sealed class FocusPosition
        {
            public FocusSource[] sources;
            public float[] local,rest,parent,delta;
            public bool[] axes;
            public float weight;
            public Vector3 Resolve(Func<string,Vector3> world)
            {
                if(sources==null || sources.Length==0 || axes==null || axes.Length!=3 || weight<0 || weight>1)
                    throw new InvalidDataException("Invalid focus sources");
                var point=Vector3.zero;
                float sum=0;
                foreach(var s in sources)
                {
                    if(s.weight<0 || s.weight>1)throw new InvalidDataException("Invalid focus source weight");
                    if(s.weight==0)continue;
                    point+=world(s.target)*s.weight;
                    sum+=s.weight;
                }
                // The exporter rejects rotated/scaled and animated parent chains.
                for(int i=0;i<3;i++)
                {
                    float original=parent[i]+local[i];
                    float desired=sum>0 ? point[i]/sum+delta[i] : parent[i]+rest[i];
                    point[i]=axes[i]?Mathf.Lerp(original,desired,weight):original;
                }
                return point;
            }
        }
        [Serializable] public sealed class Shot
        {
            public string camera,target,binding,sceneTransform;
            public double start,end;
            public float offset;
            public SceneFocus sceneFocus;
            public FocusPosition positionBinding;
        }
        [Serializable] struct Layer { public double priority, weight; public int volume, order; }
        [Serializable] sealed class ActorControl
        {
            public int slot;
            public TrueLive.Replay.LivePerformance.Curve[] rgba;
            [NonSerialized] public Material[] targets;
            public void Upload(double t)
            {
                Vector4 Value(int i)=>new Vector4(rgba[i].Sample(t),rgba[i+1].Sample(t),rgba[i+2].Sample(t),rgba[i+3].Sample(t));
                var tint=Value(0);var outline=Value(4);
                foreach(var m in targets)
                {
                    if(m.HasProperty("_MultiplyColor"))m.SetVector("_MultiplyColor",tint);
                    if(m.HasProperty("_MultiplyOutlineColor"))m.SetVector("_MultiplyOutlineColor",outline);
                }
            }
        }
        [Serializable] sealed class Data
        {
            public int version, bloomSourceWidth, post4Version;
            public string post4Bundle,post4Digest;
            public int dofVersion;
            public string dofBundle,dofDigest;
            public double heldTime;
            public Profile[] volumes;
            public ActorControl[] actorAnimation;
            public Scalar[] fields;
            public Layer[] staticLayers;
            public Track[] tracks;
            public Shot[] shots;
        }
#pragma warning restore 0649
        readonly Data data;
        readonly Dictionary<string,int> fields = new Dictionary<string,int>(StringComparer.Ordinal);
        readonly List<Layer> layers = new List<Layer>();
        readonly double[] values;
        readonly bool[] known;
        public int BloomSourceWidth => data.bloomSourceWidth;
        public const string ExpectedDofDigest="8e967370d676bf9fb6c4e910c611b08f4b3461a32f20b4e1c64a074e586ca2fb";
        public string DofDigest => data.dofDigest;
        public string DofBundle => data.dofBundle;
        public string Post4Digest => data.post4Digest;
        public string Post4Bundle => data.post4Bundle;
        public Shot ActiveShot { get; private set; }
        public double Time { get; private set; }
        readonly int shutterField,sampleField;
        public bool ShutterOverridden { get; private set; }
        public float GradeOr(string key, float neutral) =>
            fields.TryGetValue(key, out var i) && known[i] ? (float)values[i] : neutral;
        public bool HasLensDistortion => fields.ContainsKey("lensDistortion.intensity");
        public bool HasActor => fields.ContainsKey("actor.mainLightSpace");
        public int LayerCount => layers.Count;
        // Values from VLVirtualEffect::.ctor and VLLightmapVolume::.ctor.
        // Profiles only serialize overrides. Supply the original stack's starting
        // values before blending, never a post-blend substitute or a previous frame.
        static readonly Dictionary<string,float> ComponentDefaults = new Dictionary<string,float>(StringComparer.Ordinal)
        {
            ["virtualEffect.isEnabled"]=0,
            ["virtualEffect.virtualColor.0"]=1, ["virtualEffect.virtualColor.1"]=1,
            ["virtualEffect.virtualColor.2"]=1, ["virtualEffect.virtualColor.3"]=1,
            ["virtualEffect.scanLineDensity"]=1000,
            ["virtualEffect.scanlineRange"]=0.2f,
            ["virtualEffect.scanLineAlpha"]=0.5f,
            ["virtualEffect.emissiveScanlineColor.0"]=1, ["virtualEffect.emissiveScanlineColor.1"]=1,
            ["virtualEffect.emissiveScanlineColor.2"]=1, ["virtualEffect.emissiveScanlineColor.3"]=1,
            ["virtualEffect.emissiveScanlineSpeed"]=0.8f,
            ["virtualEffect.emissiveScanlinePower"]=15,
            ["virtualEffect.auraDiffusion"]=10,
            ["virtualEffect.auraColor.0"]=1, ["virtualEffect.auraColor.1"]=1,
            ["virtualEffect.auraColor.2"]=1, ["virtualEffect.auraColor.3"]=1,
            ["virtualEffect.intervalType"]=0,
            ["virtualEffect.frequency"]=1,
            ["virtualEffect.noiseType"]=0,
            ["virtualEffect.speed"]=0.5f,
            ["virtualEffect.intensity"]=0.1f,
            ["virtualEffect.granularity"]=0.01f,
            ["virtualEffect.rgbSplit"]=20,
            ["virtualEffect.chromaticAberrationIntensity"]=0.01f,
            ["lightmap.color.0"]=1, ["lightmap.color.1"]=1,
            ["lightmap.color.2"]=1, ["lightmap.color.3"]=1,
            ["lightmap.intensity"]=1, ["lightmap.reflectionScale"]=1
        };
        public GenericVolumeProgram(string path)
        {
            data = JsonUtility.FromJson<Data>(File.ReadAllText(path));
            if (data == null || data.version != 1 || data.bloomSourceWidth <= 0 || !(data.heldTime > 0) ||
                data.fields == null || data.volumes == null || data.tracks == null || data.staticLayers == null || data.shots == null)
                throw new InvalidDataException("VolumeProgram 结构错误 " + path);
            values = new double[data.fields.Length];
            known = new bool[values.Length];
            for (int i = 0; i < values.Length; ++i)
            {
                var field=data.fields[i];
                fields.Add(field.name,i);
                if (!field.known && ComponentDefaults.TryGetValue(field.name,out var initial))
                {
                    field.initial=initial;
                    field.known=true;
                }
            }
            bool hasPost4=fields.ContainsKey("VLStarStreak.type");
            if(hasPost4!=(data.post4Version==1) || hasPost4!=!string.IsNullOrEmpty(data.post4Bundle)
               || hasPost4!=!string.IsNullOrEmpty(data.post4Digest) || (!hasPost4 && data.post4Version!=0))
                throw new InvalidDataException("Incomplete post effect source program");
            bool needsMrt=false;
            if(fields.TryGetValue("dof.quality",out int quality))
            {
                var q=data.fields[quality];
                if(q.mode!=1 || !q.known)throw new InvalidDataException("Non-discrete VLDOF quality");
                void Check(double value)
                {
                    if(value==1 || value==2)needsMrt=true;
                    else if(value!=0 && value!=3)throw new InvalidDataException("Unknown VLDOF quality "+value);
                }
                Check(q.initial);
                foreach(var profile in data.volumes)
                    foreach(var e in profile.entries)
                        if(e.field==quality)Check(e.value);
            }
            if(needsMrt ? data.dofVersion!=1 || data.dofDigest!=ExpectedDofDigest || string.IsNullOrEmpty(data.dofBundle)
                        : data.dofVersion!=0 || !string.IsNullOrEmpty(data.dofDigest) || !string.IsNullOrEmpty(data.dofBundle))
                throw new InvalidDataException("Missing or unexpected native DOF source program");
            shutterField=fields.TryGetValue("motion.shutterAngle",out var index) ? index : -1;
            sampleField=fields.TryGetValue("motion.sampleCount",out var countIndex) ? countIndex : -1;
            if((shutterField>=0)!=(sampleField>=0))
                throw new InvalidDataException("Incomplete VLMotionBlur volume program");
            for (int i = 0; i < data.staticLayers.Length; ++i) data.staticLayers[i].order = i;
            foreach (var volume in data.volumes)
                foreach (var e in volume.entries)
                    if ((uint)e.field >= values.Length || !double.IsFinite(e.value))
                        throw new InvalidDataException("Volume 字段错误 " + volume.cabID);
        }

        public float this[string name]
        {
            get
            {
                if (!fields.TryGetValue(name, out var i) || !known[i])
                    throw new InvalidDataException("Volume 缺少已知基线或有效覆盖 " + name + " t=" + Time);
                return (float)values[i];
            }
        }

        static double Curve(Key[] keys, double u, bool enter)
        {
            u = Math.Max(0, Math.Min(1, u));
            if (keys.Length == 0)
            {
                double v = (3 - 2*u)*u*u;
                return enter ? v : 1-v;
            }
            if (u <= keys[0].time) return keys[0].value;
            int i = 1;
            while (i < keys.Length && keys[i].time < u) i++;
            if (i == keys.Length) return keys[i-1].value;
            Key a = keys[i-1], b = keys[i];
            double dt = b.time-a.time, s = (u-a.time)/dt, t = 1-s;
            double h = t*t*(1+2*s)*a.value + s*s*(3-2*s)*b.value + dt*s*t*(t*a.outSlope-s*b.inSlope);
            return Math.Max(0, Math.Min(1, h));
        }

        // Same positive-time rounding as UnityEngine.Timeline.DiscreteTime.
        static long Tick(double t)=>(long)(t/1e-12+0.5);
        double Weight(Clip clip, double time)
        {
            double p = time - clip.start;
            // Hold 端点可能与末段的序列化终点完全相同。保留该段的终值，普通切点仍是左闭右开。
            long at=Tick(time),begin=Tick(clip.start),end=Tick(clip.start+clip.duration);
            bool terminal=at==Tick(data.heldTime) && end==at;
            if(at<begin || (!terminal && at>=end)) return 0;
            if(at==begin)p=0;
            else if(at==end)p=clip.duration;
            double a = clip.mixIn > 0 && at<Tick(clip.start+clip.mixIn) ? Curve(clip.keysIn, p/clip.mixIn, true) : 1;
            double b = clip.mixOut > 0 && at>Tick(clip.start+clip.duration-clip.mixOut) ? Curve(clip.keysOut, 1+(p-clip.duration)/clip.mixOut, false) : 1;
            return a*b;
        }

        void Add(Clip clip, double weight, int offset)
        {
            layers.Add(new Layer { volume=clip.volume, weight=weight,
                priority=clip.priority+offset, order=layers.Count });
        }

        public void ApplyActorControls(Transform[][] groups, IList<Material> single)
        {
            if(data.actorAnimation==null)return;
            foreach(var c in data.actorAnimation)
            {
                if(c.targets==null)
                {
                    if(c.rgba==null || c.rgba.Length!=8)throw new InvalidDataException("VirtualActor RGBA");
                    var m=new HashSet<Material>();
                    if(groups!=null)
                    {
                        if((uint)c.slot>=groups.Length)throw new InvalidDataException("VirtualActor slot");
                        foreach(var r in groups[c.slot][0].GetComponentsInChildren<SkinnedMeshRenderer>(true))
                            foreach(var x in r.sharedMaterials)if(x)m.Add(x);
                    }
                    else if(c.slot==0)foreach(var x in single)if(x)m.Add(x);
                    if(m.Count==0)throw new InvalidDataException("Missing VirtualActor target");
                    c.targets=new Material[m.Count];m.CopyTo(c.targets);
                }
                c.Upload(Time);
            }
        }
        public void Evaluate(double seconds)
        {
            if (!double.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
            Time = Math.Min(data.heldTime, seconds);
            ActiveShot = null;
            foreach (var shot in data.shots)
                if (Tick(Time) >= Tick(shot.start) && Tick(Time) < Tick(shot.end)) ActiveShot = shot;
            for (int i=0; i<values.Length; ++i)
            {
                values[i] = data.fields[i].initial;
                known[i] = data.fields[i].known;
            }
            ShutterOverridden=false;
            layers.Clear();
            layers.AddRange(data.staticLayers);
            foreach (var track in data.tracks)
            {
                Clip first=null, second=null;
                double wa=0, wb=0;
                foreach (var clip in track.clips)
                {
                    double w = Weight(clip, Time);
                    if (w <= 0) continue;
                    if (first == null) { first=clip; wa=w; }
                    else if (second == null) { second=clip; wb=w; }
                    else throw new InvalidDataException("同轨超过两个正权输入 " + track.track);
                }
                if (first == null) continue;
                if (second == null) Add(first, wa, 0);
                else if (second.authored < first.authored) { Add(second, 1, 0); Add(first, wa, 1); }
                else { Add(first, 1, 0); Add(second, wb, 1); }
            }
            layers.Sort((a,b) => a.priority == b.priority ? a.order.CompareTo(b.order) : a.priority.CompareTo(b.priority));
            foreach (var layer in layers)
            foreach (var e in data.volumes[layer.volume].entries)
            {
                int i=e.field, mode=data.fields[i].mode;
                if(i==shutterField && layer.weight>0)ShutterOverridden=true;
                if (layer.weight >= 1 || mode == 1)
                {
                    values[i]=e.value;
                    known[i]=true;
                }
                else if (known[i])
                {
                    double v=values[i]+(e.value-values[i])*layer.weight;
                    // VolumeParameter<float> and IntParameter both interpolate in float.
                    if(i==sampleField || i==shutterField)
                        v=(float)values[i]+((float)e.value-(float)values[i])*(float)layer.weight;
                    values[i]=mode==2 ? Math.Truncate(v) : v;
                }
            }
        }
    }
}
