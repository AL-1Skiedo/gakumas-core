Shader "Hidden/GenericLive/Particle"
{
    Properties
    {
        _BaseMap ("Source", 2D) = "white" {}
        _DistortionTex ("Distortion", 2D) = "gray" {}
        _DistortionPower ("Distortion power", Float) = 0
        [NoScaleOffset] _CrunchTex ("Alpha mask", 2D) = "white" {}
        _CrunchParams ("Mask half width and offset", Vector) = (1,0,0,0)
        _Color ("Linear color", Vector) = (1,1,1,1)
        _ReflectLightAddictiveColor ("Reflection color", Vector) = (1,1,1,1)
        _ReflectLightPower ("Reflection power", Float) = 1
        _ReflectLightSensitive ("Reflection exponent", Float) = 1
        _SrcBlend ("Source blend", Float) = 1
        _DstBlend ("Destination blend", Float) = 1
        _SrcAlphaBlend ("Source alpha", Float) = 0
        _DstAlphaBlend ("Destination alpha", Float) = 1
        _ZTest ("Depth test", Float) = 4
        _ZWrite ("Depth write", Float) = 0
        _Cull ("Cull", Float) = 0
        _ColorMask ("Mask", Float) = 15
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Name "ForwardEffect"
            Tags { "LightMode"="GenericForwardEffect" }
            ZWrite [_ZWrite] ZTest [_ZTest] Cull [_Cull] ColorMask [_ColorMask]
            Blend [_SrcBlend] [_DstBlend], [_SrcAlphaBlend] [_DstAlphaBlend]
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVertex
            #pragma fragment ParticleColor
            #pragma multi_compile_local_vertex _ _REFLECT_LIGHT
            #pragma multi_compile_local_fragment _ _MULTIPLY_ALPHA
            #pragma multi_compile_local _ _CRUNCH _DISTORTION_TEXTURE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            TEXTURE2D(_CrunchTex); SAMPLER(sampler_CrunchTex);
            TEXTURE2D(_DistortionTex); SAMPLER(sampler_DistortionTex);
            CBUFFER_START(UnityPerMaterial)
                float4 _Color,_BaseMap_ST,_ReflectLightAddictiveColor;
                float4 _CrunchParams;
                float _ReflectLightPower,_ReflectLightSensitive;
                float4 _DistortionTex_ST;
                float _DistortionPower;
            CBUFFER_END
            struct Billboard
            {
                float4 positionCS:SV_POSITION;
                float4 color:COLOR;
                float2 uv:TEXCOORD0;
                #if defined(_CRUNCH)
                    float threshold:TEXCOORD1;
                #elif defined(_DISTORTION_TEXTURE)
                    float amount:TEXCOORD1;
                #endif
            };
            Billboard ParticleVertex(float3 p:POSITION,float4 c:COLOR,float3 normalOS:NORMAL,
                #if defined(_CRUNCH) || defined(_DISTORTION_TEXTURE)
                    float4 uv:TEXCOORD0,float2 offset:TEXCOORD1
                #else
                    float2 uv:TEXCOORD0
                #endif
            )
            {
                Billboard o;
                o.positionCS=TransformObjectToHClip(p);
                o.color=c; o.uv=uv.xy*_BaseMap_ST.xy+_BaseMap_ST.zw;
                #if defined(_CRUNCH)
                    // Source VS14 packs custom particle data after the primary UV.
                    o.uv+=offset;
                    o.threshold=uv.w+_CrunchParams.y;
                #elif defined(_DISTORTION_TEXTURE)
                    // Source VS32. The first custom pair occupies uv.zw, the second TEXCOORD1.
                    o.uv+=offset;
                    o.amount=uv.z;
                #endif
                #if defined(_REFLECT_LIGHT)
                    // Source VS39 1ac62b94 b2[0].zw, b2[6].rgb. Reflection is a vertex term.
                    float3 n=TransformObjectToWorldNormal(normalOS);
                    float edge=max(0,1-abs(dot(normalize(-UNITY_MATRIX_V[2].xyz),n)));
                    o.color.rgb+=_ReflectLightAddictiveColor.rgb*(_ReflectLightPower*pow(edge,_ReflectLightSensitive));
                #endif
                return o;
            }
            // GPA 823364287 PS90ee9baf premultiplies RGB. Source PS135 35bfb69d uses straight alpha.
            float4 ParticleColor(Billboard i):SV_Target
            {
                float2 sourceUV=i.uv;
                #if defined(_DISTORTION_TEXTURE)
                    // Source PS131. Transform the already offset UV, use RG displacement masked by A.
                    float2 mapUV=i.uv*_DistortionTex_ST.xy+_DistortionTex_ST.zw;
                    float4 map=SAMPLE_TEXTURE2D(_DistortionTex,sampler_DistortionTex,mapUV);
                    float strength=(i.amount*_DistortionPower)*map.a;
                    sourceUV+=(map.rg*2.0-1.0)*strength;
                #endif
                float4 c=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,sourceUV)*i.color*_Color;
                #if defined(_CRUNCH)
                    // Source PS114 shares the transformed UV. URP applies the global mip bias.
                    float mask=SAMPLE_TEXTURE2D(_CrunchTex,sampler_CrunchTex,i.uv).a;
                    c.a*=smoothstep(i.threshold-_CrunchParams.x,i.threshold+_CrunchParams.x,mask);
                #endif
                #if defined(_MULTIPLY_ALPHA)
                    c.rgb*=c.a;
                #endif
                return c;
            }
            ENDHLSL
        }
        Pass
        {
            Name "Distortion"
            Tags { "LightMode"="Distortion" }
            Blend One One ZTest [_ZTest] ZWrite Off Cull Back
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex OffsetVertex
            #pragma fragment OffsetFragment
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            TEXTURE2D(_DistortionTex); SAMPLER(sampler_DistortionTex);
            CBUFFER_START(UnityPerMaterial)
                float4 _Color,_BaseMap_ST,_ReflectLightAddictiveColor;
                float4 _CrunchParams;
                float _ReflectLightPower,_ReflectLightSensitive;
                float4 _DistortionTex_ST;
                float _DistortionPower;
            CBUFFER_END
            struct OffsetInput { float4 cs:SV_POSITION; float2 uv:TEXCOORD0; float weight:TEXCOORD1; };
            // Campus/Effect/Particle VS332 + PS333. Signed UV offsets accumulate additively.
            OffsetInput OffsetVertex(float3 position:POSITION,float4 uv:TEXCOORD0,float2 offset:TEXCOORD1)
            {
                OffsetInput o;
                o.cs=TransformObjectToHClip(position);
                o.uv=uv.xy*_BaseMap_ST.xy+_BaseMap_ST.zw+offset;
                o.weight=uv.z;
                return o;
            }
            float2 OffsetFragment(OffsetInput i):SV_Target
            {
                float2 uv=i.uv*_DistortionTex_ST.xy+_DistortionTex_ST.zw;
                float4 d=SAMPLE_TEXTURE2D(_DistortionTex,sampler_DistortionTex,uv);
                return (d.xy*2.0-1.0)*((i.weight*_DistortionPower)*d.a);
            }
            ENDHLSL
        }
    }
}
