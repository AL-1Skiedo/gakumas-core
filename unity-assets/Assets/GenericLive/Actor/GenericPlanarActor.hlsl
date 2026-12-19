// GenericLive shared actor mirror. Standalone HLSLPROGRAM include.
// P2594 pass 27 PS a52251a7, 6c7a9553, 5e2c19bb and VS d8667907.
// P6767 also uses 6c7a9553 for the face and unadorned props, perspective projection, A2C disabled.
// Host chooses actor draws and cull mode, binds the reflected view and GPU VP.
// Blend Off. The mirrored depth/stencil rules belong to the enclosing pass.
#ifndef GENERIC_PLANAR_ACTOR_INCLUDED
#define GENERIC_PLANAR_ACTOR_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
float4x4 _GenericPlanarVP, _GenericPlanarView;
float3 _GenericPlanarEye;
float _GenericPlanarMipBias;
float4 _MatCapMainLight, _MatCapParam, _MatCapLightColor;
float4 _MatCapRimLight, _MatCapRimColor, _ShadeMultiplyColor, _ShadeAdditiveColor;
float _SkinSaturation;
TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
TEXTURE2D(_DefMap); SAMPLER(sampler_DefMap);
TEXTURE2D(_ShadeMap); SAMPLER(sampler_ShadeMap);
TEXTURE2D(_RampMap); SAMPLER(sampler_RampMap);
TEXTURE2D(_HighlightMap); SAMPLER(sampler_HighlightMap);
TEXTURE2D(_RampAddMap);
float4 _BaseMap_ST;
// Same local material layout as GenericActorDefaultSpec's first pass.
CBUFFER_START(UnityPerMaterial)
    float4 _BaseColor, _ShadeColor, _SpecColor, _SpecularThreshold;
    float4 _RimColor, _OutlineColor, _MultiplyColor, _MultiplyOutlineColor;
    float4 _HeadXAxis;
    float4 _HeadDirection, _HeadUpDirection, _HighlightRotation, _FadeParam;
    float4 _DefValue, _RampAddColor, _AnisoDefTint, _AnisoColor, _HighlightBand;
    float _AnisotropicScale, _AnisoDesaturate, _LayerWeight, _EnableLayerMap;
    float _ColorMask, _ShaderType, _Cutoff, _ActorIndex, _VertexColor;
