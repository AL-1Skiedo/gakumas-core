#if !UNITY_EDITOR

using System;
using System.Collections.Generic;

using TrueLive.All001;
using UnityEngine;

namespace TrueLive.Replay
{
    // Same source Volume input used by the stage exporter. Keep shader globals
    // scoped to this cast so changing songs cannot leak lighting into the next set.
    sealed class GenericActorLighting : IDisposable
    {
        // Use the actual director tracks and priority stack shared with post-processing.
        GenericVolumeProgram volume;
        readonly Dictionary<string,Vector4> previous=new Dictionary<string,Vector4>();
        readonly Dictionary<string,Texture> previousCubes=new Dictionary<string,Texture>();
        readonly float oldSaturation, oldProbe;
        public GenericActorLighting()
        {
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
        float Get(string key) => volume["actor."+key];
        Vector4 Color(string rgb,float alpha=1) =>
            new Vector4(Get(rgb+"R"),Get(rgb+"G"),Get(rgb+"B"),alpha);
        public void Evaluate(GenericVolumeProgram program, Camera camera, bool cast)
        {
            volume=program;
            if(camera) Set("_CameraPos",camera.transform.position);
            bool global=Get("mainLightSpace")==1;
            float a=Get("mainLightAngleX"),b=Get("mainLightAngleY");
            float roll=camera ? camera.transform.eulerAngles.z : 0;
            Quaternion q=global ? Quaternion.Euler(-a,b+180,0)
                : Quaternion.AngleAxis(-roll,Vector3.forward)*Quaternion.Euler(-b,a,0);
            var dir=q*Vector3.forward;
            GenericActorShadowFeature.Matcap=global?dir:camera.cameraToWorldMatrix.MultiplyVector(dir);
            GenericActorShadowFeature.Strength=Get("shadowStrength");
            GenericActorShadowFeature.FaceParts=Get("facePartsShadowStrength");
            GenericActorShadowFeature.Offset=Get("useOffset");
            GenericActorShadowFeature.DirectionalType=(int)Get("directionalType");
            GenericActorShadowFeature.Angles=new Vector2(Get("lightDirectionalX"),Get("lightDirectionalY"));
            Set("_OutlineDistFade",new Vector4(0.05f,5,1f/90,45/camera.focalLength));
            var rim=Quaternion.Euler(Get("rimAngleY"),Get("rimAngleX"),0)*Vector3.forward;
            Set("_MatCapMainLight",new Vector4(dir.x,dir.y,dir.z,global ? 1 : 0));
            Set("_MatCapRimLight",new Vector4(rim.x,rim.y,rim.z,Get("rimPower")));
            Set("_MatCapRimColor",Color("rimColor",Get("rimBaseColorRatio")));
            Set("_MatCapLightColor",Color("lightColor"));
            Set("_ShadeMultiplyColor",Color("shadeColorMultiply"));
            Set("_ShadeAdditiveColor",Color("shadeColorAdditive"));
            Set("_EyeHighlightColor",Color("eyeHighlightColor"));
            Set("_VLSpecColor",Color("reflectionColor"));
            Set("_VLEyeSpecColor",Color("eyeReflectionColor"));
            if(cast)Set("_ColorScale",Vector4.one);
            Set("_MatCapParam",new Vector4(Get("matCapOffset"),Get("matCapSmoothScale"),Get("shadeApplyRatio"),0));
            Set("_GlobalLightParameter",new Vector4(Get("giScale"),Get("additiveLightScale"),Get("additiveLightSpecularScale"),0));
            Shader.SetGlobalFloat("_SkinSaturation",1+Get("skinSaturation"));
            if(cast)Shader.SetGlobalFloat("_Task004UseVenueSH",0);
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
