#if !UNITY_EDITOR
// ActorSwing 数据绑定和求解独立于编辑器、时钟与文件系统。
// 来源见 physics/PROVENANCE.md。原字段及已核对公式可追溯，运行时组合仍为 APPROX_TEMP。
using System;
using System.IO;
using Unity.Mathematics;
using static Unity.Mathematics.math;

namespace TrueLive.All001
{
    [Serializable] public sealed class SwingRig
    {
        public int schema, rigNodes, hips;
        public string body, hair, face;
        public Bone[] bones;
        public StaticBone[] statics;
        public Chain[] chains;
        public Driver[] quartz;
        public MuscleTrack[] muscles;
        public HumanoidDriver[] humanoid;

        [Serializable] public sealed class MuscleTrack
        {
            public int index;
            public double begin,rate,start,stop;
            public double[] times,coefficients;
            public float[] values;
        }
        [Serializable] public sealed class HumanoidDriver
        {
            public int node,muscle;
            public string name,kind;
            public float coefficient;
        }

        [Serializable] public sealed class Driver : Binding
        {
            public string kind;
            public int head, neck, reference;
            public int[] children;
            public float4 initial;
            public float3 headTranslateCoefficient, headTranslateLimitMin, headTranslateLimitMax;
            public float3 headRotateCoefficient, headRotateLimitMin, headRotateLimitMax;
            public float3 neckRotateCoefficient, neckRotateLimitMin, neckRotateLimitMax;
            public float3 innerCoefficient, outerCoefficient, limitMin, limitMax;
        }

        [Serializable] public class Binding { public int node, parent; public string name; }
        [Serializable] public sealed class Shape
        {
            public int type, collisionMask;
            public float3 vector3_A, vector3_B;
            public float float_A, float_B;
        }
        [Serializable] public sealed class Limits
        {
            public int useLimit;
            public float2 axisX, axisY, axisZ;
            public float3 Low => new float3(axisX.x,axisY.x,axisZ.x);
            public float3 High => new float3(axisX.y,axisY.y,axisZ.y);
        }
        [Serializable] public sealed class Bone : Binding
        {
            public int child, depth, reference, dynamicType;
            public float damping, stiffness, spring, pendulum, pendulumRange, mass;
            public float rootWeight, axisAddXToY, axisAddXToZ, wind;
            public int useWindGlobalForce;
            public float3 refMin, refMax;
            public Shape shape;
            public Limits limitInfo;
        }
        [Serializable] public sealed class StaticBone : Binding { public Shape shape; }
        [Serializable] public sealed class Chain
        {
            public int depth, around;
            public int[] nodes;
            public float radius, smoothing;
        }
    }

    // Each endpoint is a complete constraint solve. Rendering a fractional sample
    // never feeds an interpolated transform back into the integration history.
    internal sealed class SwingPlayback
    {
        readonly ActorSwingSolver solver;
        readonly quaternion[] lowerRot;
        readonly float3[] lowerPos;
        int upper=-1;
        float alpha;
        public int Resets {get;private set;}
        public int Warmup {get;private set;}
        public int Recovered {get;private set;}
        public int Interpolated {get;private set;}

        public SwingPlayback(ActorSwingSolver solver)
        {
            this.solver=solver;
            lowerRot=new quaternion[solver.Rotation.Length];
            lowerPos=new float3[solver.Translation.Length];
        }
        public void Reset() { upper=-1; solver.Reset(); }
        int target;
        bool jump;
        internal bool Pending => upper < target;
        internal bool BeginAdvance(double frame)
        {
            frame=Math.Max(0,frame);
            target=checked((int)Math.Ceiling(frame));
            jump=upper<0 || target<upper || target-upper>ActorSwingSolver.LeadFrames;
            if(jump)
            {
                Reset();
                Resets++;
                upper=Math.Max(0,target-ActorSwingSolver.LeadFrames)-1;
            }
            alpha=(float)(frame-(target-1));
            if(alpha<1f) Interpolated++;
            return Pending;
        }
        internal void PrepareStep(Action<int> sample)
        {
            if(upper+1==target && target>0)
            {
                Array.Copy(solver.Rotation,lowerRot,lowerRot.Length);
                Array.Copy(solver.Translation,lowerPos,lowerPos.Length);
            }
            sample(upper+1);
        }
        internal void CommitStep()
        {
            upper++;
            if(upper<target)
            {
                if(jump) Warmup++;
                else Recovered++;
            }
        }
        public bool Advance(double frame,Action<int> sample)
        {
            bool advanced=BeginAdvance(frame);
            try
            {
                while(Pending)
                {
                    PrepareStep(sample);
                    solver.Step();
                    CommitStep();
                }
            }
            catch { Reset(); throw; }
            return advanced;
        }
        public quaternion Rotation(int i) => alpha>=1f ? solver.Rotation[i] : slerp(lowerRot[i],solver.Rotation[i],alpha);
        public float3 Translation(int i) => alpha>=1f ? solver.Translation[i] : lerp(lowerPos[i],solver.Translation[i],alpha);
    }

