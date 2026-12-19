#if !UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using Unity.Mathematics;
using UnityEngine;

namespace TrueLive.Replay
{
    // Bind the live-physics/1 Transform identities to the same native
    // fixed-step solver used in M4. Workers touch only their own captured state.
    sealed class GenericActorDynamics
    {
        readonly Transform[] nodes;
        readonly Transform root;
        readonly Func<double,double> sample;
        readonly int[] sampled, restore;
        readonly Vector3[] restPos;
        readonly Quaternion[] restRot;
        readonly ActorSwingSolver solver;
        readonly Body[] body;
        readonly SwingPlayback playback;
        readonly Action<int> captureStep;
        double capturedAt;
        readonly LiveSongConfig.IntegrationClock clock=new LiveSongConfig.IntegrationClock(ActorSwingSolver.FixedDelta);
        static quaternion Q(Quaternion q) => new quaternion(q.x,q.y,q.z,q.w);
        static float3 V(JToken v) => new float3((float)v["x"],(float)v["y"],(float)v["z"]);
        static int Depth(Transform t)
        {
            int n=0;
            while (t) { n++; t=t.parent; }
            return n;
        }

        // Transform depth includes static locators. An ActorSwingChain layer couples
        // endpoint predictions from the same simulation step, even when their
        // static mount hierarchies are of different lengths. Keep all parent -> child
        // differences exactly one and preserve every original slot unless a ring
        // requires it to move. Commit no component earlier than its deepest mount.
        static void AlignChainLayers(Dictionary<int,SwingRig.Bone> bones,int[][] layers)
        {
            if(layers.All(row=>row.Length>0 && row.All(n=>bones[n].depth==bones[row[0]].depth)))return;
            var edges=bones.Keys.ToDictionary(n=>n,n=>new List<(int to,int offset)>());
            void Link(int a,int b,int step)
            {
                edges[a].Add((b,step));
                edges[b].Add((a,-step));
            }
            foreach(var b in bones.Values)
                if(b.child>=0)Link(b.node,b.child,1);
            foreach(var row in layers)
            {
                if(row.Length==0)throw new InvalidDataException("Empty active swing layer");
                for(int i=1;i<row.Length;i++)Link(row[0],row[i],0);
            }
            var offset=new Dictionary<int,int>();
            var queue=new Queue<int>();
            int moved=0;
            foreach(var root in bones.Keys)
            {
                if(offset.ContainsKey(root))continue;
                var members=new List<int>();
                int origin=bones[root].depth;
                offset.Add(root,0);
                queue.Enqueue(root);
                while(queue.Count!=0)
                {
                    int n=queue.Dequeue();
                    members.Add(n);
                    origin=Math.Max(origin,bones[n].depth-offset[n]);
                    foreach(var edge in edges[n])
                    {
                        int value=offset[n]+edge.offset;
                        if(offset.TryGetValue(edge.to,out int known))
                        {
                            if(known!=value)throw new InvalidDataException("Conflicting swing layer "+bones[edge.to].name);
                            continue;
                        }
                        offset.Add(edge.to,value);
                        queue.Enqueue(edge.to);
                    }
                }
                foreach(int n in members)
                {
                    int rank=origin+offset[n];
                    if(rank!=bones[n].depth)moved++;
                    bones[n].depth=rank;
                }
            }
            Debug.Log($"[SwingLayers] active={layers.Length} realigned={moved} bones={bones.Count}");
        }

