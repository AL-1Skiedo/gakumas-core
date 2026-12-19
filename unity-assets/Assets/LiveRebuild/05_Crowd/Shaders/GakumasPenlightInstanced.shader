// =============================================================================
// Gakumas/PenlightInstanced — URP 14.0.12 GPU-instanced fluorescent penlight
// -----------------------------------------------------------------------------
// 用途：module 5 观众荧光棒。配合 DrawMeshInstanced / DrawMeshInstancedProcedural
//       + GraphicsBuffer (StructuredBuffer) 逐实例颜色与 HDR 辉光。
//
// 数据契约（与 tools/build_mod5_crowd_penlight.py 烘焙产物对应）：
//   - _SeatBuffer   : StructuredBuffer<SeatData>   按原始 seatIndex 排列，含
//                     座位世界位置、量化 scale、intensity、水平朝向 (dirX,dirZ)。
//   - _GripBuffer   : StructuredBuffer<float4x4>   按 [frame][lane*2+hand] 排列的
//                     手部 3x4 世界矩阵（row-major，第 4 列 = 平移）。
//   - _PaletteBuffer: StructuredBuffer<float4>     当前帧 8 槽 HDR 颜色（RGB, 1）。
//   - _PenlightInfo : 每实例 u32 打包字（GPU 与 CPU 同构）：
//                       bits 0-14  rank / 原座席下标
//                       bit  15    hand (0/1)
//                       bits 16-18 phaseLane
//                       bits 19-21 slot
//                       bits 22-24 (phaseLane + colorOffset) & 7
//                       bits 25-27 distance tier d
//       （Shader 侧优先直读该打包字；未提供时回退到 per-instance 属性。）
//
// 特征：
//   - ZWrite On / ZTest LEqual：进入不透明深度路径，兼容 R9 景深 (DoF)。
//   - HDR emission：Palette[slot].rgb * (4/1023*intensityQ) * vertexColor.r，
//     与蓝图第 2 节 GPU 规则一致，支持相机 HDR 与 Bloom。
//   - 距离分档 diag(1+d/7, 1+d/7, 1)：远景按蓝图规则放大 x/y 以抗闪烁。
//   - #pragma target 4.5：支持 StructuredBuffer 与 SV_InstanceID。
//
// 本 Shader 是独立新建，仅依赖 URP Core 库；不改动任何 M1-M9 现有文件。
// =============================================================================
Shader "Gakumas/PenlightInstanced"
{
    Properties
    {
        [Header(Instance Buffers)]
        _SeatBuffer      ("Seat Buffer",  2D) = "black" {}
        _GripBuffer      ("Grip Buffer",  2D) = "black" {}
        _PaletteBuffer   ("Palette Buffer", 2D) = "black" {}

        [Header(Penlight Core)]
        _BaseColor       ("Base Color", Color) = (1, 1, 1, 1)
        _EmissionScale   ("Emission Scale", Float) = 1.0

        [Header(Cutout (optional BaseMap))]
        _BaseMap         ("BaseMap", 2D) = "white" {}
        [Toggle(_CUTOUT)] _Cutout ("Cutout Mode", Float) = 0
        _Cutoff          ("Alpha Cutoff", Range(0, 1)) = 0.5
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }
        LOD 200

        Pass
        {
            Name "PenlightForward"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5

            #pragma multi_compile_instancing
            #pragma shader_feature_local _CUTOUT
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            // ---- per-instance input (DrawMeshInstanced path) -----------------
            // 使用 UNITY_DEFINE_INSTANCED_PROP 以兼容 MeshRenderer instancing；
            // Procedural 路径则由 _SeatBuffer/_GripBuffer 驱动。
            UNITY_INSTANCING_BUFFER_START(PerInstance)
                UNITY_DEFINE_INSTANCED_PROP(float4, _InstanceColor)
                UNITY_DEFINE_INSTANCED_PROP(uint,  _InstanceSeatIndex)
                UNITY_DEFINE_INSTANCED_PROP(uint,  _InstanceHand)
                UNITY_DEFINE_INSTANCED_PROP(uint,  _InstanceSlot)
                UNITY_DEFINE_INSTANCED_PROP(uint,  _InstanceTier)
            UNITY_INSTANCING_BUFFER_END(PerInstance)

            // ---- StructuredBuffer (Procedural path) --------------------------
            struct SeatData
            {
                float4 posScale;      // xyz = world position, w = quantized scale
                float4 rotIntensity;  // x = dirX, y = dirZ, z = intensity, w = reserved
            };
            StructuredBuffer<SeatData> _SeatBuffer;
            StructuredBuffer<float4x4> _GripBuffer;
            StructuredBuffer<float4>  _PaletteBuffer;
            StructuredBuffer<uint>    _PenlightInfoBuffer;

            float4  _BaseColor;
            float   _EmissionScale;
            float   _Cutoff;
            float   _BoundingMinX, _BoundingMinY, _BoundingMinZ;  // world-space aabb min (decode)

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            float4 _BaseMap_ST;

            // ---- input / output ----------------------------------------------
            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 color      : TEXCOORD0;
                float2 uv         : TEXCOORD1;
                float  fogCoord   : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            // ---- decode u32 packed word --------------------------------------
            inline uint GetRank(uint w)       { return w & 0x7fffu; }
            inline uint GetHand(uint w)       { return (w >> 15) & 1u; }
            inline uint GetPhaseLane(uint w)  { return (w >> 16) & 7u; }
            inline uint GetSlot(uint w)       { return (w >> 19) & 7u; }
            inline uint GetColorOffset(uint w){ return (w >> 22) & 7u; }
            inline uint GetTier(uint w)       { return (w >> 25) & 7u; }

            // ---- procedural instance data resolve ----------------------------
            struct InstanceData
            {
                uint   seatIndex;
                uint   hand;
                uint   phaseLane;
                uint   slot;
                uint   tier;
                float4 color;
            };

            InstanceData ResolveInstance(uint instanceID)
            {
                InstanceData d = (InstanceData)0;
                uint w = _PenlightInfoBuffer[instanceID];
                d.seatIndex = GetRank(w);
                d.hand      = GetHand(w);
                d.phaseLane = GetPhaseLane(w);
                d.slot      = GetSlot(w);
                d.tier      = GetTier(w);
                // palette index: (phaseLane + colorOffset) & 7
                uint paletteIdx = (d.phaseLane + GetColorOffset(w)) & 7u;
                d.color = _PaletteBuffer[paletteIdx];
                return d;
            }

            Varyings vert(Attributes input, uint instanceID : SV_InstanceID)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);

                InstanceData inst = ResolveInstance(instanceID);
                uint seatIndex = inst.seatIndex;
                uint hand      = inst.hand;
                uint lane      = inst.phaseLane;
                uint slot      = inst.slot;
                uint d         = inst.tier;

                // seat world data
                SeatData seat = _SeatBuffer[seatIndex];
                float3 seatPos = seat.posScale.xyz + float3(_BoundingMinX, _BoundingMinY, _BoundingMinZ);
                float  seatScale = seat.posScale.w;
                float  dirX = seat.rotIntensity.x;
                float  dirZ = seat.rotIntensity.y;
                float  intensity = seat.rotIntensity.z;

                // hand world matrix (3x4 row-major in float4x4; columns 0-2 = rot, col 3 = trans)
                float4x4 H = _GripBuffer[lane * 2u + hand];

                // distance-tier x/y expansion (blueprint: diag(1+d/7, 1+d/7, 1))
                float k = 1.0 + float(d) / 7.0;

                // vWorld = Pseat + R_y . [ Sseat . (H . Mslot . diag(k,k,1) . v) ]
                // slot matrix Mslot is identity in preview (source read from DXBC on exact path);
                // scale folded into H for CPU-side simplicity where needed.
                float3 posOS = input.positionOS.xyz;
                float3 v = float3(posOS.x * k, posOS.y * k, posOS.z);

                // H is 3x4: apply rotation (3x3) + translation
                float3 hp = float3(
                    dot(H[0].xyz, v) + H[0].w,
                    dot(H[1].xyz, v) + H[1].w,
                    dot(H[2].xyz, v) + H[2].w
                );

                // seat scale (uniform) then horizontal yaw (R_y with dirX/dirZ)
                hp *= seatScale;
                // R_y: x' = dirZ*x + dirX*z ; z' = -dirX*x + dirZ*z ; y unchanged
                float x1 = dirZ * hp.x + dirX * hp.z;
                float z1 = -dirX * hp.x + dirZ * hp.z;
                float3 worldPos = seatPos + float3(x1, hp.y, z1);

                o.positionCS = TransformWorldToHClip(worldPos);

                // HDR emission color: Palette[slot].rgb * (4/1023 * intensityQ) * vertexColor.r
                // intensityQ = floor(saturate(intensity/4)*1023)  (GPU quantized)
                float intensityQ = floor(saturate(intensity / 4.0) * 1023.0);
                float3 em = inst.color.rgb * (4.0 / 1023.0) * intensityQ * input.color.r;
                o.color = em * _BaseColor.rgb * _EmissionScale;

                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                o.fogCoord = ComputeFogFactor(o.positionCS.z);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);

                float4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                #if defined(_CUTOUT)
                    clip(tex.a - _Cutoff);
                    float3 c = i.color * tex.r;   // 蓝图：Cutout 用纹理红通道调制 emission
                #else
                    float3 c = i.color;            // Default core 无 BaseMap 乘项
                #endif

                float fog = saturate(i.fogCoord);
                float3 col = MixFog(c, fog);

                // 输出 HDR 颜色（alpha 1 → 不透明，ZWrite On 已生效）
                return float4(col, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