    public sealed class ActorSwingSolver
    {
        // SWING25 0x8364cf4 / 0x8364cf0，SWING33-AB 0x13e4b8，SWING33-AE 0xaec0a。
        public const int LeadFrames = 30;
        internal const float FixedDelta = 0.01667f;
        const float StepScale = 40f, GravityScale = 0.01f;
        const float ProjectionThreshold = 9.999999439624929e-11f;
        public struct Pose
        {
            public float3 position, local, scale;
            public quaternion rotation, localRotation;
        }
        sealed class Segment
        {
            public SwingRig.Bone current, child;
            public int[] eligible;
            public int collisionMask,eligibleCount;
            public float3 velocity, previous, point, anchor, axis, cancel;
            public float length;
            public quaternion rest, candidate;
        }
        struct Collider
        {
            public int mask;
            public bool sphere;
            public float3 a, b;
            public float ra, rb;
            public float3 axis,lo,hi;
            public float axisSq,radiusBound;
        }
        sealed class Ring
        {
            public SwingRig.Chain layer;
            public Segment[] segments;
            public float3[] smooth;
            public bool[] pinned;
            public float perimeter;
        }

        public readonly Pose[] Input;
        // 每次 Step 只写有源组件的局部通道，其它关节完全由 M1 控制。
        public readonly quaternion[] Rotation;
        public readonly float3[] Translation;
        public readonly int[] RotationNodes, TranslationNodes;
        public readonly int SwingCount, SlideCount;
        public int Contacts { get; private set; }
        public int ChainContacts { get; private set; }
        public int ResidualCount { get; private set; }
        public float MaxOverlap { get; private set; }
        public float MaxAngle { get; private set; }
        public float MaxSlide { get; private set; }
        public string MaxOverlapBone { get; private set; }
        readonly Pose[] solved;
        readonly Segment[] segments;
        readonly Ring[] rings;
        readonly Collider[] colliders;
        readonly SwingRig source;
        bool history;
        internal SwingWindJob Wind;

        readonly float integrationDelta;
        // Residuals are read only by the standalone physics diagnostics module.
        readonly bool measureResiduals;
        public ActorSwingSolver(SwingRig asset) : this(asset,FixedDelta) {}
        internal ActorSwingSolver(SwingRig asset,float delta,bool declaredEmpty=false,bool measureResiduals=true)
        {
            this.measureResiduals=measureResiduals;
            if(!(delta>0) || float.IsInfinity(delta))throw new ArgumentOutOfRangeException(nameof(delta));
            integrationDelta=delta;
            if(asset == null || asset.schema != 1 || asset.rigNodes <= 0 || asset.bones == null ||
                asset.statics == null || asset.chains == null || asset.quartz==null || asset.hips < 0 || asset.hips >= asset.rigNodes)
                throw new InvalidDataException("ActorSwing 资产头缺失");
            source=asset;
            int n=asset.rigNodes;
            Input=new Pose[n];
            solved=new Pose[n];
            Rotation=new quaternion[n];
            Translation=new float3[n];
            var byNode=new SwingRig.Bone[n];
            var ends=new Segment[n];
            var collected=new System.Collections.Generic.List<Segment>();
            var rotate=new System.Collections.Generic.List<int>();
            var slide=new System.Collections.Generic.List<int>();
            int lastDepth=-1;
            foreach(var b in asset.bones)
            {
                if(byNode[b.node]!=null || lastDepth>b.depth || b.shape==null || b.limitInfo==null ||
                    (b.dynamicType!=0 && b.dynamicType!=1) || (b.shape.type!=0 && b.shape.type!=4 &&
                    !(b.shape.type==2 && b.dynamicType==0)))
                    throw new InvalidDataException("动态骨类型、顺序或组件异常 "+b.name);
                byNode[b.node]=b;
                lastDepth=b.depth;
            }
            foreach(var b in asset.bones)
            {
                if(b.reference>=0 && byNode[b.reference]==null) throw new InvalidDataException("引用骨未绑定 "+b.name);
                if(b.child<0) continue;
                var c=byNode[b.child];
                if(c==null || c.parent!=b.node || c.depth!=b.depth+1 || ends[b.child]!=null)
                    throw new InvalidDataException("子骨拓扑错误 "+b.name);
                var s=new Segment{current=b,child=c};
                ends[c.node]=s;
                collected.Add(s);
                if(c.dynamicType==0) rotate.Add(b.node);
                else slide.Add(c.node);
            }
            // Keep the common pose clock and body drivers on an explicitly empty secondary rig.
            if(collected.Count==0 && !(declaredEmpty && asset.bones.Length==0 &&
                asset.statics.Length==0 && asset.chains.Length==0 && asset.quartz.Length==0))
                throw new InvalidDataException("无有效动态段");
            SwingCount=rotate.Count;
            SlideCount=slide.Count;
            foreach(var driver in asset.quartz)
            {
                rotate.Add(driver.node);
                if(driver.kind=="Hair") slide.Add(driver.node);
                else if(driver.kind!="Skirt") throw new InvalidDataException("未核对的 Quartz 类型");
            }
            RotationNodes=rotate.ToArray();
            TranslationNodes=slide.ToArray();
            segments=collected.ToArray();
            colliders=new Collider[asset.statics.Length];
            foreach(var s in segments)s.eligible=new int[colliders.Length];
            rings=new Ring[asset.chains.Length];
            for(int i=0;i<rings.Length;i++)
            {
                var layer=asset.chains[i];
                int count=layer.nodes.Length;
                var ring=new Ring{layer=layer,segments=new Segment[count],smooth=new float3[count],pinned=new bool[count]};
                for(int j=0;j<count;j++)
                {
                    var s=ends[layer.nodes[j]];
                    if(s==null || s.current.depth!=layer.depth) throw new InvalidDataException("链层越级");
                    ring.segments[j]=s;
                }
                rings[i]=ring;
            }
        }