        internal sealed class Body
        {
            public int node, reference=-1, order, decompose, compose;
            public float factor;
            public float3 coefficient, low, high;
            public float[] curve;
            public double rate,begin;
            double start,stop;
            SourceScalarCurve stream;
            internal static Body Muscle(int node,string kind,float coefficient,float[] values,double rate,double begin,
                                        SwingRig.MuscleTrack track=null)
            {
                // Humanoid DOF conversion from physics-quartz/body-math.mjs.
                float degrees=kind=="Hand" ? -66 : kind=="Arm" ? -90 : kind=="UpLeg" ? -60 :
                    throw new InvalidDataException("Unsupported muscle driver "+kind);
                var result=new Body {node=node,factor=degrees*coefficient,curve=values,rate=rate,begin=begin};
                if(track!=null)
                {
                    result.start=track.start;
                    result.stop=track.stop;
                    if(track.times!=null && track.times.Length>0)
                    {
                        if(track.coefficients.Length!=4*track.times.Length) throw new InvalidDataException("Invalid muscle keys");
                        result.stream=new SourceScalarCurve {times=track.times,coefficients=track.coefficients};
                        return result;
                    }
                }
                if(values==null || values.Length==0 || !(rate>0)) throw new InvalidDataException("Invalid muscle curve");
                return result;
            }
            internal static Body Rotation(int node,int reference,JToken settings)
            {
                int order=(int)settings["rotationOrder"];
                int decompose=(int)settings["decomposeType"],compose=(int)settings["composeType"];
                var coefficient=V(settings["coefficient"]);
                // Only consume decompositions and axes backed by the original Calc branch.
                // Stereo projection roll uses a separate residual-twist calculation.
                if (reference<0 || order<0 || order>1 || (int)settings["connectionAxis"]!=0 ||
                    !(decompose==0 && (compose==3 || compose==0) ||
                      decompose==2 && compose==0 && coefficient.x==0))
                    throw new InvalidDataException($"Unsupported Quartz rotation node={node} ref={reference} order={order} decompose={decompose} compose={compose}");
                return new Body {node=node,reference=reference,order=order,coefficient=coefficient,
                    decompose=decompose,compose=compose,low=V(settings["limitMin"]),high=V(settings["limitMax"])};
            }
            static float3 StereoBend(float3 euler)
            {
                // ActorAnimationMathUtility.EulerToBendrollQuaternionInverse
                // uses EulerZXY(euler * Deg2Rad), projects the local X axis,
                // and returns angular components in degrees. Roll is masked at binding.
                var dir=Quaternion.Euler((Vector3)euler)*Vector3.right;
                return new float3(0,-2f*Mathf.Atan2(dir.z,1f+dir.x),2f*Mathf.Atan2(dir.y,1f+dir.x))*Mathf.Rad2Deg;
            }
            static Quaternion BendRoll(float3 angles)
            {
                // Calc passes the negated roll, pitch and yaw to the composer.
                float u=Mathf.Tan(-angles.y*.5f),v=Mathf.Tan(angles.z*.5f);
                float k=2f/(1f+u*u+v*v);
                var bend=Quaternion.FromToRotation(Vector3.right,new Vector3(k-1f,v*k,u*k));
                return Quaternion.Euler(angles.x*Mathf.Rad2Deg,0f,0f)*bend;
            }
            public Quaternion Evaluate(Transform[] actors,double t)
            {
                if (reference<0)
                {
                    if(stop>start) t=Math.Max(start,Math.Min(stop,t));
                    var e=actors[node].localEulerAngles;
                    if(stream!=null) e.x=factor*stream.Sample(t);
                    else
                    {
                        double f=Math.Max(0,Math.Min(curve.Length-1,(t-begin)*rate));
                        int k=(int)f;
                        e.x=factor*Mathf.LerpUnclamped(curve[k],curve[Math.Min(k+1,curve.Length-1)],(float)(f-k));
                    }
                    return Quaternion.Euler(e);
                }
                // body-math.mjs toEuler orders 0/1. Limits are applied in radians.
                Quaternion q=actors[reference].localRotation;
                float x=q.x,y=q.y,z=q.z,w=q.w;
                float3 a = order==0
                    ? new float3(Mathf.Atan2(2*(w*x+y*z),w*w-x*x-y*y+z*z),
                      Mathf.Asin(Mathf.Clamp(2*(w*y-x*z),-1,1)),Mathf.Atan2(2*(w*z+x*y),w*w+x*x-y*y-z*z))
                    : new float3(Mathf.Atan2(2*(w*x-y*z),w*w-x*x+y*y-z*z),
                      Mathf.Atan2(2*(w*y-x*z),w*w+x*x-y*y-z*z),Mathf.Asin(Mathf.Clamp(2*(w*z+x*y),-1,1)));
                if(decompose==2)a=StereoBend(a);
                var clamped=math.clamp(a,low,high)*coefficient;
                if(compose==0)return BendRoll(clamped);
                return Quaternion.Euler((Vector3)(clamped*Mathf.Rad2Deg));
            }
        }

