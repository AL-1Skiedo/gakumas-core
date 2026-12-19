// =============================================================================
// Gakumas/StageMoodDome — 天顶衰减程序化氛围穹顶 (Neon xHigh RC-3)
// -----------------------------------------------------------------------------
// 巨型球 (90x55x90) 内表面氛围底光：地平带最亮、天顶与地面渐暗，
// 由 M6 逐帧驱动 _ZenithColor/_HorizonColor/_Glow 按段落插值。
// 使用物体空间方向（球体中心在自身原点），无需外部中心对齐。
// Queue=Background / ZWrite Off / Cull Front（只画球内侧，先渲染，被不透明几何覆盖）。
// =============================================================================
Shader "Gakumas/StageMoodDome"
{
    Properties
    {
        _ZenithColor    ("Zenith Color",     Color) = (0.002, 0.004, 0.018, 1)
        _HorizonColor   ("Horizon Color",    Color) = (0.006, 0.012, 0.055, 1)
        _Glow           ("Stage Glow",       Color) = (0.10, 0.16, 0.55, 1)
        _GlowIntensity  ("Glow Intensity",   Float) = 0.08
        _VerticalFalloff("Vertical Falloff", Float) = 3.0
        _Boost          ("Boost",            Float) = 1.0
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Background" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        ZWrite Off
        Cull Off

        Pass
        {
            Name "MoodDome"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 dir        : TEXCOORD0;   // 物体空间方向（球心在原点）
            };

            float3 _ZenithColor;
            float3 _HorizonColor;
            float3 _Glow;
            float  _GlowIntensity;
            float  _VerticalFalloff;
            float  _Boost;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.dir = normalize(input.positionOS.xyz);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                float3 dir = i.dir;

                // 地平带：|dir.y| 越接近 0 越亮（地平），天顶/地面 |dir.y|→1 渐暗
                float horizonBand = exp(-abs(dir.y) * _VerticalFalloff);

                // 天顶与地平混合：地平带使用 _HorizonColor，远离地平使用 _ZenithColor
                float3 col = lerp(_ZenithColor, _HorizonColor, horizonBand);

                // 中心辉光：越接近水平（地平带）越强，柔和补足舞台方向氛围
                col += _Glow * horizonBand * _GlowIntensity;

                col *= _Boost;
                return float4(col, 1.0);
            }
            ENDHLSL
        }
    }
}
