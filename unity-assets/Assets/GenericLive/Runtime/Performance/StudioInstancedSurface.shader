// Standalone-only variant of GenericGBuffer. Per-renderer layer and probe vectors retain their original values.
// GBuffer source SHA-256 a015efd6c4061132c35a153ea15ddf26a0468058676209b58bf9826e14d38e83
Shader "Hidden/GenericLive/StudioInstancedSurface"
{
    Properties
    {
        [HideInInspector] _GenericSourceRaster ("Source viewport", Vector) = (0,0,0,0)
        _BaseMap ("Base", 2D) = "white" {}
        _BumpMap ("AG normal", 2D) = "bump" {}
        _DefMap ("Def", 2D) = "white" {}
        _LocalReflectionTexture ("Local reflection", Cube) = "black" {}
        _LocalReflectionTexture_HDR ("Native HDR", Vector) = (1,1,0,0)
        _BaseColor ("Base", Color) = (1,1,1,1)
        [HDR] _EmissionColor ("Emission", Color) = (0,0,0,1)
        _BumpScale ("Normal scale", Float) = 1
        _DefValue ("Def RGBA", Vector) = (1,1,1,1)
        _Tiling ("UV tiling", Vector) = (1,1,0,0)
        _Offset ("UV offset", Vector) = (0,0,0,0)
        _EmissionAlbedoScale ("Emission albedo", Float) = 0
        _Cutoff ("Cutoff", Float) = 0.5
        _Cull ("Cull", Float) = 2
        _StencilRef ("Material flags", Float) = 32
        [PerRendererData] _GenericLightmap ("Lightmap", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" "RenderType"="Opaque" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "../../Deferred/GenericBRDF.hlsl"
        #include "../Venue/VenueDecals.hlsl"
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
        TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
        TEXTURE2D(_DefMap); SAMPLER(sampler_DefMap);
        TEXTURE2D(_GenericLightmap); SAMPLER(sampler_GenericLightmap);
        TEXTURECUBE(_LocalReflectionTexture); SAMPLER(sampler_LocalReflectionTexture);
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseColor, _EmissionColor, _DefValue, _Tiling, _Offset, _LocalReflectionTexture_HDR;
            float _BumpScale, _EmissionAlbedoScale, _Cutoff;
            float4 _GenericSourceRaster;
        CBUFFER_END
        float4 _GenericIndirect;
        UNITY_INSTANCING_BUFFER_START(StudioSurface)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericLayerWords)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHAr)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHAg)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHAb)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHBr)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHBg)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHBb)
            UNITY_DEFINE_INSTANCED_PROP(float4, _GenericSHC)
        UNITY_INSTANCING_BUFFER_END(StudioSurface)
        float4 _GenericLightmapST;
        #define _GenericLayerWords UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericLayerWords)
        #define _GenericSHAr UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHAr)
        #define _GenericSHAg UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHAg)
        #define _GenericSHAb UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHAb)
        #define _GenericSHBr UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHBr)
        #define _GenericSHBg UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHBg)
        #define _GenericSHBb UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHBb)
        #define _GenericSHC UNITY_ACCESS_INSTANCED_PROP(StudioSurface, _GenericSHC)

        struct Vertex
        {
            UNITY_VERTEX_INPUT_INSTANCE_ID
            float3 positionOS : POSITION;
            float3 normalOS : NORMAL;
            float4 tangentOS : TANGENT;
            float2 uv : TEXCOORD0;
            float2 uv1 : TEXCOORD1;
        };
        struct Varyings
        {
            UNITY_VERTEX_INPUT_INSTANCE_ID
            float4 positionCS : SV_POSITION;
            float2 uvLM : TEXCOORD0;
            float4 tangentWS : TEXCOORD1;
            float2 uv : TEXCOORD2;
            float3 positionWS : TEXCOORD3;
            float3 normalWS : TEXCOORD4;
        };
        Varyings Vert(Vertex v)
        {
            UNITY_SETUP_INSTANCE_ID(v);
            Varyings o;
            UNITY_TRANSFER_INSTANCE_ID(v, o);
            o.positionWS = TransformObjectToWorld(v.positionOS);
            o.positionCS = TransformWorldToHClip(o.positionWS);
            o.normalWS = TransformObjectToWorldNormal(v.normalOS);
            o.tangentWS = float4(TransformObjectToWorldDir(v.tangentOS.xyz), v.tangentOS.w);
            o.uv = v.uv;
            o.uvLM = v.uv1 * _GenericLightmapST.xy + _GenericLightmapST.zw;
            return o;
        }
        float3 PackedSH(float3 n)
        {
            float4 p = float4(n, 1);
            float4 b = n.xyzz * n.yzzx;
            float3 linearSH = float3(dot(p, _GenericSHAr), dot(p, _GenericSHAg), dot(p, _GenericSHAb));
            float3 quadratic = float3(dot(b, _GenericSHBr), dot(b, _GenericSHBg), dot(b, _GenericSHBb));
            return max(0, linearSH + (quadratic + _GenericSHC.rgb * (n.x * n.x - n.y * n.y)));
        }
        struct GBuffer
        {
            float4 albedo : SV_Target0;
            float4 mos : SV_Target1;
            float4 normal : SV_Target2;
            float4 indirect : SV_Target3;
            float4 emission : SV_Target4;
        };
        // B.programs e15caaf/6afb4e9/971687a/f30e53a/0e1fb72/3a9b29d。
        // PS699 等使用原始视口的 UV 导数，cb0[5].x 为零。显式梯度不再叠加 URP 的全局 LOD 偏移。
        #if defined(GENERIC_SOURCE_RASTER)
            #define GENERIC_SAMPLE(tex, smp, coord) tex.SampleGrad(smp, coord, ddx(coord)*rasterScale.x, ddy(coord)*rasterScale.y)
        #else
            #define GENERIC_SAMPLE(tex, smp, coord) SAMPLE_TEXTURE2D(tex, smp, coord)
        #endif
        GBuffer Frag(Varyings i)
        {
            UNITY_SETUP_INSTANCE_ID(i);
            #if defined(GENERIC_SOURCE_RASTER)
                float2 rasterScale = GetScaledScreenParams().xy / _GenericSourceRaster.xy;
            #endif
            float2 uv = i.uv * _Tiling.xy + _Offset.xy;
            float4 baseSample = GENERIC_SAMPLE(_BaseMap, sampler_BaseMap, uv) * _BaseColor;
            #if defined(_ALPHATEST_ON)
                clip(baseSample.a - _Cutoff);
            #endif
            float4 def = GENERIC_SAMPLE(_DefMap, sampler_DefMap, uv) * _DefValue;
            float4 ag = GENERIC_SAMPLE(_BumpMap, sampler_BumpMap, uv);
            float2 xy = 2 * float2(ag.r * ag.a, ag.g) - 1;
            float z = lerp(1, sqrt(1 - saturate(dot(xy, xy))), saturate(_BumpScale));
            xy *= _BumpScale;
            float signT = (i.tangentWS.w > 0 ? 1 : -1) * GetOddNegativeScale();
            float3 bitangent = signT * cross(i.normalWS, i.tangentWS.xyz);
            float3 n = normalize(z * i.normalWS + (xy.x * i.tangentWS.xyz + xy.y * bitangent));
            float3 a = baseSample.rgb;
            float3 decalEmission = 0;
            #if defined(GENERIC_LIGHTMAP)
                uint receiverMask = (uint)_GenericLayerWords.x | ((uint)_GenericLayerWords.y << 16);
                decalEmission = ApplyVenueDecals(i.positionWS, receiverMask, a, def, n);
            #endif
            float s = def.a;
            #if defined(_SPECULAR_AA)
                float3 dx = ddx_coarse(i.normalWS), dy = ddy_coarse(i.normalWS);
                float spread = min(0.04, 0.2 * (dot(dx,dx) + dot(dy,dy)));
                float r2 = (1 - s) * (1 - s);
                s = 1 - sqrt(sqrt(min(1, r2 * r2 + spread)));
            #endif
            float3 emission = max(0, def.g - 0.02) * _EmissionColor.rgb * (1 + _EmissionAlbedoScale * (a - 1));
            #if defined(_LOCAL_REFLECTION)
                float3 v = GetWorldSpaceNormalizeViewDir(i.positionWS);
                float4 q = SAMPLE_TEXTURECUBE_LOD(_LocalReflectionTexture, sampler_LocalReflectionTexture,
                    reflect(-v, n), 6 * GenericMip(1 - s));
                float3 env = GenericDecode(q, _LocalReflectionTexture_HDR);
                emission += def.b * GenericSpecular(a, def.r, s, dot(n,v)) * env * _GenericIndirect.rgb * _GenericIndirect.w;
            #endif
            GBuffer o;
            #if defined(GENERIC_LIGHTMAP)
                o.indirect = float4(GENERIC_SAMPLE(_GenericLightmap, sampler_GenericLightmap, i.uvLM).rgb, 1);
                o.albedo = float4(a, 1);
            #else
                o.indirect = float4(PackedSH(n), 1);
                o.albedo = float4(a, unity_ProbesOcclusion.x);
            #endif
            o.mos = float4(def.r, def.b, s, 1);
            o.normal = float4(n, (asuint(unity_RenderingLayer.x) >> 4u) & 255u);
            o.emission = float4(emission + decalEmission, 1);
            return o;
        }
        #undef GENERIC_SAMPLE
        ENDHLSL
        Pass
        {
            Name "GenericGBuffer"
            Tags { "LightMode"="GenericGBuffer" }
            Cull [_Cull] ZTest LEqual ZWrite On
            Stencil { Ref [_StencilRef] WriteMask 34 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_local_fragment _ GENERIC_LIGHTMAP
            #pragma multi_compile_local_fragment _ GENERIC_SOURCE_RASTER
            #pragma multi_compile_local_fragment _ _LOCAL_REFLECTION
            #pragma multi_compile_local_fragment _ _SPECULAR_AA
            #pragma multi_compile_local_fragment _ _ALPHATEST_ON
            ENDHLSL
        }
        // 单独保留几何法线，PS464 要与扰动后 MRT2 作差；只绘制通过裁切和深度的可见像素。
        Pass
        {
            Name "GenericNormal"
            Tags { "LightMode"="GenericNormal" }
            Cull [_Cull] ZTest Equal ZWrite Off
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment GeometricNormal
            #pragma multi_compile_local_fragment _ _LOCAL_REFLECTION
            struct GeometryInfo
            {
                float4 normal : SV_Target0;
                uint layers : SV_Target1;
            };
            GeometryInfo GeometricNormal(Varyings i)
            {
                UNITY_SETUP_INSTANCE_ID(i);
                GeometryInfo o;
                o.normal = float4(normalize(i.normalWS) * 0.5 + 0.5, 1.0 / 255);
                #if defined(_LOCAL_REFLECTION)
                    o.normal.a = 0;
                #endif
                o.layers = (uint)_GenericLayerWords.x | ((uint)_GenericLayerWords.y << 16);
                return o;
            }
            ENDHLSL
        }
        UsePass "Universal Render Pipeline/Lit/ShadowCaster"
    }
}
