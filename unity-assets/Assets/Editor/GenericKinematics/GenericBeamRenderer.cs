using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace TrueLive.All001
{
    sealed partial class Stage4bLightConsumer
    {
        readonly LightProgram program;
        [Serializable] sealed class Optics
        {
            public string venue,timeline;
            public GenericPunctual.Properties[] lights;
            public BeamOptics[] beams;
        }
        [Serializable] sealed class BeamOptics
        {
            public string id,go;
            public float front,back,near,inside;
            public bool advanced;
            [NonSerialized] public Renderer lamp;
            [NonSerialized] public Light spot;
        }
        Optics genericOptics;
        readonly bool traceMotion=Environment.GetEnvironmentVariable("GAKUMAS_LIGHT_EVIDENCE")=="1";
        static Transform Emitter(Transform parent,string name,Mesh mesh,Material material,out MeshRenderer renderer)
        {
            var obj=new GameObject(name);
            obj.transform.SetParent(parent,false);
            obj.AddComponent<MeshFilter>().sharedMesh=mesh;
            renderer=obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial=material;
            renderer.shadowCastingMode=ShadowCastingMode.Off;
            renderer.receiveShadows=false;
            return obj.transform;
        }
        void InitOptics()
        {
            string dir=LiveSongConfig.Current.lightingPath;
            string contract=Path.Combine(dir,program.venue+"-optics.json");
            if(!File.Exists(contract))throw new FileNotFoundException("GenericLive requires the venue optics manifest. Check lightingPath.",contract);
            {
                genericOptics=JsonUtility.FromJson<Optics>(File.ReadAllText(contract));
                if(genericOptics.venue!=program.venue || genericOptics.timeline!=program.timeline ||
                   genericOptics.lights.Length!=program.lights.Length || genericOptics.beams.Length!=program.beams.Length)
                    throw new InvalidDataException("光学数据与设备版本不符 "+contract);
                var rig=GenericLightRig.For(ctx);
                GenericPunctual.Bind(dir);
                for(int i=0;i<genericOptics.lights.Length;i++)
                {
                    if(genericOptics.lights[i].id!=program.lights[i].id)throw new InvalidDataException(contract);
                    GenericPunctual.Register(rig.LightAt(i),genericOptics.lights[i]);
                }
                int heads=0;
                for(int i=0;i<genericOptics.beams.Length;i++)
                {
                    var b=genericOptics.beams[i];
                    if(b.id!=program.beams[i].id)throw new InvalidDataException(contract);
                    var beam=program.beams[i];
                    // The stage exporter keeps sourceLight even when the playtime coroutine is off.
                    if(beam.direct && beam.inheritVersion==1 && !string.IsNullOrEmpty(beam.sourceLight))
                    {
                        int j=Array.FindIndex(program.lights,l=>l.id==beam.sourceLight);
                        if(j<0 || program.lights[j].go!=beam.go || (beam.inheritMask & ~15)!=0 ||
                           (!string.IsNullOrEmpty(beam.attached) && beam.attached!=beam.sourceLight))
                            throw new InvalidDataException("Invalid beam light reference "+beam.id);
                        if(program.lights[j].kind==0)b.spot=rig.LightAt(j);
                        else if(beam.inheritMask!=0)throw new InvalidDataException("Expected spot source "+beam.id);
                    }
                    var t=GenericStage.Find(b.go);
                    if(t && t.TryGetComponent<Renderer>(out b.lamp))heads++;
                }
                beamConeMesh=GenericPunctual.ReadMesh(dir,"beam");
                beamMaterial=CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Beam"));
                // 沿用消费者持有的纹理槽，随 Dispose 释放。星芒图集由独立系统持有。
                flareAtlas=new Texture2D(512,32,TextureFormat.Alpha8,false,true)
                    // P2594 PS73 s1，CreateSamplerState 99074569。原图仅一个 mip。
                    { name="Generic_VLB_Noise", wrapMode=TextureWrapMode.Repeat,
                      filterMode=FilterMode.Trilinear, anisoLevel=2 };
                flareAtlas.LoadRawTextureData(File.ReadAllBytes(Path.Combine(dir,"noise.a8")));
                flareAtlas.Apply(false,true);
                beamMaterial.SetTexture("_BeamNoise",flareAtlas);
                GenericBeams.Bind(beamConeMesh,beamMaterial,program.beams.Length);
                Debug.Log($"[GenericOptics] registered={genericOptics.lights.Length} heads={heads} beams={genericOptics.beams.Length} indices={beamConeMesh.GetIndexCount(0)}");
            }
            decalQuadMesh=UnityEngine.Object.Instantiate(Resources.GetBuiltinResource<Mesh>("Cube.fbx"));
            if(genericOptics==null)foreach(var beam in program.beams)
            {
                beamTransforms.Add(Emitter(root.transform,"Beam|"+beam.id,beamConeMesh,beamMaterial,out var renderer));
                beamRenderers.Add(renderer);
            }
            GenericPunctual.BindDecals(decalQuadMesh,program.decals.Length);
            needDepth=new BeamDepth();
            RenderPipelineManager.beginCameraRendering+=BeforeCamera;
        }
        static readonly Quaternion BeamToLens=Quaternion.FromToRotation(Vector3.down,Vector3.forward);
        // DownscaleSystemRendererFeature.AddRenderPasses 0x8157591 refreshes all VLB entities.
        // VLBEntityManager.UpdateEntityData 0x70423D5 invokes slot 8 even without CoPlaytimeUpdate.
        // Read the current pose and properties after StageDevices.Sample and StageDevices.Pose.
        static void RefreshSpot(LightProgram.Beam b,Light light)
        {
            var tr=light.transform;
            var p=tr.position;
            var q=tr.rotation;
            var a=tr.forward;
            b.origin=new System.Numerics.Vector3(p.x,p.y,p.z);
            b.rotation=new System.Numerics.Quaternion(q.x,q.y,q.z,q.w);
            b.axis=new System.Numerics.Vector3(a.x,a.y,a.z);
            // AssignPropertiesFromAttachedSpotLight 0x70581D0 and ClampProperties 0x70585D0.
            if((b.inheritMask&1)!=0)b.intensity=Mathf.Max(0,light.intensity*b.multiplier);
            if((b.inheritMask&2)!=0)
            {
                var c=light.color;
                b.color=new System.Numerics.Vector3(c.r,c.g,c.b);
            }
            if((b.inheritMask&4)!=0)b.angle=Mathf.Clamp(light.spotAngle*b.spotAngleMultiplier,.1f,179.9f);
            if((b.inheritMask&8)!=0)b.range=Mathf.Max(.01f,light.range*b.fallOffEndMultiplier);
            // The beam owns its own enable flag. The spot supplies properties regardless of Light.enabled.
            b.lit=b.node.visible && b.enabled && b.intensity>0 && b.color.LengthSquared()>0 &&
                  b.range>0 && b.angle>0 && b.angle<180;
        }
        // LiveLightBasic.OnApply +007b 至 +00aa。设备先截断低值，再写光束颜色和灯头材质。
        void Submit(int index, LightProgram.Beam b, float time)
        {
            var param=genericOptics.beams[index];
            if(param.spot)RefreshSpot(b,param.spot);
#if UNITY_EDITOR
            GenericFrameTelemetry.Current?.Head(b.id,param.lamp);
#endif
            var c=GenericLightRig.V(b.color);
            if(!b.direct)
            {
                c=GenericLightRig.V(LightProgram.BeamEmission(b));
                if(param.lamp)
                {
                    // LiveLightBasic.OnApply +05c3..+0625。保留同一 Renderer 上的光照贴图与层。
                    param.lamp.GetPropertyBlock(beamMPB);
                    beamMPB.SetColor("_EmissionColor",3*new Color(c.x,c.y,c.z,LightProgram.Gate(b.intensity)));
                    param.lamp.SetPropertyBlock(beamMPB);
                }
            }
            if(!b.lit || c.sqrMagnitude==0)return;
            var origin=GenericLightRig.V(b.origin);
            var q=GenericLightRig.Q(b.rotation);
            var block=GenericBeams.Add(Matrix4x4.TRS(origin,q,Vector3.one));
#if UNITY_EDITOR
            GenericFrameTelemetry.Current?.Queue(b.id,false);
#endif
            c=new Vector3(Mathf.GammaToLinearSpace(c.x),Mathf.GammaToLinearSpace(c.y),Mathf.GammaToLinearSpace(c.z));
            float start=b.coneRadiusStart,end=b.range*Mathf.Tan(b.angle*Mathf.Deg2Rad*.5f);
            float slope=(end-start)/b.range;
            float cos=1/Mathf.Sqrt(1+slope*slope);
            float apex=start/(Mathf.Abs(slope)<.0001f?(slope<0?-.0001f:.0001f):slope);
            float power=b.direct?b.intensity:1;
            // DrawCallJob.UpdateParams +0439..+04b2 用世界原点求 simplex 噪声起相。
            float phase=Unity.Mathematics.noise.snoise(new Unity.Mathematics.float3(origin.x,origin.y,origin.z));
            block.SetVector("_BeamRGB",new Vector4(c.x,c.y,c.z,param.near));
            float fallStart=param.spot?Mathf.Clamp(b.fallOffStart,0,b.range-.01f):b.fallOffStart;
            block.SetVector("_BeamCone",new Vector4(start,end,b.range,fallStart));
            block.SetVector("_BeamProfile",new Vector4(apex,cos,cos*slope,b.fresnel));
            block.SetVector("_BeamGlare",new Vector4(param.front,param.back,b.depthBlendDistance,b.noise));
            // 0x705824C clears advanced intensity when the spot drives both sides.
            bool separate=param.advanced && !(param.spot && (b.inheritMask&1)!=0);
            block.SetVector("_BeamNoiseTime",new Vector4(phase,time/20,separate?param.inside:power,power));
        }
        RenderTexture decalAtlas;
        void DrawOptics(int frame)
        {
            if(!decalAtlas && program.decals.Length!=0)
            {
                foreach(var t in Resources.FindObjectsOfTypeAll<RenderTexture>())
                    if(t.name=="M8_CanvasRT0"){decalAtlas=t;break;}
            }
            GenericBeams.BeginFrame();
#if UNITY_EDITOR
            GenericFrameTelemetry.Current?.Optics(beamMaterial);
#endif
            float seconds=(float)LiveSongConfig.Seconds(frame);
            for(int i=0;i<program.beams.Length;i++)
            {
                var b=program.beams[i];
                if(genericOptics!=null){Submit(i,b,seconds);continue;}
                var tr=beamTransforms[i];
                if(tr.gameObject.activeSelf!=b.lit)tr.gameObject.SetActive(b.lit);
                if(!b.lit)continue;
                tr.SetPositionAndRotation(GenericLightRig.V(b.origin),GenericLightRig.Q(b.rotation)*BeamToLens);
                // BuildRings 的半径为 2.5，高为 BEAM_LENGTH，半角决定光束末端半径。
                float scale=b.range*Mathf.Tan(b.angle*Mathf.Deg2Rad/2)/2.5f;
                tr.localScale=new Vector3(scale,b.range/BEAM_LENGTH,scale);
                var c=GenericLightRig.V(b.color);
                if(!b.direct)c*=b.intensity;
                c=new Vector3(Mathf.GammaToLinearSpace(c.x),Mathf.GammaToLinearSpace(c.y),Mathf.GammaToLinearSpace(c.z));
                if(b.direct)c*=b.intensity;
                beamMPB.SetVector("_Color",new Vector4(c.x,c.y,c.z,b.intensity));
                beamMPB.SetFloat("_FresnelPow",b.fresnel);
                beamMPB.SetFloat("_C9StartRadius",b.coneRadiusStart);
                beamMPB.SetFloat("_C9FallStart",b.fallOffStart);
                beamMPB.SetFloat("_C9DepthBlend",b.depthBlendDistance);
                beamMPB.SetFloat("_C9NoiseIntensity",b.noise);
                beamMPB.SetFloat("_C9FlareScale",0);
                beamRenderers[i].SetPropertyBlock(beamMPB);
            }
            GenericPunctual.BeginDecals(decalAtlas);
            for(int i=0;i<program.decals.Length;i++)
            {
                var d=program.decals[i];
                if(!d.enabled || !d.node.visible)continue;
                var p=GenericLightRig.V(d.node.world.Translation);
                var q=GenericLightRig.Q(d.node.rotation);
                var size=GenericLightRig.V(LightProgram.Vec(d.size));
                bool point=d.kind==(int)LightType.Point;
                if(!point && d.kind!=(int)LightType.Spot)continue;
                var center=point?p:p+q*Vector3.forward*(size.z/2);
                float range=point?size.x:size.z;
                if(range<=0)continue;
                GenericPunctual.AddDecal(Matrix4x4.TRS(center,q,point?2*size:size),
                    new Vector4(p.x,p.y,p.z,1/(range*range)),
                    new Vector4(d.rgb[0],d.rgb[1],d.rgb[2],d.flatColor?1:0),
                    new Vector4(d.area[0],d.area[1],d.specular?1:0,point?1:0),
                    new Vector4(d.uvSize[0],d.uvSize[1],d.uvPivot[0],d.uvPivot[1]));
#if UNITY_EDITOR
                GenericFrameTelemetry.Current?.Queue(d.id,true);
#endif
            }
            GenericPunctual.EvidenceFrame=traceMotion?frame:-1;
            if(traceMotion)MotionTrace(frame);
        }
        [Serializable] sealed class TracedMotion
        {
            public int frame;
            public double seconds;
            public TracedPose[] lights,beams;
        }
        [Serializable] sealed class TracedPose
        {
            public string id,writer;
            public bool enabled;
            public Vector3 origin,axis,right;
            public double pitch;
            public float power,outer,inner,range;
            public Vector3 rgb;
        }
        void MotionTrace(int frame)
        {
            var log=new TracedMotion{frame=frame,seconds=LiveSongConfig.Seconds(frame),lights=new TracedPose[program.lights.Length],beams=new TracedPose[program.beams.Length]};
            for(int i=0;i<program.lights.Length;i++)
            {
                var src=program.lights[i];
                var lamp=GenericLightRig.For(ctx).LightAt(i);
                var tr=lamp.transform;
                log.lights[i]=new TracedPose{id=src.id,enabled=lamp.enabled,power=lamp.intensity,outer=lamp.spotAngle,inner=lamp.innerSpotAngle,range=lamp.range,
                    rgb=new Vector3(lamp.color.r,lamp.color.g,lamp.color.b),origin=tr.position,axis=tr.forward,right=tr.right};
            }
            for(int i=0;i<program.beams.Length;i++)
            {
                var b=program.beams[i];
                if(genericOptics!=null)
                {
                    log.beams[i]=new TracedPose{id=b.id,writer=b.writer,enabled=b.lit,power=b.intensity,outer=b.angle,range=b.range,
                        rgb=GenericLightRig.V(b.direct?b.color:LightProgram.BeamEmission(b)),
                        origin=GenericLightRig.V(b.origin),axis=GenericLightRig.Q(b.rotation)*Vector3.forward,pitch=b.pitch};
                    continue;
                }
                var tr=beamTransforms[i];
                log.beams[i]=new TracedPose{id=b.id,writer=b.writer,enabled=tr.gameObject.activeSelf,power=b.intensity,
                    origin=b.lit?tr.position:GenericLightRig.V(b.origin),axis=b.lit?-tr.up:GenericLightRig.V(b.axis),pitch=b.pitch};
            }
            string dir=Path.Combine(ctx.OutDir,"motion");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,$"f{frame:D4}.json"),JsonUtility.ToJson(log));
        }
    }
}
