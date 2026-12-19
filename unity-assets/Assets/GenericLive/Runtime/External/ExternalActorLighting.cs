#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TrueLive.Replay
{
    // Same source Volume input used by the stage exporter. Keep shader globals
    // scoped to this cast so changing songs cannot leak lighting into the next set.
    sealed class ExternalActorLighting : IDisposable
    {
        sealed class Clip
        {
            public double start, end, mixIn, mixOut;
            public float[] slopesIn, slopesOut;
            public Dictionary<string,float> values;
            public float Weight(double t)
            {
                if(t<start || t>=end) return 0;
                float w = mixIn>0 ? Ease((float)((t-start)/mixIn),slopesIn,false) : 1;
                return mixOut>0 ? w*Ease((float)(1-(end-t)/mixOut),slopesOut,true) : w;
            }
            static float Ease(float x,float[] slopes,bool fade)
            {
                x=Mathf.Clamp01(x);
                float h=x*x*(3-2*x);
                return Mathf.Clamp01((fade ? 1-h : h)+(slopes==null ? 0 : x*(1-x)*((1-x)*slopes[0]-x*slopes[1])));
            }
        }
        readonly Dictionary<string,float> defaults, state=new Dictionary<string,float>();
        readonly Clip[][] tracks;
        readonly Dictionary<string,Vector4> previous=new Dictionary<string,Vector4>();
        readonly Dictionary<string,Texture> previousCubes=new Dictionary<string,Texture>();
        readonly float oldSaturation, oldProbe;
        public ExternalActorLighting(JToken light)
        {
            defaults=light?["defaults"]?.ToObject<Dictionary<string,float>>() ?? new Dictionary<string,float>();
            tracks=light?["tracks"]?.Select(tr=>tr["clips"].ToObject<Clip[]>()).ToArray() ?? Array.Empty<Clip[]>();
            oldSaturation=Shader.GetGlobalFloat("_SkinSaturation");
            oldProbe=Shader.GetGlobalFloat("_Task004UseVenueSH");
        }
        public void Cube(string property,Cubemap cube)
        {
            previousCubes[property]=Shader.GetGlobalTexture(property);
            Shader.SetGlobalTexture(property,cube);
        }
        void Set(string name,Vector4 x)
        {
            if(!previous.ContainsKey(name)) previous.Add(name,Shader.GetGlobalVector(name));
            Shader.SetGlobalVector(name,x);
        }
        float Get(string key,float fallback=0) => state.TryGetValue(key,out var v) ? v : fallback;
        Vector4 Color(string rgb,float fallback,float alpha=1) =>
            new Vector4(Get(rgb+"R",fallback),Get(rgb+"G",fallback),Get(rgb+"B",fallback),alpha);
        void Blend(Clip c,float w)
        {
            foreach(var item in c.values)
            {
                float original=Get(item.Key,item.Value);
                state[item.Key]=item.Key=="mainLightSpace" ? item.Value : Mathf.LerpUnclamped(original,item.Value,w);
            }
        }
        public void Evaluate(double t,Camera camera)
        {
            state.Clear();
            foreach(var p in defaults) state[p.Key]=p.Value;
            foreach(var row in tracks)
            {
                Clip first=null;
                float alpha=0;
                foreach(var clip in row)
                {
                    if (clip.start>t) break;
                    float w=clip.Weight(t);
                    if(w<=0) continue;
                    if(first!=null) { Blend(first,1); first=clip;alpha=w;break; }
                    first=clip;
                    alpha=w;
                }
                if(first!=null) Blend(first,alpha);
            }
            if(camera) Set("_CameraPos",camera.transform.position);
            bool global=Get("mainLightSpace")==1;
            float a=Get("mainLightAngleX"),b=Get("mainLightAngleY");
            float roll=camera ? camera.transform.eulerAngles.z : 0;
            Quaternion q=global ? Quaternion.Euler(-a,b+180,0)
                : Quaternion.AngleAxis(-roll,Vector3.forward)*Quaternion.Euler(-b,a,0);
            var dir=q*Vector3.forward;
            var rim=Quaternion.Euler(Get("rimAngleY"),Get("rimAngleX"),0)*Vector3.forward;
            Set("_MatCapMainLight",new Vector4(dir.x,dir.y,dir.z,global ? 1 : 0));
            Set("_MatCapRimLight",new Vector4(rim.x,rim.y,rim.z,Get("rimPower",1)));
            Set("_MatCapRimColor",Color("rimColor",0,Get("rimBaseColorRatio",1)));
            Set("_MatCapLightColor",Color("lightColor",1));
            Set("_ShadeMultiplyColor",Color("shadeColorMultiply",1));
            Set("_ShadeAdditiveColor",Color("shadeColorAdditive",0));
            Set("_EyeHighlightColor",Color("eyeHighlightColor",1));
            Set("_VLSpecColor",Color("reflectionColor",1));
            Set("_VLEyeSpecColor",Color("eyeReflectionColor",1));
            Set("_ColorScale",Vector4.one);
            Set("_MatCapParam",new Vector4(Get("matCapOffset"),Get("matCapSmoothScale",1),Get("shadeApplyRatio",1),0));
            Set("_GlobalLightParameter",new Vector4(Get("giScale"),Get("additiveLightScale",1),Get("additiveLightSpecularScale",1),0));
            Shader.SetGlobalFloat("_SkinSaturation",1+Get("skinSaturation"));
            Shader.SetGlobalFloat("_Task004UseVenueSH",0);
        }
        public void Dispose()
        {
            foreach(var pair in previous) Shader.SetGlobalVector(pair.Key,pair.Value);
            foreach(var pair in previousCubes) Shader.SetGlobalTexture(pair.Key,pair.Value);
            Shader.SetGlobalFloat("_SkinSaturation",oldSaturation);
            Shader.SetGlobalFloat("_Task004UseVenueSH",oldProbe);
        }
    }
}
#endif
