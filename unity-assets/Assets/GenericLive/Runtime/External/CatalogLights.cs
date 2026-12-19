#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using UnityEngine;
using UnityEngine.Rendering;

public sealed partial class CatalogVenue
{
    sealed class Fixture
    {
        public int index;
        public Transform arm,head;
        public Renderer lamp;
    }
    sealed class Cone
    {
        public float near,inside,front,back;
        public bool advanced;
        public MeshRenderer renderer;
        public float phase;
        public Vector3 old;
    }
    readonly List<Fixture> devices=new List<Fixture>();
    readonly List<Light> lights=new List<Light>();
    readonly List<Cone> cones=new List<Cone>();
    readonly MaterialPropertyBlock block=new MaterialPropertyBlock();
    LightProgram program;
    int sampledFrames;
    float sampledFps;
    ushort[] lightSamples;
    float[] lightScale;
    static float Half(ushort u)=>Mathf.HalfToFloat(u);
    void BuildLights(JToken eq,JToken campus)
    {
        if(!Has(eq))return;
        if(!Has(eq["lightProgram"]))
        {
            if(!Has(eq["localMotion"]?["data"]))return;
            var motion=eq["localMotion"];
            sampledFrames=(int)motion["frames"];sampledFps=(float)motion["fps"];
            foreach(var row in eq["localLights"])
            {
                var t=equipment[(int)row["target"]];
                var l=t.gameObject.AddComponent<Light>();
                l.type=(bool?)row["spot"]==true?LightType.Spot:LightType.Point;
                l.range=F(row["range"]);l.renderingLayerMask=I(row["mask"],1);
                if(l.type==LightType.Spot){l.spotAngle=F(row["angle"]);l.innerSpotAngle=F(row["inner"]);}
                lights.Add(l);
            }
            lightScale=eq["localLights"].Select(row=>F(row["intensityScale"],1)).ToArray();
            lightSamples=new ushort[checked(sampledFrames*lights.Count*4)];
            using(var reader=new BinaryReader(new GZipStream(File.OpenRead(FileFor((string)motion["data"])),CompressionMode.Decompress)))
                for(int i=0;i<lightSamples.Length;i++)lightSamples[i]=reader.ReadUInt16();
            return;
        }
        var text=File.ReadAllText(FileFor((string)eq["lightProgram"]));
        program=JsonUtility.FromJson<LightProgram>(text);
        program.Bind();
        var cookies=new Dictionary<int,Texture2D>();
        if(Has(campus?["nativeLamps"]))foreach(var r in campus["nativeLamps"])
        {
            if(!Has(r["cookie"]))continue;
            var file=campus["cookies"]?[(string)r["cookie"]]?["map"];
            if(Has(file))cookies[(int)r["index"]]=Image((string)file);
        }
        for(int i=0;i<program.lights.Length;i++)
        {
            var source=program.lights[i];
            var lamp=Child(source.id).gameObject.AddComponent<Light>();
            lamp.enabled=false;lamp.type=(LightType)source.kind;lamp.shadows=LightShadows.None;lamp.renderingLayerMask=source.mask;
            if(cookies.TryGetValue(i,out var cookie)){lamp.cookie=cookie;lamp.cookieSize=source.size;}
            lights.Add(lamp);
        }
        if(Has(eq["devices"]))foreach(var d in eq["devices"])
        {
            if(!Has(d["programIndex"]))continue;
            int index=(int)d["programIndex"];
            if(index<0||index>=program.beams.Length)continue;
            equipment.TryGetValue(I(d["horizontal"]),out var a);equipment.TryGetValue(I(d["vertical"]),out var h);
            equipment.TryGetValue(I(d["emitter"]),out var e);
            devices.Add(new Fixture{index=index,arm=a,head=h,lamp=e?e.GetComponent<Renderer>():null});
        }
        var config=eq["beamConfig"];
        if(!Has(config?["mesh"])||program.beams.Length==0)return;
        var beam=Own(new Mesh{name="Catalog beam"});
        using(var r=new BinaryReader(File.OpenRead(FileFor((string)config["mesh"]))))
        {
            int stride=r.ReadInt32(),count=r.ReadInt32(),length=r.ReadInt32();
            if(stride!=7*sizeof(float)||r.BaseStream.Length!=12L+count*stride+length*2L)throw new InvalidDataException("Beam vertex layout");
            var pos=new Vector3[count];var uv=new Vector4[count];
            for(int i=0;i<count;i++)
            {
                pos[i]=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                uv[i]=new Vector4(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            }
            int[] triangles=new int[length];for(int i=0;i<length;i++)triangles[i]=r.ReadUInt16();
            beam.vertices=pos;beam.SetUVs(0,uv);beam.triangles=triangles;
        }
        var material=Own(new Material(Resources.Load<Shader>("CatalogBeam")));
        if(Has(config["noiseAlpha"]))
        {
            // Original VLB alpha lookup is 512 columns x 32 rows.
            var noise=Own(new Texture2D(512,32,TextureFormat.Alpha8,false,true));
            noise.LoadRawTextureData(File.ReadAllBytes(FileFor((string)config["noiseAlpha"])));noise.Apply(false,true);
            noise.wrapMode=TextureWrapMode.Repeat;noise.filterMode=FilterMode.Bilinear;
            material.SetTexture("_BeamNoise",noise);
        }
        var beamRows=JObject.Parse(text)["beams"];
        for(int i=0;i<program.beams.Length;i++)
        {
            var p=beamRows[i]["optics"];
            var t=Child(program.beams[i].id);
            t.gameObject.AddComponent<MeshFilter>().sharedMesh=beam;
            var draw=t.gameObject.AddComponent<MeshRenderer>();draw.sharedMaterial=material;
            draw.enabled=false;draw.shadowCastingMode=ShadowCastingMode.Off;draw.lightProbeUsage=LightProbeUsage.Off;
            cones.Add(new Cone{renderer=draw,near=F(p?["near"]),inside=F(p?["inside"],1),front=F(p?["front"]),back=F(p?["back"]),advanced=(bool?)p?["advanced"]??false});
        }
    }
    static void Joint(Transform t,LightProgram.Node n)
    {
        if(!t||n==null)return;
        t.SetLocalPositionAndRotation(V(n.pos),Q(n.local));t.localScale=V(n.scale);
    }
    static float Gate(float value)=>value>.004f?value:0;
    static Vector3 Output(LightProgram.Beam b)
    {
        var c=V(b.color);
        if(b.direct)return c;
        c*=b.intensity;
        return new Vector3(Gate(c.x),Gate(c.y),Gate(c.z));
    }
    void Submit(Cone cone,LightProgram.Beam b,Vector3 c,double t)
    {
        var draw=cone.renderer;
        Vector3 origin=V(b.origin);
        draw.transform.SetPositionAndRotation(origin,Q(b.rotation));
        if(cone.old!=origin)
        {
            cone.old=origin;
            cone.phase=Unity.Mathematics.noise.snoise(new Unity.Mathematics.float3(origin.x,origin.y,origin.z));
        }
        float start=b.coneRadiusStart,end=b.range*Mathf.Tan(b.angle*Mathf.Deg2Rad*.5f);
        float slope=(end-start)/b.range,cos=1/Mathf.Sqrt(1+slope*slope);
        float apex=start/(Mathf.Abs(slope)<.0001f?(slope<0?-.0001f:.0001f):slope);
        float power=b.direct?b.intensity:1;
        float width=2*Mathf.Max(start,end);
        draw.localBounds=new Bounds(Vector3.forward*(b.range/2),new Vector3(width,width,b.range));
        block.Clear();
        block.SetVector("_BeamRGB",new Vector4(Mathf.GammaToLinearSpace(c.x),Mathf.GammaToLinearSpace(c.y),Mathf.GammaToLinearSpace(c.z),cone.near));
        block.SetVector("_BeamCone",new Vector4(start,end,b.range,b.fallOffStart));
        block.SetVector("_BeamProfile",new Vector4(apex,cos,cos*slope,b.fresnel));
        block.SetVector("_BeamGlare",new Vector4(cone.front,cone.back,b.depthBlendDistance,b.noise));
        block.SetVector("_BeamNoiseTime",new Vector4(cone.phase,(float)t/20,cone.advanced?cone.inside:power,power));
        draw.SetPropertyBlock(block);
    }
    void SampleLights(double seconds,Camera camera,LiveConsoleEffects effects)
    {
        bool enabled=effects==null||effects.Lights, beams=effects==null||effects.Beams;
        ActiveLamps=ActiveBeams=0;
        if(program!=null)
        {
            program.Evaluate(seconds,World(head),World(hips));
            foreach(var d in devices)
            {
                var b=program.beams[d.index];
                Joint(d.arm,b.h);Joint(d.head,b.v);
                if(d.lamp)
                {
                    var rgb=enabled?Output(b):Vector3.zero;
                    d.lamp.GetPropertyBlock(block);
                    block.SetVector("_Lamp",new Color(rgb.x*3,rgb.y*3,rgb.z*3).linear);
                    d.lamp.SetPropertyBlock(block);
                }
            }
            for(int i=0;i<lights.Count;i++)
            {
                var src=program.lights[i];var l=lights[i];var rgb=src.color;
                l.enabled=enabled&&src.lit&&src.intensity>0&&rgb.X>=0&&rgb.Y>=0&&rgb.Z>=0;
                if(!l.enabled)continue;
                l.transform.SetPositionAndRotation(V(src.node.world.Translation),Q(src.node.rotation));
                l.range=src.length;
                if(l.type==LightType.Spot){l.spotAngle=src.cone;l.innerSpotAngle=src.inside;}
                l.color=new Color(rgb.X,rgb.Y,rgb.Z);l.intensity=src.intensity;ActiveLamps++;
            }
            for(int i=0;i<cones.Count;i++)
            {
                var cone=cones[i];var b=program.beams[i];var c=Output(b);
                cone.renderer.enabled=beams&&b.lit&&c.sqrMagnitude>0;
                if(!cone.renderer.enabled)continue;
                Submit(cone,b,c,seconds);ActiveBeams++;
            }
        }
        else if(lightSamples!=null)
        {
            int start=Mathf.Clamp((int)(sampledFps*seconds),0,sampledFrames-1)*lights.Count*4;
            for(int i=0;i<lights.Count;i++)
            {
                int off=start+i*4;var l=lights[i];l.intensity=lightScale[i]*Half(lightSamples[off+3]);
                l.color=new Color(Half(lightSamples[off]),Half(lightSamples[off+1]),Half(lightSamples[off+2]));
                l.enabled=enabled&&l.intensity>0;
                if(l.enabled)ActiveLamps++;
            }
        }
        if(effects!=null){effects.LightsActive=ActiveLamps>0;effects.DrewBeams=ActiveBeams>0;}
    }
}

#endif
