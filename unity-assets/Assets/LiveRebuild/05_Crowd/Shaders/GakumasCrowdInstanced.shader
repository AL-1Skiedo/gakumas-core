// =============================================================================
// Gakumas/CrowdInstanced — URP 14.0.12 GPU-instanced crowd body (dark ambient)
// -----------------------------------------------------------------------------
// 用途：module 5 观众本体。7,142 座席 GPU 实例化渲染 + 暗场氛围着色。
//
// 数据契约：
//   - _SeatBuffer   : StructuredBuffer<SeatData>  按 seatIndex 排列（同 Penlight）。
//   - _SkinBuffer   : StructuredBuffer<float4x4>  按 [frame][lane*18+joint] 排列的
//                     骨骼蒙皮矩阵（3x4 row-major；18 模型骨骼）。预览默认关闭
//                     蒙皮、使用静态 T-pose；_SKIN 关键字开启真蒙皮。
//   - _CrowdColor   : 观众本体暗色基调（氛围着色，无 HDR）。
//
// 特征：
//   - ZWrite On / ZTest LEqual：正确写入深度，避免与灯棒/舞台相互穿透。
//   - 暗场氛围：受 _CrowdColor 调制，远处进一步压暗（距离衰减），贴近看台暗场。
//   - 8 个 body submesh：按 seat.flags 选 submesh（预览用 submesh = (flags>>20)&7）。
//   - #pragma target 4.5：StructuredBuffer + SV_InstanceID。
//
// 独立新建，仅依赖 URP Core 库；不改动任何 M1-M9 现有文件。
// =============================================================================
Shader "Gakumas/CrowdInstanced"
{
    Properties
    {
        [Header(Instance Buffers)]
        _SeatBuffer      ("Seat Buffer",  2D) = "black" {}
        _SkinBuffer      ("Skin Buffer",  2D) = "black" {}

        [Header(Crowd Shading)]
        _CrowdColor      ("Crowd Color", Color) = (0.12, 0.13, 0.16, 1)
        _CrowdRim        ("Rim", Range(0, 1)) = 0.0
        _CrowdEmissive   ("Emissive Boost", Float) = 0.0

        [Header(Cutout)]
        _BaseMap         ("BaseMap", 2D) = "white" {}
        _Cutoff          ("Alpha Cutoff", Range(0, 1)) = 0.5
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }
        LOD 200

        Pass
        {
            Name "CrowdForward"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5

            #pragma multi_compile_instancing
            #pragma shader_feature_local _SKIN
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            UNITY_INSTANCING_BUFFER_START(PerInstance)
                UNITY_DEFINE_INSTANCED_PROP(uint, _InstanceSeatIndex)
                UNITY_DEFINE_INSTANCED_PROP(uint, _InstanceLane)
                UNITY_DEFINE_INSTANCED_PROP(uint, _InstanceSubmesh)
            UNITY_INSTANCING_BUFFER_END(PerInstance)

            struct SeatData
            {
                float4 posScale;
                float4 rotIntensity;  // x=dirX, y=dirZ, z=intensity, w=flags
            };
            StructuredBuffer<SeatData> _SeatBuffer;
            StructuredBuffer<float4x4> _SkinBuffer;

            float4 _CrowdColor;
            float  _CrowdRim;
            float  _CrowdEmissive;
            float  _Cutoff;
            float  _BoundingMinX, _BoundingMinY, _BoundingMinZ;

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            float4 _BaseMap_ST;

            // ---- skinning weights/indices (blueprint: 3x Float32 weights, 4x UInt32 indices)
            //      declared as TEXCOORD/COLOR/TANGENT semantics on the mesh.
            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                float4 weights    : TEXCOORD1;   // xyz = w0,w1,w2 (w3 = 1 - sum)
                float4 indices    : TEXCOORD2;   // xyzw = bone indices
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float3 worldPos   : TEXCOORD2;
                float  fogCoord   : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings vert(Attributes input, uint instanceID : SV_InstanceID)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);

                uint seatIndex = UNITY_ACCESS_INSTANCED_PROP(PerInstance, _InstanceSeatIndex);
                uint lane      = UNITY_ACCESS_INSTANCED_PROP(PerInstance, _InstanceLane);

                SeatData seat = _SeatBuffer[seatIndex];
                float3 seatPos = seat.posScale.xyz + float3(_BoundingMinX, _BoundingMinY, _BoundingMinZ);
                float  seatScale = seat.posScale.w;
                float  dirX = seat.rotIntensity.x;
                float  dirZ = seat.rotIntensity.y;

                float3 posOS = input.positionOS.xyz;
                float3 normalOS = input.normalOS;

                #if defined(_SKIN)
                {
                    // 4-bone weighted skin (column-vector math, matches blueprint G_b = G_parent * A_b)
                    float4 w = input.weights;
                    float wsum = w.x + w.y + w.z;
                    float w3 = saturate(1.0 - wsum);
                    float3 p = 0; float3 n = 0;
                    // weight[0] * bone[idx.x]
                    {
                        float4x4 M = _SkinBuffer[lane * 18u + input.indices.x];
                        p += w.x * (mul(M, float4(posOS, 1.0))).xyz;
                        n += w.x * mul((float3x3)M, normalOS);
                    }
                    {
                        float4x4 M = _SkinBuffer[lane * 18u + input.indices.y];
                        p += w.y * (mul(M, float4(posOS, 1.0))).xyz;
                        n += w.y * mul((float3x3)M, normalOS);
                    }
                    {
                        float4x4 M = _SkinBuffer[lane * 18u + input.indices.z];
                        p += w.z * (mul(M, float4(posOS, 1.0))).xyz;
                        n += w.z * mul((float3x3)M, normalOS);
                    }
                    {
                        float4x4 M = _SkinBuffer[lane * 18u + input.indices.w];
                        p += w3 * (mul(M, float4(posOS, 1.0))).xyz;
                        n += w3 * mul((float3x3)M, normalOS);
                    }
                    posOS = p;
                    normalOS = n;
                }
                #endif

                // seat scale + horizontal yaw
                float3 sp = posOS * seatScale;
                float x1 = dirZ * sp.x + dirX * sp.z;
                float z1 = -dirX * sp.x + dirZ * sp.z;
                float3 worldPos = seatPos + float3(x1, sp.y, z1);

                float nx = dirZ * normalOS.x + dirX * normalOS.z;
                float nz = -dirX * normalOS.x + dirZ * normalOS.z;
                float3 normalWS = float3(nx, normalOS.y, nz);

                o.positionCS = TransformWorldToHClip(worldPos);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                o.normalWS = normalWS;
                o.worldPos = worldPos;
                o.fogCoord = ComputeFogFactor(o.positionCS.z);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);

                float4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                clip(tex.a - _Cutoff);

                float3 N = normalize(i.normalWS);
                float3 V = normalize(_WorldSpaceCameraPos - i.worldPos);
                float rim = pow(saturate(1.0 - saturate(dot(N, V))), 3.0);

                float3 base = _CrowdColor.rgb * tex.rgb;
                float3 col = base + rim * _CrowdRim * base + _CrowdEmissive * _CrowdColor.rgb;

                float fog = saturate(i.fogCoord);
                col = MixFog(col, fog);

                return float4(col, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