        public void Reset() { history=false; }

        // Quartz 先于 Swing。按已验证的 Calc 子域移植，资产载入器完成一次 ConvertToUnity。
        // 发根参考算法的 MIT 许可见本目录 LICENSE-Arin3000.txt。
        static float3 QuartzEuler(quaternion q,bool order2)
        {
            float4 v=q.value;
            float x=v.x,y=v.y,z=v.z,w=v.w;
            if(order2) return new float3(
                asin(clamp(2f*(w*x+y*z),-1f,1f)),
                atan2(2f*(w*y-z*x),w*w-x*x-y*y+z*z),
                atan2(2f*(w*z-x*y),w*w-x*x+y*y-z*z));
            return new float3(
                atan2(2f*(w*x+y*z),w*w-x*x-y*y+z*z),
                asin(clamp(2f*(w*y-x*z),-1f,1f)),
                atan2(2f*(w*z+x*y),w*w+x*x-y*y-z*z));
        }

        static float3 FormatDegrees(float3 a)
        {
            return select(select(a,a-360f,a>180f),a+360f,a< -180f);
        }

        static float3 HairInput(quaternion q)
        {
            float3 r=QuartzEuler(q,true);
            sincos(r*0.5f,out float3 s,out float3 c);
            float x=s.x*c.y*c.z-s.y*s.z*c.x;
            float y=s.y*c.x*c.z+s.x*s.z*c.y;
            float z=s.z*c.x*c.y+s.x*s.y*c.z;
            float w=c.x*c.y*c.z-s.y*s.z*s.x;
            float d=2f-2f*z*z-2f*x*x;
            return FormatDegrees(degrees(new float3(
                2f*atan2(2f*z*y+2f*x*w,d),r.y,-2f*atan2(2f*x*y-2f*z*w,d))));
        }

        static quaternion Bend(float3 euler)
        {
            float p=tan(euler.y*0.5f), y=tan(-euler.z*0.5f);
            float scale=2f/(p*p+y*y+1f);
            var swing=Align(new float3(1,0,0),new float3(scale-1f,scale*y,scale*p));
            return mul(Unity.Mathematics.quaternion.RotateX(-euler.x),swing);
        }

        void Drive(SwingRig.Driver d)
        {
            Pose result=Input[d.node], parent=Input[d.parent];
            if(d.kind=="Hair")
            {
                float3 head=HairInput(Input[d.head].localRotation), neck=HairInput(Input[d.neck].localRotation);
                float3 h=clamp(head,d.headRotateLimitMin,d.headRotateLimitMax)*d.headRotateCoefficient;
                float3 n=clamp(neck,d.neckRotateLimitMin,d.neckRotateLimitMax)*d.neckRotateCoefficient;
                result.local=(clamp(head,d.headTranslateLimitMin,d.headTranslateLimitMax)*d.headTranslateCoefficient).yzx;
                result.localRotation=Unity.Mathematics.quaternion.EulerZXY(QuartzEuler(Bend(radians(h+n)),false));
                Translation[d.node]=result.local;
            }
            else
            {
                quaternion q=mul(Input[d.reference].localRotation,inverse(new quaternion(d.initial)));
                var local=Unity.Mathematics.quaternion.EulerXYZ(QuartzEuler(q,false));
                float3 v=rotate(local,new float3(0,1,0));
                float3 a=FormatDegrees(degrees(new float3(0,-2f*atan2(v.x,1f+v.y),2f*atan2(v.z,1f+v.y))));
                float3 bounded=clamp(a,d.limitMin,d.limitMax);
                result.localRotation=Bend(radians((d.innerCoefficient-d.outerCoefficient)*bounded+a*d.outerCoefficient));
            }
            if(!all(isfinite(result.local)) || !all(isfinite(result.localRotation.value)))
                throw new InvalidDataException("非有限 Quartz 姿态 "+d.name);
            Rotation[d.node]=result.localRotation;
            result.position=parent.position+rotate(parent.rotation,result.local*parent.scale);
            result.rotation=mul(parent.rotation,result.localRotation);
            solved[d.node]=result;
            foreach(int node in d.children)
            {
                Pose t=Input[node];
                t.position=result.position+rotate(result.rotation,t.local*result.scale);
                t.rotation=mul(result.rotation,t.localRotation);
                solved[node]=t;
            }
        }

