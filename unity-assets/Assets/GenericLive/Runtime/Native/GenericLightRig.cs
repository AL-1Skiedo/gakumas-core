#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using NV=System.Numerics.Vector3;
using NQ=System.Numerics.Quaternion;

namespace TrueLive.All001
{
    internal sealed class GenericLightRig : IDisposable
    {
        // Shared forward layout, 4 x 4 packed actor masks. Slot 15 remains the unfiltered mask.
        sealed class ForwardCast : IDisposable
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit,Size=16)]
            struct Register
            {
                [System.Runtime.InteropServices.FieldOffset(0)] public Vector4 value;
                [System.Runtime.InteropServices.FieldOffset(0)] public uint a;
                [System.Runtime.InteropServices.FieldOffset(4)] public uint b;
                [System.Runtime.InteropServices.FieldOffset(8)] public uint c;
                [System.Runtime.InteropServices.FieldOffset(12)] public uint d;
                public void Include(int actor,uint mask)
                {
                    uint m=mask<<((actor&3)*8);
                    switch(actor>>2){case 0:a|=m;break;case 1:b|=m;break;case 2:c|=m;break;case 3:d|=m;break;}
                }
            }
            readonly Register[] cb=new Register[33];
            readonly Matrix4x4[] cookieUV=new Matrix4x4[8];
            readonly Vector4[] cookieSize=new Vector4[8];
            readonly int[] cookies=Enumerable.Range(0,8).Select(i=>Shader.PropertyToID("_GenericActorCookie"+i)).ToArray();
            readonly Bounds[] boxes;
            readonly Renderer[][] actors;
            readonly Plane[] planes=new Plane[6];
            readonly ComputeBuffer gpu;
            const string Key="_ADDITIONAL_ACTOR_LIGHTS";
            readonly bool previous;
            static readonly bool traceForward=Environment.GetEnvironmentVariable("GAKUMAS_LIGHT_EVIDENCE")=="1";
            public ForwardCast(LiveContext context)
            {
                var groups=context.CastNodes;
                if(groups!=null && groups.Length>15)throw new InvalidDataException("Actor forward buffer requires batches of at most 15");
                actors=groups==null ? new Renderer[][] {context.ActorRenderers} : groups.Select(x=>x[0].GetComponentsInChildren<SkinnedMeshRenderer>(true).Cast<Renderer>().ToArray()).ToArray();
                boxes=new Bounds[actors.Length];
                for(int j=0;j<actors.Length;j++)foreach(var r in actors[j])foreach(var m in r.sharedMaterials)
                    if(m&&m.HasProperty("_ActorIndex"))m.SetFloat("_ActorIndex",j);
#if !UNITY_EDITOR
                gpu=StudioBufferOwners.Record(new ComputeBuffer(33,16,ComputeBufferType.Constant));
#else
                gpu=new ComputeBuffer(33,16,ComputeBufferType.Constant);
#endif
                StudioResources.Buffer("Stage.ForwardCB",gpu.count,gpu.stride);
                previous=Shader.IsKeywordEnabled(Key);
            }
            public void Upload(Camera camera,Light[] lights,LightProgram data,int frame)
            {
                Array.Clear(cb,0,cb.Length);
                GeometryUtility.CalculateFrustumPlanes(camera,planes);
                for(int j=0;j<actors.Length;j++){
                    bool empty=true;
                    foreach(var r in actors[j]){
                        if(!r || !r.enabled || !r.gameObject.activeInHierarchy)continue;
                        if(empty)boxes[j]=r.bounds;else boxes[j].Encapsulate(r.bounds);
                        empty=false;
                    }
                    if(empty)boxes[j]=new Bounds(Vector3.positiveInfinity,Vector3.zero);
                }
                int slot=0,overflow=0;
                for(int i=0;i<lights.Length;i++){
                    var light=lights[i];
                    if(!light.enabled || !GenericPunctual.IlluminatesActors(light))continue;
                    bool spot=light.type==LightType.Spot;
                    if(!spot && light.type!=LightType.Point)continue;
                    var p=light.transform.position;var axis=light.transform.forward;
                    float range=light.range,r2=range*range,half=spot?light.spotAngle*Mathf.Deg2Rad*.5f:0;
                    if(r2<=0)continue;
                    bool visible=true;
                    foreach(var plane in planes){
                        float v=Vector3.Dot(plane.normal,axis);
                        float radial=range*Mathf.Tan(half)*Mathf.Sqrt(Mathf.Max(0,1-v*v));
                        float dist=plane.GetDistanceToPoint(p);
                        if(spot?dist<0 && dist+range*v+radial<0:dist < -range){visible=false;break;}
                    }
                    if(!visible)continue;
                    int mask=0;
                    for(int j=0;j<actors.Length;j++)if(boxes[j].SqrDistance(p)<=r2)mask|=1<<j;
                    if(mask==0)continue;
                    if(slot>=8){overflow++;continue;}
                    var c=light.color.linear*light.intensity;
                    float cos=Mathf.Cos(half);
                    float inv=spot?1/Mathf.Max(.001f,Mathf.Cos(light.innerSpotAngle*Mathf.Deg2Rad*.5f)-cos):0;
                    cb[1+slot].value=new Vector4(p.x,p.y,p.z,1);
                    bool project=spot && light.cookie;
                    if(project)
                    {
                        var proj=Matrix4x4.Perspective(light.spotAngle,1,.001f,range);
                        proj.SetColumn(2,-proj.GetColumn(2));
                        cookieUV[slot]=proj*light.transform.worldToLocalMatrix;
                        cookieSize[slot]=new Vector4(1f/light.cookie.width,1f/light.cookie.height,0,0);
                        Shader.SetGlobalTexture(cookies[slot],light.cookie);
                    }
                    cb[9+slot].value=new Vector4(c.r,c.g,c.b,project?slot:-1);
                    cb[17+slot].value=new Vector4(1/Mathf.Max(.0001f,r2),-r2/(.8f*.8f*r2-r2),inv,spot?-cos*inv:1);
                    cb[25+slot].value=new Vector4(-axis.x,-axis.y,-axis.z,data.lights[i].emission?1:0);
#if UNITY_EDITOR
                    GenericFrameTelemetry.Current?.Forward(light,slot,mask,cb[1+slot].value,cb[9+slot].value,cb[17+slot].value,cb[25+slot].value);
#endif
                    for(int j=0;j<actors.Length;j++)if((mask&(1<<j))!=0)cb[0].Include(j,1u<<slot);
                    if(traceForward)
                        Debug.Log($"[ForwardSlot] frame={frame} index={slot} id={data.lights[i].id} p={cb[1+slot].value.ToString("R")} c={cb[9+slot].value.ToString("R")} a={cb[17+slot].value.ToString("R")} d={cb[25+slot].value.ToString("R")}");
                    slot++;
                }
                cb[0].Include(15,(1u<<slot)-1);
                StudioResources.Lights("Stage.CastForward",slot,8);
                Shader.SetGlobalMatrixArray("_GenericActorCookieUV",cookieUV);
                Shader.SetGlobalVectorArray("_GenericActorCookieSize",cookieSize);
                gpu.SetData(cb);Shader.SetGlobalConstantBuffer(Shader.PropertyToID("ShaderVariablesActorLighting"),gpu,0,33*16);
                if(slot>0)Shader.EnableKeyword(Key);else Shader.DisableKeyword(Key);
                if(Application.isEditor)Debug.Log($"[CastForward] frame={frame} slots={slot} overflow={overflow} mask={cb[0].a:x8}");
            }
            public void Dispose()
            {
                Shader.SetGlobalConstantBuffer(Shader.PropertyToID("ShaderVariablesActorLighting"),(ComputeBuffer)null,0,0);
                if(previous)Shader.EnableKeyword(Key);else Shader.DisableKeyword(Key);
                foreach(int id in cookies)Shader.SetGlobalTexture(id,null);
                StudioResources.Free("Stage.ForwardCB");
                gpu.Dispose();
            }
        }
        ForwardCast forward;
        const string RigKey="GenericLightRig";
        readonly LiveContext ctx;
        readonly GameObject root;
        internal GameObject PreviewRoot => root;
        readonly Transform head,hips;
        readonly Transform[] castHips;
        readonly NV[] positions;
        int emissionCount;
        public IEnumerable<Transform> Anchors => lamps.Select(l=>l.transform);
        public void Preview(LiveConsoleEffects controls)
        {
            if(root.activeSelf!=controls.Lights) root.SetActive(controls.Lights);
            controls.LightsActive=root.activeInHierarchy;
            GenericDeferredFeature.EmissionCookies(emission,controls.Lights ? emissionCount : 0);
        }
        readonly Light[] lamps;
        struct LampState
        {
            public Transform transform;
            public bool valid,driven,enabled;
            public NV position,color;
            public NQ rotation;
            public float range,cone,inside,intensity;
        }
        readonly LampState[] previousLamps;
        long evaluatedLamps,reusedPoses,reusedSettings;
        readonly bool campusShadows;
        readonly GenericFlares.Source[] flares;
        readonly LightProgram.Beam[] flareOwners;
        readonly Vector4[] emission;
        readonly Dictionary<LightProgram.Node,Transform> joints = new Dictionary<LightProgram.Node,Transform>();
        internal readonly LightProgram data;
        internal Light LightAt(int index)=>lamps[index];
        internal static GenericLightRig For(LiveContext ctx) => (GenericLightRig)ctx.ModuleMetrics[RigKey];
        internal static Vector3 V(NV v) => new Vector3(v.X,v.Y,v.Z);
        internal static Quaternion Q(NQ q) => new Quaternion(q.X,q.Y,q.Z,q.W);
        static NV Read(Transform transform)
        {
            if(!transform)return NV.Zero;
            var p=transform.position;
            return new NV(p.x,p.y,p.z);
        }
        internal static Texture2D Texture(string id)
        {
            var t=GenericStage.Texture(id);
            if(!t)throw new InvalidDataException("纹理 PPtr 未解析 "+id);
            return t;
        }
        static UnityEngine.Texture Cookie(string id,LightType kind)
        {
            if(kind==LightType.Point)return GenericStage.PointCookie(id);
            return Texture(id);
        }
        public GenericLightRig(LiveContext context)
        {
            ctx=context;
            var config=LiveSongConfig.Current;
            string program=File.ReadAllText(config.motionPath);
            data=JsonUtility.FromJson<LightProgram>(program);
            // Pre-Campus exports have no shadow fields. Preserve their static source settings.
            campusShadows=program.Contains("\"useShadow\"") && program.Contains("\"shadowStrength\"");
            if(data==null || data.venue!=config.venue || data.timeline!=config.timeline)
                throw new InvalidDataException("设备运动学数据与场馆或 Timeline 不匹配 "+config.motionPath);
            data.Bind();
            foreach(var node in data.nodes)
            {
                var binding=node.serializedActorBind;
                if(!string.IsNullOrEmpty(binding?.controller))
                {
                    int slot=binding.slot;
                    if(!binding.enabled || slot<0 || (ctx.CastNodes!=null ? slot>=ctx.CastNodes.Length : slot!=0 || ctx.Rig==null))
                        throw new InvalidDataException($"Invalid virtual marker slot {slot} for {node.id}");
                    var rig=ctx.CastNodes!=null?ctx.CastNodes[slot]:ctx.Rig.Nodes;
                    var bone=StageDevices.ActorBone(rig,binding.bone);
                    if(!bone || binding.bone!=node.target)
                        throw new InvalidDataException($"Missing virtual marker {slot}/{binding.bone} for {node.id}");
                    // Offsets from PositionConstraint are carried separately in the light graph.
                    node.scenePosition=binding.bone==LightProgram.HipsXZ
                        ? (Func<double,NV>)(_=>LightProgram.ProjectHipsXZ(Read(bone),Read(rig[0]).Y))
                        : _=>Read(bone);
                    continue;
                }
                var source=GenericStage.SceneSource(node.id);
                if(string.IsNullOrEmpty(source))continue;
                if(node.target==LightProgram.HipsXZ)
                {
                    var marker=GenericStage.Find(source);
                    if(!marker)throw new InvalidDataException($"Missing XZ marker {source}");
                    node.markerHeight=marker.position.y;
                    Debug.Log($"[SceneConstraint] owner={node.id} source={source} baseY={node.markerHeight:R}");
                    continue;
                }
                // Lighting runs before the venue pass. Sample the target's animated ancestors at this tick.
                var sample=GenericStage.PropAnchor(source);
                node.scenePosition=seconds=>{
                    var p=sample(seconds).position;
                    return new NV(p.x,p.y,p.z);
                };
                Debug.Log($"[SceneConstraint] owner={node.id} source={source} target={node.target} aim={node.aim}");
            }
            GenericPlanarReflection.Bind(data.planars.Length);
            foreach(var p in data.planars)
                if(p.enabled && (p.maskType!=0 || p.fullResolution || p.additionalShaderTagId || !string.IsNullOrEmpty(p.mesh)))
                    Debug.LogWarning("[GenericPlanar] unsupported surface "+p.id);
            if(ctx.CastNodes!=null)
            {
                castHips=ctx.CastNodes.Select(group=>group.FirstOrDefault(n=>n && n.name=="Hips")).ToArray();
                positions=new NV[castHips.Length];
            }
            StageDevices.Bind(data,ctx,program);
            head=(ctx.Rig?.Nodes??ctx.CastNodes?[0])?.FirstOrDefault(n=>n && n.name=="Head");
            hips=(ctx.Rig?.Nodes??ctx.CastNodes?[0])?.FirstOrDefault(n=>n && n.name=="Hips");
            lamps=new Light[data.lights.Length];
            previousLamps=new LampState[lamps.Length];
            emission=new Vector4[data.lights.Count(x=>x.emission && !string.IsNullOrEmpty(x.cookie))];
            foreach(var beam in data.beams)
                if(!beam.direct){BindJoint(beam.h);BindJoint(beam.v);}
            foreach(var track in data.animations)foreach(var slot in track.clips)BindJoint(slot.node);
            foreach(var l in data.lights)if(!string.IsNullOrEmpty(l.cookie))Cookie(l.cookie,(LightType)l.kind);
            root=new GameObject("Generic_Lights");
            for(int i=0;i<lamps.Length;i++)
            {
                var source=data.lights[i];
                var go=new GameObject("S4A|"+source.id);
                go.transform.SetParent(root.transform,false);
                var light=lamps[i]=go.AddComponent<Light>();
                previousLamps[i].transform=go.transform;
                light.enabled=false;
                light.type=(LightType)source.kind;
                light.shadows=LightShadows.None;
                light.renderingLayerMask=source.mask;
                if(!string.IsNullOrEmpty(source.cookie))
                {
                    var cookie=Cookie(source.cookie,light.type);
                    light.cookie=cookie;
                    if(light.cookie!=cookie)throw new InvalidDataException("Light rejected cookie "+source.cookie);
                    if(cookie is Cubemap && Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_MATERIAL_QA")=="1")
                        Debug.Log($"[StagePointCookie] id={source.id} source={source.cookie} kind={light.type} dimension={light.cookie.dimension} width={light.cookie.width}");
                    light.cookieSize=source.size;
                }
            }
            GenericActorShadowFeature.BindSpots(program,data.lights.Select(x=>x.id).ToArray(),lamps);
            flares=GenericStage.Flares ?? Array.Empty<GenericFlares.Source>();
            flareOwners=new LightProgram.Beam[flares.Length];
            var devices=data.beams.ToDictionary(b=>b.id);
            for(int i=0;i<flares.Length;i++)
            {
                var f=flares[i];
                f.anchor=GenericStage.Find(f.go);
                if(!f.anchor)throw new InvalidDataException("ProFlare 挂点丢失 "+f.id);
                if(!string.IsNullOrEmpty(f.device))flareOwners[i]=devices[f.device];
            }
            if(flares.Length!=0)
                GenericFlares.Bind(flares,Texture,StudioBindings.Current.flare);
            ctx.ModuleMetrics[RigKey]=this;
            Debug.Log($"[GenericRig] lights={lamps.Length} beams={data.beams.Length} joints={joints.Count} decals={data.decals.Length} animations={data.animations.Length} equipment={data.equipment.Length}");
        }
        void BindJoint(LightProgram.Node n)
        {
            var t=GenericStage.Find(n.id);
            if(t)joints[n]=t;
        }
        public void Evaluate(int frame)
        {
#if UNITY_EDITOR
            GenericFrameTelemetry.Begin(ctx,this,frame);
#endif
            // CampusVirtualActorController.get_rootPosition uses hip X/Z at the actor origin's height.
            if(positions!=null)for(int i=0;i<positions.Length;i++)
            {
                NV rootPos=Read(ctx.CastNodes[i][0]);
                NV v=castHips[i]?Read(castHips[i]):rootPos;
                positions[i]=new NV(v.X,rootPos.Y,v.Z);
            }
            using(SampleCost.Track(SamplePart.LightProgram))
                data.Evaluate(LiveSongConfig.Seconds(frame),Read(head),Read(hips),positions);
            var planarTime=SampleCost.Track(SamplePart.Planars);
            for(int i=0;i<data.planars.Length;i++)
            {
                var p=data.planars[i];
                GenericPlanarReflection.Place(i,p.enabled && p.node.visible && p.maskType==0 &&
                    !p.fullResolution && !p.additionalShaderTagId && string.IsNullOrEmpty(p.mesh),
                    V(p.node.world.Translation),Q(p.node.rotation),p.size,p.layerMask,p.renderingLayerMask,
                    p.minimumRenderQueue,p.maximumRenderQueue);
            }
            foreach(var binding in joints)
            {
                var n=binding.Key;
                binding.Value.SetLocalPositionAndRotation(V(n.pos),Q(n.local));
                binding.Value.localScale=V(n.scale);
            }
            GenericActorShadowFeature.ScenicLight=null;
            planarTime.Dispose();
            Shader.SetGlobalFloat("_StageShadowStrength",0);
            using(SampleCost.Track(SamplePart.StageDevices))StageDevices.Sample(data,ctx,frame,positions);
            int visible=0,count=0;
            evaluatedLamps+=lamps.Length;
            using(SampleCost.Track(SamplePart.Lamps))
            for(int i=0;i<lamps.Length;i++)
            {
                var l=lamps[i];var src=data.lights[i];
                ref var prior=ref previousLamps[i];
                var tr=prior.transform;
                var position=src.node.world.Translation;
                var rotation=src.node.rotation;
                bool driven=src.driver!=null && src.driver.weight>0;
                // These lamps belong to this rig. Reapply their absolute base
                // pose throughout a constraint and on its first inactive frame.
                if(!prior.valid || prior.driven || driven || !prior.position.Equals(position) || !prior.rotation.Equals(rotation)){
                    tr.SetPositionAndRotation(V(position),Q(rotation));
                    StageDevices.Pose(src,tr);
                    prior.position=position;prior.rotation=rotation;
                }else reusedPoses++;
                prior.driven=driven;
                var type=l.type;
                if(campusShadows && src.driver!=null && type==LightType.Spot)
                    GenericActorShadowFeature.SetCampusSpot(l,src.driver.castsShadow,src.driver.mixedShadowStrength);
                GenericPunctual.Animate(l,src.backLightingIntensity,src.mainLightShadowStrength,src.specularStrength);
                if(type==LightType.Directional)
                {
                    GenericActorShadowFeature.ScenicLight=l;
                    GenericActorShadowFeature.Scenic=-tr.forward;
                    Shader.SetGlobalFloat("_StageShadowStrength",src.lit?Mathf.Clamp01(src.intensity):0);
                }
                bool writeRange=!prior.valid || prior.range!=src.length;
                bool writeAngle=type==LightType.Spot && (!prior.valid || prior.cone!=src.cone || prior.inside!=src.inside);
                if(writeRange){l.range=src.length;prior.range=src.length;}
                if(writeAngle){
                    l.spotAngle=src.cone;l.innerSpotAngle=src.inside;
                    prior.cone=src.cone;prior.inside=src.inside;
                }
                var c=src.color;
                float intensity=Mathf.Max(0,src.intensity);
                bool writeColor=!prior.valid || !prior.color.Equals(c);
                bool writeIntensity=!prior.valid || prior.intensity!=intensity;
                if(writeColor){l.color=new Color(c.X,c.Y,c.Z);prior.color=c;}
                if(writeIntensity){l.intensity=intensity;prior.intensity=intensity;}
                bool enabled=src.lit && intensity>0 && c.X>=0 && c.Y>=0 && c.Z>=0;
                if(!prior.valid || prior.enabled!=enabled){l.enabled=enabled;prior.enabled=enabled;}
                else if(!writeRange && !writeAngle && !writeColor && !writeIntensity)reusedSettings++;
                prior.valid=true;
                if(!enabled)continue;
                visible++;
                if(src.emission && l.cookie)
                {
                    var p=tr.position;
                    float w=(src.mask & data.environmentMask)!=0 ? 1:0;
                    emission[count++]=new Vector4(p.x,p.y,p.z,w);
                }
            }
            for(int i=0;i<flares.Length;i++)
            {
                var b=flareOwners[i];
                if(b!=null)
                    flares[i].Drive(b.flareIndex,b.flareScale,V(b.color),b.intensity);
            }
            if(ctx.CastNodes!=null || ctx.ActorRenderers!=null){
                forward??=new ForwardCast(ctx);
                using(SampleCost.Track(SamplePart.Forward))forward.Upload(ctx.MainCamera,lamps,data,frame);
            }
            LiveSongConfig.FlareFrame(frame,ctx.CurrentShotName,LiveSongConfig.Current.fps,LiveSongConfig.Seconds(frame));
            emissionCount=count;
            StudioResources.Lights("Stage.Active",visible,lamps.Length);
            StudioResources.Lights("Stage.Emission",count,emission.Length);
            GenericDeferredFeature.EmissionCookies(emission,count);
            ctx.StageDrivenLights=lamps.Length;
            ctx.StageLitLights=visible;
        }
        public void Dispose()
        {
            Debug.Log($"[StageLamp] evaluated={evaluatedLamps} reusedPoses={reusedPoses} reusedSettings={reusedSettings}");
            GenericPlanarReflection.Bind(0);
            GenericActorShadowFeature.ClearSpots();
            forward?.Dispose();
#if UNITY_EDITOR
            GenericFrameTelemetry.Stop();
#endif
            GenericBeams.Clear();
            GenericFlares.Clear();
            GenericDeferredFeature.EmissionCookies(null,0);
            ctx.ModuleMetrics.Remove(RigKey);
            if(root)UnityEngine.Object.DestroyImmediate(root);
        }
    }
}
#endif
