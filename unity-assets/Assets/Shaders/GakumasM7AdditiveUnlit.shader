// =============================================================================
// Gakumas/M7AdditiveUnlit — 硬编码加法混合 Unlit（M7 光束/光晕/荧光棒专用）
// -----------------------------------------------------------------------------
// Neon R2 P0-1：URP/Unlit 运行时改 _SrcBlend/_DstBlend 在 batchmode 下不生效，
// 导致 34 根 Beam 变不透明纯黑尖刺、荧光棒变黑方块。此 Shader 把加法混合
// 状态硬编码在 GPU 状态层，物理上不可能画出黑色遮挡像素。
// =============================================================================
Shader "Gakumas/M7AdditiveUnlit"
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

        Blend SrcAlpha One
        ZWrite Off
        Cull Off

        Pass
        {
            Name "M7Additive"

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
                // 加法：输出 tex.rgb * _BaseColor.rgb，alpha = tex.a * _BaseColor.a
                // 锥尖/光晕边缘 alpha=0 → 完全不贡献，绝无黑色遮挡。
                return float4(tex.rgb * _BaseColor.rgb, tex.a * _BaseColor.a);
            }
            ENDHLSL
        }
    }
}