        // SWING03/04 的 ZXY 欧拉转换和 FromTo。运行时在四元数分解前归一化，
        // 以处理浮点误差使 asin 输入越过 [-1,1] 的奇异点，未承诺 Burst 位级一致。
        static float3 Angles(quaternion q)
        {
            float4 v=normalize(q.value);
            float x=v.x,y=v.y,z=v.z,w=v.w;
            return degrees(new float3(asin(clamp(2f*(x*w-z*y),-1f,1f)),
                atan2(2f*(x*z+w*y),w*w-x*x-y*y+z*z),atan2(2f*(x*y+w*z),w*w-x*x+y*y-z*z)));
        }

        static quaternion Align(float3 from,float3 to)
        {
            float cosine=dot(normalizesafe(from),normalizesafe(to));
            if(cosine>=1f) return Unity.Mathematics.quaternion.identity;
            float3 axis;
            if(cosine<=-1f)
            {
                axis=cross(from,new float3(1,0,0));
                if(lengthsq(axis)<1e-10f) axis=cross(from,new float3(0,1,0));
                return new quaternion(new float4(normalizesafe(axis),0f));
            }
            axis=normalizesafe(cross(from,to));
            float half=acos(cosine)*0.5f;
            return new quaternion(new float4(axis*sin(half),cos(half)));
        }

        static float3 Project(float3 p,float3 anchor,float span)
        {
            float3 d=p-anchor;
            float sq=lengthsq(d);
            return sq<=ProjectionThreshold ? anchor : anchor+d/sqrt(sq)*span;
        }

        // SWING33-V/W，中点 +/- (半高 - 首端半径)，保留负半长。类型 2 的第二端
        // 过长裁剪按 0xd772e..0xd773a 使用已经裁过的第一端长度。
        Collider Build(SwingRig.StaticBone b)
        {
            Pose t=Input[b.node];
            float scale=cmin(t.scale);
            var d=b.shape;
            var s=new Collider{mask=d.collisionMask,ra=d.float_A*scale,rb=d.float_B*scale};
            float3 center=t.position+rotate(t.rotation,d.vector3_A*scale);
            switch(d.type)
            {
                case 0: s.sphere=true; s.a=s.b=center; s.rb=s.ra; break;
                case 1:
                    float3 delta=default;
                    delta[(int)d.vector3_B.x]=d.vector3_B.y*0.5f*scale-s.ra;
                    delta=rotate(t.rotation,delta);
                    s.a=center-delta;
                    s.b=center+delta;
                    break;
                case 2:
                    s.a=t.position;
                    s.b=Input[b.parent].position;
                    float3 ab=s.b-s.a;
                    float span=length(ab);
                    float2 trim=max(d.vector3_A.xy,0f)*scale;
                    if(span>0.01f && any(trim>0f))
                    {
                        float excess=csum(trim)-span;
                        if(excess>0)
                        {
                            trim.x-=trim.x*excess/csum(trim);
                            trim.y-=trim.y*excess/csum(trim);
                        }
                        s.a+=ab/span*trim.x;
                        s.b-=ab/span*trim.y;
                    }
                    break;
                case 4: s.mask=0; break;
                default: throw new InvalidDataException("不支持的静态碰撞体 "+d.type);
            }
            s.axis=s.b-s.a;
            s.axisSq=lengthsq(s.axis);
            // Bound the exact expression a + t*(b-a), including rounding at t=1.
            float3 end=s.a+s.axis;
            s.lo=min(s.a,end);
            s.hi=max(s.a,end);
            s.radiusBound=abs(s.ra)+abs(s.rb);
            return s;
        }

        static float Fraction(float3 p,float3 a,float3 d)
        {
            float t=dot(p-a,d);
            return t<=0f ? 0f : t>=lengthsq(d) ? 1f : t/lengthsq(d);
        }

