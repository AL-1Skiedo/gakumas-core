Shader "Gakumas/M7Stage6Penlight"
{
    Properties
    {
        _BaseMap ("Original texture", 2D) = "white" {}
        _Kind ("Body / Default / Cutout", Float) = 0
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        ZWrite On
        ZTest LEqual
        Cull Back
        Blend One Zero
        Pass
        {
            Name "Stage6Crowd"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            CBUFFER_START(UnityPerMaterial)
                float _Kind;
            CBUFFER_END

            struct Instance
            {
                float4x4 objectToWorld;
                float4 color;
            };
            StructuredBuffer<Instance> _Instances;

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 color : TEXCOORD1;
            };

            Varyings vert(float3 position : POSITION, float2 uv : TEXCOORD0,
                          float4 color : COLOR, uint id : SV_InstanceID)
            {
                Instance data = _Instances[id];
                Varyings o;
                o.positionCS = TransformWorldToHClip(mul(data.objectToWorld, float4(position, 1)).xyz);
                o.uv = uv;
                o.color = data.color.rgb * color.r;
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                if (_Kind == 1) return float4(i.color, 1);
                float4 texel = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                if (_Kind == 2)
                {
                    clip(texel.a - 0.5);
                    return float4(i.color * (texel.r * 0.25), 1);
                }
                // M7 dark-room tint applied to the original audience albedo.
                return float4(texel.rgb * float3(0.02, 0.025, 0.06), 1);
            }
            ENDHLSL
        }
    }
}
