// =============================================================================
// Gakumas/StageDecalGlow — 阶梯/地面软径向光斑（additive, 114 Campus Decal Light）
// -----------------------------------------------------------------------------
// Mod3-R1: 114 个真实 Campus Decal Light 阶梯光斑，逐帧由 lightmap/paraffin 染色。
//   * 加法软径向渐变，平贴地面/阶梯。
//   * ZWrite Off + Transparent 队列，不污染景深。
// =============================================================================
Shader "Gakumas/StageDecalGlow"
{
    Properties
    {
        _MainTex   ("Glow Texture", 2D) = "white" {}
        _Color     ("Tint (HDR)",   Color) = (1, 1, 1, 1)
        _Intensity ("Intensity",     Float) = 0.3
        _Aspect    ("Aspect",        Float) = 1.0
        [HideInInspector] _C9Cull ("Volume culling", Float) = 0
        [HideInInspector] _DecalAreaType ("Area and source type", Vector) = (1,1,0,0)
        [HideInInspector] _DecalSize ("Extent", Vector) = (1,1,1,0)
        [HideInInspector] _DecalUV ("UV scale and pivot", Vector) = (1,1,0,0)
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        Blend SrcAlpha One
        ZWrite Off
        Cull [_C9Cull]

        Pass
        {
            Name "StageDecalGlow"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0
            #pragma multi_compile_local_fragment _ GAKUMAS_C9_DECAL
            #pragma target 3.5 GAKUMAS_C9_DECAL

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #if defined(GAKUMAS_C9_DECAL)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
                float4 _DecalAreaType, _DecalSize, _DecalUV;
            #endif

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
            float  _Aspect;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = input.uv;
                o.color = input.color;
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                #if defined(GAKUMAS_C9_DECAL)
                // PS16/18 use a 36-index volume and reconstruct the receiving
                // surface from depth. Forward+ has no deferred GBuffer, so use
                // its geometric normal and a neutral diffuse reflectance.
                float2 uv = i.positionCS.xy / GetScaledScreenParams().xy;
                float depth = LoadSceneDepth(uint2(i.positionCS.xy));
                #if !UNITY_REVERSED_Z
                    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
                #endif
                float3 world = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
                float3 local = TransformWorldToObject(world);
                float3 normal = SafeNormalize(cross(ddy(world), ddx(world)));
                if (dot(normal, GetCameraPositionWS() - world) < 0) normal = -normal;
                float3 sourceOS = 0;
                float2 atlas = _DecalUV.zw;
                float range = _DecalSize.x;
                float edge = 1;
                if (_DecalAreaType.z < 0.5)
                {
                    // PS16. The two axes expand from authored area to full
                    // width and height along the projector's forward axis.
                    float2 area = _DecalAreaType.xy;
                    float2 span = lerp(area, 1.0, local.z + 0.5);
                    float2 q = local.xy / max(span, 1e-5);
                    clip(0.5 - max(abs(local.z), max(abs(q.x), abs(q.y))));
                    edge = saturate(1.0 - 2.0 * max(abs(q.x), abs(q.y)));
                    sourceOS = float3(local.xy * area * (1.0 - (local.z + 0.5) * (1.0 - area)), -0.5);
                    atlas += q * float2(1,-1) * _DecalUV.xy;
                    range = _DecalSize.z;
                }
                float3 delta = TransformObjectToWorld(sourceOS) - world;
                float d2 = max(dot(delta, delta), 0.000061);
                float ratio = d2 / (range * range);
                clip(1.0 - ratio);
                float fade = saturate(1.0 - ratio * ratio);
                float diffuse = saturate(dot(normal, delta * rsqrt(d2)));
                // Original _Color.w=0 selects t4 modulation. Missing monitor
                // input uses the material's white texture, not a baked tint.
                float3 mask = SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, atlas, 0).rgb;
                float3 light = _Color.rgb * mask * (_Intensity * edge * fade * fade * diffuse / d2);
                return float4(light * (0.96 * 0.18), 1.0);
                #else
                // 径向渐变：中心亮、边缘暗
                float2 c = (i.uv - 0.5) * 2.0;
                c.x *= _Aspect;
                float d = saturate(1.0 - dot(c, c));
                float glow = d * d;   // 更集中的软核

                float a = glow * i.color.a * _Color.a * _Intensity;
                float3 rgb = i.color.rgb * _Color.rgb * _Intensity;
                return float4(rgb, a);
                #endif
            }
            ENDHLSL
        }
    }
}
