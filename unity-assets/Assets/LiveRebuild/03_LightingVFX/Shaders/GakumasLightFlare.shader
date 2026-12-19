// =============================================================================
// Gakumas/LightFlare — 相机朝向加法径向光晕 / 星芒 billboard
// -----------------------------------------------------------------------------
// Mod3-R1: 顶棚桁架灯 (f15/f150) 与地灯上光晕 (f252) 的柔和光斑 + 星芒。
//   * 相机朝向 billboard（在顶点阶段用相机右/上向量展开）。
//   * 加法混合、ZWrite Off、Transparent 队列，不污染景深。
// =============================================================================
Shader "Gakumas/LightFlare"
{
    Properties
    {
        _MainTex   ("Flare Texture", 2D) = "white" {}
        _Color     ("Tint (HDR)",    Color) = (1, 1, 1, 1)
        _Intensity ("Intensity",      Float) = 1.0
        _StarScale ("Star Scale",     Float) = 0.0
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
            Name "LightFlare"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float4 color      : TEXCOORD1;
            };

            float4 _Color;
            float  _Intensity;
            float  _StarScale;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);

                // 相机朝向 billboard：quad 顶点局部坐标 (x,y) 映射到世界右/上，
                // 并乘对象世界缩放，让 localScale 真正控制光晕尺寸。
                float3 camRight = UNITY_MATRIX_V._m00_m10_m20;
                float3 camUp    = UNITY_MATRIX_V._m01_m11_m21;
                // 提取对象世界均匀缩放（billboard 只用 x/y 缩放）
                float3 scale = float3(
                    length(float3(UNITY_MATRIX_M._m00, UNITY_MATRIX_M._m10, UNITY_MATRIX_M._m20)),
                    length(float3(UNITY_MATRIX_M._m01, UNITY_MATRIX_M._m11, UNITY_MATRIX_M._m21)),
                    length(float3(UNITY_MATRIX_M._m02, UNITY_MATRIX_M._m12, UNITY_MATRIX_M._m22)));
                float3 offset = (camRight * (input.positionOS.x * scale.x) + camUp * (input.positionOS.y * scale.y));
                float3 billboardPos = TransformObjectToWorld(float3(0, 0, 0)) + offset;

                o.positionCS = TransformWorldToHClip(billboardPos);
                o.uv = input.uv;
                o.color = input.color;
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                float4 tex = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);
                float a = tex.a * i.color.a * _Color.a * _Intensity;
                float3 rgb = tex.rgb * i.color.rgb * _Color.rgb * _Intensity;
                return float4(rgb, a);
            }
            ENDHLSL
        }
    }
}