        // t is clamped to [0,1]. Both weighted radii are bounded by their
        // absolute endpoint values. Only reject on strict separation of one axis.
        static bool Separated(float3 c,float radius,in Collider body)
        {
            float bound=abs(radius)+body.radiusBound;
            float limit=bound*bound;
            float x=c.x<body.lo.x ? body.lo.x-c.x : c.x-body.hi.x;
            if(x>0f && x*x>limit)return true;
            float y=c.y<body.lo.y ? body.lo.y-c.y : c.y-body.hi.y;
            if(y>0f && y*y>limit)return true;
            float z=c.z<body.lo.z ? body.lo.z-c.z : c.z-body.hi.z;
            return z>0f && z*z>limit;
        }

        static bool Contact(float3 center,float radius,in Collider body,out float3 contact,out float overlap)
        {
            contact=default;
            overlap=0;
            if(Separated(center,radius,body))return false;
            float3 d=body.axis;
            float along=dot(center-body.a,d);
            float t=along<=0f?0f:along>=body.axisSq?1f:along/body.axisSq;
            float3 near=body.a+t*d;
            float sum=radius+((1f-t)*body.ra+t*body.rb);
            float3 offset=center-near;
            float sq=lengthsq(offset);
            if(sq>sum*sum) return false;
            float distance=sqrt(sq);
            // A coincident centre has no radial direction. Use a perpendicular to the capsule axis.
            float3 normal=normalizesafe(offset,normalizesafe(cross(d,new float3(0,1,0)),new float3(1,0,0)));
            contact=near+normal*sum;
            overlap=sum-distance;
            return true;
        }

        // Burst d75e0:7697 / d7900:79b7. A follows the moving child, B the fixed anchor.
        // Apply the two trims in source order; the second denominator uses the trimmed first end.
        static void BoneEnds(ref float3 a,ref float3 b,float2 trim)
        {
            if(!any(trim>0f))return;
            float3 delta=b-a;
            float span=length(delta);
            if(span<=0.01f)return;
            float excess=csum(trim)-span;
            if(excess>0f)
            {
                trim.x-=trim.x*excess/csum(trim);
                trim.y-=trim.y*excess/csum(trim);
                trim=max(trim,0f);
            }
            float3 dir=delta/span;
            a+=dir*trim.x;
            b-=dir*trim.y;
        }

        // d3450:575c-5bb9 uses the same 0x13e36c cutoff on squared lengths and determinant.
        static void ClosestParameters(float3 u,float3 v,float3 w,out float s,out float t)
        {
            const float eps=1e-5f;
            float a=dot(u,u),e=dot(v,v);
            s=t=0f;
            if(a<=eps)
            {
                if(e>eps)t=saturate(dot(w,v)/e);
                return;
            }
            float c=dot(w,u);
            if(e<=eps){s=saturate(-c/a);return;}
            float b=dot(u,v),f=dot(w,v),den=a*e-b*b;
            if(den>eps)s=saturate((b*f-e*c)/den);
            t=(f+b*s)/e;
            if(t<0f){t=0f;s=saturate(-c/a);}
            else if(t>1f){t=1f;s=saturate((b-c)/a);}
        }

        // type 2 vs sphere (d5606) or two-ended shape (d575c). Rebuild from the
        // latest candidate after every hit. Both radii vary along their own axes.
        static bool BoneContact(float3 point,float3 anchor,SwingRig.Shape shape,float scale,
            in Collider body,out float3 contact,out float overlap)
        {
            contact=default;
            overlap=0f;
            float3 a=point,b=anchor;
            BoneEnds(ref a,ref b,max(shape.vector3_A.xy,0f)*scale);
            float ra=shape.float_A*scale,rb=shape.float_B*scale;
            float3 u=b-a,v=body.b-body.a;
            float bound=(length(u)+2f*max(ra,rb))*0.5f*1.1f;
            bound+=body.sphere ? body.ra*1.1f : (length(v)+2f*max(body.ra,body.rb))*0.5f*1.1f;
            if(lengthsq((b+(a-b)*0.5f)-(body.b+(body.a-body.b)*0.5f))>bound*bound)return false;

            float s,t;
            if(body.sphere){s=Fraction(body.a,a,u);t=0f;}
            else ClosestParameters(u,v,a-body.a,out s,out t);
            float3 near=body.a+v*t;
            float3 delta=(body.sphere && s==1f ? b : a+u*s)-near;
            float sum=((1f-s)*ra+s*rb)+((1f-t)*body.ra+t*body.rb);
            float sq=lengthsq(delta);
            if(sq>sum*sum)return false;
            float distance=sqrt(sq);
            float3 normal=distance>1e-5f ? delta/distance : default;
            contact=near+normal*sum;
            overlap=sum-distance;
            return true;
        }

