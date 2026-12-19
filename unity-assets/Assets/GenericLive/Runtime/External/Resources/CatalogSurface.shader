Shader "Hidden/CatalogVenue/Surface"
{
    Properties
    {
        _BaseMap ("Albedo",2D)="white"{}
        _BaseColor ("Tint",Vector)=(1,1,1,1)
        _Cutoff ("Clip",Float)=0
        _Cull ("Cull",Float)=2
        _Dst ("Dest blend",Float)=0
        _Write ("ZWrite",Float)=1
        _Unlit ("Unlit",Float)=0
        _Mapping ("Scale and bias",Vector)=(1,1,0,0)
        _DefMap ("Definition",2D)="white"{}
        _Definition ("MOS",Vector)=(0,0,1,0)
        _Bump ("Normal",2D)="bump"{}
        _NormalScale ("Normal scale",Float)=0
        _Emission ("Emission",Vector)=(0,0,0,0)
        _Reflection ("Probe",Cube)="black"{}
        _ProbePower ("Intensity",Float)=0
        _Monitor ("Screen",Float)=0
        _VideoST ("Monitor coordinates",Vector)=(1,1,0,0)
        _Led ("Pixel mask",2D)="white"{}
        _LedST ("LED tiling",Vector)=(1,1,0,0)
        _LedGain ("LED intensity",Vector)=(1,1,1,1)
        [PerRendererData]_Bake ("Irradiance",2D)="black"{}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }
        HLSLINCLUDE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "CatalogDecals.hlsl"
            TEXTURE2D(_BaseMap);SAMPLER(sampler_BaseMap);
            TEXTURE2D(_DefMap);TEXTURE2D(_Bump);TEXTURE2D(_Led);
            TEXTURE2D(_Bake);SAMPLER(sampler_Bake);
            TEXTURECUBE(_Reflection);SAMPLER(sampler_Reflection);
            float4 _CatalogIndirect;
            float4 _Packed0,_Packed1,_Packed2,_Packed3,_Packed4,_Packed5,_Packed6,_LayerPair;
            float _IndirectMode;
            float4 _BakeST,_Lamp;
            CBUFFER_START(UnityPerMaterial)
            float4 _BaseColor,_Mapping,_Definition,_Emission,_VideoST,_LedST,_LedGain;
            float _NormalScale,_ProbePower,_Cutoff,_Monitor,_Unlit,_Dst;
            CBUFFER_END
            struct InVertex
            {
                float3 pos:POSITION;float3 n:NORMAL;float4 tangent:TANGENT;
                float2 uv:TEXCOORD0;float2 uv1:TEXCOORD1;
            };
            struct Pixel
            {
                float4 cs:SV_POSITION;float3 p:TEXCOORD0;float3 normal:TEXCOORD1;
                float4 tangent:TEXCOORD2;float2 uv:TEXCOORD3;float2 lm:TEXCOORD4;float fog:TEXCOORD5;
            };
            Pixel Vert(InVertex v)
            {
                Pixel o;
                o.p=TransformObjectToWorld(v.pos);
                o.cs=TransformWorldToHClip(o.p);
                o.normal=TransformObjectToWorldNormal(v.n);
                o.tangent=float4(TransformObjectToWorldDir(v.tangent.xyz),v.tangent.w*GetOddNegativeScale());
                o.uv=v.uv*_Mapping.xy+_Mapping.zw;
                o.lm=v.uv1*_BakeST.xy+_BakeST.zw;
                o.fog=ComputeFogFactor(o.cs.z);
                return o;
            }
            float3 ProbeLight(float3 n)
            {
                float4 a=float4(n,1),b=n.xyzz*n.yzzx;
                return max(0,float3(dot(_Packed0,a)+dot(_Packed3,b),dot(_Packed1,a)+dot(_Packed4,b),
                    dot(_Packed2,a)+dot(_Packed5,b))+_Packed6.rgb*(n.x*n.x-n.y*n.y));
            }
            float3 Direct(BRDFData brdf,Light l,float3 n,float3 view,uint receiver)
            {
                #if defined(_LIGHT_LAYERS)
                if(!IsMatchingLightLayer(l.layerMask,receiver))return 0;
                #endif
                return LightingPhysicallyBased(brdf,l,n,view);
            }

            struct GData { float4 a:SV_Target0;float4 mos:SV_Target1;float4 normal:SV_Target2;float4 gi:SV_Target3;float4 light:SV_Target4; };
            GData Geometry(Pixel i) {
                float4 base=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,i.uv)*_BaseColor;
                clip(base.a-_Cutoff);
                if(_Unlit>0||_Monitor>0)discard;
                float4 def=SAMPLE_TEXTURE2D(_DefMap,sampler_BaseMap,i.uv)*_Definition;
                float3 n=normalize(i.normal);
                if(_NormalScale>0)
                {
                    float4 map=SAMPLE_TEXTURE2D(_Bump,sampler_BaseMap,i.uv);
                    float2 xy=float2(map.r*map.a,map.g)*2-1;
                    float z=lerp(1,sqrt(saturate(1-dot(xy,xy))),saturate(_NormalScale));
                    n=SafeNormalize(n*z+_NormalScale*(xy.x*i.tangent.xyz+xy.y*i.tangent.w*cross(n,i.tangent.xyz)));
                }
                uint receiver=(uint)_LayerPair.x|((uint)_LayerPair.y<<16);
                float3 color=base.rgb;
                float3 projection=0;
                if(_IndirectMode==1)projection=ApplyVenueDecals(i.p,receiver,color,def,n);
                float3 gi=_IndirectMode==1?SAMPLE_TEXTURE2D(_Bake,sampler_Bake,i.lm).rgb:(_IndirectMode==2?ProbeLight(n):SampleSH(n));

                GData o;
                o.a=float4(color,1);o.mos=float4(def.r,def.b,def.a,1);
                o.normal=float4(n,(receiver>>4u)&255u);
                o.gi=float4(gi,1);o.light=float4(projection+max(0,def.g-.02)*(_Emission.rgb*(1+_Emission.w*(color-1))+_Lamp.rgb),1);
                return o;
            }
            struct Norm { float4 n:SV_Target0;uint mask:SV_Target1; };
            Norm FaceNormal(Pixel i){
                Norm o;o.n=float4(normalize(i.normal)*.5+.5,1.0/255);
                o.mask=(uint)_LayerPair.x|((uint)_LayerPair.y<<16);return o;
            }
        ENDHLSL
        Pass{
            Name "GenericGBuffer" Tags { "LightMode"="GenericGBuffer" }
            Cull [_Cull] ZTest LEqual ZWrite On
            Stencil { Ref 32 WriteMask 34 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Geometry
            ENDHLSL
        }
        Pass{
            Name "GenericNormal" Tags { "LightMode"="GenericNormal" }
            Cull [_Cull] ZTest Equal ZWrite Off
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment FaceNormal
            ENDHLSL
        }
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            Cull [_Cull] ZWrite [_Write] Blend One [_Dst]
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _FORWARD_PLUS
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _LIGHT_LAYERS
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile_fog
            TEXTURE2D(_GenericReflection);TEXTURE2D(_GenericGeometry);TEXTURE2D(_GenericAO);
            SamplerState sampler_Catalog_Trilinear_Clamp;
            int _GenericHasAO;float _CatalogSSR;
            float4 Frag(Pixel i):SV_Target
            {
                if(_Monitor>0)
                {
                    float2 uv=i.uv*_VideoST.xy+_VideoST.zw;
                    float3 col=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,saturate(uv)).rgb;
                    float3 led=SAMPLE_TEXTURE2D(_Led,sampler_BaseMap,i.uv*_LedST.xy).rgb;
                    return float4(col*led*_LedGain.rgb,1);
                }
                float4 base=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,i.uv)*_BaseColor;
                clip(base.a-_Cutoff);
                if(_Unlit>0)return base;
                float4 def=SAMPLE_TEXTURE2D(_DefMap,sampler_BaseMap,i.uv)*_Definition;
                float3 n=normalize(i.normal);
                if(_NormalScale>0)
                {
                    float4 map=SAMPLE_TEXTURE2D(_Bump,sampler_BaseMap,i.uv);
                    float2 xy=float2(map.r*map.a,map.g)*2-1;
                    float z=lerp(1,sqrt(saturate(1-dot(xy,xy))),saturate(_NormalScale));
                    n=SafeNormalize(n*z+_NormalScale*(xy.x*i.tangent.xyz+xy.y*i.tangent.w*cross(n,i.tangent.xyz)));
                }
                uint receiver=(uint)_LayerPair.x|((uint)_LayerPair.y<<16);
                float3 color=base.rgb;
                float3 projection=0;
                if(_IndirectMode==1)projection=ApplyVenueDecals(i.p,receiver,color,def,n);
                float3 gi=_IndirectMode==1?SAMPLE_TEXTURE2D(_Bake,sampler_Bake,i.lm).rgb:(_IndirectMode==2?ProbeLight(n):SampleSH(n));
                float2 screen=GetNormalizedScreenSpaceUV(i.cs);
                if(_Dst==0 && _GenericHasAO!=0)def.b=min(def.b,_GenericAO.SampleLevel(sampler_Catalog_Trilinear_Clamp,screen,0).g);
                float3 diffuse=.96*(1-def.r)*color;
                float3 li=diffuse*gi*(diffuse+def.b*(1-diffuse));
                float3 view=SafeNormalize(GetWorldSpaceViewDir(i.p));
                float r=1-def.a;
                float3 refl=SAMPLE_TEXTURECUBE_LOD(_Reflection,sampler_Reflection,reflect(-view,n),6*r*(1.7-.7*r)).rgb;
                float edge=1-saturate(dot(n,view));edge*=edge;
                float3 spec=lerp(.04+def.r*(color-.04),saturate(1+def.a-.96*(1-def.r)),edge*edge);
                float r2=max(r*r,1./128.);
                // Same roughness cutoff, normal offset, history mip curve and fade as GenericDeferred.
                float3 reflection=refl*_ProbePower*_CatalogIndirect.rgb;
                if(_Dst==0 && _CatalogSSR>0 && r<=.2){
                    float3 geom=_GenericGeometry.SampleLevel(sampler_Catalog_Trilinear_Clamp,screen,0).xyz*2-1;
                    float2 offset=mul((float3x3)UNITY_MATRIX_V,n-geom).xz*float2(.1,-.1);
                    float m=saturate(5*r);
                    float4 history=_GenericReflection.SampleLevel(sampler_Catalog_Trilinear_Clamp,screen+offset,2*m*(1.7-.7*m));
                    float z=saturate(4-20*r);
                    reflection=lerp(reflection,history.rgb,history.a*z*z*(3-2*z));
                }
                li=li*_CatalogIndirect.rgb+def.b*spec*reflection/(1+r2*r2);
                li+=projection+max(0,def.g-.02)*(_Emission.rgb*(1+_Emission.w*(color-1))+_Lamp.rgb);
                BRDFData brdf;
                half alpha=1;
                InitializeBRDFData(color,def.r,half3(0,0,0),def.a,alpha,brdf);
                li+=Direct(brdf,GetMainLight(),n,view,receiver);
                InputData inputData=(InputData)0;
                inputData.normalizedScreenSpaceUV=GetNormalizedScreenSpaceUV(i.cs);
                inputData.positionWS=i.p;
                uint count=GetAdditionalLightsCount();
                LIGHT_LOOP_BEGIN(count)
                    Light l=GetAdditionalLight(lightIndex,i.p,half4(1,1,1,1));
                    li+=Direct(brdf,l,n,view,receiver);
                LIGHT_LOOP_END
                li=MixFog(li,i.fog);
                return float4(_Dst>0?li*base.a:li,base.a);
            }
            ENDHLSL
        }
    }
}
