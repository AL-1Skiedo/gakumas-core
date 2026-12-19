#if !UNITY_EDITOR
using System;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using NV=System.Numerics.Vector3;
using LF=Unity.Mathematics.float3;
using LQ=Unity.Mathematics.quaternion;
using LM=Unity.Mathematics.math;

#pragma warning disable 0649
namespace TrueLive.All001
{
    // Timeline Light anchors and generated Laser meshes share the normal stage draw queue.
    public static class StageDevices
    {
        static readonly bool traceAnchors=Environment.GetEnvironmentVariable("GENERIC_TRACE_ANCHORS")=="1";
        // HeadFace is the unoffset Head marker in CastTargetEvaluator.
        internal static Transform ActorBone(Transform[] rig,string marker)
        {
            string name=marker==LightProgram.HipsXZ?"Hips":marker=="HeadFace"?"Head":marker;
            return rig.SingleOrDefault(t=>t && t.name==name);
        }
        [Serializable] public sealed class ConstraintSource
        {
            public string go;
            public int slot;
            public float weight;
            [NonSerialized] public Func<double,Pose> sample;
        }
        [Serializable] public sealed class ProxyPosition
        {
            public float weight,sourceWeight;
            public bool[] axes;
            public Vector3 delta,rest;
            [NonSerialized] public Transform anchor;
            [NonSerialized] public Func<double,Pose> authored;
            public void Bind(string id)
            {
                anchor=GenericStage.Find(id);
                if(!anchor || axes==null || axes.Length!=3 || !(weight>=0 && weight<=1 && sourceWeight>=0 && sourceWeight<=1))
                    throw new System.IO.InvalidDataException("Invalid campus position proxy "+id);
                authored=GenericStage.PropAnchor(id);
            }
            public Vector3 Project(Vector3 bone,double time)
            {
                // Sample the unconstrained transform, never feed the last constrained result back.
                var current=authored(time).position;
                var parent=anchor.parent;
                var from=parent?parent.InverseTransformPoint(current):current;
                // Single nonzero source normalizes to 1. An empty-weight constraint uses local rest.
                var to=sourceWeight>0 ? (parent?parent.InverseTransformPoint(bone+delta):bone+delta) : rest;
                for(int i=0;i<3;i++) if(axes[i])from[i]=Mathf.Lerp(from[i],to[i],weight);
                return parent?parent.TransformPoint(from):from;
            }
        }
        [Serializable] public sealed class Cue
        {
            public string anchor,bone,id,authoredAnchor;
            public ProxyPosition proxyPosition;
            // JsonUtility constructs an empty inline object even on ordinary
            // scene (non-actor) cues. Only use a validated runtime binding.
            [NonSerialized] public ProxyPosition activeProxy;
            public int actor,controlTransform,useShadow;
            public bool emptyReference;
            public Vector3 anchorOffset,constraintOffset;
            public int[] constraintSlots;
            public ConstraintSource[] sceneConstraintSources;
            public float[] constraintWeights;
            [NonSerialized] public bool virtualRoot;
            bool ProjectHips => actor>=0 && bone==LightProgram.HipsXZ;
            [NonSerialized] float? markerHeight;
            [NonSerialized] Transform eyeCamera;
            public void BindActor(Transform[] rig,Camera camera)
            {
                virtualRoot=bone!=null && bone.StartsWith("VirtualActor_",StringComparison.Ordinal);
                if(ProjectHips)
                {
                    var marker=GenericStage.Find(anchor);
                    if(marker)markerHeight=marker.position.y;
                    else if(!string.IsNullOrEmpty(anchor))throw new System.IO.InvalidDataException($"Missing XZ marker {anchor} for {id}");
                }
                if(bone=="FocusedEye")
                {
                    // CampusVirtualActorController._binds names a driven marker, not a rig bone.
                    if(!camera || string.IsNullOrEmpty(anchor))
                        throw new System.IO.InvalidDataException($"Missing FocusedEye camera or marker for {id}");
                    eyeCamera=camera.transform;
                    target=ActorBone(rig,"Head");
                    return;
                }
                target=virtualRoot?rig.FirstOrDefault():ActorBone(rig,bone);
            }
            public Vector3 Center(NV[] origins,double seconds)
            {
                if(sceneConstraintSources!=null && sceneConstraintSources.Length>0)
                {
                    Vector3 position=Vector3.zero;
                    float total=0;
                    foreach(var input in sceneConstraintSources)
                    {
                        var point=input.slot>=0 ? GenericLightRig.V(origins[input.slot]) : input.sample(seconds).position;
                        position+=point*input.weight;
                        total+=input.weight;
                    }
                    return position/total+constraintOffset;
                }
                if(virtualRoot && origins!=null)return GenericLightRig.V(origins[actor]);
                if(constraintSlots==null || constraintSlots.Length==0)
                {
                    var p=target.position;
                    if(bone=="FocusedEye")
                    {
                        // FocusedEyeBoneResult.LateUpdate (0x2B46590), full correction weight.
                        // Sample after cast and director evaluation, before constraint and cue offsets.
                        float d=Mathf.Clamp01(Vector3.Dot(target.right,(eyeCamera.position-p).normalized));
                        p+=target.rotation*new Vector3(.1f*d-.05f,.05f,.09f);
                    }
                    if(ProjectHips)
                    {
                        var y=markerHeight ?? (origins!=null ? origins[actor].Y :
                            throw new System.IO.InvalidDataException($"Missing virtual actor origin for {id}"));
                        p=GenericLightRig.V(LightProgram.ProjectHipsXZ(new NV(p.x,p.y,p.z),y));
                    }
                    p+=constraintOffset; // Evaluate the source bone marker before its dependent proxy.
                    return activeProxy!=null?activeProxy.Project(p,seconds):p;
                }
                NV center=NV.Zero;
                float sum=0;
                for(int j=0;j<constraintSlots.Length;j++)
                {
                    center+=origins[constraintSlots[j]]*constraintWeights[j];
                    sum+=constraintWeights[j];
                }
                return GenericLightRig.V(center/sum)+constraintOffset;
            }
            public Color color;
            public float intensity,range,spotAngle,innerSpotAngleRatio,pitch,yaw,roll,distance,shadowStrength;
            public LightProgram.Placement time;
            [NonSerialized] public Transform target;
        }
        [Serializable] public sealed class Campus
        {
            public string id,lamp;
            public Cue[] clips;
            [NonSerialized] public LightProgram.Lamp source;
            [NonSerialized] public Quaternion q;
            [NonSerialized] public Vector3 p;
            [NonSerialized] public float weight;
            [NonSerialized] public bool castsShadow;
            [NonSerialized] public float mixedShadowStrength;
            // CampusLightMixerBehaviour.PrepareFrame 0x2A6F520 accumulates the authored
            // fields independently. No positive input is an unlit state, not a prefab fallback.
            public bool Sample(double seconds,NV[] origins)
            {
                float power=0,length=0,cone=0,ratio=0,pitch=0,yaw=0,roll=0,distance=0;
                Vector3 offset=Vector3.zero;
                NV rgb=NV.Zero;
                Cue selected=null;
                mixedShadowStrength=0;
                foreach(var c in clips)
                {
                    if(!c.time.Sample(seconds,out _,out double mix) || !(mix>0))continue;
                    float w=(float)mix;
                    power+=c.intensity*w;length+=c.range*w;
                    cone+=c.spotAngle*w;ratio+=c.innerSpotAngleRatio*w;
                    rgb+=new NV(c.color.r,c.color.g,c.color.b)*w;
                    pitch+=c.pitch*w;yaw+=c.yaw*w;roll+=c.roll*w;
                    distance+=c.distance*w;offset+=c.anchorOffset*w;
                    // CampusLightMixerBehaviour.PrepareFrame 0x2A6F520: +0x6c is additive;
                    // only the last positive input supplies the bit at +0x68.
                    mixedShadowStrength+=c.shadowStrength*w;
                    selected=c;
                }
                castsShadow=selected!=null && selected.useShadow!=0;
                source.color=rgb;source.intensity=power;source.length=length;
                source.cone=cone;source.inside=cone*ratio;
                weight=0;
                if(selected!=null && selected.controlTransform!=0)
                {
                    // CampusTransformAnchor.get_AnchorPosition returns zero for an unassigned reference.
                    Vector3 anchor=selected.target ? selected.Center(origins,seconds)+offset : Vector3.zero;
                    if(selected.actor>=0 && selected.bone==LightProgram.HipsXZ && traceAnchors)
                        Debug.Log($"[CampusXZ] t={seconds:R} cue={selected.id} hip={selected.target.position.ToString("F5")} offset={offset.ToString("F5")} anchor={anchor.ToString("F5")}");
                    Vector3 radial=Quaternion.AngleAxis(yaw,Vector3.up)*Quaternion.AngleAxis(pitch,Vector3.right)*Vector3.back;
                    p=anchor+radial*distance;
                    var euler=Quaternion.LookRotation(-radial.normalized,Vector3.up).eulerAngles;
                    euler.z=roll;q=Quaternion.Euler(euler);
                    weight=1;
                }
                return selected!=null;
            }
        }
        public static void Pose(LightProgram.Lamp l,Transform t)
        {
            var d=l.driver;
            if(d==null||d.weight<=0)return;
            t.SetPositionAndRotation(Vector3.Lerp(t.position,d.p,d.weight),Quaternion.Slerp(t.rotation,d.q,d.weight));
        }
        public static void Bind(LightProgram data,LiveContext ctx,string program)
        {
            // Unity may instantiate absent inline classes. Only a serialized three-axis
            // mask denotes a projection, including all-false axes and zero weights.
            // Match the original key count so a damaged projection cannot become identity.
            int declared=System.Text.RegularExpressions.Regex.Matches(program, @"""proxyPosition""\s*:").Count;
            int bound=0;
            int missing=0,unassigned=0;
            foreach(var d in data.campus??Array.Empty<Campus>())
            {
                d.source=data.lights.Single(l=>l.id==d.lamp);
                d.source.driver=d;
                foreach(var c in d.clips)
                {
                    c.activeProxy=null;
                    if(c.controlTransform==0)continue;
                    if(c.actor<0)c.target=GenericStage.Find(c.anchor);
                    else{
                        if(ctx.CastNodes!=null ? c.actor>=ctx.CastNodes.Length : c.actor!=0 || ctx.Rig==null)
                            throw new System.IO.InvalidDataException($"Missing actor {c.actor} for Campus cue {c.id}");
                        c.BindActor(ctx.CastNodes!=null?ctx.CastNodes[c.actor]:ctx.Rig.Nodes,ctx.MainCamera);
                        if(c.proxyPosition?.axes!=null && c.proxyPosition.axes.Length>0)
                        {
                            c.proxyPosition.Bind(c.authoredAnchor);
                            c.activeProxy=c.proxyPosition;
                            bound++;
                        }
                    }
                    if(c.sceneConstraintSources!=null && c.sceneConstraintSources.Length>0)
                    {
                        if((c.constraintSlots!=null && c.constraintSlots.Length>0) || !(c.sceneConstraintSources.Sum(s=>s.weight)>0))
                            throw new System.IO.InvalidDataException("Conflicting scene constraint sources "+c.id);
                        foreach(var s in c.sceneConstraintSources)
                        {
                            if(s.slot< -1 || s.weight<0 || string.IsNullOrEmpty(s.go) ||
                                (s.slot>=0 && (ctx.CastNodes==null || s.slot>=ctx.CastNodes.Length)))
                                throw new System.IO.InvalidDataException("Invalid scene constraint source "+c.id);
                            if(s.slot<0)s.sample=GenericStage.PropAnchor(s.go);
                        }
                    }
                    if(c.constraintSlots!=null && c.constraintSlots.Length>0 &&
                        (ctx.CastNodes==null || c.constraintWeights==null || c.constraintWeights.Length!=c.constraintSlots.Length ||
                         c.constraintSlots.Any(j=>j<0 || j>=ctx.CastNodes.Length) || !(c.constraintWeights.Sum()>0)))
                        throw new System.IO.InvalidDataException("Invalid position constraints for "+c.id);
                    if(!c.target && c.actor<0 && string.IsNullOrEmpty(c.anchor) && c.emptyReference){unassigned++;continue;}
                    if(!c.target)
                    {
                        // Older exports omit emptyReference for null PPtrs. Only declared targets are mandatory.
                        if(c.actor>=0 || !string.IsNullOrEmpty(c.anchor))
                            throw new System.IO.InvalidDataException($"Unresolved Campus target cue={c.id} lamp={d.lamp} actor={c.actor} bone={c.bone} anchor={c.anchor}");
                        missing++;
                        Debug.LogWarning($"[CampusAnchor] unresolved {c.id} lamp={d.lamp} actor={c.actor} bone={c.bone} anchor={c.anchor}");
                    }
                }
            }
            if(bound!=declared)
                throw new System.IO.InvalidDataException($"Campus position proxies declared={declared} bound={bound}");
            foreach(var track in data.laserTracks??Array.Empty<LightProgram.Track>())
            foreach(var c in track.clips)
            {
                if(c.mode!=0 || string.IsNullOrEmpty(c.target))continue;
                if(c.laserActor<=0)
                {
                    var anchor=GenericStage.PropAnchor(c.target);
                    c.laserGoal=time=>{var p=anchor(time).position;return new NV(p.x,p.y,p.z);};
                }
                else if(!string.IsNullOrEmpty(c.laserBone))
                {
                    int slot=c.laserActor-1;
                    var rig=ctx.CastNodes!=null && slot<ctx.CastNodes.Length?ctx.CastNodes[slot]:
                        slot==0 && ctx.Rig!=null?ctx.Rig.Nodes:null;
                    var t=rig==null?null:ActorBone(rig,c.laserBone);
                    if(!t)throw new System.IO.InvalidDataException("Unbound laser bone "+c.id);
                    c.laserGoal=time=>{var p=t.position;return new NV(p.x,p.y,p.z);};
                }
            }
            foreach(var d in data.lasers??Array.Empty<Laser>())d.Bind();
            Debug.Log($"[StageDevices] Campus={data.campus?.Length} missing={missing} lasers={data.lasers?.Length} tracks={data.laserTracks?.Length} unassigned={unassigned}");
        }
        public static void Sample(LightProgram data,LiveContext ctx,int frame,NV[] origins)
        {
            double t=LiveSongConfig.Seconds(frame);
            int active=0,lit=0;
            if(data.campus!=null)foreach(var d in data.campus)
                if(d.Sample(t,origins)){active++;if(d.source.intensity>0 && d.source.lit)lit++;}
            data.EvaluateLasers(t,ctx.MainCamera,origins);
            if(Application.isEditor && (active>0 || data.lasers?.Length>0))
                Debug.Log($"[StageDevices] f={frame} active={active} lit={lit} laserBeams={data.lasers?.Sum(x=>x.visible)}");
        }

        [Serializable] public sealed class Laser
        {
            public int address;
            public string root,h,v,beam,material;
            public string[] activationTracks;
            public LightProgram.Placement[] activation;
            NV initialPosition;
            System.Numerics.Quaternion inverse;
            bool initialBound;
            [NonSerialized] public int visible;
            Transform horizontal,vertical,lens;
            Mesh mesh;
            MeshRenderer renderer;
#if UNITY_EDITOR
            internal MeshRenderer ObservedRenderer => renderer;
#endif
            Vector3[] positions;
            Vector2[] uv,noise;
            Color[] colors;
            int[] indices;
            public void Bind()
            {
                horizontal=GenericStage.Find(h);vertical=GenericStage.Find(v);lens=GenericStage.Find(beam);
                if(!string.IsNullOrEmpty(root))
                {
                    var tr=GenericStage.Find(root);
                    if(!tr || !vertical)throw new System.IO.InvalidDataException("Missing laser pivot "+root);
                    var p=vertical.position;
                    var q=Quaternion.Inverse(tr.rotation);
                    initialPosition=new NV(p.x,p.y,p.z);
                    inverse=new System.Numerics.Quaternion(q.x,q.y,q.z,q.w);
                    initialBound=true;
                }
                mesh=GenericStage.Own(new Mesh{name="LiveLaser"});mesh.MarkDynamic();
                lens.gameObject.AddComponent<MeshFilter>().sharedMesh=mesh;
                renderer=lens.gameObject.AddComponent<MeshRenderer>();
                renderer.enabled=false;renderer.sharedMaterial=GenericStage.dynamicSurface(material);
                renderer.shadowCastingMode=ShadowCastingMode.Off;
                // Original UniversalForward is submitted by URP already. Extra
                // command-buffer draws would double its additive contribution.
                if(!GenericStage.OriginalLaser(renderer.sharedMaterial))
                    GenericTransparentDraw.Register(renderer,renderer.sharedMaterial,0);
                positions=new Vector3[240];colors=new Color[240];uv=new Vector2[240];noise=new Vector2[240];
                indices=new int[768];int k=0;
                for(int i=0;i<16;i++)for(int row=0;row<4;row++)for(int c=0;c<2;c++){
                    int b=i*15+row*3+c;
                    indices[k++]=b;indices[k++]=b+3;indices[k++]=b+1;
                    indices[k++]=b+1;indices[k++]=b+3;indices[k++]=b+4;
                }
            }
            // LiveLaser.LaserVertexJob.Execute (0x2af6148) calls UpdateCone for both cone
            // enums. The archived UpdateCone (0x2af6290) overwrites fullRandom before
            // reading it. No random state is advanced. Only the noise UV uses the clock.
            internal static class RandomCone
            {
                internal static void Validate(int kind,int count,int light,float angle,float length,float radius,string id)
                {
                    if(kind<0 || kind>2 || count>16 || (kind==2 &&
                       (count<1 || light<0 || light>4 || !(angle>=0 && angle<=179) ||
                        !(length>0 && length<float.PositiveInfinity && radius>0 && radius<float.PositiveInfinity))))
                        throw new NotSupportedException(id);
                }
                internal static LQ Roll(float? roll)
                {
                    if(!roll.HasValue)return LQ.identity;
                    float phase=roll.Value*LM.PI;
                    return LQ.RotateZ(phase+phase);
                }
                internal static LQ Facing(LQ lensRoll,float dx,float dz)
                {
                    float angle=(float)Math.Atan2(dx,dz);
                    return LM.mul(LM.inverse(lensRoll),LQ.AxisAngle(new LF(0,0,1),angle));
                }
                internal static LQ Rotation(LQ facing,int i,int count,float angle)
                {
                    float half=count>1 ? angle*.5f*(float)(Math.PI/180.0) : 0;
                    float radial=LM.sin(half);
                    float phase=((float)i/count)*LM.PI;
                    phase+=phase;
                    var dir=new LF(LM.cos(phase)*radial,LM.sin(phase)*radial,LM.cos(half));
                    return LM.mul(facing,LQ.LookRotation(dir,new LF(0,1,0)));
                }
                internal static LF Vertex(LQ rotation,int col,float t,float width,float length,float edge)
                {
                    float x=col*((width+width)*.5f)-width;
                    float z=t*length;
                    z+=(z*edge-z)*(LM.abs(x)/width);
                    return LM.mul(rotation,new LF(x,0,z));
                }
                internal static float Extent(int count,float angle,float radius)
                {
                    return LM.sin((count-1)*angle*.5f*(float)(Math.PI/180.0))+radius;
                }
            }

            void DrawRandomCone(LightProgram.Writer cue,double clock,NV rgb,float? roll,
                                float angle,float length,float radius,Camera camera,double seconds)
            {
                if(!initialBound || !camera || !GenericStage.OriginalLaser(renderer.sharedMaterial))
                    throw new System.IO.InvalidDataException("RandomCone requires device, camera and source shader "+cue.id);
                var device=GenericStage.Find(root);
                if(!device)throw new System.IO.InvalidDataException("Missing laser source root "+cue.id);
                var delta=device.position-camera.transform.position;
                var lensRoll=RandomCone.Roll(roll);
                lens.localRotation=new Quaternion(lensRoll.value.x,lensRoll.value.y,lensRoll.value.z,lensRoll.value.w);
                var facing=RandomCone.Facing(lensRoll,delta.x,delta.z);
                int n=cue.laserCount;
                float time=(float)clock,width=20*radius,edge=length/LM.sqrt(width*width+length*length);
                var lit=new Color(rgb.X>.004f?rgb.X:0,rgb.Y>.004f?rgb.Y:0,rgb.Z>.004f?rgb.Z:0,1);
                var report=traceAnchors && lens.gameObject.activeInHierarchy ? new string[n] : null;
                for(int i=0;i<n;i++)
                {
                    int k=cue.lightType==2?n-1-i:cue.lightType==3?Math.Abs(i-n/2):cue.lightType==4?n/2-Math.Abs(i-n/2):i;
                    float cycle=cue.lightOnTime+cue.lightOffTime;
                    bool on=cue.lightType==0 || !(cue.lightOffTime>LM.max(0f,time-k*cue.lightDelay)%cycle);
                    if(on)visible++;
                    var color=on?lit:Color.black;
                    var rotation=RandomCone.Rotation(facing,i,n,angle);
                    if(report!=null)
                    {
                        var q=rotation.value;
                        report[i]=FormattableString.Invariant($"{q.x:R},{q.y:R},{q.z:R},{q.w:R}");
                    }
                    float u=(time*cue.randomSpeed)%1+i*.0625f;
                    for(int j=0;j<=4;j++)for(int c=0;c<3;c++)
                    {
                        int b=i*15+j*3+c;
                        float t=j*.25f;
                        var p=RandomCone.Vertex(rotation,c,t,width,length,edge);
                        positions[b]=new Vector3(p.x,p.y,p.z);
                        colors[b]=color;
                        uv[b]=new Vector2((.124f*c+.001f)+.5f,t);
                        noise[b]=new Vector2(.03125f*c+u,t);
                    }
                }
                mesh.vertices=positions;mesh.colors=colors;mesh.uv=uv;mesh.uv2=noise;
                mesh.SetIndices(indices,0,n*48,MeshTopology.Triangles,0,false);
                float x=RandomCone.Extent(n,angle,radius);
                // The source endpoint pair can reverse when sin changes sign.
                // Preserve both endpoints but provide Unity with ordered bounds.
                var bounds=new Bounds();
                bounds.SetMinMax(new Vector3(LM.min(-x,x),-radius,0),new Vector3(LM.max(-x,x),radius,length));
                mesh.bounds=bounds;
                renderer.enabled=true;
                if(report!=null)
                {
                    if(mesh.vertexCount!=240 || mesh.GetIndexCount(0)!=n*48)throw new System.IO.InvalidDataException("RandomCone mesh "+cue.id);
                    Debug.Log(FormattableString.Invariant($"[LaserRandomCone] address={address} cue={cue.id} t={seconds:R} count={n} length={length:R} radius={radius:R} angle={angle:R} visible={visible} vertices={n*15} indices={mesh.GetIndexCount(0)} rotations={string.Join("|",report)} capacity={mesh.vertexCount} dx={delta.x:R} dz={delta.z:R} roll={roll??0f:R} signedX={x:R} boundsX={mesh.bounds.extents.x:R} material={material}"));
                }
            }

            // LiveLaser OnEnable / UpdateMesh, plane and cone pattern evaluators.
            public void Draw(LightProgram.Writer cue,double clock,NV rgb,double yaw,double pitch,float? roll,
                             float angle,float length,float radius,Camera camera,LightProgram.LaserMotion movement,NV goal,double seconds)
            {
                visible=0;renderer.enabled=false;
                // ActivationMixerPlayable samples director time, independent of
                // the per-device delay. Never override an unbound object's state.
                if(activationTracks?.Length>0)
                {
                    bool on=false;
                    foreach(var span in activation)
                        if(span.Sample(seconds,out _,out double weight) && (float)weight>0){on=true;break;}
                    if(lens.gameObject.activeSelf!=on)lens.gameObject.SetActive(on);
                }
                if(cue==null || length<=0 || radius<=0 || Mathf.Max(rgb.X,Mathf.Max(rgb.Y,rgb.Z))<=.004f)return;
                RandomCone.Validate(cue.laserType,cue.laserCount,cue.lightType,angle,length,radius,cue.id);
                horizontal.localRotation=Quaternion.AngleAxis((float)yaw*90,Vector3.up);
                vertical.localRotation=Quaternion.AngleAxis(-(float)pitch*90,Vector3.right);
                if(movement.mix>0)
                {
                    if(!initialBound)throw new System.IO.InvalidDataException("Laser has no initial pose "+cue.id);
                    var h0=horizontal.localRotation;
                    var v0=vertical.localRotation;
                    var a=new System.Numerics.Quaternion(h0.x,h0.y,h0.z,h0.w);
                    var b=new System.Numerics.Quaternion(v0.x,v0.y,v0.z,v0.w);
                    movement.Resolve(initialPosition,inverse,goal,ref a,ref b);
                    horizontal.localRotation=new Quaternion(a.X,a.Y,a.Z,a.W);
                    vertical.localRotation=new Quaternion(b.X,b.Y,b.Z,b.W);
                    if(traceAnchors)Debug.Log($"[LaserMotion] address={address} cue={cue.id} mix={movement.mix:R} angle={movement.angle:R} phase={movement.phase:R} target={movement.target?.target} h={horizontal.localRotation.ToString("R")} v={vertical.localRotation.ToString("R")}");
                }
                if(cue.laserType==2)
                {
                    DrawRandomCone(cue,clock,rgb,roll,angle,length,radius,camera,seconds);
                    return;
                }
                var delta=lens.position-camera.transform.position;
                lens.localRotation=Quaternion.AngleAxis(roll.HasValue?360*roll.Value:Mathf.Atan2(delta.x,delta.z)*Mathf.Rad2Deg,Vector3.forward);
                float time=(float)clock,width=20*radius,edge=length/Mathf.Sqrt(width*width+length*length);
                int n=cue.laserCount;
                for(int i=0;i<n;i++)
                {
                    int k=cue.lightType==2?n-1-i:cue.lightType==3?Math.Abs(i-n/2):cue.lightType==4?n/2-Math.Abs(i-n/2):i;
                    float cycle=cue.lightOnTime+cue.lightOffTime;
                    bool on=cue.lightType==0 || cycle<=0 || Mathf.Max(0,time-k*cue.lightDelay)%cycle>=cue.lightOffTime;
                    if(on)visible++;
                    var color=on?new Color(rgb.X,rgb.Y,rgb.Z,1):Color.black;
                    var rot=Quaternion.identity;
                    if(n>1)rot=cue.laserType==0?Quaternion.AngleAxis(angle*(i/(n-1f)-.5f),Vector3.up):
                        Quaternion.AngleAxis(360f*i/n,Vector3.forward)*Quaternion.AngleAxis(angle*.5f,Vector3.up);
                    for(int j=0;j<=4;j++)for(int c=0;c<3;c++)
                    {
                        int b=i*15+j*3+c;
                        float t=j*.25f;
                        positions[b]=rot*new Vector3((c-1)*width,0,t*length*(c==1?1:edge));
                        colors[b]=color;
                        uv[b]=new Vector2(.501f+.124f*c,t);
                        noise[b]=new Vector2((time*cue.randomSpeed)%1+i/16f+.03125f*c,t);
                    }
                }
                if(visible==0)return;
                mesh.vertices=positions;mesh.colors=colors;mesh.uv=uv;mesh.uv2=noise;
                mesh.SetIndices(indices,0,n*48,MeshTopology.Triangles,0,false);
                mesh.bounds=new Bounds(Vector3.zero,Vector3.one*2*(length+width));
                renderer.enabled=true;
            }
        }
    }
}
#pragma warning restore 0649
#endif
