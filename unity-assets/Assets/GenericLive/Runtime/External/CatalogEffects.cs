#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using P=VenuePerformance;

public sealed partial class CatalogVenue
{
    static readonly HashSet<string> scalarNames=new HashSet<string>(("startDelay startLifetime startSpeed startSize startSizeY startSizeZ startRotationX startRotationY startRotation gravityModifier rateOverTime rateOverDistance curve x y z frameOverTime startFrame orbitalX orbitalY orbitalZ orbitalOffsetX orbitalOffsetY orbitalOffsetZ radial speedModifier magnitude drag strength strengthY strengthZ scrollSpeed positionAmount rotationAmount sizeAmount lifetime widthOverTrail countCurve").Split(' '));
    static JObject CurveKeys(JToken data)
    {
        var keys=new JArray();
        foreach(var v in data["keys"])keys.Add(new JObject{["time"]=v[0],["value"]=v[1],["inSlope"]=v[2],["outSlope"]=v[3]});
        return new JObject{["m_PostInfinity"]=data["wrap"],["m_PreInfinity"]=data["wrap"],["m_Curve"]=keys};
    }
    static JToken Scalar(JToken a)
    {
        if(a is JArray)return new JObject{["minMaxState"]=3,["minScalar"]=a[0],["scalar"]=a[1]};
        if(!(a is JObject))return new JObject{["minMaxState"]=0,["scalar"]=a};
        var result=new JObject{["minMaxState"]=Has(a["low"])?2:1,["scalar"]=a["scale"],["maxCurve"]=CurveKeys(a["high"])};
        if(Has(a["low"]))result["minCurve"]=CurveKeys(a["low"]);
        return result;
    }
    static JObject RGBA(JToken a)=>new JObject{["r"]=a[0],["g"]=a[1],["b"]=a[2],["a"]=a[3]};
    static JObject Gradient(JToken data)
    {
        var rgb=data["rgb"];var alpha=data["alpha"];
        var result=new JObject{["m_Mode"]=data["mode"],["m_NumColorKeys"]=rgb.Count(),["m_NumAlphaKeys"]=alpha.Count()};
        for(int i=0;i<Math.Max(rgb.Count(),alpha.Count());i++)
        {
            var color=new JObject();
            if(i<rgb.Count())
            {
                color["r"]=rgb[i][1];color["g"]=rgb[i][2];color["b"]=rgb[i][3];
                result["ctime"+i]=Mathf.RoundToInt(F(rgb[i][0])*65535);
            }
            if(i<alpha.Count()){color["a"]=alpha[i][1];result["atime"+i]=Mathf.RoundToInt(F(alpha[i][0])*65535);}
            result["key"+i]=color;
        }
        return result;
    }
    static JObject Expand(JObject src)
    {
        var obj=new JObject{["enabled"]=true};
        foreach(var pair in src.Properties())
        {
            string k=pair.Name;var v=pair.Value;
            if(k.EndsWith("Module",StringComparison.Ordinal))obj[k]=Expand((JObject)v);
            else if(scalarNames.Contains(k))obj[k]=Scalar(v);
            else if(k=="startColor"||k=="gradient"||k=="colorOverLifetime"||k=="colorOverTrail")
            {
                int mode=(int)v["mode"];
                var c=new JObject{["minMaxState"]=mode};
                if(mode==0||mode==2)
                {
                    c["maxColor"]=RGBA(v["high"]);if(Has(v["low"]))c["minColor"]=RGBA(v["low"]);
                }
                else
                {
                    c["maxGradient"]=Gradient(v["high"]);if(Has(v["low"]))c["minGradient"]=Gradient(v["low"]);
                }
                obj[k]=c;
            }
            else if(k=="m_Bursts")obj[k]=new JArray(v.Select(x=>Expand((JObject)x)));
            else if(v is JArray a&&(a.Count==2||a.Count==3)&&a[0].Type!=JTokenType.Object)
            {
                var p=new JObject{["x"]=a[0],["y"]=a[1]};
                if(a.Count==3)p["z"]=a[2];obj[k]=p;
            }
            else obj[k]=v;
        }
        return obj;
    }
    static P.Cue[] Clips(JToken spec,JToken row)
    {
        return row["clips"].Select(x=>{
            var c=spec["clips"][(int)x];
            return new P.Cue{start=(double)c["start"],end=(double)c["end"],speed=(double?)c["timeScale"]??1,
                clipIn=(double?)c["clipIn"]??0,seed=unchecked((uint)((long?)c["seed"]??0))};
        }).ToArray();
    }
    static float[] Axis(JToken p)=>new[]{F(p["x"]),F(p["y"]),F(p["z"])};
    void Effects(JObject spec)
    {
        if(spec==null)return;
        if(spec["textures"] is JObject maps)foreach(var pair in maps.Properties())
        {
            var info=pair.Value;
            var tex=Image((string)info["file"],(bool?)info["srgb"]==false);
            if(Has(info["wrap"])){tex.wrapModeU=(TextureWrapMode)I(info["wrap"][0]);tex.wrapModeV=(TextureWrapMode)I(info["wrap"][1]);}
            fxMaps[pair.Name]=tex;
        }
        if(spec["meshes"] is JObject shapes)foreach(var pair in shapes.Properties())
        {
            int n=(int)pair.Value["vertices"];
            var buf=File.ReadAllBytes(FileFor((string)pair.Value["file"]));
            var mesh=Own(new Mesh{name=(string)pair.Value["name"]});
            mesh.vertices=Vec3(buf,new JArray(0,3*n));mesh.uv=Vec2(buf,new JArray(12*n,2*n));
            mesh.triangles=Indices(buf,20*n,buf.Length/4-5*n);mesh.RecalculateNormals();
            meshes[pair.Name]=mesh;
        }
        var shader=Resources.Load<Shader>("CatalogParticle");
        if(spec["materials"] is JObject materials)foreach(var pair in materials.Properties())
        {
            var x=pair.Value;
            if((string)x["shader"]!="Campus/Effect/Particle")continue;
            var m=Own(new Material(shader){name=(string)x["name"]});
            if(I(x["queue"],-1)>=0)m.renderQueue=(int)x["queue"];
            foreach(var flag in x["keywords"])if((string)flag=="_MULTIPLY_ALPHA"||(string)flag=="_REFLECT_LIGHT")m.EnableKeyword((string)flag);
            foreach(var kv in ((JObject)x["floats"]).Properties())if(m.HasProperty(kv.Name))m.SetFloat(kv.Name,(float)kv.Value);
            foreach(var kv in ((JObject)x["colors"]).Properties())if(m.HasProperty(kv.Name))m.SetVector(kv.Name,Four(kv.Value));
            foreach(var kv in ((JObject)x["textures"]).Properties())if(m.HasProperty(kv.Name))
            {
                var map=kv.Value;m.SetTexture(kv.Name,fxMaps[(string)map["texture"]]);
                m.SetTextureScale(kv.Name,new Vector2(F(map["scale"][0]),F(map["scale"][1])));
                m.SetTextureOffset(kv.Name,new Vector2(F(map["offset"][0]),F(map["offset"][1])));
            }
            surfaces[pair.Name]=m;
        }
        if(Has(spec["systems"]))foreach(var row in spec["systems"])
        {
            var t=Child((string)row["name"]);Place(t,Matrix(row["world"]));
            var id="emitter/"+emitters.Count;fxNodes.Add(id,t);
            var rd=row["renderer"];var a=row["anchor"] as JObject;
            string mat=(string)row["material"];
            bool trail=Has(row["system"]["TrailModule"]);
            var cues=Clips(spec,row);
            if(cues.Length==0)cues=new[]{new P.Cue{start=0,end=(double)spec["duration"],speed=1}};
            var p=new P.Emitter{id=id,go=id,root=id,drawable=surfaces.ContainsKey(mat),mesh=(string)row["mesh"],
                mode=I(rd["RenderMode"]),alignment=I(rd["RenderAlignment"]),length=F(rd["LengthScale"]),velocity=F(rd["VelocityScale"]),
                minSize=F(rd["MinParticleSize"]),maxSize=F(rd["MaxParticleSize"],1),roll=true,normal=1,
                materials=trail?new[]{null,mat}:new[]{mat},bone=(string)a?["bone"],axes=a?["axes"]?.ToObject<bool[]>(),
                rotate=(bool?)a?["rotation"]??false,local=a?["local"]?.ToObject<float[]>(),cues=cues,
                settings=Expand((JObject)row["system"]).ToString(Formatting.None)};
            emitters.Add(p);
            if(row["animation"] is JObject motion)
                translations.Add(new P.Translation{go=id,offset=motion["offset"].ToObject<float[]>(),rotation=motion["rotation"].ToObject<float[]>(),
                    timeOffset=F(motion["timeOffset"]),curves=motion["tracks"].Select(tr=>new P.Curve{
                        keys=tr.SelectMany(v=>new[]{F(v[0]),F(v[1][0]),F(v[1][1]),F(v[1][2]),F(v[1][3])}).ToArray()}).ToArray()});
        }
        if(!Has(spec["projectors"]))return;
        foreach(var row in spec["projectors"].OrderBy(x=>I(x["projector"]["m_DecalPriority"])).ThenBy(x=>x["clips"].Any()))
        {
            var d=row["projector"];var m=spec["materials"][(string)row["material"]];
            var maps2=m["textures"];var albedo=maps2["_BaseMap"];
            if(!Has(albedo)||I(d["m_Enabled"])==0)continue;
            var c=m["colors"];var f=m["floats"];
            var tint=c["_BaseColor"].ToObject<float[]>();uint rgba=(uint)d["m_Color"]["rgba"];
            for(int i=0;i<4;i++)tint[i]*=((rgba>>(8*i))&255)/255f;
            float sx=F(albedo["scale"][0]),sy=F(albedo["scale"][1]);
            volumes.Add(new P.Decal{id=(string)row["id"],world=row["world"].ToObject<float[]>(),scaleMode=I(d["m_ScaleMode"]),
                mask=(uint)d["m_DecalLayerMask"],size=Axis(d["m_Size"]),offset=Axis(d["m_Offset"]),fade=F(d["m_FadeFactor"]),
                drawDistance=F(d["m_DrawDistance"]),fadeScale=F(d["m_FadeScale"]),tint=tint,emission=c["_EmissionColor"].ToObject<float[]>(),
                definition=c["_DefScale"].ToObject<float[]>(),blend=new[]{F(f["_NormalBlend"]),F(f["_MAOSBlend"]),F(f["_BumpScale"]),0},
                st=new[]{sx*F(d["m_UVScale"]["x"]),sy*F(d["m_UVScale"]["y"]),sx*F(d["m_UVBias"]["x"])+F(albedo["offset"][0]),sy*F(d["m_UVBias"]["y"])+F(albedo["offset"][1])},
                maps=new[]{"_BaseMap","_BumpMap","_DefMap"}.Select(k=>(string)maps2[k]?["texture"]).ToArray(),cues=Clips(spec,row)});
        }
    }
}

#endif
