// Standalone pass for the CanvasEmission LIGHTMAP_ON + _ALPHATEST_ON variant.
// Source VS 2d9976cc, PS 4f3e0056. Draw only while the reflected view is active.
#ifndef GENERIC_PLANAR_CANVAS_INCLUDED
#define GENERIC_PLANAR_CANVAS_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

// The per-material fields must match GenericCanvas.shader's GBuffer pass.
CBUFFER_START(UnityPerMaterial)
    float4 _Color, _EmissionColor, _CanvasTex_TexelSize;
    float _Metallic, _Smoothness, _EmissionAlbedoScale, _LEDScale;
CBUFFER_END
TEXTURE2D(_GenericLightmap); SAMPLER(sampler_GenericLightmap);
TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
TEXTURE2D(_DefMap); SAMPLER(sampler_DefMap);
TEXTURE2D(_CanvasTex); SAMPLER(sampler_CanvasTex);

float4 _GenericLightmapST, _GenericLayerWords;
float4 _GenericIndirect, _GenericMainMask, _GenericPlanarLightFlags;
float4 _GenericPlanarFog, _GenericPlanarFogColor;
float4 _GenericPlanarSphere, _GenericPlanarSphereColor;
float4x4 _GenericPlanarVP, _GenericPlanarView;
float3 _GenericPlanarEye;
float _GenericPlanarMipBias;

struct PlanarCanvasMesh
{
    float3 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float4 tangentOS : TANGENT;
    float2 uv0 : TEXCOORD0;
    float2 uv1 : TEXCOORD1;
    float2 uv2 : TEXCOORD2;
};

struct PlanarCanvasData
{
    float4 positionCS : SV_POSITION;
    float2 uvLM : TEXCOORD0;
    float4 tangentWS : TEXCOORD1;
    float2 uvBase : TEXCOORD2;
    float2 uvCanvas : TEXCOORD3;
    float3 world : TEXCOORD4;
    float3 normalWS : TEXCOORD5;
};

PlanarCanvasData PlanarCanvasVertex(PlanarCanvasMesh v)
{
    PlanarCanvasData o;
    o.world=TransformObjectToWorld(v.positionOS);
    o.positionCS=mul(_GenericPlanarVP,float4(o.world,1.0));
    o.uvLM=v.uv1*_GenericLightmapST.xy+_GenericLightmapST.zw;
    o.tangentWS=float4(normalize(mul((float3x3)GetObjectToWorldMatrix(),v.tangentOS.xyz)),v.tangentOS.w);
    o.uvBase=v.uv0;
    o.uvCanvas=v.uv2;
    o.normalWS=normalize(mul(v.normalOS,(float3x3)GetWorldToObjectMatrix()));
    return o;
}

// CB0[9] and CB1[10] are integer bits. GenericLive supplies the masks as
// two unsigned 16-bit numbers encoded numerically in xy. Only the low word is used.
float3 PlanarCanvasSun(PlanarCanvasData i,float3 diffuse,float3 albedo,float3 lm,float metal,float gloss)
{
    uint mainBits=(uint)_GenericMainMask.x;
    uint layers=((((uint)_GenericLayerWords.x)>>4u)&254u)+1u;
    if ((mainBits&1u)==0u || (layers&(mainBits>>4u))==0u) return 0;
    uint flags=(uint)_GenericPlanarLightFlags.w;
    float3 modulation=(flags&16u)!=0u ? lm : 1.0;
    float3 lit=diffuse*modulation;
    float3 sunColor=_MainLightColor.rgb;
    if ((flags&1u)!=0u) return lit*sunColor;
    float4 ag=_BumpMap.SampleBias(sampler_BumpMap,i.uvBase,_GenericPlanarMipBias);
    float2 xy=float2(ag.r*ag.a,ag.g)*2.0-1.0;
    float z=sqrt(1.0-min(dot(xy,xy),1.0));
    float signT=(i.tangentWS.w>0.0 ? 1.0 : -1.0)*(unity_WorldTransformParams.w>=0.0 ? 1.0 : -1.0);
    float3 bitangent=cross(i.normalWS,i.tangentWS.xyz)*signT;
    float3 normal=normalize(xy.x*i.tangentWS.xyz+xy.y*bitangent+z*i.normalWS);
    float3 L=_MainLightPosition.xyz;
    if (_GenericPlanarLightFlags.z>0.0)
    {
        float3 V=unity_OrthoParams.w==0.0 ? normalize(_GenericPlanarEye-i.world) : _GenericPlanarView[2].xyz;
        float3 H=normalize(L+V);
        float nh=saturate(dot(normal,H));
        float lh=saturate(dot(L,H));
        float r=1.0-saturate(gloss*_Smoothness);
        r=max(r*r,0.0078125);
        float d=nh*nh*(r*r-1.0)+1.00001;
        float spec=(r*r)/((4.0*r+2.0)*(d*d*max(0.1,lh*lh)));
        lit+=((0.04+metal*(albedo-0.04))*modulation)*(spec*_GenericPlanarLightFlags.z);
    }
    float3 direct=(saturate(dot(normal,L))*sunColor)*lit;
    if (_GenericPlanarLightFlags.x>0.0)
        direct+=lit*sunColor*(saturate(dot(normal,-L)*0.5+0.5)*_GenericPlanarLightFlags.x);
    return clamp(direct,0.0,100.0);
}

