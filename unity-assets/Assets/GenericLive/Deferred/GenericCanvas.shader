Shader "Hidden/GenericLive/Canvas"
{
    Properties
    {
        _BaseMap ("Base", 2D) = "white" {}
        _BumpMap ("AG normal", 2D) = "bump" {}
        _DefMap ("Def", 2D) = "white" {}
        _LEDMap ("LED", 2D) = "white" {}
        _CanvasTex ("Canvas RT", 2D) = "black" {}
        _Color ("Color", Color) = (1,1,1,1)
        _EmissionColor ("Linear emission", Vector) = (0,0,0,1)
        _Metallic ("Metallic", Float) = 1
        _Smoothness ("Smoothness", Float) = 1
        _LEDScale ("LED scale", Float) = 1
        _EmissionAlbedoScale ("Albedo modulation", Float) = 0
        _Cull ("Cull", Float) = 2
        _StencilRef ("Material flags", Float) = 32
        [PerRendererData] _GenericLightmap ("Lightmap", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" "RenderType"="Opaque" }
        Pass
        {
            Name "GenericGBuffer"
            Tags { "LightMode"="GenericGBuffer" }
            Cull [_Cull] ZTest LEqual ZWrite On
            // 复用相机 DSV，仅写入环境两个模板位，演员覆盖在后续阶段单独标记。
            Stencil { Ref [_StencilRef] WriteMask 34 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex CanvasVertex
            #pragma fragment CanvasGBuffer
            #pragma multi_compile_local_fragment _ GENERIC_CANVAS_MONITOR
            #pragma multi_compile_local_fragment _ _ALPHATEST_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
            TEXTURE2D(_DefMap); SAMPLER(sampler_DefMap);
            TEXTURE2D(_CanvasTex); SAMPLER(sampler_CanvasTex);
            TEXTURE2D(_LEDMap); SAMPLER(sampler_LEDMap);
            TEXTURE2D(_GenericLightmap); SAMPLER(sampler_GenericLightmap);
            CBUFFER_START(UnityPerMaterial)
                float4 _Color, _EmissionColor, _CanvasTex_TexelSize;
                float _Metallic, _Smoothness, _EmissionAlbedoScale, _LEDScale;
            CBUFFER_END
            float4 _GenericLightmapST, _GenericLayerWords;
            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float4 tangentOS : TANGENT;
                float2 uv : TEXCOORD0;
                float2 uvLM : TEXCOORD1;
                float2 uvStrip : TEXCOORD2;
            };
            struct CanvasVaryings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 uvLM : TEXCOORD1;
                float2 uvStrip : TEXCOORD2;
                float3 normalWS : TEXCOORD3;
                float4 tangentWS : TEXCOORD4;
            };
            // A：VS 2d9976cc 把 TEXCOORD2 直接传给 v4；两种 VS 均按 b1[23] 变换 UV1。
            CanvasVaryings CanvasVertex(Attributes v)
            {
                CanvasVaryings o;
                o.positionCS = TransformObjectToHClip(v.positionOS);
                o.uv = v.uv;
                o.uvLM = v.uvLM * _GenericLightmapST.xy + _GenericLightmapST.zw;
                o.uvStrip = v.uvStrip;
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.tangentWS = float4(TransformObjectToWorldDir(v.tangentOS.xyz), v.tangentOS.w);
                return o;
            }
            struct CanvasTargets
            {
                float4 albedo : SV_Target0;
                float4 mos : SV_Target1;
                float4 normal : SV_Target2;
                float4 indirect : SV_Target3;
                float4 emission : SV_Target4;
            };
            // A：PS 3a25f42d 灯带、684758b6 屏幕。b2[2] 对应 _Color，并非 _BaseColor。
            CanvasTargets CanvasGBuffer(CanvasVaryings i)
            {
                float4 a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv) * _Color;
                #if defined(_ALPHATEST_ON)
                    clip(a.a - 0.5);
                #endif
                float4 def = SAMPLE_TEXTURE2D(_DefMap, sampler_DefMap, i.uv);
                float4 ag = SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, i.uv);
                float2 xy = 2 * float2(ag.r * ag.a, ag.g) - 1;
                float z = sqrt(1 - saturate(dot(xy,xy)));
                float signT = (i.tangentWS.w > 0 ? 1 : -1) * GetOddNegativeScale();
                float3 bitangent = signT * cross(i.normalWS, i.tangentWS.xyz);
                float3 n = normalize(z * i.normalWS + (xy.x * i.tangentWS.xyz + xy.y * bitangent));
                float3 e = def.g * _EmissionColor.rgb;
                #if defined(GENERIC_CANVAS_MONITOR)
                    // b0[131].zw 为实际 Canvas 宽高。保留原始 UV0，不按相机距离淡出。
                    float2 ledUV = i.uv * _CanvasTex_TexelSize.zw * _LEDScale;
                    float3 led = SAMPLE_TEXTURE2D(_LEDMap, sampler_LEDMap, ledUV).rgb;
                    float3 video = SAMPLE_TEXTURE2D(_CanvasTex, sampler_CanvasTex, i.uv).rgb;
                    e *= led * video;
                #else
                    float3 strip = SAMPLE_TEXTURE2D(_CanvasTex, sampler_CanvasTex, i.uvStrip).rgb;
                    e = (1 + _EmissionAlbedoScale * (a.rgb - 1)) * (e * strip);
                #endif
                CanvasTargets o;
                o.albedo = float4(a.rgb, 1);
                o.mos = float4(def.r * _Metallic, 1, def.a * _Smoothness, 1);
                o.normal = float4(n, (((uint)_GenericLayerWords.x >> 4u) & 253u) + 2u);
                o.indirect = float4(SAMPLE_TEXTURE2D(_GenericLightmap, sampler_GenericLightmap, i.uvLM).rgb, 1);
                o.emission = float4(e, 1);
                return o;
            }
            ENDHLSL
        }
        UsePass "Hidden/GenericLive/GBuffer/GENERICNORMAL"
        Pass
        {
            Name "GenericPlanarCanvas"
            Tags { "LightMode"="GenericPlanarCanvas" }
            Cull [_Cull] ZTest LEqual ZWrite On Blend Off
            Stencil { Ref 4 ReadMask 12 WriteMask 2 Comp Equal Pass Zero }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex PlanarCanvasVertex
            #pragma fragment PlanarCanvasFragment
            #include "GenericPlanarCanvas.hlsl"
            ENDHLSL
        }
    }
}