        // SWING33-X/Y/Z 的顺序掩码、最近点、接触和骨长重投影。每次命中更新形状。
        void Resolve(Segment s,bool measure)
        {
            var shape=s.child.shape;
            if(shape.type==4 || s.eligibleCount==0) return;
            float scale=cmin(Input[s.child.node].scale);
            bool segment=shape.type==2;
            float3 offset=segment ? default : rotate(s.candidate,shape.vector3_A*scale);
            for(int i=0;i<s.eligibleCount;i++)
            {
                ref readonly var body=ref colliders[s.eligible[i]];
                float3 contact;
                float overlap;
                bool hit=segment
                    ? BoneContact(s.point,s.anchor,shape,scale,body,out contact,out overlap)
                    : Contact(s.point+offset,shape.float_A*scale,body,out contact,out overlap);
                if(!hit)continue;
                if(measure)
                {
                    if(overlap>0f) ResidualCount++;
                    if(overlap>MaxOverlap) { MaxOverlap=overlap; MaxOverlapBone=s.child.name; }
                }
                else
                {
                    // Contact is a world-space collider centre, not the child pivot.
                    float3 pivot=contact-offset;
                    s.point=s.child.dynamicType==0 ? Project(pivot,s.anchor,s.length) : pivot;
                    Contacts++;
                }
            }
        }

        // SWING25 的力学参数归属，默认管理分支的全局风、附加力为零，权重均为一。
        // O = Hips.localPosition * (1 - current.rootWeight)，历史在去根补偿空间保存。
        void Predict(Segment s)
        {
            var b=s.current;
            var c=s.child;
            Pose parent=solved[b.node], child=Input[c.node];
            s.cancel=Input[source.hips].local*(1f-b.rootWeight);
            s.anchor=parent.position;
            s.rest=parent.rotation;
            float3 start=s.anchor-s.cancel;
            float3 local=child.local*parent.scale;
            s.length=length(local);
            s.axis=s.length>1e-5f ? local/s.length : new float3(1,0,0);
            float3 axis=rotate(s.rest,s.axis);
            float3 target=start+rotate(s.rest,local);
            float3 p=history ? s.previous : target;
            float pendulum=0f;
            if(c.pendulum>1e-5f && c.pendulumRange>1e-5f)
            {
                if(c.dynamicType==0)
                {
                    float ratio=abs(dot(p,target))/(length(p)*length(target));
                    float excess=ratio-(1f-c.pendulumRange);
                    if(excess>0f) pendulum=(1f/c.pendulumRange)*excess*c.pendulum;
                }
                else pendulum=(1f-min(length(target-p)*10f,c.pendulumRange)/c.pendulumRange)*c.pendulum;
            }
            float retain=1f-c.damping;
            float3 force=(c.dynamicType==0 ? axis : target-p)*(c.stiffness-pendulum);
            force+=(target-p)*(retain*retain);
            // d7 9C8C25..9C8D5A: self position and gate, child wind, inverse root.
            if(Wind!=null) force+=Wind.Force(parent.position,b.useWindGlobalForce!=0,c.wind,b.node);
            force.y-=c.mass*GravityScale;
            if(history) force+=s.velocity*c.spring;
            if(b.dynamicType==1)
            {
                float3 localForce=rotate(inverse(s.rest),force);
                localForce.y+=sign(localForce.y)*abs(localForce.x)*c.axisAddXToY;
                localForce.z+=sign(localForce.z)*abs(localForce.x)*c.axisAddXToZ;
                force=rotate(s.rest,localForce);
            }
            s.velocity=force*(integrationDelta*StepScale);
            s.point=p+s.velocity+s.cancel;
            s.candidate=s.rest;
            if(c.dynamicType==0)
            {
                s.candidate=mul(Align(axis,s.point-s.anchor),s.rest);
                s.point=Project(s.point,s.anchor,s.length);
            }
            Resolve(s,false);
        }

