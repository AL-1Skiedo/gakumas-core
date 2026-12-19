// =============================================================================
// Gakumas/MonitorRepeat — S1..S4 / T1..T2 灯带合成（离屏 blit）
// -----------------------------------------------------------------------------
// Mod4: 用于离线 / RT 合成 CanvasRenderTexture[0] 中 6 条 MonitorRepeatImage
//   灯带（每条约 336x24 像素，位于 CanvasRT[0] 底部 y=0..144 的条带区域）。
//   * 在 sprite1RectNorm 与 sprite2RectNorm 内采样 eff_cav_uv_atlas_all-001.png，
//     以 frac(uv * _UvScale + _ScrollOffset) 回绕采样。
//   * _Sprite1 / _Sprite2 按 _Blend 混合，_Tint 着色，输出 HDR 安全色。
//   * 由 M8 在 EvaluateFrame 中逐帧 blit 进 CanvasRT[0]。
//   * 纯 URP HLSL，零 URP/Lit 关键字，零洋红风险。
// =============================================================================
Shader "Gakumas/MonitorRepeat"
{
    Properties
    {
        _Atlas        ("Strip Atlas (512x512)", 2D) = "white" {}
        _Sprite1Rect  ("Sprite1 Rect (xy=uv0, zw=size)", Vector) = (0.3418, 0.6465, 0.65625, 0.046875)
        _Sprite2Rect  ("Sprite2 Rect (xy=uv0, zw=size)", Vector) = (0.3418, 0.7480, 0.65625, 0.046875)
        _Tint         ("Tint",               Color) = (0.5, 0.5, 0.5, 1)
        _Blend        ("Sprite2 Blend",      Float) = 0.0
        _UvScale      ("UV Scale",           Vector) = (0.5, 1.0, 0, 0)
        _ScrollOffset ("Scroll Offset",      Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags { "Queue" = "Overlay" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        ZWrite Off
        ZTest Always
        Cull Off
        Blend One Zero

        Pass
        {
            Name "MonitorRepeat"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv0        : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv0        : TEXCOORD0;
            };

            TEXTURE2D(_Atlas);
            SAMPLER(sampler_Atlas);

            float4 _Sprite1Rect;
            float4 _Sprite2Rect;
            float4 _Tint;
            float  _Blend;
            float4 _UvScale;
            float4 _ScrollOffset;

            // 在 sprite rect 内以 wrap 回绕采样（沿 x 滚动，uvScale.x 控制重复密度）
            half3 sample_wrapped(float2 uv, float4 rect)
            {
                float2 local = (uv - rect.xy) / max(rect.zw, 0.0001);
                // frac 回绕，uvScale 缩放重复
                float2 wrapped = frac(local * _UvScale.xy + _ScrollOffset.xy);
                float2 atlasUV = rect.xy + wrapped * rect.zw;
                return SAMPLE_TEXTURE2D(_Atlas, sampler_Atlas, atlasUV).rgb;
            }

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv0 = input.uv0;
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                half3 s1 = sample_wrapped(i.uv0, _Sprite1Rect);
                half3 s2 = sample_wrapped(i.uv0, _Sprite2Rect);
                half3 col = lerp(s1, s2, saturate(_Blend));
                col = col * _Tint.rgb;
                return float4(col, _Tint.a);
            }
            ENDHLSL
        }
    }
}
