// =============================================================================
// Gakumas/CanvasEmission — 舞台 LED 灯带（URP HLSL, Opaque, ZWrite On）
// -----------------------------------------------------------------------------
// Mod4: 替换 m_livestg_all001_00_emi04，用于 5 条舞台 LED 灯带网格
//   Geo_dome_02_illumination / _frontillumination / _stairillumination /
//   _staircillumination / _overillumination。
//   * UV0 采样原暗色金属外壳 _BaseMap，_BaseDarken 压暗。
//   * UV2（TEXCOORD2）采样 CanvasRT[0]（768x768 HDR 图集），自动映射每条
//     灯带到其精确的 T2/T1/S4/S3/S2/S1 条带。
//   * _EmissionColor x _StripBoost（<= 1.75 HDR）让灯带与 all-001_Monitor 同步发光。
//   * Opaque + Queue=Geometry + ZWrite On：保 R9 轴向景深深度缓冲。
//   * 纯 URP HLSL，零 URP/Lit 关键字，零洋红风险。
// =============================================================================
Shader "Gakumas/CanvasEmission"
{
    Properties
    {
        _BaseMap        ("Housing Base Map", 2D) = "white" {}
        _CanvasTex      ("Canvas RT (768x768)", 2D) = "black" {}
        _BaseColor      ("Housing Base Color", Color) = (0, 0, 0, 1)
        _BaseDarken     ("Housing Darken",    Float) = 0.15
        _EmissionColor  ("Emission Color",    Color) = (0.749, 0.749, 0.749, 1)
        _StripBoost     ("Strip Boost",       Float) = 1.6
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        ZWrite On
        Cull Back

        Pass
        {
            Name "CanvasEmission"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv0        : TEXCOORD0;
                float2 uv2        : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv0        : TEXCOORD0;
                float2 uv2        : TEXCOORD1;
            };

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_CanvasTex);
            SAMPLER(sampler_CanvasTex);

            float4 _BaseColor;
            float4 _EmissionColor;
            float  _BaseDarken;
            float  _StripBoost;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv0 = input.uv0;
                o.uv2 = input.uv2;
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                // 暗色金属外壳（UV0 基础贴图，压暗）
                half3 housing = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv0).rgb;
                housing = housing * _BaseColor.rgb * _BaseDarken;

                // LED 灯带（UV2 采样 CanvasRT[0] HDR 图集），HDR 钳制 <= 1.75
                half3 strip = SAMPLE_TEXTURE2D(_CanvasTex, sampler_CanvasTex, i.uv2).rgb;
                half3 emissive = strip * _EmissionColor.rgb * _StripBoost;
                emissive = min(emissive, half3(1.75, 1.75, 1.75));

                half3 finalCol = max(housing, emissive);
                return float4(finalCol, 1.0);
            }
            ENDHLSL
        }
    }
}
