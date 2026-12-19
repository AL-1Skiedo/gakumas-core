Shader "Hidden/CatalogVenue/Particle"
{
    Properties
    {
        _BaseMap ("Source", 2D) = "white" {}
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
            Tags { "LightMode"="UniversalForward" }
            ZWrite [_ZWrite] ZTest [_ZTest] Cull [_Cull] ColorMask [_ColorMask]
            Blend [_SrcBlend] [_DstBlend], [_SrcAlphaBlend] [_DstAlphaBlend]
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVertex
            #pragma fragment ParticleColor
            #pragma multi_compile_local_vertex _ _REFLECT_LIGHT
            #pragma multi_compile_local_fragment _ _MULTIPLY_ALPHA
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            CBUFFER_START(UnityPerMaterial)
                float4 _Color,_BaseMap_ST,_ReflectLightAddictiveColor;
                float _ReflectLightPower,_ReflectLightSensitive;
            CBUFFER_END
            struct Billboard
            {
                float4 positionCS:SV_POSITION;
                float4 color:COLOR;
                float2 uv:TEXCOORD0;
            };
            Billboard ParticleVertex(float3 p:POSITION,float4 c:COLOR,float3 normalOS:NORMAL,float2 uv:TEXCOORD0)
            {
                Billboard o;
                o.positionCS=TransformObjectToHClip(p);
                o.color=c; o.uv=uv*_BaseMap_ST.xy+_BaseMap_ST.zw;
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
                float4 c=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,i.uv)*i.color*_Color;
                #if defined(_MULTIPLY_ALPHA)
                    c.rgb*=c.a;
                #endif
                return c;
            }
            ENDHLSL
        }
    }
}
