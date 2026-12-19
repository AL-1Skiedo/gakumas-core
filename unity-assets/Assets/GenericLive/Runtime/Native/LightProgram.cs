#if !UNITY_EDITOR
// 组件程序仅含序列化参数、曲线和 PPtr。求值器不引用帧表、项目路径或 Unity 场景。
// 使用 System.Numerics 便于在 Editor 外直接执行生产内核对账。矩阵为行向量约定。
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace TrueLive.All001
{
    [Serializable]
    public sealed class LightProgram
    {
        // Serialized position constraints and Campus cues use the same computed marker.
        internal const string HipsXZ = "Hips-PosXZ";
        internal static Vector3 ProjectHipsXZ(Vector3 hips,float baseY) => new Vector3(hips.X,baseY,hips.Z);
        const float Deg = (float)(Math.PI / 180);
        public string venue,timeline,atlas;
        public int environmentMask;
        public Node[] nodes;
        [Serializable] public sealed class Planar
        {
            public string id,go,mesh;
            public bool enabled,fullResolution,additionalShaderTagId;
            public int maskType,layerMask,minimumRenderQueue,maximumRenderQueue;
            public uint renderingLayerMask;
            public float[] size;
            public string[] shaderTagNames;
            [NonSerialized] public Node node;
        }
        public Planar[] planars;
        public Lamp[] lights;
        public Beam[] beams;
        public Decal[] decals;
        public Clip[] assets;
        public Anim[] animations;
        public Track[] equipment,laserTracks;
        public StageDevices.Campus[] campus;
        public StageDevices.Laser[] lasers;
        public Tempo[] bpm;

        public static Vector3 Vec(float[] a) => new Vector3(a[0],a[1],a[2]);
        static Quaternion Rot(float[] a) => Quaternion.Normalize(new Quaternion(a[0],a[1],a[2],a[3]));
        static double Clamp(double v) => Math.Min(1,Math.Max(0,v));
        static double Repeat(double t,double d)
        {
            if(d<=0)return 0;
            double r=t-d*Math.Floor(t/d);
            return Math.Round(r/1e-12)==0 || Math.Round((d-r)/1e-12)==0 ? 0 : r;
        }
        static double Cubic(double a,double b,double c,double d,double u)
        {
            double v=1-u;
            return v*v*v*a + 3*v*u*(v*b+u*c) + u*u*u*d;
        }
        [Serializable] public sealed class Key
        {
            public double t,v,a,b,u,w;
            public bool weighted,step;
        }
        static int Index(Key[] keys,double time)
        {
            int i=0,j=keys.Length;
            while(i+1<j){int mid=(i+j)/2;if(keys[mid].t>time)j=mid;else i=mid;}
            return i;
        }
        public static double Curve(Key[] keys,double time)
        {
            int i=Index(keys,time);
            Key l=keys[i];
            if(i+1==keys.Length || time<=l.t || l.step)return l.v;
            Key r=keys[i+1];
            double x=(time-l.t)/(r.t-l.t),u=x;
            if(l.weighted)
            {
                // 在二进制双精度下对横轴单调三次式做二分反解，包含零权重端点。
                double lo=0,hi=1;
                for(int k=0;k<52;k++){
                    u=(lo+hi)*0.5;
                    if(Cubic(0,l.a,1-l.b,1,u)<x)lo=u;else hi=u;
                }
            }
            return Cubic(l.v,l.u,l.w,r.v,u);
        }
        [Serializable] public sealed class Scalar
        {
            public bool valid;
            public double value;
            public Key[] keys;
            public double Sample(double phase) => keys==null || keys.Length==0 ? value : Curve(keys,phase*keys[keys.Length-1].t);
        }
        [Serializable] public sealed class ColorKey { public double t; public float[] rgb; }
        [Serializable] public sealed class Gradient
        {
            public bool valid,step;
            public float[] rgb;
            public ColorKey[] keys;
            public Vector3 Sample(double f)
            {
                if(keys==null || keys.Length==0)return Vec(rgb);
                int i=0;
                while(i+1<keys.Length && keys[i+1].t<=f)i++;
                if (i+1==keys.Length || f<=keys[i].t)return Vec(keys[i].rgb);
                // Fixed 的键指定该颜色的结束时刻。原始 ctime 末键常为 1，左值保持会丢掉整段末色。
                if (step)return Vec(keys[i+1].rgb);
                return Vector3.Lerp(Vec(keys[i].rgb),Vec(keys[i+1].rgb),(float)Clamp((f-keys[i].t)/(keys[i+1].t-keys[i].t)));
            }
        }
        [Serializable] public sealed class Placement
        {
            public double start,duration,clipIn,rate,preTime,postTime,fadeIn,fadeOut;
            public int pre,post;
            public bool infinite;
            public Key[] mixIn,mixOut;
            // TimelineClip.mixInCurve / mixOutCurve 在键数小于 2 时取端点切线均为零的 EaseInOut。
            static double Mix(Key[] keys,double phase,bool entering)
            {
                if(keys!=null && keys.Length>=2)return Clamp(Curve(keys,phase));
                double u=Clamp(phase);
                return entering ? Cubic(0,0,1,1,u) : Cubic(1,1,0,0,u);
            }
            // Timeline's EvaluateMixIn/Out subtracts in double, then divides two floats.
            // Preserve the original continuous channels separately from rounded optical fields.
            internal float LaserOpticsWeight(double time)
            {
                float enter=1, leave=1;
                if(fadeIn>0)
                {
                    float u=LaserMotion.Single(LaserMotion.Single((float)(time-start))/LaserMotion.Single((float)fadeIn));
                    enter=LaserMotion.Single((float)Mix(mixIn,u,true));
                }
                if(fadeOut>0)
                {
                    double origin=(duration-fadeOut)+start;
                    float u=LaserMotion.Single(LaserMotion.Single((float)(time-origin))/LaserMotion.Single((float)fadeOut));
                    leave=LaserMotion.Single((float)Mix(mixOut,u,false));
                }
                return LaserMotion.Single(enter*leave);
            }
            public bool Sample(double time,out double t,out double weight)
            {
                t=0;weight=1;
                double x=time-start;
                // Match the serialized Timeline tick before applying extrapolation.
                long tick=(long)(time/1e-12+0.5);
                if(tick==(long)(start/1e-12+0.5))x=0;
                else if(tick==(long)((start+duration)/1e-12+0.5))x=duration;
                if(!infinite && (x<0 || x>=duration))
                {
                    bool before=x<0;
                    double window=before?preTime:postTime,over=before?-x:x-duration;
                    if(window>=0 && over>=window)return false;
                    switch(before?pre:post){
                        case 1:x=before?0:duration;break;
                        case 2:x=Repeat(x,duration);break;
                        case 3:x=duration-Math.Abs(Repeat(x,2*duration)-duration);break;
                        case 4:break;
                        default:return false;
                    }
                }
                if(fadeIn>0 && x<fadeIn)weight*=Mix(mixIn,x/fadeIn,true);
                if(fadeOut>0 && x>duration-fadeOut)weight*=Mix(mixOut,1-(duration-x)/fadeOut,false);
                t=x*rate+clipIn;
                return weight>0;
            }
        }
        [Serializable] public sealed class Channel
        {
            public string prop;
            public long path;
            public Key[] keys;
            public float[] values;
            public double begin,rate,constant;
            public float Sample(double time)
            {
                if(keys!=null && keys.Length!=0){
                    var k=keys[Index(keys,time)];
                    double d=Math.Max(0,time-k.t);
                    return (float)(((k.a*d+k.b)*d+k.u)*d+k.v);
                }
                if(values==null || values.Length==0)return (float)constant;
                double sample=Math.Max(0,Math.Min(values.Length-1,(time-begin)*rate));
                int i=(int)sample;
                return i+1==values.Length?values[i]:values[i]+(values[i+1]-values[i])*(float)(sample-i);
            }
        }
        [Serializable] public sealed class Clip
        {
            public string id;
            public double begin,end;
            public bool loop;
            public Channel[] channels;
        }
        [Serializable] public sealed class AnimationSlot
        {
            public string asset,go;
            public int loop;
            public long path;
            public float[] offset,basis;
            public bool moves,turns;
            public Placement time;
            [NonSerialized] internal Clip clip;
            [NonSerialized] internal Node node;
        }
        [Serializable] public sealed class Anim { public string id; public AnimationSlot[] clips; }
        [Serializable] public sealed class Tempo { public double start,value; }
        [Serializable] public sealed class ActorBinding
        {
            public int slot;
            public string controller,bone;
            public bool enabled;
        }
        [Serializable] public sealed class Node
        {
            public string id,parent,target;
            public ActorBinding serializedActorBind;
            [NonSerialized] public Func<double,Vector3> scenePosition;
            [NonSerialized] public float? markerHeight;
            public int targetActor;
            public float[] p,q,s,offset;
            public bool active,aim;
            public float weight;
            [NonSerialized] internal Node up;
            [NonSerialized] internal Lamp light;
            [NonSerialized] internal Beam beam;
            [NonSerialized] internal bool euler;
            [NonSerialized] internal Vector3 e;
            [NonSerialized] public bool visible;
            [NonSerialized] public Quaternion local,rotation;
            [NonSerialized] public Vector3 pos,scale;
            [NonSerialized] public Matrix4x4 world;
            [NonSerialized] Node priorParent;
            [NonSerialized] Vector3 previousPosition,previousScale;
            [NonSerialized] Quaternion previousLocal;
            [NonSerialized] long revision,parentRevision;
            public void Reset()
            {
                pos=Vec(p);scale=Vec(s);local=Rot(q);e=Vector3.Zero;euler=false;
            }
            public void World()
            {
                long parentVersion=up==null?0:up.revision;
                if(revision!=0 && priorParent==up && parentRevision==parentVersion &&
                    local.Equals(previousLocal) && pos.Equals(previousPosition) && scale.Equals(previousScale))return;
                previousPosition=pos;previousScale=scale;previousLocal=local;
                priorParent=up;parentRevision=parentVersion;++revision;
                var trs=Matrix4x4.CreateScale(scale)*Matrix4x4.CreateFromQuaternion(local);
                trs.Translation=pos;
                world=up==null?trs:trs*up.world;
                rotation=up==null?local:Quaternion.Normalize(up.rotation*local);
            }
            public void Apply(string prop,float x)
            {
                switch(prop)
                {
                    case "px":pos.X=x;break;
                    case "py":pos.Y=x;break;
                    case "pz":pos.Z=x;break;
                    case "sx":scale.X=x;break;
                    case "sy":scale.Y=x;break;
                    case "sz":scale.Z=x;break;
                    case "ex":e.X=x;euler=true;break;
                    case "ey":e.Y=x;euler=true;break;
                    case "ez":e.Z=x;euler=true;break;
                    case "qx":local.X=x;break;
                    case "qy":local.Y=x;break;
                    case "qz":local.Z=x;break;
                    case "qw":local.W=x;break;
                    case "m_Intensity":if(light!=null)light.intensity=x;break;
                    case "m_SpecularStrength":if(light!=null)light.specularStrength=x;break;
                    case "m_MainLightShadowStrength":if(light!=null)light.mainLightShadowStrength=x;break;
                    case "m_BackLightingIntensity":if(light!=null)light.backLightingIntensity=x;break;
                    case "m_Color.r":if(light!=null)light.color.X=x;break;
                    case "m_Color.g":if(light!=null)light.color.Y=x;break;
                    case "m_Color.b":if(light!=null)light.color.Z=x;break;
                    case "m_Range":if(light!=null)light.length=x;break;
                    case "m_SpotAngle":if(light!=null)light.cone=x;break;
                    case "m_InnerSpotAngle":if(light!=null)light.inside=x;break;
                    case "m_Enabled":if(light!=null)light.lit=x!=0;break;
                    case "intensityOutside":if(beam!=null)beam.intensity=x;break;
                }
            }
        }
        [Serializable] public sealed class Lamp
        {
            public string id,go,cookie;
            [NonSerialized] public StageDevices.Campus driver;
            public bool enabled,emission;
            public int kind,mask,address;
            public float[] rgb,cookieSize,cookieOffset;
            public float power,range,outer,inner,size,scale;
            [NonSerialized] public Node node;
            [NonSerialized] public Vector3 color;
            [NonSerialized] public float intensity,length,cone,inside;
            [NonSerialized] public float? specularStrength,mainLightShadowStrength,backLightingIntensity;
            [NonSerialized] public bool lit;
        }
        [Serializable] public sealed class Beam
        {
            public string id,source,go,horizontal,vertical,attached,sourceLight;
            public int inheritVersion,inheritMask;
            public float spotAngleMultiplier,fallOffEndMultiplier;
            public bool enabled,direct;
            public int address;
            public float[] rgb;
            public float spotAngle,fallOffStart,fallOffEnd,noiseIntensity,fresnelPow,coneRadiusStart,depthBlendDistance,power,multiplier;
            [NonSerialized] public Node node,h,v;
            [NonSerialized] public Lamp lamp,deviceSpot;
            [NonSerialized] public Vector3 color,origin,axis;
            [NonSerialized] public Quaternion rotation;
            [NonSerialized] public float intensity,range,angle,noise,fresnel,flareScale;
            [NonSerialized] public int flareIndex;
            [NonSerialized] public double pitch;
            [NonSerialized] public bool lit;
            [NonSerialized] public string writer,goal;
        }
        [Serializable] public sealed class Decal
        {
            public string id,go;
            public bool enabled,flatColor,specular;
            public int kind;
            public float[] size,area,uvPivot,uvSize,rgb;
            [NonSerialized] public Node node;
        }
        [Serializable] public sealed class Writer
        {
            public string id,target;
            public int laserActor;
            public string laserBone;
            public bool reverseMix,ignoreMix;
            public Scalar rotateSpeed,rotateAngle;
            [NonSerialized] public Func<double,Vector3> laserGoal;
            public Placement time;
            public bool sub,bpm,reverseYaw,reversePitch,ignoreYaw,ignorePitch;
            public float angle,limit,edge,noise,flareScale;
            public int mode,fire,flare;
            public double delay,interval,beat,offset;
            public Scalar yaw,pitch,mix,power,spread,roll,realLight,lightSpec;
            public int laserCount,laserLength,laserRadius,laserType,lightType;
            public float randomSpeed,lightOnTime,lightOffTime,lightDelay;
            public Gradient tint;
            static bool Animated(Scalar channel) => channel?.keys?.Length > 0;
            bool UsesPhase => Animated(yaw) || Animated(pitch) || Animated(mix) || Animated(power)
                || Animated(rotateSpeed) || Animated(rotateAngle) || Animated(realLight) || Animated(lightSpec) || Animated(spread) || Animated(roll) || tint?.keys?.Length > 0;
            public double Phase(double t,int index,int count,double hz)
            {
                if(fire!=0)t=Math.Max(0,t+delay-interval*(fire==2?count-1-index:index));
                // Constant channels never read phase. The clip weight and trigger clock still apply.
                if (!UsesPhase) return 0;
                if (hz<=0 && (bpm || offset!=0)) throw new InvalidDataException("No tempo for animated equipment "+id);
                double shift = offset==0 ? 0 : offset/hz;
                return bpm ? Repeat(t*hz/beat+shift,1) : Clamp((t+shift)/time.duration);
            }
        }
        [Serializable] public sealed class Receiver { public int address;public bool reverse; }
        [Serializable] public sealed class Track { public string id,owner; public Receiver[] targets;public Writer[] clips; }
        struct Value
        {
            public double sum,w;
            public double Mean => w>0?sum/w:0;
            public void Mix(Scalar curve,double phase,double weight,bool reverse=false)
            {
                if(curve==null||!curve.valid)return;
                sum+=(reverse?-1:1)*curve.Sample(phase)*weight;
                w+=weight;
            }
        }
        // ProcessFrame writes +0x30..+0x44 per address. Unlike ordinary fixture
        // channels these values are accumulated across subtracks without normalization.
        public struct LaserMotion
        {
            // Match the intermediate float stores in ProcessFrame and SampleLookAtParam
            // even when the editor's Mono runtime evaluates float expressions as doubles.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static float Single(float value) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(value));
            public float mix,angle,phase;
            public bool rotate;
            public Writer target;
            public void Sample(Writer c,Receiver receiver,float clock,double curveTime,float weight,float tempo)
            {
                if(c.mix?.valid==true)
                {
                    float factor=(receiver.reverse || c.reverseMix) && !c.ignoreMix ? -1:1;
                    mix=Single(mix+Single((float)c.mix.Sample(curveTime)*weight)*factor);
                }
                if(c.mode==0)
                {
                    if(!string.IsNullOrEmpty(c.target))target=c;
                    return;
                }
                if(c.mode!=1)throw new NotSupportedException("Laser movement mode "+c.mode+" "+c.id);
                rotate=true;
                mix=1;
                // Both branches in SampleLookAtParam test rotateSpeed.isValid.
                if(c.rotateSpeed?.valid!=true)return;
                float speed=Single((float)c.rotateSpeed.Sample(curveTime)*weight);
                float scale=c.bpm && c.beat>0 ? Single(Single(tempo/60f)/(float)c.beat) : 1f;
                float shift=tempo>0 ? Single(Single(60f/tempo)*(float)c.offset) : 0f;
                float turns=Single(Single(Single(scale*clock)*speed)+shift);
                turns=c.bpm ? turns%1f : turns/(float)c.time.duration;
                phase=Single(phase+Single((turns+turns)*(float)Math.PI));
                angle=Single(angle+Single(Single((float)c.rotateAngle.Sample(curveTime)*(float)(2*Math.PI))/360f));
            }
            static Quaternion Blend(Quaternion from,Quaternion to,float ratio)
            {
                float dot=Quaternion.Dot(from,to);
                if(dot<0){to=Quaternion.Negate(to);dot=-dot;}
                return dot<0.9995f ? Quaternion.Slerp(from,to,ratio) : Quaternion.Normalize(from+(to-from)*ratio);
            }
            public void Resolve(Vector3 pivot,Quaternion inverse,Vector3 goal,ref Quaternion h,ref Quaternion v)
            {
                if(!(mix>0))return;
                if(rotate)
                {
                    var around=inverse*Quaternion.CreateFromAxisAngle(Vector3.UnitY,phase);
                    var tilt=inverse*Quaternion.CreateFromAxisAngle(Vector3.UnitX,angle);
                    goal=pivot+Vector3.Transform(Vector3.Transform(Vector3.UnitY,inverse),((h*v)*around)*tilt);
                }
                var d=Vector3.Transform(goal-pivot,inverse);
                // UpdateHVRotation uses atan2(horizontal length, Y) for the vertical pivot.
                float yaw=(float)Math.Atan2(d.X,d.Z);
                float pitch=(float)Math.Atan2((float)Math.Sqrt(d.X*d.X+d.Z*d.Z),d.Y);
                h=Blend(h,Quaternion.CreateFromAxisAngle(Vector3.UnitY,yaw),mix);
                v=Blend(v,Quaternion.CreateFromAxisAngle(Vector3.UnitX,pitch),mix);
            }
        }
        struct Sample
        {
            public string owner;
            public Value power,pitch,yaw,mix,roll,realLight,lightSpec;
            public double clock;
            public int length,radius,spread;
            public Vector3 color;
            public double cw;
            public Writer optical,aim;
            public LaserMotion movement;
            // OnUpdateAnimationData: MULSS -> signed round-to-even -> integer sum per writer.
            internal static int Optical(float input,float weight)
            {
                float value=LaserMotion.Single(LaserMotion.Single(input)*LaserMotion.Single(weight));
                return (int)Math.Round((double)value,MidpointRounding.ToEven);
            }
            public void Add(Writer clip,Receiver receiver,double phase,double w,double seconds)
            {
                if(!clip.sub && optical==null)optical=clip;
                if(clip.spread!=null){
                    roll.Mix(clip.roll,phase,w);
                    if(!clip.sub){
                        float weight=clip.time.LaserOpticsWeight(seconds);
                        length+=Optical(LaserMotion.Single((float)clip.laserLength*1000f),weight);
                        radius+=Optical(clip.laserRadius,weight);
                        spread+=Optical((float)clip.spread.Sample(phase),weight);
                    }
                }
                if(!string.IsNullOrEmpty(clip.target) && clip.mode==0 && clip.mix.valid)aim=clip;
                pitch.Mix(clip.pitch,phase,w,(receiver.reverse || clip.reversePitch) && !clip.ignorePitch);
                yaw.Mix(clip.yaw,phase,w,(receiver.reverse || clip.reverseYaw) && !clip.ignoreYaw);
                mix.Mix(clip.mix,phase,w);
                power.Mix(clip.power,phase,w);
                realLight.Mix(clip.realLight,phase,w);
                lightSpec.Mix(clip.lightSpec,phase,w);
                if(clip.tint.valid){color+=clip.tint.Sample(phase)*(float)w;cw+=w;}
            }
            public void Merge(Sample other)
            {
                if(optical==null && other.optical!=null){
                    optical=other.optical;clock=other.clock;
                    spread=other.spread;length=other.length;radius=other.radius;
                }
                if(other.roll.w>0)roll=other.roll;
                if(other.aim!=null)aim=other.aim;
                if(other.pitch.w>0)pitch=other.pitch;
                if(other.yaw.w>0)yaw=other.yaw;
                if(other.mix.w>0)mix=other.mix;
                if(other.power.w>0)power=other.power;
                if(other.realLight.w>0)realLight=other.realLight;
                if(other.lightSpec.w>0)lightSpec=other.lightSpec;
                if(other.cw>0){color=other.color/(float)other.cw;cw=other.cw;}
            }
        }
        [NonSerialized] Dictionary<string,Node> scene;
        [NonSerialized] Dictionary<int,Sample> values;
        public void Bind()
        {
            scene=new Dictionary<string,Node>();
            values=new Dictionary<int,Sample>();
            foreach(var n in nodes)
            {
                scene.Add(n.id,n);
                if(!string.IsNullOrEmpty(n.parent))n.up=scene[n.parent];
                n.visible=n.active && (n.up==null || n.up.visible);
            }
            var byId=new Dictionary<string,Lamp>();
            foreach(var l in lights){byId.Add(l.id,l);l.node=scene[l.go];l.node.light=l;}
            foreach(var b in beams)
            {
                b.node=scene[b.go];b.node.beam=b;
                if(!b.direct){b.h=scene[b.horizontal];b.v=scene[b.vertical];}
                // 受控设备上的同位原生灯不拥有束参数。只有独立光束可从关联原生灯继承。
                if(b.direct && !string.IsNullOrEmpty(b.attached))b.lamp=byId[b.attached];
                if(!b.direct && !string.IsNullOrEmpty(b.attached) && byId[b.attached].kind==0)
                    b.deviceSpot=byId[b.attached];
            }
            foreach(var d in decals)d.node=scene[d.go];
            if(planars==null)planars=Array.Empty<Planar>();
            foreach(var p in planars)p.node=scene[p.go];
            var clips=new Dictionary<string,Clip>();
            foreach(var a in assets)clips.Add(a.id,a);
            foreach(var tr in animations)foreach(var slot in tr.clips){slot.clip=clips[slot.asset];slot.node=scene[slot.go];}
        }
        readonly Dictionary<(Node node,string property),Value> fades=new Dictionary<(Node,string),Value>();
        void Animate(double seconds)
        {
            foreach(var n in nodes)n.Reset();
            foreach(var l in lights)
            {
                l.specularStrength=l.mainLightShadowStrength=l.backLightingIntensity=null;
                l.color=Vec(l.rgb);l.intensity=l.power;l.length=l.range;l.cone=l.outer;l.inside=l.inner;
                l.lit=l.enabled && l.node.visible;
            }
            foreach(var b in beams)b.intensity=b.power;
            foreach(var tr in animations)
            {
            fades.Clear();
            foreach(var slot in tr.clips)
            {
                if(!slot.time.Sample(seconds,out double t,out double w))continue;
                Clip c=slot.clip;
                bool loop=slot.loop==1 || slot.loop==0 && c.loop;
                t=loop ? c.begin+Repeat(t,c.end-c.begin):Math.Min(c.end,Math.Max(c.begin,t));
                foreach(var channel in c.channels)
                    if(channel.path==slot.path)
                    {
                        float x=channel.Sample(t);
                        if(channel.prop=="m_Intensity" || channel.prop=="intensityOutside")
                        {
                            var key=(slot.node,channel.prop);
                            fades.TryGetValue(key,out var sum);
                            sum.sum+=w*x;sum.w+=w;fades[key]=sum;
                        }
                        else slot.node.Apply(channel.prop,x);
                    }
                if(slot.moves || slot.turns)
                {
                    var n=slot.node;
                    var q=Quaternion.CreateFromYawPitchRoll(slot.basis[1]*Deg,slot.basis[0]*Deg,slot.basis[2]*Deg);
                    if(slot.moves)n.pos=Vec(slot.offset)+Vector3.Transform(n.pos,q);
                    if(slot.turns)
                    {
                        n.local=q*(n.euler?Quaternion.CreateFromYawPitchRoll(n.e.Y*Deg,n.e.X*Deg,n.e.Z*Deg):n.local);
                        n.euler=false;
                    }
                }
            }
            // Timeline blends concurrent clips on each track and supplies the
            // remaining weight from the value evaluated before the track.
            foreach(var item in fades)
            {
                var n=item.Key.node;
                string prop=item.Key.property;
                float rest=prop=="m_Intensity" ? n.light?.intensity??0 : n.beam?.intensity??0;
                var v=item.Value;
                n.Apply(prop,(float)((v.sum+Math.Max(0,1-v.w)*rest)/Math.Max(1,v.w)));
            }
            }
            foreach(var n in nodes)
                n.local=n.euler ? Quaternion.CreateFromYawPitchRoll(n.e.Y*Deg,n.e.X*Deg,n.e.Z*Deg) : Quaternion.Normalize(n.local);
        }
        Dictionary<int,Sample> laserValues=new Dictionary<int,Sample>();
        public void EvaluateLasers(double seconds,UnityEngine.Camera camera,Vector3[] origins=null)
        {
            if(lasers==null || lasers.Length==0)return;
            Resolve(seconds,laserTracks,laserValues);
            foreach(var d in lasers){
                laserValues.TryGetValue(d.address,out var v);
                var aim=v.movement.target;
                Vector3 goal=Vector3.Zero;
                if(v.movement.mix>0 && !v.movement.rotate && aim!=null)
                {
                    if(aim.laserGoal!=null)goal=aim.laserGoal(seconds);
                    else if(aim.laserActor>0 && origins!=null && aim.laserActor<=origins.Length)
                        goal=origins[aim.laserActor-1];
                    else throw new InvalidDataException("Missing laser target "+aim.id);
                }
                d.Draw(v.optical,v.clock,v.color*(float)v.power.Mean,v.yaw.Mean,v.pitch.Mean,v.roll.w>0?(float?)v.roll.Mean:null,v.spread,v.length*.001f,v.radius*.001f,camera,v.movement,goal,seconds);
#if UNITY_EDITOR
                GenericFrameTelemetry.Current?.Laser(d,v.optical,v.clock,v.power.Mean,v.color,v.spread,v.length*.001f,v.radius*.001f);
#endif
            }
        }
        struct ActiveClip { public Writer clip;public double t,w; }
        [NonSerialized] ActiveClip[] activeClips=Array.Empty<ActiveClip>();
        void Resolve(double seconds,Track[] tracks,Dictionary<int,Sample> values)
        {
            values.Clear();
            double hz=0;
            foreach(var q in bpm)if(q.start<=seconds)hz=q.value/60;
            foreach(var track in tracks)
            {
            if(track.targets.Length==0)continue;
            // Placement depends on timeline time only. Keep receiver-specific
            // phase, delays, movement and layer accumulation in authored order.
            if(activeClips.Length<track.clips.Length)activeClips=new ActiveClip[track.clips.Length];
            int used=0;
            foreach(var clip in track.clips)
                if(clip.time.Sample(seconds,out double time,out double weight))
                    activeClips[used++]=new ActiveClip{clip=clip,t=time,w=weight};
            if(used==0)continue;
            for(int i=0;i<track.targets.Length;i++)
            {
                var r=track.targets[i];
                if(values.TryGetValue(r.address,out var current) && current.owner!=track.owner)continue;
                Sample layer=default;
                for(int j=0;j<used;j++)
                {
                    ref readonly var selected=ref activeClips[j];
                    var clip=selected.clip;
                    double t=selected.t,w=selected.w;

                    if(!clip.sub)layer.clock=clip.fire==0?t:Math.Max(0,t+clip.delay-clip.interval*(clip.fire==2?track.targets.Length-1-i:i));
                    double phase=clip.Phase(t,i,track.targets.Length,hz);
                    if(tracks==laserTracks)
                    {
                        float clock=(float)t;
                        if(clip.fire==1 || clip.fire==2)
                            clock=LaserMotion.Single(clock+LaserMotion.Single((float)clip.delay-
                                LaserMotion.Single((float)clip.interval*(clip.fire==2?track.targets.Length-1-i:i))));
                        current.movement.Sample(clip,r,Math.Max(0,clock),phase,(float)w,(float)(hz*60));
                    }
                    layer.Add(clip,r,phase,w,seconds);
                }
                current.owner=track.owner;current.Merge(layer);values[r.address]=current;
            }
            }
            }
        void Devices(double seconds)
        {
            Resolve(seconds,equipment,values);
            foreach(var l in lights)if(values.TryGetValue(l.address,out var v))
            {
                if(v.power.w>0)l.intensity=(float)v.power.Mean*l.scale;
                if(v.cw>0)l.color=v.color;
            }
            foreach(var b in beams)
            {
                b.color=Vec(b.rgb);b.angle=b.spotAngle;b.range=b.fallOffEnd;b.noise=b.noiseIntensity;
                b.fresnel=b.fresnelPow;b.flareIndex=-1;b.flareScale=0;b.writer=null;b.goal=null;b.pitch=0;
                if(!values.TryGetValue(b.address,out var v))continue;
                if(v.power.w>0)b.intensity=(float)v.power.Mean;
                if(v.cw>0)b.color=v.color;
                // LiveEquipmentStreamJob.Execute +0651..0717：设备输出从零开始，
                // 只有颜色通道（0x20）写 RGB。空片段不应点亮组件预设色。
                else if(!b.direct)b.color=Vector3.Zero;
                if(v.yaw.w>0)b.h.local=Quaternion.CreateFromAxisAngle(Vector3.UnitY,(float)(Math.PI/2*v.yaw.Mean));
                if(v.pitch.w>0){b.pitch=v.pitch.Mean;b.v.local=Quaternion.CreateFromAxisAngle(Vector3.UnitX,(float)(-Math.PI/2*b.pitch));}
                Writer o=v.optical;
                if(o==null)continue;
                b.writer=o.id;
                if(o.angle>0)b.angle=o.angle;
                if(o.limit>0)b.range=o.limit;
                b.noise=o.noise;b.fresnel=Math.Max(.001f,10*(1-o.edge));
                b.flareIndex=Math.Max(0,o.flare);b.flareScale=o.flareScale;
                // LiveLightBasic.OnApply (0x2aff200). The spot receives the gated
                // beam RGB and a separate authored intensity, not beam power twice.
                var spot=b.deviceSpot;
                if(spot!=null && v.realLight.w>0)
                {
                    spot.intensity=(float)v.realLight.Mean;
                    spot.lit=spot.node.visible && spot.intensity>0;
                    spot.color=BeamEmission(b);
                    spot.cone=b.angle;spot.length=b.range;
                    if(v.lightSpec.w>0)spot.specularStrength=(float)v.lightSpec.Mean;
                }
            }
        }
        public static float Gate(float x)=>x>.004f?x:0;
        public static Vector3 BeamEmission(Beam b)
        {
            Vector3 c=b.color*b.intensity;
            return new Vector3(Gate(c.X),Gate(c.Y),Gate(c.Z));
        }
        static Quaternion Aim(Node pivot,Vector3 current,Vector3 goal,double mix)
        {
            // 把两条世界方向变换回枢轴的父空间，再求最短弧。保留镜头本身的滚转。
            if(pivot.up!=null)
            {
                if(!Matrix4x4.Invert(pivot.up.world,out var inv))throw new InvalidDataException("不可逆的枢轴父矩阵 "+pivot.id);
                current=Vector3.TransformNormal(current,inv);
                goal=Vector3.TransformNormal(goal,inv);
            }
            if(current.LengthSquared()==0 || goal.LengthSquared()==0)return pivot.local;
            current=Vector3.Normalize(current);goal=Vector3.Normalize(goal);
            Vector3 normal=Vector3.Cross(current,goal);
            float length=normal.Length(),dot=Vector3.Dot(current,goal);
            if(length==0)
            {
                if(dot>=0)return pivot.local;
                normal=Vector3.Transform(Vector3.UnitX,pivot.local);
            }
            var delta=Quaternion.CreateFromAxisAngle(Vector3.Normalize(normal),(float)(Math.Atan2(length,dot)*Clamp(mix)));
            return Quaternion.Normalize(delta*pivot.local);
        }
        public void Evaluate(double seconds,Vector3 head,Vector3 hips,Vector3[] actorPositions=null)
        {
            using(SampleCost.Track(SamplePart.Animate))Animate(seconds);
            using(SampleCost.Track(SamplePart.Devices))Devices(seconds);
            foreach(var n in nodes)
            {
                if(!string.IsNullOrEmpty(n.target))
                {
                    var source=n.scenePosition!=null ? n.scenePosition(seconds) :
                        n.targetActor>0 ? actorPositions[n.targetActor-1] :
                        n.target==HipsXZ ? ProjectHipsXZ(hips,n.markerHeight ??
                            (actorPositions!=null && actorPositions.Length>0 ? actorPositions[0].Y :
                            throw new InvalidDataException($"Missing virtual actor origin for {n.id}"))) :
                        n.target=="Head" ? head :
                        throw new InvalidDataException($"Unresolved light constraint {n.id} -> {n.target}");
                    Vector3 target=source+Vec(n.offset);
                    if(n.aim)
                    {
                        n.World();
                        n.local=Aim(n,Vector3.Transform(Vector3.UnitZ,n.rotation),target-n.world.Translation,n.weight);
                    }
                    else
                    {
                        if(n.up!=null && Matrix4x4.Invert(n.up.world,out var inv))target=Vector3.Transform(target,inv);
                        n.pos=Vector3.Lerp(n.pos,target,n.weight);
                    }
                }
                n.World();
            }
            bool changed=false;
            foreach(var b in beams)
            {
                if(!values.TryGetValue(b.address,out var v) || v.aim==null || v.mix.Mean<=0)continue;
                b.goal=v.aim.target;
                Vector3 axis=Vector3.TransformNormal(Vector3.UnitZ,b.node.world);
                Vector3 delta=scene[b.goal].world.Translation-b.v.world.Translation;
                b.v.local=Aim(b.v,axis,delta,v.mix.Mean);
                changed=true;
            }
            if(changed)foreach(var n in nodes)n.World();
            foreach(var b in beams)
            {
                Node n=b.node;
                if(b.lamp!=null)
                {
                    n=b.lamp.node;
                    // SD source flags select which properties the attached spot drives.
                    int mask=b.inheritVersion>0 ? b.inheritMask : 15;
                    if((mask&1)!=0)b.intensity=b.lamp.intensity*b.multiplier;
                    if((mask&2)!=0)b.color=b.lamp.color;
                    if((mask&4)!=0)b.angle=b.lamp.cone*(b.inheritVersion>0 ? b.spotAngleMultiplier : 1);
                    if((mask&8)!=0)b.range=b.lamp.length*(b.inheritVersion>0 ? b.fallOffEndMultiplier : 1);
                }
                b.origin=n.world.Translation;b.rotation=n.rotation;
                b.axis=Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ,n.world));
                b.lit=b.node.visible && b.enabled && b.intensity>0 && b.color.LengthSquared()>0 && b.range>0 && b.angle>0 && b.angle<180;
            }
        }
    }
}
#endif