        public GenericActorDynamics(JObject pack,Transform[] nodes,Transform root,Func<double,double> sample)
        {
            this.nodes=nodes; this.root=root; this.sample=sample;
            string[] ids=pack["nodeIds"].ToObject<string[]>();
            if ((string)pack["schema"]!="live-physics/1" || ids.Length!=nodes.Length)
                throw new InvalidDataException("Physics schema or node count mismatch");
            var index=ids.Select((id,i)=>(id,i)).ToDictionary(p=>p.id,p=>p.i);
            int Id(JToken token) => token==null || token.Type==JTokenType.Null ? -1 : index[(string)token];
            var swing=pack["swing"];
            var source=new SwingRig { schema=1,rigNodes=nodes.Length,hips=Array.FindIndex(nodes,t=>t.name=="Hips") };
            var byNode=new Dictionary<int,SwingRig.Bone>();
            var dynamicIds=new HashSet<int>(swing["entries"].Select(e=>Id(e["node"])));
            foreach (var e in swing["entries"])
            {
                var b=e["scalar_parameters"].ToObject<SwingRig.Bone>();
                if((int?)e["component_enabled_source"]==0) b.useWindGlobalForce=0;
                b.node=Id(e["node"]);
                b.name=(string)e["name"];
                b.parent=Id(e["direct_parent"]);
                b.depth=Depth(nodes[b.node]);
                if (nodes[b.node].name!=b.name || b.parent<0 || nodes[b.node].parent!=nodes[b.parent])
                    throw new InvalidDataException("Unmatched swing bone "+b.name);
                int child=Id(e["first_child"]);
                b.child=dynamicIds.Contains(child) ? child : -1;
                b.reference=Id(e["reference_node"]);
                b.shape=e["dynamic_collider_source"].ToObject<SwingRig.Shape>();
                b.limitInfo=e["limit_source"].ToObject<SwingRig.Limits>();
                b.refMin=V(e["reference_limit_source"]["min"]);
                b.refMax=V(e["reference_limit_source"]["max"]);
                byNode.Add(b.node,b);
            }
            var active=swing["chain_layers"].Where(x=>(int)x["active"]!=0).ToArray();
            var layerNodes=active.Select(x=>x["nodes"].Select(Id).ToArray()).ToArray();
            AlignChainLayers(byNode,layerNodes);
            var pending=byNode.Values.OrderBy(b=>b.depth).ToList();
            var ordered=new List<SwingRig.Bone>();
            while(pending.Count>0)
            {
                var next=pending.First(b=>b.depth==pending[0].depth &&
                    !pending.Any(other=>other.depth==b.depth && other.node==b.reference));
                pending.Remove(next);ordered.Add(next);
            }
            source.bones=ordered.ToArray();
            source.statics=swing["statics"].Where(x=>(int?)x["enabled"]!=0).Select(x=>new SwingRig.StaticBone {
                node=Id(x["node"]),parent=Id(x["parent"]),name=(string)x["name"],shape=x["source"].ToObject<SwingRig.Shape>()
            }).ToArray();
            source.chains=active.Select((x,i)=>{
                int[] chain=layerNodes[i];
                return new SwingRig.Chain {nodes=chain,depth=byNode[chain[0]].depth-1,around=(int)x["around"],
                    radius=(float)x["radius"],smoothing=(float)x["smoothing"]};
            }).ToArray();
            var drivers=swing["drivers"];
            source.quartz=drivers["skirts"].Select(x=>{
                int node=Id(x["node"]),r=Id(x["reference_node"]);
                var setting=x["setting"];
                var rotation=swing["nodes"][ids[r]]["q"];
                var d=new SwingRig.Driver { node=node,kind="Skirt",name=nodes[node].name,
                    parent=Array.IndexOf(nodes,nodes[node].parent),reference=r,
                    initial=new float4((float)rotation[0],(float)rotation[1],(float)rotation[2],(float)rotation[3]),
                    children=source.bones.Where(b=>b.parent==node).Select(b=>b.node).ToArray(),
                    innerCoefficient=V(setting["innerCoefficient"]),outerCoefficient=V(setting["outerCoefficient"]),
                    limitMin=V(setting["limitMin"]),limitMax=V(setting["limitMax"]) };
                for (int i=(bool)x["flip_y"] ? 1 : 2; i<=2; i++)
                {
                    d.innerCoefficient[i]*=-1;
                    d.outerCoefficient[i]*=-1;
                    float lo=d.limitMin[i];
                    d.limitMin[i]=-d.limitMax[i]; d.limitMax[i]=-lo;
                }
                return d;
            }).ToArray();
            int skirtDrivers=source.quartz.Length;
            string hairPath=LiveSongConfig.Current.actorHairPath;
            if(!string.IsNullOrWhiteSpace(hairPath))
            {
                var table=JObject.Parse(File.ReadAllText(hairPath));
                if((string)table["schema"]!="cast-hair/1" || (string)table["timeline"]!=LiveSongConfig.Current.timeline)
                    throw new InvalidDataException("Invalid hair driver table "+hairPath);
                var match=table["actors"].Single(x=>(string)x["motion"]==(string)pack["motion"] &&
                    x["nodeIds"].Values<string>().SequenceEqual(ids));
                var hair=new List<SwingRig.Driver>();
                var occupied=new HashSet<int>(source.quartz.Select(d=>d.node));
                foreach(var h in match["hair"])
                {
                    int node=Id(h["transformId"]);
                    int parent=(int)h["parent"],head=(int)h["head"],neck=(int)h["neck"];
                    if(node!=(int)h["node"] || node<0 || !occupied.Add(node) || byNode.ContainsKey(node) ||
                       (uint)parent>=nodes.Length || (uint)head>=nodes.Length || (uint)neck>=nodes.Length ||
                       nodes[node].name!=(string)h["name"] || nodes[node].parent!=nodes[parent] ||
                       (string)h["kind"]!="Hair")
                        throw new InvalidDataException("Invalid hair driver binding "+h["name"]);
                    var children=source.bones.Where(b=>b.parent==node).Select(b=>b.node).ToArray();
                    if(!new HashSet<int>(children).SetEquals(h["children"].Values<int>()))
                        throw new InvalidDataException("Invalid hair driver children "+nodes[node].name);
                    // The exporter applies the source ConvertToUnity axis and unit conversion once.
                    hair.Add(new SwingRig.Driver {
                        node=node,kind="Hair",name=nodes[node].name,parent=parent,head=head,neck=neck,
                        children=children,reference=-1,
                        headTranslateCoefficient=V(h["headTranslateCoefficient"]),
                        headTranslateLimitMin=V(h["headTranslateLimitMin"]),
                        headTranslateLimitMax=V(h["headTranslateLimitMax"]),
                        headRotateCoefficient=V(h["headRotateCoefficient"]),
                        headRotateLimitMin=V(h["headRotateLimitMin"]),
                        headRotateLimitMax=V(h["headRotateLimitMax"]),
                        neckRotateCoefficient=V(h["neckRotateCoefficient"]),
                        neckRotateLimitMin=V(h["neckRotateLimitMin"]),
                        neckRotateLimitMax=V(h["neckRotateLimitMax"])
                    });
                }
                source.quartz=source.quartz.Concat(hair).ToArray();
            }
            body=drivers["body"].Select(x=>{
                int node=Id(x["node"]);
                var settings=x["setting"];
                string kind=(string)x["kind"];
                if (kind=="Rotation")
                {
                    return Body.Rotation(node,Id(x["reference_node"]),settings);
                }
                else
                {
                    var curve=pack["muscles"][x["muscle_index"].ToString()];
                    return Body.Muscle(node,kind,(float)settings["coefficient"],curve["values"].ToObject<float[]>(),
                        (double)curve["rate"],(double)curve["begin"]);
                }
            }).ToArray();
            bool declaredEmpty=(int?)swing["component_count"]==0 && (int?)swing["solved_segments"]==0 &&
                swing["entries"] is JArray entries && entries.Count==0 &&
                swing["chain_layers"] is JArray layers && layers.Count==0 &&
                swing["statics"] is JArray statics && statics.Count==0;
            solver=new ActorSwingSolver(source,(float)clock.step,declaredEmpty,measureResiduals:false);
            if(clock.rate>0)Debug.Log(FormattableString.Invariant($"[CastClock] rate={clock.rate} step={clock.step:R} fixed={Time.fixedDeltaTime:R}"));
            playback=new SwingPlayback(solver);
            captureStep=Capture;
            var used=new HashSet<int>{source.hips};
            foreach(var b in source.bones){used.Add(b.node);used.Add(b.parent);}
            foreach(var s in source.statics){used.Add(s.node);used.Add(s.parent);}
            foreach(var d in source.quartz)
            {
                used.Add(d.node);used.Add(d.parent);
                if(d.kind=="Hair"){used.Add(d.head);used.Add(d.neck);}
                else used.Add(d.reference);
            }
            sampled=used.Where(i=>i>=0).ToArray();
            restore=solver.RotationNodes.Concat(solver.TranslationNodes).Concat(body.Select(d=>d.node)).Distinct().ToArray();
            restPos=restore.Select(i=>nodes[i].localPosition).ToArray();
            restRot=restore.Select(i=>nodes[i].localRotation).ToArray();
            Debug.Log($"[CastPhysics] {root.name} segments={solver.SwingCount+solver.SlideCount} colliders={source.statics.Length} chainLayers={source.chains.Length} body={body.Length} skirt={skirtDrivers} hair={source.quartz.Length-skirtDrivers}");
        }
        void Input(double t,bool drivers)
        {
            using var inputTime=SampleCost.Track(SamplePart.PoseInput);
            using(SampleCost.Track(SamplePart.Restore))
            for(int i=0;i<restore.Length;i++) nodes[restore[i]].SetLocalPositionAndRotation(restPos[i],restRot[i]);
            var motionTime=SampleCost.Track(SamplePart.Motion);
            double poseTime=sample(t);
            motionTime.Dispose();
            using(SampleCost.Track(SamplePart.Body))
            if(drivers) foreach(var item in body) nodes[item.node].localRotation=item.Evaluate(nodes,poseTime);
        }
        void Capture(int tick)
        {
            capturedAt=clock.TimeAt(tick);
            Input(capturedAt,true);
            var pass=ActorWindPass.Current;
            if(pass==null) solver.Wind=null;
            else
            {
                var wind=solver.Wind;
                if(wind==null)
                {
                    solver.Wind=wind=new SwingWindJob();
                    wind.BeginFrame();
                    pass.Register(root.name,wind);
                }
                wind.Begin(playback.Resets,tick,pass.Serial,pass.Published,root.position,Q(root.rotation),
                    root.lossyScale,(float)clock.step,clock.rate);
            }
            var inverse=Quaternion.Inverse(root.rotation);
            foreach(int i in sampled)
            {
                var n=nodes[i];
                solver.Input[i]=new ActorSwingSolver.Pose {position=root.InverseTransformPoint(n.position),
                    local=n.localPosition,localRotation=Q(n.localRotation),rotation=Q(inverse*n.rotation),scale=n.lossyScale};
            }
        }
        public void Evaluate(double t,bool enabled)
        {
            if(!enabled)
            {
                playback.Reset(); Input(t,false);return;
            }
            using(SampleCost.Track(SamplePart.Advance))
            {
                Begin(t);
                try { while(Pending) RunStep(false); }
                catch { Abort(); throw; }
            }
            Publish(t);
        }

