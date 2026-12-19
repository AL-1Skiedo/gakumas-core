Shader "Hidden/FinalPropsEnvLightmap"
{
    Properties
    {
        _SourceAG ("DXT5nm packed PNG", Float) = 1
        _LocalProbe ("Unmapped rail ambient", Float) = 0
        _IndirectScale ("Local indirect gain", Float) = 1
        _OriginalVenueMap ("Venue BC6H", 2D) = "black" {}
        _OriginalVenueST ("Venue ST", Vector) = (1,1,0,0)
        _BaseMap           ("Base Map",        2D) = "white" {}
        _BumpMap           ("Normal Map",      2D) = "bump" {}
        _DefMap            ("Def Map",         2D) = "white" {}   // R=金属 G=发光遮罩 B=AO A=光滑
        _BaseColor         ("Base Color",      Color) = (1, 1, 1, 1)
        _Color             ("Color",           Color) = (1, 1, 1, 1)
        _DefScale          ("Def Scale",       Color) = (1, 1, 1, 1)
        _DefValue          ("Def Value",       Color) = (1, 1, 1, 1)
        _EmissionColor     ("Emission Color",  Color) = (0, 0, 0, 1)
        _SpecColor         ("Spec Color",      Color) = (0.2, 0.2, 0.2, 1)
        _BumpScale         ("Bump Scale",      Float) = 1.0
        _Smoothness        ("Smoothness",      Float) = 1.0
        _Metallic          ("Metallic",        Float) = 1.0
        _OcclusionStrength ("Occlusion",       Float) = 1.0
        _EmissionAlbedoScale ("Emission Albedo Scale", Float) = 0.0
        _Cutoff            ("Alpha Cutoff",    Float) = 0.5
        _AlphaClip         ("Alpha Clip",      Float) = 0.0
        _Cull              ("Cull Mode",       Float) = 2.0   // 2=Back, 0=Off
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        Cull [_Cull]
        ZWrite On

        Pass
        {
            Name "EnvironmentDefault"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _FORWARD_PLUS
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile_fragment _ GAKUMAS_C9_COOKIES
            // URP owns _LIGHT_COOKIES. Keep the legacy path until the Stage 4b
            // consumer opts this shader into sampling the runtime cookie atlas.
            #if !defined(GAKUMAS_C9_COOKIES)
                #undef _LIGHT_COOKIES
            #endif
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma shader_feature _ALPHATEST_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv0        : TEXCOORD0;
                float2 uv1 : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv0        : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float3 normalWS   : TEXCOORD2;
                float4 tangentWS  : TEXCOORD3;
                float2 uvLM : TEXCOORD4;
            };

            TEXTURE2D(_OriginalVenueMap); SAMPLER(sampler_OriginalVenueMap);
            TEXTURE2D(_BaseMap);        SAMPLER(sampler_BaseMap);
            TEXTURE2D(_BumpMap);        SAMPLER(sampler_BumpMap);
            TEXTURE2D(_DefMap);         SAMPLER(sampler_DefMap);

            CBUFFER_START(UnityPerMaterial)
                float _SourceAG;
                float _LocalProbe;
                float _IndirectScale;
                float4 _OriginalVenueST;
                float4 _BaseMap_ST;
                float4 _BumpMap_ST;
                float4 _DefMap_ST;
                float4 _BaseColor;
                float4 _Color;
                float4 _DefScale;
                float4 _DefValue;
                float4 _EmissionColor;
                float4 _SpecColor;
                float  _BumpScale;
                float  _Smoothness;
                float  _Metallic;
                float  _OcclusionStrength;
                float  _EmissionAlbedoScale;
                float  _Cutoff;
                float  _AlphaClip;
            CBUFFER_END

            // 按帧从 Volume 求值传入（VLLightmapVolume color*intensity，约 0.05~0.25）
            float4 _VLLightmapColor;
            #if defined(GAKUMAS_C9_COOKIES) && defined(_LIGHT_COOKIES) && USE_FORWARD_PLUS
                float4 _C9EmissionPositions[26];
                int _C9EmissionCount;
            #endif

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv0 = TRANSFORM_TEX(input.uv0, _BaseMap);
                o.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                o.uvLM=input.uv1*_OriginalVenueST.xy+_OriginalVenueST.zw;
                VertexNormalInputs nrm = GetVertexNormalInputs(input.normalOS, input.tangentOS);
                o.normalWS = nrm.normalWS;
                o.tangentWS = float4(nrm.tangentWS, input.tangentOS.w);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                float4 base = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv0) * _BaseColor * _Color;
                if (_AlphaClip > .5) clip(base.a - _Cutoff);

                // DefMap（原作 DXBC 语义）：
                //   R=金属度, G=自发光遮罩, B=AO, A=光滑度
                float4 def = SAMPLE_TEXTURE2D(_DefMap, sampler_DefMap, i.uv0) * _DefScale;
                float metallic   = saturate(def.r * _DefValue.r) * _Metallic;
                float emiMask    = max(0.0, def.g * _DefValue.g - 0.02);
                float occlusion  = saturate(def.b * _DefValue.b) * _OcclusionStrength;
                float smoothness = saturate(def.a * _DefValue.a) * _Smoothness;

                // 法线：AG 压缩解码（原 DXT5nm 风格：(bump.r * bump.a) 复现 G，x = r*2-1）
                float4 bump = SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, i.uv0);
                if (_SourceAG > .5)
                {
                    // Reverse the sRGB sampling of packed normal bytes by M8.
                    #ifndef UNITY_COLORSPACE_GAMMA
                    bump.rgb=LinearToSRGB(bump.rgb);
                    #endif
                    bump.r*=bump.a;
                }
                float2 xy = float2(bump.r * _BumpScale, bump.g * _BumpScale) * 2.0 - 1.0;
                float z = sqrt(saturate(1.0 - dot(xy, xy)));
                float3 nTS = float3(xy, z);
                float sgn = i.tangentWS.w;
                float3 bitangent = sgn * cross(i.normalWS, i.tangentWS.xyz);
                float3 N = normalize(nTS.x * i.tangentWS.xyz + nTS.y * bitangent + nTS.z * i.normalWS);

                // 发射：emiMask 门控，避免整具灯壳 HDR 发光
                float3 emission = emiMask * _EmissionColor.rgb
                    * (1.0 + _EmissionAlbedoScale * (base.rgb - 1.0));

                // Unoccluded SSAOOnly lightmap term verified in source-lightmap-global-consumption-001.
                // Keep C7 material AO on indirect diffuse. Do not multiply point or cookie lighting.
                float3 diffuse = base.rgb * (0.96 * (1.0 - metallic));
                float3 baked = SAMPLE_TEXTURE2D(_OriginalVenueMap,sampler_OriginalVenueMap,i.uvLM).rgb;
                InputData inputData = (InputData)0;
                inputData.positionWS = i.positionWS;
                inputData.normalWS = N;
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(i.positionWS);
                inputData.shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(i.positionCS);
                inputData.bakedGI = lerp(diffuse * baked, 1.0.xxx, _LocalProbe) * _VLLightmapColor.rgb * _IndirectScale;

                SurfaceData surface = (SurfaceData)0;
                surface.albedo = base.rgb;
                surface.metallic = metallic;
                surface.smoothness = smoothness;
                surface.occlusion = occlusion;
                surface.alpha = base.a;
                surface.emission = emission;
                surface.normalTS = nTS;

                half4 color = UniversalFragmentPBR(inputData, surface);
                #if defined(GAKUMAS_C9_COOKIES) && defined(_LIGHT_COOKIES) && USE_FORWARD_PLUS
                // Emission cookies (PS209) replace the ordinary spot BRDF.
                // Match only active customLightingType=1 sources. The URP atlas
                // and cluster indices are both transient, so use world positions.
                BRDFData goboBRDF;
                InitializeBRDFData(surface, goboBRDF);
                LIGHT_LOOP_BEGIN(GetAdditionalLightsCount())
                    if (!IsLightCookieEnabled(lightIndex)) continue;
                    #if USE_STRUCTURED_BUFFER_FOR_LIGHT_DATA
                        float3 lampPosition = _AdditionalLightsBuffer[lightIndex].position.xyz;
                        half3 lampAxis = _AdditionalLightsBuffer[lightIndex].spotDirection.xyz;
                        half2 lampAngles = _AdditionalLightsBuffer[lightIndex].attenuation.zw;
                    #else
                        float3 lampPosition = _AdditionalLightsPosition[lightIndex].xyz;
                        half3 lampAxis = _AdditionalLightsSpotDir[lightIndex].xyz;
                        half2 lampAngles = _AdditionalLightsAttenuation[lightIndex].zw;
                    #endif
                    bool emissionGobo = false;
                    float stageWeight = 0;
                    [loop] for (int k = 0; k < _C9EmissionCount; ++k)
                    {
                        float3 delta = _C9EmissionPositions[k].xyz - lampPosition;
                        if (dot(delta,delta) < 1e-8) { emissionGobo = true; stageWeight = _C9EmissionPositions[k].w; break; }
                    }
                    if (!emissionGobo) continue;
                    Light gobo = GetAdditionalLight(lightIndex, inputData.positionWS, half4(1,1,1,1));
                    half angular = AngleAttenuation(lampAxis, gobo.direction, lampAngles);
                    color.rgb -= LightingPhysicallyBased(goboBRDF, gobo, N, inputData.viewDirectionWS);
                    color.rgb += goboBRDF.diffuse * gobo.color * angular * stageWeight;
                LIGHT_LOOP_END
                #endif
                return color;
            }
            ENDHLSL
        }

        // 阴影投射（保深度/阴影一致）
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            Cull [_Cull]
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0
            #pragma shader_feature _ALPHATEST_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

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

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            float4 _BaseMap_ST; float4 _BaseColor; float4 _Color; float _Cutoff; float _AlphaClip;

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv0 = TRANSFORM_TEX(input.uv0, _BaseMap);
                return o;
            }

            float4 frag(Varyings i) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    float a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv0).a * _BaseColor.a * _Color.a;
                    clip(a - _Cutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }
    }

    Fallback "Universal Render Pipeline/Lit"
}