        // 链拓扑、半径、环闭合和邻接平滑来自 ActorSwingChain，调用序见 SWING06/07。
        // 有效非空链的几何投影是参考实现路径，未取得同版本完整链的运行时真值。
        void ChainContactsFor(Ring ring)
        {
            int count=ring.segments.Length;
            int pairs=ring.layer.around!=0 ? count : count-1;
            for(int i=0;i<pairs;i++)
            {
                Segment a=ring.segments[i], b=ring.segments[(i+1)%count];
                float3 u=b.point-a.point;
                float uu=dot(u,u);
                float3 end=a.point+u;
                float3 low=min(a.point,end),high=max(a.point,end);
                for(int j=0;j<a.eligibleCount;j++)
                {
                    ref readonly var body=ref colliders[a.eligible[j]];
                    if((body.mask&a.collisionMask&b.collisionMask)==0) continue;
                    // q = a + t*u with t in [0,1]. Both closest-point tests
                    // stay in these bounds. Refresh immediately after a hit.
                    float bound=abs(ring.layer.radius)+body.radiusBound;
                    float limit=bound*bound;
                    float gap=low.x>body.hi.x ? low.x-body.hi.x : body.lo.x-high.x;
                    if(gap>0 && gap*gap>limit)continue;
                    gap=low.y>body.hi.y ? low.y-body.hi.y : body.lo.y-high.y;
                    if(gap>0 && gap*gap>limit)continue;
                    gap=low.z>body.hi.z ? low.z-body.hi.z : body.lo.z-high.z;
                    if(gap>0 && gap*gap>limit)continue;
                    float3 v=body.axis, w=a.point-body.a;
                    float vv=body.axisSq, uv=dot(u,v);
                    float det=uu*vv-uv*uv;
                    float t=det>0 ? saturate((dot(w,v)*uu-dot(w,u)*uv)/det) : 0;
                    float3 q=a.point+u*Fraction(body.a+v*t,a.point,u);
                    t=Fraction(q,body.a,v);
                    q=a.point+u*Fraction(body.a+v*t,a.point,u);
                    if(!Contact(q,ring.layer.radius,body,out float3 contact,out _)) continue;
                    float3 normal=normalizesafe(u);
                    float3 diff=contact-a.point;
                    float3 offset=diff-normal*dot(diff,normal);
                    a.point=Project(a.point+offset,a.anchor,a.length);
                    b.point=Project(b.point+offset,b.anchor,b.length);
                    u=b.point-a.point;uu=dot(u,u);end=a.point+u;
                    low=min(a.point,end);high=max(a.point,end);
                    ring.pinned[i]=ring.pinned[(i+1)%count]=true;
                    ChainContacts++;
                }
            }
        }

        void ProcessRing(Ring ring)
        {
            Array.Clear(ring.pinned,0,ring.pinned.Length);
            ChainContactsFor(ring);
            if(ring.layer.around==0 || ring.layer.smoothing<1e-5f) return;
            int n=ring.segments.Length;
            if(!history)
            {
                ring.perimeter=0;
                for(int i=0;i<n;i++)
                    ring.perimeter+=distance(Input[ring.segments[i].child.node].position,Input[ring.segments[(i+1)%n].child.node].position);
            }
            float3 center=default;
            for(int i=0;i<n;i++)
            {
                var a=ring.segments[(i+n-1)%n];
                var b=ring.segments[(i+1)%n];
                var p=ring.segments[i].point;
                ring.smooth[i]=p+((a.point-p)+(b.point-p))*0.5f*ring.layer.smoothing;
                center+=ring.smooth[i];
            }
            center/=n;
            float perimeter=0;
            for(int i=0;i<n;i++) perimeter+=distance(ring.smooth[i],ring.smooth[(i+1)%n]);
            for(int i=0;i<n;i++)
            {
                // d2130: both ends of a hit edge retain their first-pass positions
                // after perimeter expansion and before the second contact pass.
                if(ring.pinned[i]) continue;
                var s=ring.segments[i];
                float3 p=ring.smooth[i];
                if(perimeter>0 && perimeter<ring.perimeter) p=center+(p-center)*(ring.perimeter/perimeter);
                s.point=Project(p,s.anchor,s.length);
                Resolve(s,false);
            }
            ChainContactsFor(ring);
        }

        // Recheck the final (constrained) orientation. Resolve against the sphere
        // swept by the rotating centre, retaining all joint and reference limits.
        static quaternion Constrain(Segment s,quaternion q,quaternion reference)
        {
            var b=s.current;
            if (b.limitInfo.useLimit==1)
            {
                float3 a=Angles(mul(inverse(s.rest),q));
                a=max(b.limitInfo.Low,min(b.limitInfo.High,a));
                q=mul(s.rest,Unity.Mathematics.quaternion.EulerZXY(radians(a)));
                if (b.reference>=0)
                {
                    float3 r=Angles(reference);
                    a=Angles(q);
                    a=select(a,min(a,r),b.refMax!=0);
                    a=select(a,max(a,r),b.refMin!=0);
                    q=Unity.Mathematics.quaternion.EulerZXY(radians(a));
                }
            }
            return normalize(q);
        }

        float Worst(float3 center,float radius,Segment segment,out float3 near,out float sum)
        {
            float worst=0f;
            near=default;
            sum=0;
            for(int i=0;i<segment.eligibleCount;i++)
            {
                ref readonly var body=ref colliders[segment.eligible[i]];
                if(Separated(center,radius,body))continue;
                float3 d=body.axis;
                float along=dot(center-body.a,d);
                float t=along<=0f?0f:along>=body.axisSq?1f:along/body.axisSq;
                float3 p=body.a+t*d;
                float r=radius+((1-t)*body.ra+t*body.rb);
                float sq=lengthsq(p-center);
                if(sq>=r*r) continue;
                float depth=r-sqrt(sq);
                if(depth>worst) { worst=depth;near=p;sum=r; }
            }
            return worst;
        }

