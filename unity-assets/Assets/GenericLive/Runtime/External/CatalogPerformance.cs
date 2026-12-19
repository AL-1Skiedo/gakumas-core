#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using UnityEngine;
using UnityEngine.Rendering;
using P=VenuePerformance;

public sealed partial class CatalogVenue
{
    readonly List<P.Gate> gates=new List<P.Gate>();
    readonly List<P.Stick> sticks=new List<P.Stick>();
    readonly List<P.Motion> motions=new List<P.Motion>();
    readonly List<P.Emitter> emitters=new List<P.Emitter>();
    readonly List<P.Translation> translations=new List<P.Translation>();
    readonly List<P.Decal> volumes=new List<P.Decal>();
    readonly Dictionary<string,Texture2D> fxMaps=new Dictionary<string,Texture2D>();
    VenuePerformance performance;
    public int ActiveSystems=>performance?.ActiveSystems??0;
    public int ActiveProjections=>performance?.ActiveProjections??0;
    public int ActiveRibbons=>performance?.ActiveRibbons??0;
    public int MotionClips=>motions.Count;
    public int LiveParticles=>performance?.LiveParticles??0;
    static string Crew(int i)=>"crew/"+i;
    static P.Cue[] Windows(JToken list)=>list.Select(d=>new P.Cue{start=(double)d[0],end=(double)d[1]}).ToArray();
    void MatchActivation(JToken spec,JToken item,Transform transform)
    {
        if(!Has(spec)||!Has(spec["activations"]))return;
        foreach(var a in spec["activations"])
        {
            if((string)a["mesh"]!=(string)item["mesh"])continue;
            if(Has(a["matrix"]))
            {
                var left=Matrix(a["matrix"]);var right=Matrix(item["matrix"]);
                bool same=true;
                for(int k=0;k<16;k++)if(!Mathf.Approximately(left[k],right[k])){same=false;break;}
                if(!same)continue;
            }
            var go="gate/"+gates.Count;
            fxNodes.Add(go,transform);gates.Add(new P.Gate{go=go,cues=Windows(a["intervals"]),effect=true});
            return;
        }
    }
    void CrewGeometry(JToken mob,JToken campus)
    {
        if(!Has(mob)||!Has(mob["nodes"]))return;
        var nodes=mob["nodes"];
        for(int i=0;i<nodes.Count();i++)
        {
            var n=nodes[i];
            int parent=I(n["parent"],-1);
            var t=Child((string)n["name"],parent<0?root.transform:fxNodes[Crew(parent)]);
            t.localPosition=V(n["position"]);t.localRotation=Q(n["rotation"]);t.localScale=V(n["scale"]);
            t.gameObject.SetActive((bool?)n["active"]??true);
            fxNodes.Add(Crew(i),t);
        }
        var binary=File.ReadAllBytes(FileFor((string)mob["binary"]));
        byte[] normals=Has(mob["normals"])?File.ReadAllBytes(FileFor((string)mob["normals"])):null;
        foreach(var pair in ((JObject)mob["geometry"]).Properties())
        {
            var row=pair.Value;
            var m=Own(new Mesh{name=pair.Name,indexFormat=IndexFormat.UInt32});
            m.vertices=Vec3(binary,row["pos"]);m.uv=Vec2(binary,row["uv"]);
            var groups=row["groups"];m.subMeshCount=groups.Count();
            int offset=I(row["indices"][0]);
            for(int i=0;i<m.subMeshCount;i++)
            {
                int count=(int)groups[i];m.SetTriangles(Indices(binary,offset,count),i,false);offset+=4*count;
            }
            if(normals!=null&&Has(row["normal"]))m.normals=Vec3(normals,row["normal"]);else m.RecalculateNormals();
            m.RecalculateTangents();
            if(Has(row["bones"]))
            {
                var ids=Indices(binary,(int)row["bones"][0],(int)row["bones"][1]);
                var w=Floats(binary,(int)row["weights"][0],(int)row["weights"][1]);
                var weights=new BoneWeight[m.vertexCount];
                for(int i=0;i<weights.Length;i++)
                {
                    int a=i*4;
                    weights[i]=new BoneWeight{boneIndex0=ids[a],boneIndex1=ids[a+1],boneIndex2=ids[a+2],boneIndex3=ids[a+3],
                        weight0=w[a],weight1=w[a+1],weight2=w[a+2],weight3=w[a+3]};
                }
                var bind=Floats(binary,(int)row["bind"][0],(int)row["bind"][1]);
                var poses=new Matrix4x4[bind.Length/16];
                for(int i=0;i<bind.Length;i++)poses[i/16][i%16/4,i%4]=bind[i];
                m.bindposes=poses;m.boneWeights=weights;
            }
            m.RecalculateBounds();meshes["mob/"+pair.Name]=m;
        }
        foreach(var pair in ((JObject)mob["materials"]).Properties())
            surfaces["mob/"+pair.Name]=Surface(pair.Value,mob["nativeSurfaces"]?[pair.Name]??campus?["surfaces"]?[pair.Name],campus?["probe"]);
        var idsByRenderer=new Dictionary<string,string>();
        foreach(var draw in mob["draws"])
        {
            string id=Crew((int)draw["node"]);
            var t=fxNodes[id];
            var mesh=meshes["mob/"+(string)draw["mesh"]];
            Renderer r;
            if(Has(draw["bones"])&&draw["bones"].Any())
            {
                var skin=t.gameObject.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh=mesh;skin.bones=draw["bones"].Select(x=>fxNodes[Crew((int)x)]).ToArray();
                skin.rootBone=skin.bones[0];skin.updateWhenOffscreen=true;r=skin;
            }
            else
            {
                t.gameObject.AddComponent<MeshFilter>().sharedMesh=mesh;
                r=t.gameObject.AddComponent<MeshRenderer>();
            }
            r.sharedMaterials=draw["materials"].Select(x=>surfaces["mob/"+(string)x]).ToArray();
            r.renderingLayerMask=(uint?)draw["receiverMask"]??1u;r.shadowCastingMode=ShadowCastingMode.Off;
            BindIrradiance(r,draw);
            idsByRenderer[(string)draw["renderer"]]=id;
        }
        foreach(var c in mob["clips"])
        {
            if(!Has(c["data"]))continue;
            motions.Add(new P.Motion{data=FileFor((string)c["data"]),start=(double)c["start"],end=(double)c["end"],
                fps=(float)c["fps"],frames=(int)c["frames"],stride=(int)c["stride"],cuts=c["cuts"]?.ToObject<int[]>()??Array.Empty<int>(),
                channels=c["channels"].Select(x=>new P.Channel{go=Crew((int)x[0]),attr=(string)x[1],offset=(int)x[2]}).ToArray()});
        }
        if(Has(mob["activation"]))foreach(var item in mob["activation"])
            gates.Add(new P.Gate{go=Crew((int)item["node"]),effect=false,cues=Windows(item["windows"])});
        if(!Has(mob["slots"])||!Has(mob["colors"]))return;
        foreach(var s in mob["slots"])
        {
            var colors=new List<P.Cue>();
            foreach(var c in mob["colors"])
            {
                double start=(double)c["start"],end=(double)c["end"];
                int index=(int)s["color"];
                if(Has(mob["overrides"]))foreach(var o in mob["overrides"])
                    if((double)o["start"]<=start&&(double)o["end"]>start)index=I(o["colors"]?[(string)s["slot"]],index);
                if(index<0||index>=c["table"].Count())continue;
                colors.Add(new P.Cue{start=start,end=end,color=c["table"][index].ToObject<float[]>()});
            }
            foreach(var r in s["renderers"])
                if(idsByRenderer.TryGetValue((string)r,out var node))sticks.Add(new P.Stick{go=node,cues=colors.ToArray()});
        }
    }
    void BuildPerformance(JObject doc)
    {
        var actors=UnityEngine.Object.FindObjectsOfType<SkinnedMeshRenderer>();
        foreach(var actor in actors)foreach(var bone in actor.bones)
        {
            if(!bone)continue;
            if(!head&&bone.name=="Head")head=bone;
            if(!hips&&bone.name=="Hips")hips=bone;
        }
        CrewGeometry(doc["mob"],doc["campus"] as JObject);
        Effects(doc["vfx"] as JObject);
        performance=new VenuePerformance{timeline=(string)doc["venuePreset"]??"catalog",clips=motions.ToArray(),animations=translations.ToArray(),
            gates=gates.ToArray(),sticks=sticks.ToArray(),decals=volumes.ToArray(),particles=emitters.ToArray()};
        performance.Bind(root.transform,key=>fxNodes[key],key=>fxMaps[key],key=>meshes[key],key=>surfaces[key],actors);
        // The standard UniversalForward pass handles these materials in catalog mode.
        GenericTransparentDraw.Clear();
    }
    void SamplePerformance(double t,Camera camera,LiveConsoleEffects effects)
    {
        performance.EffectsEnabled=effects==null||effects.Props;
        performance.Sample(t,camera);
    }
}

#endif