        int previousReset,previousSteps,previousForces;
        bool advanced;
        internal bool Pending => playback.Pending;
        internal void Begin(double t)
        {
            previousReset=playback.Resets;
            previousSteps=solver.Wind?.WindSteps ?? 0;
            previousForces=solver.Wind?.Forces ?? 0;
            solver.Wind?.BeginFrame();
            advanced=playback.BeginAdvance(clock.TickAt(t));
        }

        // A single producer (main thread) owns the Unity pose, wind inputs,
        // sample counters and playback cursor. At most one step per slot is in flight.
        sealed class Worker : IDisposable
        {
            readonly System.Threading.AutoResetEvent start=new System.Threading.AutoResetEvent(false);
            readonly System.Threading.AutoResetEvent done=new System.Threading.AutoResetEvent(false);
            readonly System.Threading.Thread thread;
            readonly GenericActorDynamics owner;
            bool stopping;
            public Worker(GenericActorDynamics owner)
            {
                this.owner=owner;
                thread=new System.Threading.Thread(Execute){IsBackground=true,Name="Cast physics"};
                thread.Start();
            }
            void Execute()
            {
                for(;;)
                {
                    start.WaitOne();
                    if(stopping)return;
                    try{owner.Solve();}
                    catch(Exception e){owner.failure=e;}
                    finally{done.Set();}
                }
            }
            public void Dispatch()=>start.Set();
            public void Wait()=>done.WaitOne();
            public void Dispose()
            {
                stopping=true;start.Set();thread.Join();
                start.Dispose();done.Dispose();
            }
        }
        Worker worker;
        bool outstanding;
        Exception failure;
        long solveTicks,steps,workerSteps;
        void Solve()
        {
            long begin=System.Diagnostics.Stopwatch.GetTimestamp();
            solver.Step();
            solveTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-begin;
            steps++;
        }
        internal void RunStep(bool parallel)
        {
            playback.PrepareStep(captureStep);
            if(parallel)
            {
                worker??=new Worker(this);
                worker.Dispatch();
                outstanding=true;
                workerSteps++;
            }
            else
            {
                Solve();
                playback.CommitStep();
            }
        }
        internal void Join()
        {
            if(!outstanding)return;
            worker.Wait();
            outstanding=false;
            if(failure!=null)throw new InvalidOperationException("Actor solver failed",failure);
            playback.CommitStep();
        }
        internal void Abort()
        {
            if(outstanding){worker.Wait();outstanding=false;}
            failure=null;
            playback.Reset();
        }
        internal void Close(int slot)
        {
            if(worker!=null)
            {
                if(outstanding){worker.Wait();outstanding=false;}
                worker.Dispose();
                worker=null;
            }
            double ms=solveTicks*1000.0/System.Diagnostics.Stopwatch.Frequency;
            Debug.Log(FormattableString.Invariant($"[CastSteps] slot={slot} rate={clock.rate} steps={steps} parallel={workerSteps} warm={playback.Warmup} recovered={playback.Recovered} resets={playback.Resets} solverMs={ms:F5}"));
        }
        internal void Publish(double t)
        {
            var w=solver.Wind;
            bool trace=ActorWindPass.Trace;
            if(w!=null && (trace || previousReset!=playback.Resets || previousSteps==0 && w.WindSteps>0 ||
                           previousForces==0 && w.Forces>0))
            {
                var v=w.PeakForce;
                string bone=w.PeakNode<0 ? "none" : nodes[w.PeakNode].name;
                Debug.Log(FormattableString.Invariant($"[SwingWind] actor={root.name} discrete={w.Discrete} restarts={w.Discontinuities} solves={w.Steps} windSolves={w.WindSteps} jobTime={w.JobTime:R} time={t:R} serial={ActorWindPass.Current?.Serial ?? 0} forces={w.Forces} frameForces={w.Forces-previousForces} node={w.PeakNode} bone={bone} force={v.x:R},{v.y:R},{v.z:R}"));
            }
            // Capture writes the live pose. Step advances private solver arrays only.
            // Reuse the final input only if it was written at this exact instant.
            if(!advanced || capturedAt!=t)Input(t,true);
            using var publishTime=SampleCost.Track(SamplePart.Publish);
            foreach(int i in solver.RotationNodes)
            {
                float4 q=playback.Rotation(i).value;
                nodes[i].localRotation=new Quaternion(q.x,q.y,q.z,q.w);
            }
            foreach(int i in solver.TranslationNodes) nodes[i].localPosition=playback.Translation(i);
            if(trace) TracePose(t);
        }
        bool tracedNodes;
        void TracePose(double t)
        {
            // Short-window evidence only. Keep records below the editor log's long-line limit.
            for(int j=0;j<restore.Length;j+=48)
            {
                int count=Math.Min(48,restore.Length-j);
                if(!tracedNodes)
                {
                    string names=string.Join("|",restore.Skip(j).Take(count).Select(i=>i+"="+nodes[i].name));
                    Debug.Log($"[WindNodes] actor={root.name} offset={j} nodes={names}");
                }
                using var bytes=new MemoryStream(count*28);
                using var writer=new BinaryWriter(bytes);
                for(int n=j;n<j+count;n++)
                {
                    var tr=nodes[restore[n]];
                    var q=tr.localRotation;
                    var p=tr.position;
                    writer.Write(q.x);writer.Write(q.y);writer.Write(q.z);writer.Write(q.w);
                    writer.Write(p.x);writer.Write(p.y);writer.Write(p.z);
                }
                Debug.Log(FormattableString.Invariant($"[WindPose] actor={root.name} time={t:R} offset={j} qxyz={Convert.ToBase64String(bytes.ToArray())}"));
            }
            tracedNodes=true;
        }
    }
}
#endif
