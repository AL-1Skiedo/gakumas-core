using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Playables;
using UnityEngine.Timeline;

// This document contains Unity-space transforms and absolute half-open intervals in director seconds.
#pragma warning disable 0649
[Serializable]
public sealed partial class VenuePerformance : IDisposable
{
    [Serializable] public sealed class Cue
    {
        public double start,end,clipIn,speed;
        public uint seed;
        public float[] color,uv; public bool projection;
    }
    static Cue At(Cue[] list,double t)
    {
        for(int i=list.Length-1;i>=0;i--)if((long)(t/1e-12+0.5)>=(long)(list[i].start/1e-12+0.5) && (long)(t/1e-12+0.5)<(long)(list[i].end/1e-12+0.5))return list[i];
        return null;
    }
    static Vector3 V(float[] v,int i=0)=>new Vector3(v[i],v[i+1],v[i+2]);
    static Vector4 V4(float[] v)=>new Vector4(v[0],v[1],v[2],v[3]);
    static Matrix4x4 Matrix(float[] x)
    {
        var m=new Matrix4x4();
        for(int i=0;i<16;i++)m[i]=x[i];
        return m;
    }
    [Serializable] public sealed class Gate
    {
        public string go;
        public Cue[] cues;
        public bool effect;
        [NonSerialized] public GameObject target;
    }
    [Serializable] public sealed class Stick
    {
        public string go,rendererId,actorId,actorGo; public int actorIndex;public Cue[] cues;
        [NonSerialized] public Renderer target;
        MaterialPropertyBlock props;
        bool native,probe,projecting;
        Transform actor;
        Material material;
        Vector4 bounds;
        const string ProjectionKeyword="_USE_COLOR_PROJECTION";
        static readonly int PenUV=Shader.PropertyToID("_PenlightProjectionUV");
        static readonly int PenCanvas=Shader.PropertyToID("CanvasRenderTexture0");
        static readonly int PenColor=Shader.PropertyToID("_PenlightColor");
        public void Bind(Renderer r,Func<string,Transform> find,float[] limits)
        {
            if(!r)throw new InvalidDataException("Missing NPC penlight renderer "+go);
            target=r;
            material=r.sharedMaterial;
            native=material && material.shader.name=="Environment/MobPenlight";
            if(!native)return; // separate catalog preview keeps its own material contract
            if(r.sharedMaterials.Length!=1 || !material.HasProperty(PenColor) ||
                !material.GetTexture("_BaseMap") || !material.GetTexture("_DefMap"))
                throw new InvalidDataException("Invalid NPC penlight material "+go);
            if(Array.Exists(cues,c=>c.projection))
            {
                if(string.IsNullOrEmpty(actorGo) || !(actor=find(actorGo)) || !r.transform.IsChildOf(actor)
                    || limits?.Length!=4 || !(limits[2]>0 && limits[3]>0)
                    || Array.Exists(cues,c=>c.projection && c.uv?.Length!=4))
                    throw new InvalidDataException("Invalid NPC projection source "+go);
                bounds=new Vector4(limits[0]/limits[2],limits[1]/limits[3],1f/limits[2],1f/limits[3]);
            }
            probe=Application.isEditor && Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_MATERIAL_QA")=="1";
            if(probe)
            {
                string path=r.name;
                for(Transform t=r.transform.parent;t;t=t.parent)path=t.name+"/"+path;
                Debug.Log($"[NPCPenlightBind] go={go} instance={r.GetInstanceID()} actor={actorId} slot={actorIndex} renderer={rendererId} path={path} material={material.name} shader={material.shader.name} base={material.GetTexture("_BaseMap").name} def={material.GetTexture("_DefMap").name} palette={cues.Length}");
            }
        }
        public void Sample(double t,RenderTexture canvas)
        {
            var cue=At(cues,t);
            if(cue==null && !native)return;
            if(props==null)props=new MaterialPropertyBlock();
            target.GetPropertyBlock(props);
            // Projection is a single track shared by all slots. Palette overrides affect only table indices.
            bool project=cue!=null && cue.projection;
            if(project)
            {
                if(!native || !actor || !canvas || !canvas.IsCreated())
                    throw new InvalidDataException("Missing NPC projection canvas or actor "+go);
                if(!projecting)material.EnableKeyword(ProjectionKeyword);
                // MobAudiencePenlightController uses the unexpanded CrowdData.aabb and signed UV span.
                var p=actor.position;
                float x=Mathf.Clamp01(p.x*bounds.z-bounds.x), z=Mathf.Clamp01(p.z*bounds.w-bounds.y);
                var a=cue.uv;
                var uv=new Vector4(Mathf.Clamp01(x*(a[2]-a[0])+a[0]),Mathf.Clamp01(z*(a[3]-a[1])+a[1]),0,0);
                props.SetTexture(PenCanvas,canvas);
                props.SetVector(PenUV,uv);
                target.SetPropertyBlock(props);
                if(!projecting || probe)
                {
                    target.GetPropertyBlock(props);
                    if(!material.IsKeywordEnabled(ProjectionKeyword) || !props.GetVector(PenUV).Equals(uv)
                        || props.GetTexture(PenCanvas)!=canvas)
                        throw new InvalidDataException("NPC projection binding mismatch "+go);
                    if(Application.isEditor)Debug.Log($"[NPCProjection] go={go} actor={actorGo} t={t:R} x={p.x:R} z={p.z:R} u={uv.x:R} v={uv.y:R} canvas={canvas.name} size={canvas.width}x{canvas.height} enabled={target.enabled && target.gameObject.activeInHierarchy}");
                }
                projecting=true;
                return;
            }
            if(projecting)
            {
                material.DisableKeyword(ProjectionKeyword);
                projecting=false;
            }
            var v=cue==null ? Vector3.one : V(cue.color);
            // MobAudiencePenlightController.UpdateColorTableParams -> MaterialInfo.SetVector.
            // ColorTable is already HDR. Keep the texture's original _BaseColor and SH fields.
            var rgba=new Vector4(v.x,v.y,v.z,cue!=null && cue.color.Length>3?cue.color[3]:1f);
            if(native)props.SetVector(PenColor,rgba);
            else props.SetVector("_BaseColor",rgba);
            target.SetPropertyBlock(props);
            if(probe)
            {
                target.GetPropertyBlock(props);
                if(!props.GetVector(PenColor).Equals(rgba))throw new InvalidDataException("NPC color binding "+go);
                Debug.Log($"[NPCPenlightSample] go={go} instance={target.GetInstanceID()} t={t:R} active={target.enabled && target.gameObject.activeInHierarchy} position={target.transform.position.ToString("R")} cue={cue!=null} color={rgba.ToString("R")}");
            }
        }
    }
    [Serializable] public sealed class Channel
    {
        public string go,attr;
        public int offset;
        [NonSerialized] public Transform target;
    }
    [Serializable] public sealed class Motion
    {
        public string data;
        public int frames,stride;
        public float fps;
        public double start,end;
        public int[] cuts;
        public Channel[] channels;
        float[] samples;
        public void Bind(Func<string,Transform> find)
        {
            foreach(var ch in channels)ch.target=find(ch.go);
            samples=new float[checked(frames*stride)];
            var bytes=new byte[checked(samples.Length*sizeof(float))];
            using(var stream=new GZipStream(File.OpenRead(data),CompressionMode.Decompress))
            {
                int pos=0;
                while(pos<bytes.Length)
                {
                    int size=stream.Read(bytes,pos,bytes.Length-pos);
                    if(size<=0)throw new EndOfStreamException(data);
                    pos+=size;
                }
                if(stream.ReadByte()!=-1)throw new InvalidDataException(data);
            }
            Buffer.BlockCopy(bytes,0,samples,0,bytes.Length);
        }
        Quaternion Q(int i)=>new Quaternion(samples[i],samples[i+1],samples[i+2],samples[i+3]).normalized;
        public void Sample(double t)
        {
            double frame=Math.Min(frames-1,Math.Max(0,(t-start)*fps));
            int i=(int)frame;
            float alpha=(float)(frame-i);
            int left=i*stride;
            int right=i+1==frames||Array.BinarySearch(cuts,i+1)>=0?left:left+stride;
            foreach(var ch in channels)
            {
                int a=left+ch.offset,b=right+ch.offset;
                if(ch.attr=="rotation")ch.target.localRotation=Quaternion.SlerpUnclamped(Q(a),Q(b),alpha);
                else
                {
                    var v=Vector3.LerpUnclamped(V(samples,a),V(samples,b),alpha);
                    if(ch.attr=="position")ch.target.localPosition=v;
                    else ch.target.localScale=v;
                }
            }
        }
    }
    [Serializable] public sealed class Curve
    {
        public float[] keys;
        public float[] samples;
        public float begin,rate,constant;
        public bool isConstant;
        public float Evaluate(float t)
        {
            if(isConstant)return constant;
            if(samples!=null && samples.Length>0)
            {
                var f=Mathf.Clamp((t-begin)*rate,0,samples.Length-1);
                int j=(int)f;
                return Mathf.Lerp(samples[j],samples[Math.Min(j+1,samples.Length-1)],f-j);
            }
            int i=keys.Length-5;
            while(i>0 && keys[i]>t)i-=5;
            float dt=keys[i]==float.MinValue?0:Math.Max(0,t-keys[i]);
            return ((keys[i+1]*dt+keys[i+2])*dt+keys[i+3])*dt+keys[i+4];
        }
    }
    [Serializable] public sealed class Translation
    {
        public string go;
        public string field;
        public int channel;
        [NonSerialized] ParticleSystem ps;
        [NonSerialized] Renderer draw;
        [NonSerialized] MaterialPropertyBlock properties;
        [NonSerialized] Emitter[] constrained;
        public void BindEffects(Emitter[] emitters)
        {
            if(string.IsNullOrEmpty(field))return;
            if(channel<0 || channel>3 || curves.Length!=1)throw new InvalidDataException("Invalid effect channel "+go);
            if(field=="positionEnabled")
            {
                constrained=Array.FindAll(emitters,e=>e.root==go || e.go==go || e.positionTarget==go);
                if(constrained.Length==0)throw new InvalidDataException("Unresolved particle constraint "+go);
                return;
            }
            ps=target.GetComponent<ParticleSystem>();
            if(!ps)throw new InvalidDataException("Missing animated ParticleSystem "+go);
            if(field=="materialColor")
            {
                draw=ps.GetComponent<ParticleSystemRenderer>();
                properties=new MaterialPropertyBlock();
            }
        }
        void Apply(float value)
        {
            if(field=="positionEnabled")
            {
                foreach(var emitter in constrained)emitter.follow=value!=0;
                return;
            }
            if(field=="materialColor")
            {
                draw.GetPropertyBlock(properties);
                Color c=properties.HasColor("_Color") ? properties.GetColor("_Color") :
                    (draw.sharedMaterial && draw.sharedMaterial.HasProperty("_Color") ? draw.sharedMaterial.GetColor("_Color") : Color.white);
                c[channel]=value;
                properties.SetColor("_Color",c);
                draw.SetPropertyBlock(properties);
                return;
            }
            if(field=="customVector")
            {
                var custom=ps.customData;
                var curve=custom.GetVector(ParticleSystemCustomData.Custom1,channel);
                curve.constant=value;
                custom.SetVector(ParticleSystemCustomData.Custom1,channel,curve);
                return;
            }
            if(field!="minColor" && field!="maxColor")throw new InvalidDataException("Unknown particle field "+field);
            var main=ps.main;
            var color=main.startColor;
            var sample=field=="minColor"?color.colorMin:color.colorMax;
            sample[channel]=value;
            if(field=="minColor")color.colorMin=sample;else color.colorMax=sample;
            main.startColor=color;
        }
        public float[] offset,rotation;
        public int transformAttribute;
        public float timeOffset;
        public Curve[] curves;
        [NonSerialized] public Transform target;
        public void Sample(double seconds)
        {
            float t=(float)seconds+timeOffset;
            if(!string.IsNullOrEmpty(field)){Apply(curves[0].Evaluate(t));return;}
            var pos=new Vector3(curves[0].Evaluate(t),curves[1].Evaluate(t),curves[2].Evaluate(t));
            switch(transformAttribute)
            {
                case 0: case 1: target.localPosition=Quaternion.Euler(V(rotation))*pos+V(offset);break;
                case 2: target.localRotation=Quaternion.Euler(V(rotation))*new Quaternion(pos.x,pos.y,pos.z,curves[3].Evaluate(t)).normalized;break;
                case 3: target.localScale=pos;break;
                case 4: target.localRotation=Quaternion.Euler(V(rotation))*Quaternion.Euler(pos);break;
                default: throw new InvalidDataException("Unknown particle transform "+transformAttribute);
            }
        }
    }
    [Serializable] public sealed class Emitter
    {
        [NonSerialized] public bool follow=true;
        public string id,go,root,mesh,settings,bone;
        public int actorSlot;
        public bool rootSource;
        public string positionTarget;
        public float[] offset;
        Transform constrainedNode;
        Vector3 offsetLocal;
        public string[] materials;
        public int[] customStreams;
        public int mode,alignment,order,sort;
        public float length,velocity,minSize,maxSize,normal;
        public bool roll,rotate,drawable;
        public float[] local;
        public bool[] axes;
        public Cue[] cues;
        ParticleSystem ps;
        ParticleSystemRenderer draw;
        Transform anchor,target;
        Matrix4x4 relative;
        Cue last;
        PlayableGraph graph;
        ScriptPlayable<ParticleControlPlayable> control;
        public void Release()
        {
            if(graph.IsValid())graph.Destroy();
            last=null;
        }
        void Begin(Cue cue)
        {
            Release();
            graph=PlayableGraph.Create("Venue control "+id);
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            // The descriptor has resolved any authored fixed seed against the
            // ControlPlayableAsset seed. Timeline owns restart and simulation.
            ps.useAutoRandomSeed=true;
            control=ParticleControlPlayable.Create(graph,ps,cue.seed);
            var output=ScriptPlayableOutput.Create(graph,"ParticleControl");
            output.SetSourcePlayable(control);
            graph.Play();
            last=cue;
        }
        public bool Bind(Func<string,Transform> find,Func<string,Mesh> meshFor,Func<string,Material> surface,Dictionary<string,Transform> skeleton,Transform actorRoot)
        {
            var obj=find(go).gameObject;
            if(!obj.TryGetComponent<MeshFilter>(out _))obj.AddComponent<MeshFilter>();
            ps=obj.AddComponent<ParticleSystem>();
            follow=true;
            ps.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            VenueEmitterSettings.Apply(ps,settings);
            settings=null;
            ps.useAutoRandomSeed=false;
            draw=ps.GetComponent<ParticleSystemRenderer>();draw.enabled=false;
            draw.shadowCastingMode=ShadowCastingMode.Off;
            if(!drawable)return true;
            target=find(root);
            if(!string.IsNullOrEmpty(bone))
            {
                if(rootSource)anchor=actorRoot;
                else if(!skeleton.TryGetValue(bone,out anchor) && bone.StartsWith("Opt_",StringComparison.Ordinal))
                    skeleton.TryGetValue(bone.Substring(4),out anchor);
                if(!string.IsNullOrEmpty(positionTarget))
                {
                    constrainedNode=find(positionTarget);
                    if(!anchor || !constrainedNode || !ps.transform.IsChildOf(constrainedNode)
                        || axes?.Length!=3 || offset?.Length!=3)
                        throw new InvalidDataException("Invalid particle position anchor "+id);
                    offsetLocal=new Vector3(offset[0],offset[1],offset[2]);
                }
                else relative=Matrix(local);
            }
            draw.renderMode=(ParticleSystemRenderMode)mode;
            if(!string.IsNullOrEmpty(mesh))draw.mesh=meshFor(mesh);
            if(customStreams!=null && customStreams.Length>0)
                draw.SetActiveVertexStreams(new List<ParticleSystemVertexStream>(
                    Array.ConvertAll(customStreams,x=>(ParticleSystemVertexStream)x)));
            draw.sortingOrder=order;draw.sortMode=(ParticleSystemSortMode)sort;
            draw.alignment=(ParticleSystemRenderSpace)alignment;
            draw.minParticleSize=minSize;draw.maxParticleSize=maxSize;
            draw.lengthScale=length;draw.velocityScale=velocity;
            draw.allowRoll=roll;draw.normalDirection=normal;
            var slots=new Material[materials.Length];
            for(int i=0;i<slots.Length;i++)
            {
                if(string.IsNullOrEmpty(materials[i]))continue;
                slots[i]=surface(materials[i]);
                GenericTransparentDraw.Register(draw,slots[i],i);
            }
            draw.sharedMaterials=slots;
            return string.IsNullOrEmpty(bone)||anchor!=null;
        }
#if UNITY_EDITOR
        static readonly bool traceParticles=Environment.GetEnvironmentVariable("GAKUMAS_PARTICLE_QA")=="1";
        [NonSerialized] ParticleSystem.Particle[] inspectBuffer;
        static string CurveInfo(ParticleSystem.MinMaxCurve v)
        {
            if(v.mode==ParticleSystemCurveMode.Constant)return $"Constant,{v.constant:R}";
            if(v.mode==ParticleSystemCurveMode.TwoConstants)return $"TwoConstants,{v.constantMin:R},{v.constantMax:R}";
            return $"{v.mode},{v.curveMultiplier:R},{v.Evaluate(0,0):R},{v.Evaluate(0,1):R},{v.Evaluate(1,0):R},{v.Evaluate(1,1):R}";
        }
        void TraceParticles(double seconds,Cue cue,bool began)
        {
            var main=ps.main;
            var emit=ps.emission;
            if(began)
            {
                Debug.Log($"[EmitterCue] id={id} root={root} t={seconds:R} start={cue.start:R} end={cue.end:R} clipIn={cue.clipIn:R} speed={cue.speed:R} cueSeed={cue.seed} seed={ps.randomSeed} loop={main.loop} duration={main.duration:R} simSpeed={main.simulationSpeed:R} delay={CurveInfo(main.startDelay)} life={CurveInfo(main.startLifetime)} emission={emit.enabled} rate={CurveInfo(emit.rateOverTime)} distance={CurveInfo(emit.rateOverDistance)} bursts={emit.burstCount}");
                for(int i=0;i<emit.burstCount;++i)
                {
                    var burst=emit.GetBurst(i);
                    Debug.Log($"[EmitterBurst] id={id} t={seconds:R} index={i} at={burst.time:R} count={CurveInfo(burst.count)} cycles={burst.cycleCount} interval={burst.repeatInterval:R} probability={burst.probability:R}");
                }
            }
            int live=ps.particleCount;
            string ages="-";
            if(live>0)
            {
                if(inspectBuffer==null || inspectBuffer.Length<live)inspectBuffer=new ParticleSystem.Particle[live];
                int copied=ps.GetParticles(inspectBuffer);
                if(copied!=live)throw new InvalidDataException("Particle readback mismatch "+id);
                var details=new System.Text.StringBuilder();
                for(int i=0;i<copied;++i)
                {
                    var p=inspectBuffer[i];
                    if(i>0)details.Append('|');
                    details.Append($"{p.randomSeed},{p.startLifetime:R},{p.remainingLifetime:R}");
                }
                ages=details.ToString();
            }
            Debug.Log($"[EmitterSample] id={id} t={seconds:R} begin={began} local={control.GetTime():R} sim={ps.time:R} live={live} seed={ps.randomSeed} emitting={ps.isEmitting} draw={draw.enabled} particles={ages}");
        }
#endif
        public int Sample(double seconds,bool enabled,ref int active)
        {
            if(!drawable)return 0;
            var cue=enabled?At(cues,seconds):null;
            if(cue==null || (!string.IsNullOrEmpty(bone)&&!anchor))
            {
                if(last!=null){Release();ps.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);}
                draw.enabled=false;last=null;return 0;
            }
            if(!target.gameObject.activeSelf)target.gameObject.SetActive(true);
            if(!draw.gameObject.activeInHierarchy)return 0;
            if(anchor && follow)
            {
                if(constrainedNode)
                {
                    var parent=constrainedNode.parent;
                    var localFollow=(parent ? parent.InverseTransformPoint(anchor.position) : anchor.position)+offsetLocal;
                    var current=constrainedNode.localPosition;
                    for(int i=0;i<3;i++)if(axes[i])current[i]=localFollow[i];
                    constrainedNode.localPosition=current;
                }
                else if(rotate)
                {
                    var m=anchor.localToWorldMatrix*relative;
                    ps.transform.SetPositionAndRotation(m.GetColumn(3),m.rotation);
                }
                else
                {
                    Vector3 pos=ps.transform.position;
                    Vector3 follow=anchor.position+(Vector3)relative.GetColumn(3);
                    for(int i=0;i<3;i++)if(axes[i])pos[i]=follow[i];
                    ps.transform.position=pos;
                }
            }
            bool began=last!=cue;
            if(began)Begin(cue);
            control.SetTime((seconds-cue.start)*cue.speed+cue.clipIn);
            graph.Evaluate(0f);
            draw.enabled=true;active++;
#if UNITY_EDITOR
            if(traceParticles)TraceParticles(seconds,cue,began);
#endif
            return ps.particleCount;
        }
    }
    public string timeline,venue;
    public Motion[] clips;
    public Translation[] animations;
    public Gate[] gates;
    public Stick[] sticks;
    public float[] penBounds;
    [NonSerialized] public RenderTexture penCanvas;
    [Serializable] public sealed class MotionMesh
    {
        [Serializable] public sealed class Draw
        {
            public string go,mesh;
            public string[] materials;
        }
        public string root,path,bone;
        public int actorSlot;
        public Cue[] cues;
        public Draw[] draws;
        Transform target,originalParent;
        public void Bind(Transform[][] castNodes,Func<string,Transform> find,
                         Func<string,Mesh> meshFor,Func<string,Material> surface)
        {
            if(castNodes==null || actorSlot<0 || actorSlot>=castNodes.Length ||
               castNodes[actorSlot].Length==0 || string.IsNullOrEmpty(path) ||
               cues==null || cues.Length==0 || draws==null || draws.Length==0)
                throw new InvalidDataException("Incomplete motion mesh "+root);
            var anchor=castNodes[actorSlot][0].Find(path);
            var instance=find(root);
            if(!anchor || anchor.name!=bone || !instance)
                throw new InvalidDataException("Motion mesh attachment "+actorSlot+" "+path);
            foreach(var row in draws)
            {
                var leaf=find(row.go);
                if(!leaf || !leaf.IsChildOf(instance) || !leaf.TryGetComponent<MeshFilter>(out var filter) ||
                   !leaf.TryGetComponent<MeshRenderer>(out var renderer) || !renderer.enabled ||
                   !filter.sharedMesh || filter.sharedMesh!=meshFor(row.mesh))
                    throw new InvalidDataException("Motion mesh renderer "+row.go);
                var slots=renderer.sharedMaterials;
                if(slots.Length!=row.materials.Length || slots.Length!=filter.sharedMesh.subMeshCount)
                    throw new InvalidDataException("Motion mesh slots "+row.go);
                for(int i=0;i<slots.Length;i++)
                {
                    var m=slots[i];
                    if(!m || surface(row.materials[i])!=m || m.shader.name!="Campus/Effect/Particle" ||
                       !m.IsKeywordEnabled("_FULLSCREENMODE_ON") || m.GetFloat("_FullScreenMode")!=1 ||
                       !m.GetTexture("_BaseMap") || m.GetShaderPassEnabled("Distortion"))
                        throw new InvalidDataException("Motion mesh surface "+row.materials[i]);
                }
            }
            target=instance;
            originalParent=target.parent;
            target.gameObject.SetActive(false);
            target.SetParent(anchor,false);
            Debug.Log($"[MotionMesh] root={root} slot={actorSlot} path={path} draws={draws.Length} cues={cues.Length}");
        }
        public void Sample(double time,bool effects)
        {
            bool active=effects && At(cues,time)!=null;
            if(target.gameObject.activeSelf==active)return;
            target.gameObject.SetActive(active);
            if(Application.isEditor)Debug.Log($"[MotionMesh] root={root} t={time:R} active={active} visibleHierarchy={target.gameObject.activeInHierarchy} bone={target.parent.name}");
        }
        public void Release()
        {
            if(target && originalParent)target.SetParent(originalParent,false);
        }
    }
    public MotionMesh[] motionMeshes;
    public Emitter[] particles;
    public Decal[] decals;
    public bool EffectsEnabled {get;set;}=true;
    public int ActiveSystems {get;private set;}
    public int LiveParticles {get;private set;}
    public int ActiveProjections {get;private set;}
    public int ActiveRibbons {get;private set;}
    public void Bind(Transform stage,Func<string,Transform> find,Func<string,Texture2D> tex,Func<string,Mesh> mesh,
        Func<string,Material> surface,SkinnedMeshRenderer[] actors,Transform[][] castNodes=null)
    {
        if(string.IsNullOrEmpty(timeline))return;
        var skeleton=new Dictionary<string,Transform>();
        var bySlot=new List<Dictionary<string,Transform>>();
        if(castNodes!=null)foreach(var group in castNodes)
        {
            var index=new Dictionary<string,Transform>();
            foreach(var bone in group)if(bone)index[bone.name]=bone;
            bySlot.Add(index);
        }
        else if(actors!=null)foreach(var actor in actors)
        {
            if(!actor)continue;
            foreach(var b in actor.bones)if(b)skeleton[b.name]=b;
            if(actor.rootBone)foreach(var b in actor.rootBone.GetComponentsInChildren<Transform>(true))skeleton[b.name]=b;
        }
        foreach(var c in clips)c.Bind(find);
        foreach(var g in gates)g.target=find(g.go).gameObject;
        foreach(var s in sticks)s.Bind(find(s.go).GetComponent<Renderer>(),find,penBounds);
        foreach(var a in animations)a.target=find(a.go);
        int unbound=0,visible=0;
        foreach(var p in particles)
        {
            // GenericCastModule gets all transforms starting at cast.GetRoot(slot).
            Transform actorRoot=p.rootSource && castNodes!=null ? castNodes[p.actorSlot][0] : null;
            if(!p.Bind(find,mesh,surface,castNodes==null?skeleton:bySlot[p.actorSlot],actorRoot))unbound++;
            if(!string.IsNullOrEmpty(p.bone)&&Application.isEditor)Debug.Log($"[ParticleAnchor] id={p.id} slot={p.actorSlot} bone={p.bone}");
            if(p.drawable)visible++;
        }
        foreach(var a in animations)a.BindEffects(particles);
        if(motionMeshes!=null)foreach(var attachment in motionMeshes)attachment.Bind(castNodes,find,mesh,surface);
        BindDecals(tex);
        Debug.Log($"[Venue] systems={particles.Length} drawable={visible} unboundAnchors={unbound} clips={clips.Length} decals={decals.Length} gates={gates.Length} sticks={sticks.Length}");
    }
    public void Sample(double t,Camera camera)
    {
        if(string.IsNullOrEmpty(timeline))return;
        foreach(var c in clips)c.Sample(t);
        int ribbons=0;
        foreach(var g in gates)
        {
            bool visible=(!g.effect||EffectsEnabled)&&At(g.cues,t)!=null;
            if(visible&&g.effect)ribbons++;
            if(g.target.activeSelf!=visible)g.target.SetActive(visible);
        }
        foreach(var s in sticks)s.Sample(t,penCanvas);
        foreach(var a in animations)a.Sample(t);
        int live=0,active=0;
        foreach(var p in particles)live+=p.Sample(t,EffectsEnabled,ref active);
        if(motionMeshes!=null)foreach(var attachment in motionMeshes)attachment.Sample(t,EffectsEnabled);
        ActiveRibbons=ribbons;ActiveSystems=active;LiveParticles=live;
        ActiveProjections=SampleDecals(t,camera);
    }
    public void Dispose()
    {
        if(particles!=null)foreach(var p in particles)p.Release();
        if(motionMeshes!=null)foreach(var attachment in motionMeshes)attachment.Release();
        penCanvas=null;
        ClearDecals();
    }
}
#pragma warning restore 0649
