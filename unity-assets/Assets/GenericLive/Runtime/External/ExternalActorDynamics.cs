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
    // Bind the external live-physics/1 Transform identities to the same native
    // main-thread ActorSwing solver used in M4. No worker or delayed output.
    sealed class ExternalActorDynamics
    {
        readonly Transform[] nodes;
        readonly Transform root;
        readonly Action<double> sample;
        readonly int[] sampled, restore;
        readonly Vector3[] restPos;
        readonly Quaternion[] restRot;
        readonly ActorSwingSolver solver;
        readonly Body[] body;
        int previous=-1;
        // Source time step in ActorSwingSolver; follow the solver at display-independent tick boundaries.
        const double Dt=0.01667;
        static quaternion Q(Quaternion q) => new quaternion(q.x,q.y,q.z,q.w);
        static float3 V(JToken v) => new float3((float)v["x"],(float)v["y"],(float)v["z"]);
        static int Depth(Transform t)
        {
            int n=0;
            while (t) { n++; t=t.parent; }
            return n;
        }

        sealed class Body
        {
            public int node, reference=-1, order;
            public float factor;
            public float3 coefficient, low, high;
            public float[] curve;
            public double rate,begin;
            public Quaternion Evaluate(Transform[] actors,double t)
            {
                if (reference<0)
                {
                    double f=Math.Max(0,Math.Min(curve.Length-1,(t-begin)*rate));
                    int k=(int)f;
                    var e=actors[node].localEulerAngles;
                    e.x=factor*Mathf.LerpUnclamped(curve[k],curve[Math.Min(k+1,curve.Length-1)],(float)(f-k));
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
                return Quaternion.Euler((Vector3)(math.clamp(a,low,high)*coefficient*Mathf.Rad2Deg));
            }
        }

        public ExternalActorDynamics(JObject pack,Transform[] nodes,Transform root,Action<double> sample)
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
            source.chains=swing["chain_layers"].Where(x=>(int)x["active"]!=0).Select(x=>{
                int[] chain=x["nodes"].Select(Id).ToArray();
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
            body=drivers["body"].Select(x=>{
                var driver=new Body {node=Id(x["node"])};
                var settings=x["setting"];
                string kind=(string)x["kind"];
                if (kind=="Rotation")
                {
                    driver.reference=Id(x["reference_node"]);
                    driver.order=(int)settings["rotationOrder"];
                    driver.coefficient=V(settings["coefficient"]);
                    driver.low=V(settings["limitMin"]); driver.high=V(settings["limitMax"]);
                }
                else
                {
                    // Same Humanoid DOF conversion as physics-quartz/body-math.mjs.
                    float degrees=kind=="Hand" ? -66 : kind=="Arm" ? -90 : kind=="UpLeg" ? -60 :
                        throw new InvalidDataException("Unsupported muscle driver "+kind);
                    driver.factor=degrees*(float)settings["coefficient"];
                    var curve=pack["muscles"][x["muscle_index"].ToString()];
                    driver.curve=curve["values"].ToObject<float[]>();
                    driver.rate=(double)curve["rate"];driver.begin=(double)curve["begin"];
                }
                return driver;
            }).ToArray();
            solver=new ActorSwingSolver(source);
            var used=new HashSet<int>{source.hips};
            foreach(var b in source.bones){used.Add(b.node);used.Add(b.parent);}
            foreach(var s in source.statics){used.Add(s.node);used.Add(s.parent);}
            foreach(var d in source.quartz){used.Add(d.node);used.Add(d.parent);used.Add(d.reference);}
            sampled=used.Where(i=>i>=0).ToArray();
            restore=solver.RotationNodes.Concat(solver.TranslationNodes).Concat(body.Select(d=>d.node)).Distinct().ToArray();
            restPos=restore.Select(i=>nodes[i].localPosition).ToArray();
            restRot=restore.Select(i=>nodes[i].localRotation).ToArray();
            Debug.Log($"[CastPhysics] {root.name} segments={solver.SwingCount+solver.SlideCount} colliders={source.statics.Length} chainLayers={source.chains.Length} body={body.Length} skirt={source.quartz.Length}");
        }
        void Input(double t,bool drivers)
        {
            for(int i=0;i<restore.Length;i++) nodes[restore[i]].SetLocalPositionAndRotation(restPos[i],restRot[i]);
            sample(t);
            if(drivers) foreach(var item in body) nodes[item.node].localRotation=item.Evaluate(nodes,t);
        }
        void Step(double t)
        {
            Input(t,true);
            var inverse=Quaternion.Inverse(root.rotation);
            foreach(int i in sampled)
            {
                var n=nodes[i];
                solver.Input[i]=new ActorSwingSolver.Pose {position=root.InverseTransformPoint(n.position),
                    local=n.localPosition,localRotation=Q(n.localRotation),rotation=Q(inverse*n.rotation),scale=n.lossyScale};
            }
            solver.Step();
        }
        public void Evaluate(double t,bool enabled)
        {
            if(!enabled)
            {
                if (previous>=0) solver.Reset();
                previous=-1; Input(t,false);return;
            }
            int target=(int)Math.Round(Math.Max(0,t)/Dt);
            if(previous<0 || target<previous || target-previous>ActorSwingSolver.LeadFrames)
            {
                solver.Reset();
                previous=Math.Max(0,target-ActorSwingSolver.LeadFrames)-1;
            }
            while(previous<target) Step(++previous*Dt);
            Input(t,true);
            foreach(int i in solver.RotationNodes)
            {
                float4 q=solver.Rotation[i].value;
                nodes[i].localRotation=new Quaternion(q.x,q.y,q.z,q.w);
            }
            foreach(int i in solver.TranslationNodes) nodes[i].localPosition=solver.Translation[i];
        }
    }
}
#endif
