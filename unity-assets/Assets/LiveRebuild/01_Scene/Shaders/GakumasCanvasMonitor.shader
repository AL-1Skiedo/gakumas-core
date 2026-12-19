// =============================================================================
// Gakumas/CanvasMonitor — LED 视频主屏（URP HLSL, Opaque, ZWrite On）
// -----------------------------------------------------------------------------
// Mod4: 替换 m_livestg_all001_00_mni01，用于 3 块动态 LED 屏
//   Geo_dome_02_monitor / Geo_dome_02_monitor_over / Geo_dome_02_monitor_center。
//   * UV0 采样 CanvasRT[0]（768x768 HDR 图集）的屏幕区域。
//   * _LEDMap（MonitorLED.png 128x128）按 uv0 / max(_LEDScale,0.005) 平铺，
//     以 viewDist 抗摩尔纹 lerp 柔和淡出点阵对比度。
//   * 软 HDR 发射曲线：midtones 干净抬升，_MaxHDR 钳制（<= 1.55）防 Bloom 过曝。
//   * Opaque + Queue=Geometry + ZWrite On：保 R9 轴向景深深度缓冲。
//   * 纯 URP HLSL，零 URP/Lit 关键字，零洋红风险。
// =============================================================================
Shader "Gakumas/CanvasMonitor"
{
    Properties
    {
        _CanvasTex     ("Canvas RT (768x768)", 2D) = "black" {}
        _LEDMap        ("LED Dot Map",          2D) = "white" {}
        _Color         ("Bezel Base",           Color) = (0.16, 0.16, 0.16, 1.0)
        _EmissionScale ("Emission Scale",       Float) = 1.35
        _MaxHDR        ("Max HDR Clamp",        Float) = 1.55
        _LEDScale      ("LED Scale",            Float) = 0.065
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        ZWrite On
        Cull Back

        Pass
        {
            Name "CanvasMonitor"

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
                float3 posWS      : TEXCOORD1;
            };

            TEXTURE2D(_CanvasTex);
            SAMPLER(sampler_CanvasTex);
            TEXTURE2D(_LEDMap);
            SAMPLER(sampler_LEDMap);

            float4 _CanvasTex_TexelSize;
            float4 _Color;
            float  _EmissionScale;
            float  _MaxHDR;
            float  _LEDScale;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv0 = input.uv0;
                o.posWS = TransformObjectToWorld(input.positionOS.xyz);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                // 主屏内容（HDR 图集 UV0）
                half3 screenCol = SAMPLE_TEXTURE2D(_CanvasTex, sampler_CanvasTex, i.uv0).rgb;

                // LED 点阵掩码：平铺 + 距离抗摩尔纹
                float viewDist = length(_WorldSpaceCameraPos - i.posWS);
                float distFade = smoothstep(18.0, 45.0, viewDist);
                float2 ledUV = i.uv0 / max(_LEDScale, 0.005);
                half3 ledMask = SAMPLE_TEXTURE2D(_LEDMap, sampler_LEDMap, ledUV).rgb;
                ledMask = lerp(ledMask, half3(1, 1, 1), distFade * 0.65);

                // 软 HDR 发射曲线，钳制 <= _MaxHDR
                half3 hdrCol = screenCol * ledMask * _EmissionScale;
                hdrCol = min(hdrCol, half3(_MaxHDR, _MaxHDR, _MaxHDR));

                // 暗色边框底座 + LED 发射
                half3 finalCol = max(_Color.rgb * 0.25, hdrCol);
                return float4(finalCol, 1.0);
            }
            ENDHLSL
        }
    }
}
