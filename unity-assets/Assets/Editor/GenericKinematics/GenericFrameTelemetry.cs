#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using U = UnityEngine.Object;

namespace TrueLive.All001
{
    // Read-only observer for the offline GenericLive editor pipeline. No scene objects are created.
    internal sealed class GenericFrameTelemetry : GenericSubmitTrace
    {
        static GenericFrameTelemetry session;
        internal static GenericFrameTelemetry Current => Active as GenericFrameTelemetry;
        static bool checkedEnv;
        static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
        readonly int lo,hi;
        readonly LiveContext ctx;
        readonly GenericLightRig rig;
        readonly LightProgram data;
        readonly Camera camera;
        readonly StreamWriter clocks,objects,props;
        readonly MaterialPropertyBlock common=new MaterialPropertyBlock(),slot=new MaterialPropertyBlock();
        readonly Dictionary<Light,string> lamps=new Dictionary<Light,string>();
        readonly Dictionary<Renderer,string> lasers=new Dictionary<Renderer,string>();
        readonly Dictionary<string,Renderer> heads=new Dictionary<string,Renderer>();
        readonly Dictionary<string,string> submitted=new Dictionary<string,string>(),forward=new Dictionary<string,string>();
        readonly Dictionary<string,string> mask=new Dictionary<string,string>();
        readonly Dictionary<string,Material> materials=new Dictionary<string,Material>();
        readonly Dictionary<string,Matrix4x4> drawMatrices=new Dictionary<string,Matrix4x4>();
        readonly List<string> beams=new List<string>(),decals=new List<string>();
        sealed class LaserSample
        {
            public LightProgram.Writer cue;
            public double clock,power;
            public Vector3 color;
            public float spread,length,radius;
        }
        readonly Dictionary<string,LaserSample> laserState=new Dictionary<string,LaserSample>();
        Material beamMaterial;
        int frame,render,step,attempt,rows,propertyRows;
        double seconds,startDSP;
        bool observing;
        internal static void Begin(LiveContext context,GenericLightRig rig,int frame)
        {
            if(!checkedEnv)
            {
                checkedEnv=true;
                var range=Environment.GetEnvironmentVariable("GENERIC_TELEMETRY_RANGE");
                if(!string.IsNullOrWhiteSpace(range) && Application.isBatchMode)
                {
                    var p=range.Split(':');
                    if(p.Length!=2 || !int.TryParse(p[0],out int a) || !int.TryParse(p[1],out int b) || a<0 || b<a)
                        throw new ArgumentException("GENERIC_TELEMETRY_RANGE expects first:last (inclusive)");
                    session=new GenericFrameTelemetry(context,rig,a,b);
                }
            }
            Active=null;
            if(session==null || frame<session.lo || frame>session.hi)return;
            Active=session;
            session.ResetFrame(frame);
        }
        internal static void Stop()
        {
            Active=null;checkedEnv=false;
            var s=session;session=null;
            if(s==null)return;
            RenderPipelineManager.beginCameraRendering-=s.Open;
            RenderPipelineManager.endCameraRendering-=s.Close;
            s.objects.Dispose();s.props.Dispose();s.clocks.Dispose();
        }
        static string Str(object o)
        {
            if(o==null)return "NA";
            if(o is float f)return f.ToString("R",Inv);
            if(o is double d)return d.ToString("R",Inv);
            if(o is bool b)return b?"1":"0";
            if(o is Vector3 v)return Str(v.x)+" "+Str(v.y)+" "+Str(v.z);
            if(o is Vector4 w)return Str(w.x)+" "+Str(w.y)+" "+Str(w.z)+" "+Str(w.w);
            if(o is Quaternion q)return Str(new Vector4(q.x,q.y,q.z,q.w));
            if(o is Color c)return Str((Vector4)c);
            if(o is Matrix4x4 m)return Str(m.GetRow(0))+" "+Str(m.GetRow(1))+" "+Str(m.GetRow(2))+" "+Str(m.GetRow(3));
            if(o is Texture t)return t ? t.name+"#"+t.GetInstanceID()+" "+t.width+"x"+t.height+" "+t.dimension+" "+t.filterMode+" "+t.wrapModeU+"/"+t.wrapModeV+" mips="+t.mipmapCount : "unbound";
            return Convert.ToString(o,Inv);
        }
        static void Row(StreamWriter w,params object[] fields)
        {
            for(int i=0;i<fields.Length;i++)
            {
                if(i!=0)w.Write(',');
                string s=Str(fields[i]);
                if(s.Contains(',')||s.Contains('"')||s.Contains('\n')||s.Contains('\r'))
                { w.Write('"');w.Write(s.Replace("\"","\"\""));w.Write('"'); }
                else w.Write(s);
            }
            w.WriteLine();
        }
        GenericFrameTelemetry(LiveContext c,GenericLightRig r,int a,int b)
        {
            ctx=c;rig=r;data=r.data;camera=c.MainCamera;lo=a;hi=b;
            var dir=Path.Combine(ctx.OutDir,"telemetry");
            Directory.CreateDirectory(dir);
            StreamWriter Csv(string file,string header)
            {
                var w=new StreamWriter(new FileStream(Path.Combine(dir,file+".csv"),FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(true));
                w.WriteLine(header);return w;
            }
            objects=Csv("objects","render,frame,kind,id,source_go,source_or_scene_path,runtime_path,address,source_enabled,hierarchy_active,component_enabled,evaluated_active,queued,visible_list,submitted,draw_path,forward_slot,reason,intensity,rgb,world_position,rotation_xyzw,world_scale,range,outer_deg,inner_deg,cookie_or_source_material,shader,material,keywords,notes,source_local_scale,source_world_matrix,draw_world_matrix,draw_position,draw_lossy_scale,draw_rotation_xyzw,matrix_source");
            props=Csv("properties","render,frame,id,role,material,shader,keywords,source,property,type,value,material_instance,value_access");
            clocks=Csv("clocks","render,step,attempt,frame,sequence,shot,timeline_s,timeline_source,fps,engine_delta_s,unscaled_delta_s,dsp_start_s,dsp_end_s,dsp_source,audio_sources,audio_playing,sync_state,audio_offset_s,camera,objects,properties,first,last");
            for(int i=0;i<data.lights.Length;i++)lamps.Add(r.LightAt(i),data.lights[i].id);
            foreach(var d in data.lasers??Array.Empty<StageDevices.Laser>())lasers.Add(d.ObservedRenderer,d.beam);
            RenderPipelineManager.beginCameraRendering+=Open;
            RenderPipelineManager.endCameraRendering+=Close;
        }
        void ResetFrame(int f)
        {
            frame=f;seconds=LiveSongConfig.Seconds(f);step++;attempt=0;
            forward.Clear();laserState.Clear();heads.Clear();beams.Clear();decals.Clear();
        }
        internal void Optics(Material m){beamMaterial=m;beams.Clear();decals.Clear();}
        internal void Queue(string id,bool decal)=>(decal?decals:beams).Add(id);
        internal void Head(string id,Renderer r){if(r)heads[id]=r;}
        internal void Forward(Light l,int index,int actors,Vector4 pos,Vector4 color,Vector4 att,Vector4 axis)
            =>forward[lamps[l]]=index+" mask="+actors+" position="+Str(pos)+" color="+Str(color)+" attenuation="+Str(att)+" axis="+Str(axis);
        internal void Laser(StageDevices.Laser d,LightProgram.Writer cue,double clock,double power,System.Numerics.Vector3 color,int spread,float length,float radius)
            =>laserState[d.beam]=new LaserSample{cue=cue,clock=clock,power=power,color=GenericLightRig.V(color),spread=spread,length=length,radius=radius};
        void Open(ScriptableRenderContext _,Camera cam)
        {
            if(Active!=this||cam!=camera)return;
            startDSP=AudioSettings.dspTime;
            render++;attempt++;observing=true;rows=propertyRows=0;
            submitted.Clear();mask.Clear();materials.Clear();drawMatrices.Clear();
        }
        static string PathOf(Transform t)
        {
            if(!t)return null;
            var result="";
            for(;t;t=t.parent)result="/"+t.name+"["+t.GetSiblingIndex()+"]"+result;
            return result;
        }
        static string SourcePath(LightProgram.Node n)
        {
            if(n==null)return null;
            var result="";
            for(;n!=null;n=n.up)result="/"+n.id+result;
            return result;
        }
        string ID(Light light)=>lamps.TryGetValue(light,out string id)?id:"UnityLight:"+PathOf(light.transform)+"#"+Array.IndexOf(light.GetComponents<Light>(),light);
        public override void Mask(Camera cam,Light light,bool main,int index,uint effective)
        {
            if(!observing||cam!=camera)return;
            string id=ID(light);
            mask[id]=(main?"main":"additional["+index+"]")+" mask="+effective;
            if(effective!=0)submitted[id]=main?"main-mask":"additional-mask";
        }
        public override void Lamp(Camera cam,Light light,Material m,MaterialPropertyBlock b,Matrix4x4 model)
        {
            if(!observing||cam!=camera)return;
            Draw(ID(light),"punctual-pass0+1",m,b,model);
        }
        public override void Volume(Camera cam,int index,Material m,MaterialPropertyBlock b,bool decal,Matrix4x4 model)
        {
            if(!observing||cam!=camera)return;
            Draw((decal?decals:beams)[index],decal?"decal-pass2":"beam-pass0",m,b,model);
        }
        public override void Surface(Camera cam,Renderer r,Material m,int index)
        {
            if(observing&&cam==camera&&lasers.TryGetValue(r,out var id))Draw(id,"transparent-pass0-slot"+index,m,null,r.localToWorldMatrix);
        }
        void Draw(string id,string route,Material m,MaterialPropertyBlock block,Matrix4x4 model)
        {
            submitted[id]=submitted.TryGetValue(id,out string prior)?prior+"|"+route:route;
            materials[id]=m;drawMatrices[id]=model;
            if(block==null)return;
            foreach(string key in route.StartsWith("beam")?BeamParams:route.StartsWith("decal")?DecalParams:LampParams)
            {
                object value=null;string type="unset";
                if(block.HasVector(key)){value=block.GetVector(key);type="Vector";}
                else if(block.HasMatrix(key)){value=block.GetMatrix(key);type="Matrix";}
                else if(block.HasTexture(key)){value=block.GetTexture(key);type="Texture";}
                Prop(id,"draw",m,"command-MPB",key,type,value);
            }
        }
        static readonly string[] BeamParams={"_BeamRGB","_BeamCone","_BeamProfile","_BeamGlare","_BeamNoiseTime"};
        static readonly string[] LampParams={"_Volume","_LampPosition","_LampAxis","_LampColor","_LampAttenuation","_LampControls","_GoboSize","_Gobo","_CookieProjection","_LocalShadowParams","_LocalShadowVP","_LocalShadowMap"};
        static readonly string[] DecalParams={"_DecalAtlas","_DecalOrigin","_DecalRadiance","_DecalArea","_DecalUV"};
        static string Keys(Material m)=>!m?null:m.shaderKeywords.Length==0?"none":string.Join("|",m.shaderKeywords);
        void Prop(string id,string role,Material m,string source,string key,string type,object value)
        {
            Row(props,render,frame,id,role,m?m.name:null,m&&m.shader?m.shader.name:null,Keys(m),source,key,type,value,
                m?(int?)m.GetInstanceID():null,type=="Color"?"GetVector/RGBA":type=="ColorAPI"?"GetColor/RGBA":null);propertyRows++;
        }
        void Inspect(string id,string role,Material m,Renderer r=null,int sub=0)
        {
            if(!m||!m.shader){Prop(id,role,m,"unavailable",null,null,null);return;}
            common.Clear();slot.Clear();
            if(r && r.HasPropertyBlock()){r.GetPropertyBlock(common);r.GetPropertyBlock(slot,sub);}
            var block=slot.isEmpty?common:slot;
            var shader=m.shader;
            Prop(id,role,m,"material","renderQueue","Int",m.renderQueue);
            for(int i=0;i<shader.GetPropertyCount();i++)
            {
                string key=shader.GetPropertyName(i);
                var type=shader.GetPropertyType(i);
                bool found=block.HasProperty(key);
                string source=found?(slot.isEmpty?"renderer-MPB":"slot-MPB"):"material";
                object value;
                switch(type)
                {
                    case ShaderPropertyType.Texture:
                        value=found?block.GetTexture(key):m.GetTexture(key);
                        string st=key+"_ST";
                        Vector2 sc=m.GetTextureScale(key),offset=m.GetTextureOffset(key);
                        Prop(id,role,m,block.HasVector(st)?"MPB":"material",st,"Vector",block.HasVector(st)?block.GetVector(st):new Vector4(sc.x,sc.y,offset.x,offset.y));
                        break;
                    case ShaderPropertyType.Int:value=found?block.GetInteger(key):m.GetInteger(key);break;
                    case ShaderPropertyType.Color:
                        Prop(id,role,m,source,key,"ColorAPI",found?block.GetColor(key):m.GetColor(key));
                        value=found?block.GetVector(key):m.GetVector(key);break;
                    case ShaderPropertyType.Vector:value=found?block.GetVector(key):m.GetVector(key);break;
                    default:value=found?block.GetFloat(key):m.GetFloat(key);break;
                }
                Prop(id,role,m,source,key,type.ToString(),value);
            }
            if(block.HasVector("_EmissionColor")&&!m.HasProperty("_EmissionColor"))
                Prop(id,role,m,"MPB","_EmissionColor","Vector",block.GetVector("_EmissionColor"));
        }
        void Device(string kind,string id,string go,string path,Transform tr,int? address,bool? enabled,bool? active,bool? component,
            bool lit,bool? queued,string reason,object power,Vector3 color,Vector3 pos,Quaternion rot,Vector3 scale,
            float? range,float? outer,float? inner,string source,Material material,string notes,Vector3? localScale=null,Matrix4x4? sourceWorld=null)
        {
            var visible=mask.TryGetValue(id,out var vis);
            bool drawn=submitted.TryGetValue(id,out string route);
            bool cast=forward.TryGetValue(id,out string slotText);
            if(materials.TryGetValue(id,out var actual))material=actual;
            if(material)Inspect(id,"device",material);
            else Prop(id,"device",null,"no-device-material",null,null,null);
            bool hasDraw=drawMatrices.TryGetValue(id,out var model);
            Row(objects,render,frame,kind,id,go,path,PathOf(tr),address,enabled,active,component,lit,queued,
                visible?vis:(kind=="lamp"||kind=="unity-light"?"absent":"NA"),drawn||cast,route,slotText,
                drawn||cast?"submitted":reason,power,color,pos,rot,scale,range,outer,inner,source,material?material.shader.name:null,
                material?material.name:null,Keys(material),notes,localScale,sourceWorld,
                hasDraw?(Matrix4x4?)model:null,hasDraw?(Vector3?)(Vector3)model.GetColumn(3):null,
                hasDraw?(Vector3?)model.lossyScale:null,hasDraw?(Quaternion?)model.rotation:null,
                hasDraw?(kind=="laser"?"Renderer.localToWorldMatrix":"CommandBuffer.DrawMesh"):null);
            rows++;
        }
        void OutputLamp(Light l,LightProgram.Lamp src)
        {
            string id=ID(l);
            var t=l.transform;
            bool spot=l.type==LightType.Spot;
            var status=!l.enabled?"disabled":!l.gameObject.activeInHierarchy?"inactive":!mask.ContainsKey(id)?"outside-visible-list":"visible-no-submit";
            Device(src==null?"unity-light":"lamp",id,src?.go,SourcePath(src?.node)??PathOf(t),t,src?.address,src?.enabled,
                l.gameObject.activeInHierarchy,l.enabled,l.isActiveAndEnabled,null,status,l.intensity,new Vector3(l.color.r,l.color.g,l.color.b),
                t.position,t.rotation,t.lossyScale,l.range,spot?l.spotAngle:(float?)null,spot?l.innerSpotAngle:(float?)null,src?.cookie,
                src!=null&&(spot||l.type==LightType.Point)?GenericPunctual.ObserverMaterial:null,
                l.type+" lightMask="+l.renderingLayerMask+" sourceLit="+Str(src?.lit)+" sourcePower="+Str(src?.intensity)+" shadow="+l.shadows+" shadowStrength="+Str(l.shadowStrength));
            Prop(id,"component",null,"light","cookie","Texture",l.cookie);
        }
        void Close(ScriptableRenderContext _,Camera cam)
        {
            if(!observing||cam!=camera)return;
            double endDSP=AudioSettings.dspTime;
            observing=false;
            var audio=U.FindObjectsByType<AudioSource>(FindObjectsInactive.Include,FindObjectsSortMode.None);
            int playing=audio.Count(x=>x.isPlaying);
            for(int i=0;i<data.lights.Length;i++)OutputLamp(rig.LightAt(i),data.lights[i]);
            foreach(var l in U.FindObjectsByType<Light>(FindObjectsInactive.Include,FindObjectsSortMode.InstanceID))
                if(!lamps.ContainsKey(l))OutputLamp(l,null);
            foreach(var b in data.beams)
            {
                bool queued=beams.Contains(b.id);
                var tr=GenericStage.Find(b.go);
                Device("beam",b.id,b.go,SourcePath(b.node),tr,b.address,b.enabled,b.node.visible,null,b.lit,queued,
                    !b.lit?"unlit":!queued?"zero-emission-or-not-queued":"queued-no-draw",b.intensity,GenericLightRig.V(b.color),
                    GenericLightRig.V(b.origin),GenericLightRig.Q(b.rotation),Vector3.one,b.range,b.angle,null,b.source,beamMaterial,
                    "direct="+Str(b.direct)+" writer="+Str(b.writer)+" attached="+Str(b.attached)+" flareScale="+Str(b.flareScale));
                if(heads.TryGetValue(b.id,out var head))
                {
                    var list=head.sharedMaterials;
                    for(int i=0;i<list.Length;i++)Inspect(b.id,"head["+i+"]",list[i],head,i);
                }
                else Prop(b.id,"head",null,"no-bound-head",null,null,null);
            }
            foreach(var d in data.decals)
            {
                bool queued=decals.Contains(d.id);
                var size=GenericLightRig.V(LightProgram.Vec(d.size));
                // LightProgram uses System.Numerics row vectors. Unity takes column vectors.
                // Preserve the full matrix (including reflections/shear) separately from lossyScale.
                var n=d.node.world;
                var sourceWorld=new Matrix4x4(new Vector4(n.M11,n.M12,n.M13,n.M14),
                    new Vector4(n.M21,n.M22,n.M23,n.M24),new Vector4(n.M31,n.M32,n.M33,n.M34),
                    new Vector4(n.M41,n.M42,n.M43,n.M44));
                Device("decal",d.id,d.go,SourcePath(d.node),GenericStage.Find(d.go),null,d.enabled,d.node.visible,null,d.enabled&&d.node.visible,queued,
                    !d.enabled?"disabled":!d.node.visible?"inactive":!queued?"not-queued":"queued-no-draw",null,GenericLightRig.V(LightProgram.Vec(d.rgb)),
                    GenericLightRig.V(d.node.world.Translation),GenericLightRig.Q(d.node.rotation),sourceWorld.lossyScale,null,null,null,null,
                    GenericPunctual.ObserverMaterial,"size="+Str(size)+" kind="+d.kind,GenericLightRig.V(d.node.scale),sourceWorld);
            }
            foreach(var d in data.lasers??Array.Empty<StageDevices.Laser>())
            {
                var r=d.ObservedRenderer;var t=r.transform;
                var s=laserState[d.beam];
                string reason=s.cue==null?"no-cue":!r.enabled?"no-visible-rays":!r.gameObject.activeInHierarchy?"inactive":
                    (camera.cullingMask & (1<<r.gameObject.layer))==0?"layer-culled":
                    !GeometryUtility.TestPlanesAABB(GeometryUtility.CalculateFrustumPlanes(cam),r.bounds)?"frustum-culled":"not-submitted";
                Device("laser",d.beam,d.beam,PathOf(t),t,d.address,null,r.gameObject.activeInHierarchy,r.enabled,s.cue!=null,
                    null,reason,s.power,s.color,t.position,t.rotation,t.lossyScale,s.length,s.spread,null,d.material,r.sharedMaterial,
                    "cue="+Str(s.cue?.id)+" cueClock="+Str(s.clock)+" visible="+d.visible+" count="+Str(s.cue?.laserCount)+" radius="+Str(s.radius)+
                    " vertexRGBWhenOn="+Str(s.color*(float)s.power));
                Inspect(d.beam,"slot[0]",r.sharedMaterial,r);
            }
            Row(clocks,render,step,attempt,frame,LiveSongConfig.EngineSample(frame),ctx.CurrentShotName,seconds,
                LiveSongConfig.HasSample(frame)?"LiveSongConfig.SetSample":"LiveSongConfig.frame/fps",LiveSongConfig.Current.fps,
                LiveSongConfig.EngineDelta,LiveSongConfig.UnscaledDelta,startDSP,endDSP,"Unity.AudioSettings.dspTime",audio.Length,playing,
                playing==0?"offline-no-playing-source":"unpaired-source-playing",null,PathOf(cam.transform),rows,propertyRows,lo,hi);
            objects.Flush();props.Flush();clocks.Flush();
        }
    }
}
#endif