float PlanarCanvasIntegral(float t,float b,float c)
{
    return (b*(t*t)+c*t)+t*(t*t)*(1.0/3.0);
}

float3 PlanarCanvasFog(float3 rgb,float rawDepth,float3 world)
{
    float4 fog=0.0;
    if (_GenericPlanarFog.x>0.0)
    {
        float z=rcp(_ZBufferParams.z*rawDepth+_ZBufferParams.w);
        float f=max(0.0,1.0-exp2((-z*_GenericPlanarFog.x)*1.4426950408889634));
        f*=max(rawDepth==0.0 ? 0.0 : 1.0,_GenericPlanarFog.y);
        fog=float4(f*_GenericPlanarFogColor.rgb,min(f,_GenericPlanarFogColor.w));
    }
    if (_GenericPlanarFog.z>0.0)
    {
        float3 ray=world-_GenericPlanarEye;
        float3 delta=(_GenericPlanarEye-_GenericPlanarSphere.xyz)/_GenericPlanarSphere.w;
        float dist=length(ray)/_GenericPlanarSphere.w;
        float b=dot(normalize(ray),delta);
        float c=dot(delta,delta)-1.0;
        float discriminant=b*b-c;
        if (discriminant>=0.0)
        {
            float root=sqrt(discriminant);
            float nearHit=-b-root,farHit=-b+root;
            if (farHit>=0.0 && dist>=nearHit)
            {
                float f=PlanarCanvasIntegral(max(0.0,nearHit),b,c)-PlanarCanvasIntegral(min(dist,farHit),b,c);
                f=(0.75*f)*_GenericPlanarFog.z;
                fog+=float4(f*_GenericPlanarSphereColor.rgb,min(f,_GenericPlanarSphereColor.w));
            }
        }
    }
    return lerp(rgb,fog.rgb,saturate(fog.a));
}

float4 PlanarCanvasFragment(PlanarCanvasData i) : SV_Target
{
    float4 a=_BaseMap.SampleBias(sampler_BaseMap,i.uvBase,_GenericPlanarMipBias)*_Color;
    float4 def=_DefMap.SampleBias(sampler_DefMap,i.uvBase,_GenericPlanarMipBias);
    float3 canvas=_CanvasTex.SampleBias(sampler_CanvasTex,i.uvCanvas,_GenericPlanarMipBias).rgb;
    clip(a.a-0.5);
    float3 lm=_GenericLightmap.SampleBias(sampler_GenericLightmap,i.uvLM,_GenericPlanarMipBias).rgb;
    float metal=saturate(def.r*_Metallic);
    float3 diffuse=(0.96-0.96*metal)*a.rgb;
    float3 direct=PlanarCanvasSun(i,diffuse,a.rgb,lm,metal,def.a);
    float3 rgb=(diffuse*lm)*_GenericIndirect.rgb+direct;
    rgb+=(1.0+_EmissionAlbedoScale*(a.rgb-1.0))*((def.g*_EmissionColor.rgb)*canvas);
    return float4(PlanarCanvasFog(rgb,i.positionCS.z,i.world),saturate(a.a));
}
#endif
