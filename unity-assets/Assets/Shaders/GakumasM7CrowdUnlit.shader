// =============================================================================
// Gakumas/M7CrowdUnlit — 硬编码 Alpha 混合 Unlit（M7 观众剪影专用）
// -----------------------------------------------------------------------------
// Neon R2 P0-1：观众剪影纹理透明背景 (0,0,0,0) 在默认不透明混合下变黑 T-Pose
// 小人。此 Shader 硬编码 SrcAlpha OneMinusSrcAlpha，透明背景完全穿透，
// 只留下暗色剪影；ZWrite Off 避免遮挡后景。
// =============================================================================
Shader "Gakumas/M7CrowdUnlit"
{
    Properties
    {
        _BaseMap   ("Texture", 2D) = "white" {}
        _BaseColor ("Color", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off
        Cull Off

        Pass
        {
            Name "M7Crowd"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                float4 _BaseColor;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                float4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                // 透明背景 tex.a=0 → 完全穿透；剪影 tex.a=1 → 输出暗色
                return float4(tex.rgb * _BaseColor.rgb, tex.a * _BaseColor.a);
            }
            ENDHLSL
        }
    }
}