        quaternion Refine(Segment s,quaternion q,float3 childLocal,quaternion reference)
        {
            var shape=s.child.shape;
            if(shape.type!=0 || s.eligibleCount==0) return q;
            float scale=cmin(Input[s.child.node].scale);
            float3 lever=childLocal+shape.vector3_A*scale;
            float radius=shape.float_A*scale;
            float3 delta=rotate(q,lever);
            float depth=Worst(s.anchor+delta,radius,s,out float3 near,out float sum);
            for(int step=0;step<6 && depth*depth>ProjectionThreshold;step++)
            {
                float3 normal=near-s.anchor;
                float n=length(normal), span=length(lever);
                if(n*n<=ProjectionThreshold || span*span<=ProjectionThreshold) break;
                normal/=n;
                // The capsule centreline parameter is fixed only within this iteration.
                float axial=clamp((n*n+span*span-sum*sum)/(2*n),-span,span);
                float3 tangent=delta-normal*dot(normal,delta);
                float3 target=normal*axial+normalizesafe(tangent)*sqrt(max(0,span*span-axial*axial));
                quaternion candidate=Constrain(s,mul(Align(delta,target),q),reference);
                float3 next=rotate(candidate,lever);
                float residual=Worst(s.anchor+next,radius,s,out near,out sum);
                if(residual>=depth) break;
                q=candidate;
                delta=next;
                depth=residual;
            }
            return q;
        }

        void Commit(Segment s)
        {
            var b=s.current;
            var c=s.child;
            Pose parent=solved[b.node], child=Input[c.node];
            if(c.dynamicType==0)
            {
                quaternion q=mul(Align(rotate(s.candidate,s.axis),s.point-s.anchor),s.candidate);
                var reference=b.reference>=0 ? solved[b.reference].rotation : Unity.Mathematics.quaternion.identity;
                q=Constrain(s,q,reference);
                parent.rotation=Refine(s,q,child.local*parent.scale,reference);
                parent.localRotation=mul(inverse(solved[b.parent].rotation),parent.rotation);
                Rotation[b.node]=parent.localRotation;
                if(measureResiduals) MaxAngle=max(MaxAngle,degrees(2f*acos(saturate(abs(dot(s.rest,parent.rotation))))));
                solved[b.node]=parent;
                child.position=s.anchor+rotate(parent.rotation,child.local*parent.scale);
            }
            else
            {
                float3 local=rotate(inverse(parent.rotation),s.point-s.anchor)/parent.scale;
                float3 delta=local-child.local;
                if(c.limitInfo.useLimit==1)
                    delta=max(c.limitInfo.Low*0.001f,min(c.limitInfo.High*0.001f,delta));
                if(measureResiduals) MaxSlide=max(MaxSlide,length(delta));
                child.local+=delta;
                Translation[c.node]=child.local;
                child.position=s.anchor+rotate(parent.rotation,child.local*parent.scale);
            }
            child.rotation=mul(parent.rotation,child.localRotation);
            if(!all(isfinite(child.position)) || !all(isfinite(parent.rotation.value)) || !all(isfinite(s.velocity)))
                throw new InvalidDataException("非有限物理状态 "+b.name);
            solved[c.node]=child;
            s.point=child.position;
            s.candidate=parent.rotation;
            s.previous=child.position-s.cancel;
            if(measureResiduals) Resolve(s,true);
        }

        public void Step()
        {
            Array.Copy(Input,solved,Input.Length);
            foreach(var driver in source.quartz) Drive(driver);
            MaxAngle=MaxOverlap=MaxSlide=0;
            Contacts=ChainContacts=ResidualCount=0;
            MaxOverlapBone=null;
            bool changedMasks=!history;
            for(int i=0;i<colliders.Length;i++){
                var body=Build(source.statics[i]);
                changedMasks|=body.mask!=colliders[i].mask;
                colliders[i]=body;
            }
            // A mask change, reset or first step rebuilds the affected ordered
            // lists. Positions, taper, scales and bounds are rebuilt every step.
            foreach(var s in segments){
                int mask=s.child.shape.collisionMask;
                if(!changedMasks && mask==s.collisionMask)continue;
                s.collisionMask=mask;
                s.eligibleCount=0;
                for(int i=0;i<colliders.Length;++i)
                    if((colliders[i].mask&mask)!=0)s.eligible[s.eligibleCount++]=i;
            }
            for(int i=0;i<segments.Length;)
            {
                int end=i+1, depth=segments[i].current.depth;
                while(end<segments.Length && segments[end].current.depth==depth) end++;
                for(int j=i;j<end;j++) Predict(segments[j]);
                foreach(var r in rings) if(r.layer.depth==depth) ProcessRing(r);
                for(int j=i;j<end;j++) Commit(segments[j]);
                i=end;
            }
            Wind?.Commit();
            history=true;
        }
    }
}
#endif
