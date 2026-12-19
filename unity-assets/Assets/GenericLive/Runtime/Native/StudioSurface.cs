#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
[Serializable] internal class StudioSurface
{
    [Serializable] public class Table { public StudioSurface[] items; }
    [Serializable] public class Scalar { public string k; public float v; }
    [Serializable] public class Tint { public string k; public float[] v; }
    [Serializable] public class Tag { public string k,v; }
    [Serializable] public class Slot { public string k,name; public float[] st; }
    public string name,bundle,id;
    public string[] keywords,passes;
    public Scalar[] scalars;
    public Tint[] colors;
    public Slot[] textures;
    public Tag[] tags;
    public int queue;
    public Material Make(Material src,Shader spec,Shader eye)
    {
        var shader=scalars.Single(x=>x.k=="_ShaderType").v==4f?eye:spec;
        var mat=new Material(src){shader=shader,name=name,renderQueue=queue};
        foreach(var a in scalars){
            int i=shader.FindPropertyIndex(a.k);if(i<0)continue;
            var t=shader.GetPropertyType(i);
            if(t==ShaderPropertyType.Range||t==ShaderPropertyType.Float)mat.SetFloat(a.k,a.v);
        }
        foreach(var a in colors){
            int i=shader.FindPropertyIndex(a.k);if(i<0)continue;
            var v=new Vector4(a.v[0],a.v[1],a.v[2],a.v[3]);var t=shader.GetPropertyType(i);
            if(t==ShaderPropertyType.Vector)mat.SetVector(a.k,v);
            if(t==ShaderPropertyType.Color)mat.SetColor(a.k,v);
        }
        foreach(var a in textures){
            if(!mat.HasProperty(a.k))continue;
            var tex=mat.GetTexture(a.k);
            if(string.IsNullOrEmpty(a.name))tex=null;
            else if(!tex || tex.name!=a.name){
                tex=Resources.FindObjectsOfTypeAll<Texture2D>().FirstOrDefault(x=>x.name==a.name);
                if(!tex)throw new InvalidDataException("Unresolved texture "+name+" "+a.k+" "+a.name);
            }
            mat.SetTexture(a.k,tex);mat.SetTextureScale(a.k,new Vector2(a.st[0],a.st[1]));mat.SetTextureOffset(a.k,new Vector2(a.st[2],a.st[3]));
        }
        mat.enabledKeywords=keywords.Select(k=>shader.keywordSpace.FindKeyword(k)).Where(k=>k.isValid).ToArray();
        foreach(var t in tags)mat.SetOverrideTag(t.k,t.v);
        foreach(var pass in passes){
            mat.SetShaderPassEnabled(pass,false);
            if(string.Equals(pass,"UniversalForwardOutline",StringComparison.OrdinalIgnoreCase))mat.SetShaderPassEnabled("SRPDefaultUnlit",false);
        }
        return mat;
    }
}
#endif