CBUFFER_END
struct PlanarAttributes
{
    float3 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float2 uv : TEXCOORD0;
    float4 color : COLOR;
};
struct PlanarVaryings
{
    float4 positionCS : SV_POSITION;
    float3 world : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    float2 uv : TEXCOORD2;
    float2 rimAndAdd : TEXCOORD3;
    float3 headMirrorWS : TEXCOORD4;
};
PlanarVaryings PlanarVertex(PlanarAttributes v)
{
    PlanarVaryings o;
    o.world=TransformObjectToWorld(v.positionOS);
    o.positionCS=mul(_GenericPlanarVP,float4(o.world,1));
    o.normalWS=TransformObjectToWorldNormal(v.normalOS);
    o.headMirrorWS=reflect(o.normalWS,_HeadXAxis.xyz);
    o.uv=v.uv*_BaseMap_ST.xy+_BaseMap_ST.zw;
    float2 hi=floor(v.color.ag*15.9375+0.03125);
    o.rimAndAdd=float2(hi.x,v.color.g*255.0-hi.y*16.0)/15.0;
    return o;
}
float4 PlanarFragment(PlanarVaryings i, bool front : SV_IsFrontFace) : SV_Target
{
    bool face=_ShaderType==9.0;
    bool cutout=_ShaderType==1.0;
    bool hair=_ShaderType==8.0;
    if (!(_ShaderType==0.0 || cutout || hair || face || _ShaderType==3.0 || _ShaderType==6.0)) discard;
    float3 N=normalize(i.normalWS);
    if(cutout && !front) N=-N;
    float3 V=normalize(_GenericPlanarEye-i.world);
    float3 X=cross(V,_GenericPlanarView[1].xyz);
    float3 Y=cross(X,V);
    float3 Nc=float3(dot(X,N),dot(Y,N),dot(V,N));
    float3 Nv=mul((float3x3)_GenericPlanarView,N);
    float3 L=_MatCapMainLight.xyz;
    float3 H=normalize(L+float3(0,0,1));
    float nh=saturate(dot(Nc,H)),lh=saturate(dot(L,H));
    float nl=dot(Nc,L);
    float bias=_GenericPlanarMipBias-1.0;
    // Direct SampleBias avoids an additional automatic URP bias.
    float4 baseSample=_BaseMap.SampleBias(sampler_BaseMap,i.uv,bias);
    if(cutout) clip(baseSample.a-0.33);
    float3 albedo=baseSample.rgb;
    float4 def=_DefMap.SampleBias(sampler_DefMap,i.uv,bias);
    float4 shade=_ShadeMap.SampleBias(sampler_ShadeMap,i.uv,bias);
    float specMask=min(1.0,def.a);
    float3 specTint=1.0;
    if(hair)
    {
        bool excluded=all(i.uv>0.75);
        float nh2=nh*nh;
        float lo=_SpecularThreshold.x-_SpecularThreshold.y;
        float hi=_SpecularThreshold.x+_SpecularThreshold.y;
        precise float t=saturate((nh2*nh2-lo)*rcp(hi-lo));
        float weight=excluded ? 0.0 : specMask*t*t*(3.0-2.0*t);
        float3 highlight=_HighlightMap.SampleBias(sampler_HighlightMap,i.uv,bias).rgb;
        albedo=lerp(albedo,highlight,weight);
        specMask=excluded ? specMask : 0.0;
    }
    #ifdef _RAMPADD_ON
    {
        float2 uvAdd=float2(saturate(Nc.z+2.0*def.r-1.0),i.rimAndAdd.y);
        float4 extra=_RampAddMap.SampleBias(sampler_RampMap,uvAdd,_GenericPlanarMipBias);
        float3 rgb=extra.rgb*_RampAddColor.rgb;
        albedo+=rgb*(1.0-extra.a);
        shade.rgb+=rgb*(1.0-extra.a);
        specTint=lerp(1.0,rgb,extra.a);
    }
    #endif
    float rampDot=_MatCapMainLight.w>0.5 ? dot(N,L) : nl;
    float u=saturate(0.5*rampDot+def.r-0.5*_MatCapParam.x);
    if(face)
    {
        float3 m=i.headMirrorWS;
        float3 mb=float3(dot(X,m),dot(Y,m),dot(V,m));
        float ml=dot(_MatCapMainLight.w>0.5 ? m : mb,L);
        float u2=saturate(0.5*ml+def.r-0.5*_MatCapParam.x);
        u=lerp(u,max(u,u2),def.b);
        def.b=0.0;
    }
    float4 ramp=_RampMap.SampleBias(sampler_RampMap,float2(u,0),_GenericPlanarMipBias);
    float ratio=_MatCapParam.z;
    float3 primary=lerp(albedo,shade.rgb*_ShadeMultiplyColor.rgb,ramp.a*ratio);
    float3 secondary=albedo*lerp(1.0,lerp(ramp.rgb,ramp.rgb*_ShadeMultiplyColor.rgb,ramp.a),ratio);
    float3 c=lerp(primary,secondary,shade.a);
    float y=dot(c,float3(0.212673,0.715152,0.072175));
    c=lerp(y.xxx,c,lerp(1.0,_SkinSaturation,shade.a))*_BaseColor.rgb;
    float smoothness=min(1.0,def.g);
    float rough=max(0.0078125,(1.0-smoothness)*(1.0-smoothness));
    float r2=rough*rough;
    float diffuseWeight=0.96*(1.0-def.b);
    float3 f0=lerp(0.04,c,def.b);
    float grazing=saturate(smoothness+1.0-diffuseWeight);
    float fresnel=1.0-saturate(Nc.z);
    fresnel*=fresnel;
    float3 brdf=lerp(f0,grazing.xxx,fresnel*fresnel)/(1.0+r2);
    float d=nh*nh*(r2-1.0)+1.00001;
    float direct=r2/(d*d*max(lh*lh,0.1)*(4.0*rough+2.0));
    float3 spec=specTint*specMask*brdf*(direct*saturate(nl));
    if(_ShaderType==6.0 && all(i.uv>0.96875)) spec+=2.0*c;
    float rim=min(1.0,pow(saturate(1.0-dot(Nv,_MatCapRimLight.xyz)),_MatCapRimLight.w));
    rim*=min(1.0,2.0*def.r)*i.rimAndAdd.x;
    float3 rimColor=rim*_MatCapRimColor.rgb*lerp(1.0,c,_MatCapRimColor.a);
    float3 result=(c*diffuseWeight+spec)*_MatCapLightColor.rgb+rimColor+_ShadeAdditiveColor.rgb*ramp.a;
    return float4(clamp(result*_MultiplyColor.rgb,0.00001,100.0),1.0);
}
#endif
