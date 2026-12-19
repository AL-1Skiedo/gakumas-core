// =============================================================================
// Gakumas/VolumetricBeam — 体积光束（URP HLSL, additive cone）
// -----------------------------------------------------------------------------
// Mod3-R1: 193 台真实灯具的 133 根 Volumetric Light Beam 锥体光柱。
//   * 锥体局部空间：apex 在原点、base 沿 -Y 展开（与 M7 BuildConeMesh 一致）。
//   * Fresnel 边缘软化 + 轴向 apex→base 衰减 + HDR tint。
//   * ZWrite Off + Transparent 队列：绝不污染 R9 轴向景深深度缓冲。
//   * 纯 URP HLSL，零 URP/Lit 关键字，零洋红风险。
// =============================================================================
Shader "Gakumas/VolumetricBeam"
{
    Properties
    {
        _Color       ("Tint (HDR)", Color) = (0.3, 0.6, 1.0, 1.0)
        _Intensity   ("Intensity",   Float) = 0.4
        _FresnelPow  ("Fresnel Pow", Float) = 1.6
        _ApexFade    ("Apex Fade",   Float) = 1.2
        _BaseFade    ("Base Fade",   Float) = 1.0
        _BeamHeight  ("Beam Height", Float) = 6.0
        [HideInInspector] _C9Native         ("Stage 4b optics", Float) = 0
        [HideInInspector] _C9SrcBlend       ("Source blend", Float) = 5
        _C9Atlas ("Emitter atlas", 2D) = "black" {}
        _C9FlareScale ("Emitter scale", Float) = 0
        _C9StartRadius    ("Start radius (m)", Float) = 0.1
        _C9FallStart      ("Attenuation start (m)", Float) = 0
        _C9DepthBlend     ("Depth blend (m)", Float) = 2
        _C9NoiseIntensity ("Noise intensity", Float) = 0.2
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        // Legacy SrcAlpha One (5). C9 adds the already weighted RGB with One One (1).
        Blend [_C9SrcBlend] One
        ZWrite Off
        Cull Off

        Pass
        {
            Name "VolumetricBeam"

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 corner : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS   : TEXCOORD0;
                float3 posWS      : TEXCOORD1;
                float  axial      : TEXCOORD2;   // 0=apex, 1=base (local -Y depth)
                float4 axisRange  : TEXCOORD3;   // C9 world axis, length (m)
                float  endRadius  : TEXCOORD4;
                float3 emitter : TEXCOORD5;
            };

            TEXTURE2D(_C9Atlas);
            SAMPLER(sampler_C9Atlas);
            float _C9FlareScale;
            float4 _Color;
            float  _Intensity;
            float  _FresnelPow;
            float  _ApexFade;
            float  _BaseFade;
            float  _BeamHeight;
            float  _C9Native, _C9StartRadius, _C9FallStart, _C9DepthBlend, _C9NoiseIntensity;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.axial = saturate(clamp(-input.positionOS.y, 0.0, _BeamHeight) / max(_BeamHeight, 0.001));
                o.axisRange = 0;
                o.endRadius = 0;
                o.emitter = 0;
                if (_C9Native > 0.5)
                {
                    // Equal-radius rings in object space. Apply the emitter aperture in
                    // metres after non-uniform object scale, as in VLB variant 26.
                    float3 offset = TransformObjectToWorldDir(float3(input.positionOS.x, 0, input.positionOS.z), false);
                    float3 axis = TransformObjectToWorldDir(float3(0, -_BeamHeight, 0), false);
                    o.endRadius = length(offset);
                    o.axisRange.w = max(length(axis), 1e-5);
                    o.axisRange.xyz = axis / o.axisRange.w;
                    // Interpolate the radius vector itself. Unit normals would skew
                    // the profile along triangle diagonals on wide, tapered beams.
                    if (abs(input.corner.x) > 0.5)
                    {
                        o.posWS = TransformObjectToWorld(float3(0,0,0));
                        o.normalWS = o.axisRange.xyz;
                        o.positionCS = TransformWorldToHClip(o.posWS);
                        float dist = length(_WorldSpaceCameraPos - o.posWS);
                        float extent = 100.0 * _C9FlareScale * saturate(1.0 - dist/150.0);
                        o.positionCS.xy += input.corner * float2(_ScreenParams.y / _ScreenParams.x,1)
                                         * o.positionCS.w * extent * (6.0 / 544.0);
                        o.emitter = float3(input.corner,1.0);
                        return o;
                    }
                    o.normalWS = offset * (lerp(_C9StartRadius, o.endRadius, o.axial) / max(o.endRadius, 1e-5));
                    o.posWS = TransformObjectToWorld(float3(0,0,0)) + axis * o.axial + o.normalWS;
                    o.positionCS = TransformWorldToHClip(o.posWS);
                    return o;
                }
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.posWS = TransformObjectToWorld(input.positionOS.xyz);
                return o;
            }

            // VLB_SD_URP_GPUInstancing, VS32 / PS73, instanced + depth blend.
            // Evaluate the longitudinal curve per pixel to avoid linear interpolation
            // over a two-ring frustum. The shared legacy cone has a single apex normal.
            float4 Stage4bBeam(Varyings i, float3 viewDir)
            {
                float3 axis = i.axisRange.xyz;
                float range = i.axisRange.w;
                float z = i.axial * range;
                float slope = (i.endRadius - _C9StartRadius) / range;
                float3 radial = SafeNormalize(i.normalWS);
                float3 normal = normalize(radial - axis * slope);
                float3 ray = normalize(axis + radial * slope);
                float3 transverse = SafeNormalize(viewDir - ray * dot(viewDir, ray));
                float along = dot(viewDir, axis);
                float grazing = lerp(dot(normal, transverse), dot(normal, viewDir), abs(along));
                float edge = smoothstep(0.0, 1.0, abs(grazing));
                float exponent = lerp(_FresnelPow, min(0.75, _FresnelPow), abs(along));
                float profile = pow(edge, max(0.001, exponent));

                // The two sides share the light. The original uses two sets of faces
                // with a vertex flag. Here the analytic outer normal selects the side.
                float front = smoothstep(-1.0, 1.0, along);
                float weight = dot(normal, viewDir) >= 0 ? 1.0 - front : front;
                float t = saturate((z - _C9FallStart) / max(range - _C9FallStart, 1e-4));
                float axial = smoothstep(0.0, 0.2, 1.0 - t) / (1.0 + 25.0 * t * t);

                float eye = -TransformWorldToView(i.posWS).z;
                float raw = LoadSceneDepth(uint2(i.positionCS.xy));
                float sceneEye = LinearEyeDepth(raw, _ZBufferParams);
                float blend = min(z, _C9DepthBlend);
                float soft = lerp(1.0, saturate((sceneEye - eye) / max(blend, 1e-5)),
                                  saturate(100.0 * z / max(_C9DepthBlend, 1e-5)));
                if (_C9DepthBlend <= 0) soft = 1.0;
                float cameraFade = smoothstep(0.0, 0.5, eye - _ProjectionParams.y);
                // The original scrolls two noise alpha samples. Without the original
                // atlas, use their neutral 0.5 * 0.5 average for deterministic seeks.
                float modulation = lerp(1.0, 0.25, saturate(_C9NoiseIntensity));
                float gain = profile * weight * axial * soft * cameraFade * modulation;
                return float4(_Color.rgb * (_Intensity * gain), 0.0);
            }

            // Source ProFlare group 4. Sample original atlas 11676 / texture 1246.
            // Approximate the angular gain and scale, without temporal occlusion history.
            float3 FlareElement(float2 p, float2 center, float2 size)
            {
                float2 uv = center + clamp(p, -0.499, 0.499) * size;
                float3 value = SAMPLE_TEXTURE2D_LOD(_C9Atlas, sampler_C9Atlas, uv, 0).rgb;
                return max(abs(p.x),abs(p.y)) < 0.5 ? value : 0;
            }

            float4 frag(Varyings i) : SV_Target
            {
                // R5 阻塞2：零长度视向量保护（相机与片段重合时安全归一化）
                float3 toCam = _WorldSpaceCameraPos - i.posWS;
                float toCamLenSq = dot(toCam, toCam);
                float3 viewDir = (toCamLenSq > 1e-8) ? (toCam * rsqrt(toCamLenSq)) : float3(0.0, 0.0, 1.0);
                if (_C9Native > 0.5 && i.emitter.z > 0.5)
                {
                    float2 p = i.emitter.xy;
                    float facing = smoothstep(0.8,1.0,dot(viewDir,i.normalWS));
                    float3 streak = FlareElement(p*float2(.55,1.65),float2(1882,866)/2048.0,float2(180,60)/2048.0);
                    float3 glow = FlareElement(p*1.45,float2(.8125,.375),float2(.125,.125));
                    float3 glint = FlareElement(p*.92,float2(.125,.375),float2(.25,.25));
                    float3 rgb = streak*1.29 + glow*.455 + glint*.36;
                    return float4(_Color.rgb * facing * rgb,0);
                }
                if (_C9Native > 0.5)
                    return Stage4bBeam(i, viewDir);
                float ndv = saturate(dot(i.normalWS, viewDir));

                // 边缘 Fresnel 软化：掠射角最亮、正对最弱，但给一个 0.25 的底，
                // 保证光束正面也不至于完全消失（体积感 + 可见性）。
                float fresnel = lerp(0.25, 1.0, pow(1.0 - ndv, _FresnelPow));

                // 轴向：apex 集中、base 渐隐
                float axial = lerp(1.0, _BaseFade, i.axial);
                float apex = lerp(_ApexFade, 1.0, i.axial);

                float a = saturate(fresnel * axial * apex * _Intensity * _Color.a);
                return float4(_Color.rgb * a, a);
            }
            ENDHLSL
        }
    }
}
