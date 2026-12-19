Shader "Hidden/GenericLive/Deferred"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "GenericBRDF.hlsl"

        TEXTURE2D(_GenericA);
        TEXTURE2D(_GenericMOS);
        TEXTURE2D(_GenericN);
        TEXTURE2D(_GenericL);
        TEXTURE2D(_GenericE);
        TEXTURE2D(_GenericAO);
        TEXTURE2D(_GenericProbeAtlas);
        TEXTURECUBE(_GenericSky);
        SAMPLER(sampler_GenericLinearClamp);
        SAMPLER(sampler_GenericPointClamp);
        SAMPLER(sampler_GenericTrilinearClamp);
        float4 _GenericIndirect;
        TEXTURE2D_SHADOW(_StageShadowmapTexture); SAMPLER_CMP(sampler_StageShadowmapTexture);
        float4x4 _WorldToStageShadow,_WorldToStageShadowFar;
        float4 _StageNearSphere,_StageFarSphere;
        float4 _StageShadowTexel;
        float _StageShadowStrength;
        float GroundShadow(float3 p)
        {
            float3 a=p-_StageNearSphere.xyz,b=p-_StageFarSphere.xyz;
            bool nearTile=dot(a,a)<_StageNearSphere.w;
            if(!nearTile && dot(b,b)>=_StageFarSphere.w)return 1;
            float3 q=nearTile?mul(_WorldToStageShadow,float4(p,1)).xyz:mul(_WorldToStageShadowFar,float4(p,1)).xyz;
            if(any(q<=0)||any(q>=1))return 1;
            float shadow=0;
            [unroll]for(int k=0;k<4;k++)
            {
                float2 h=float2((k&1)-0.5,(k>>1)-0.5)*_StageShadowTexel.xy;
                shadow+=0.25*SAMPLE_TEXTURE2D_SHADOW(_StageShadowmapTexture,sampler_StageShadowmapTexture,float3(q.xy+h,q.z));
            }
            float3 delta=p-_WorldSpaceCameraPos;
            // D16 main shadow fade, GPA cb1, quadratic distance from 16 to 20 m.
            float fade=saturate((dot(delta,delta)-16*16)/(20*20-16*16));
            return lerp(1,shadow,_StageShadowStrength*(1-fade));
        }
        float4 _GenericProbeUpper[64], _GenericProbeLower[64], _GenericProbeCenter[64], _GenericProbeST[448];
        int _GenericProbeCount, _GenericHasSky, _GenericHasAO;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };
        Varyings Fullscreen(uint id : SV_VertexID)
        {
            Varyings o;
            o.positionCS = GetFullScreenTriangleVertexPosition(id);
            o.uv = GetFullScreenTriangleTexCoord(id);
            return o;
        }
        #include "GenericSSR.hlsl"
        #include "GenericGTAO.hlsl"

        // PS446 323985d。视深四邻域均在 10% 以内时双线性取 G，否则按深度最近点取样。
        float DiffuseAO(float2 uv, uint2 pixel)
        {
            if (_GenericHasAO == 0) return 1;
            float4 depths = _GenericHiZ.GatherRed(sampler_GenericPointClamp, uv);
            float4 eye = rcp(_ZBufferParams.z * depths + _ZBufferParams.w);
            float z = LinearEyeDepth(LoadSceneDepth(pixel), _ZBufferParams);
            float4 diff = abs(z - eye);
            if (all(diff < 0.1 * z)) return _GenericAO.SampleLevel(sampler_GenericLinearClamp, uv, 0).g;
            float2 scale = rcp(GetScaledScreenParams().xy);
            float2 offset = float2(-1,1);
            float best = diff.x;
            if (diff.y < best) { best = diff.y; offset = float2(1,1); }
            if (diff.z < best) { best = diff.z; offset = float2(1,-1); }
            if (diff.w < best) offset = float2(-1,-1);
            return _GenericAO.SampleLevel(sampler_GenericPointClamp, uv + offset * scale, 0).g;
        }

        float4 IndirectDiffuse(Varyings i) : SV_Target
        {
            uint2 pixel = (uint2)i.positionCS.xy;
            float3 a = _GenericA.Load(int3(pixel,0)).rgb;
            float2 mo = _GenericMOS.Load(int3(pixel,0)).xy;
            float3 l = _GenericL.Load(int3(pixel,0)).rgb;
            float3 d = 0.96 * (1 - mo.x) * a;
            float ao = min(mo.y, DiffuseAO(i.uv, pixel));
            float3 p=ComputeWorldSpacePosition(i.uv,LoadSceneDepth(pixel),UNITY_MATRIX_I_VP);
            return float4(d * l * _GenericIndirect.rgb * (d + ao * (1 - d)), 1);
        }

        float2 Octahedral(float3 r)
        {
            float3 projected = r / max(0.000001, dot(abs(r), float3(1,1,1)));
            float2 signXY = float2(projected.x >= 0 ? 1 : -1, projected.y >= 0 ? 1 : -1);
            float2 oct = projected.xy + signXY * saturate(-projected.z);
            return saturate(oct * 0.5 + 0.5);
        }

        float3 ProbeSample(int tile, float2 oct)
        {
            float4 st = _GenericProbeST[tile];
            return _GenericProbeAtlas.SampleLevel(sampler_GenericLinearClamp, oct * st.xy + st.zw, 0).rgb;
        }

        // PS464。用相机当前场馆的盒子逐个测试，盒外权重为零，无需复用原 GPU 的簇索引。
        float3 EnvironmentLight(float3 p, float3 r, float lod)
        {
            float total = 0;
            float3 env = 0;
            [loop] for (int j = 0; j < _GenericProbeCount && total < 0.99; ++j)
            {
                float4 upper = _GenericProbeUpper[j];
                float3 lower = _GenericProbeLower[j].xyz;
                float3 margin = min(upper.xyz - p, p - lower);
                float edge = min(margin.x, min(margin.y, margin.z));
                if (edge < 0) continue;
                float weight = min(1 - total, upper.w > 0 ? saturate(edge / upper.w) : 1);
                float4 center = _GenericProbeCenter[j];
                float3 dir = r;
                if (center.w > 0)
                {
                    float3 plane = float3(r.x > 0 ? upper.x : lower.x, r.y > 0 ? upper.y : lower.y,
                                          r.z > 0 ? upper.z : lower.z);
                    float3 distanceToPlane = (plane - p) / r;
                    dir = p - center.xyz + r * min(distanceToPlane.x, min(distanceToPlane.y, distanceToPlane.z));
                }
                float2 oct = Octahedral(dir);
                int last = (int)abs(center.w) - 1;
                float level = min(lod, last);
                int lo = (int)floor(level);
                int hi = min(last, lo + 1);
                env += weight * lerp(ProbeSample(7 * j + lo, oct), ProbeSample(7 * j + hi, oct), frac(level));
                total += weight;
            }
            if (total < 0.99 && _GenericHasSky != 0)
            {
                float4 q = _GenericSky.SampleLevel(sampler_GenericTrilinearClamp, r, lod);
                // PS464 b0[3] 原生 BC6H，无 RGBM 包装。
                env += (1 - total) * GenericDecode(q, float4(1,1,0,0));
            }
            return env;
        }

        float4 IndirectSpecular(Varyings i) : SV_Target
        {
            int3 coord = int3(i.positionCS.xy, 0);
            float3 a = _GenericA.Load(coord).rgb;
            float3 mos = _GenericMOS.Load(coord).xyz;
            float3 n = normalize(_GenericN.Load(coord).xyz);
            float3 p = ComputeWorldSpacePosition(i.uv, LoadSceneDepth(coord.xy), UNITY_MATRIX_I_VP);
            float3 v = GetWorldSpaceNormalizeViewDir(p);
            float ao = _GenericHasAO==0 ? mos.y : min(mos.y, _GenericAO.SampleLevel(sampler_GenericLinearClamp, i.uv, 0).g);
            float rough = 1 - mos.z;
            float4 q = 0;
            if (rough <= 0.2)
            {
                float3 geom = _GenericGeometry.SampleLevel(sampler_GenericLinearClamp, i.uv, 0).xyz * 2 - 1;
                float2 offset = mul((float3x3)UNITY_MATRIX_V, n - geom).xz * float2(0.1,-0.1);
                float lod = 2 * GenericMip(saturate(5 * rough));
                q = _GenericReflection.SampleLevel(sampler_GenericTrilinearClamp, i.uv + offset, lod);
                float z = saturate(4 - 20 * rough);
                q.a *= z * z * (3 - 2 * z);
            }
            float3 reflected = q.a * q.rgb;
            if (q.a < 1)
            {
                float3 env = EnvironmentLight(p, reflect(-v,n), 6 * GenericMip(rough));
                reflected += (1 - q.a) * _GenericIndirect.rgb * _GenericIndirect.a * env;
            }
            return float4(ao * GenericSpecular(a, mos.x, mos.z, dot(n,v)) * reflected, 1);
        }
        ENDHLSL

        Pass
        {
            Name "ActorCoverage"
            ColorMask 0 ZTest Equal
            Stencil { Ref 64 WriteMask 64 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Actor
            #pragma fragment Covered
            float4 Actor(float3 p : POSITION) : SV_POSITION { return TransformObjectToHClip(p); }
            float4 Covered() : SV_Target { return 0; }
            ENDHLSL
        }
        Pass
        {
            Name "EmissionAndLocalReflection"
            ColorMask RGB
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment BaseColor
            float4 BaseColor(Varyings i) : SV_Target { return _GenericE.Load(int3(i.positionCS.xy,0)); }
            ENDHLSL
        }
        Pass
        {
            Name "PS446"
            ColorMask RGB Blend One One
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment IndirectDiffuse
            ENDHLSL
        }
        Pass
        {
            Name "DirectionalAndUnregisteredDirect"
            ColorMask RGB Blend One One
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment Direct
            #pragma multi_compile _ _FORWARD_PLUS
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            // 仅处理方向灯与未注册的旧配置光源。原始 PS44/45/49/209 走 GenericPunctual。
            int _GenericCookieCount;
            float4 _GenericCookiePositions[256];
            Texture2D<uint> _GenericLayers;
            float4 _GenericMainMask, _GenericLightMasks[256];
            bool Receives(uint layers, float4 words)
            {
                uint mask = (uint)words.x | ((uint)words.y << 16);
                return (layers & mask) != 0;
            }
            float4 Direct(Varyings i) : SV_Target
            {
                int3 pixel = int3(i.positionCS.xy,0);
                uint layers = _GenericLayers.Load(pixel);
                float3 mos = _GenericMOS.Load(pixel).rgb;
                float3 n = normalize(_GenericN.Load(pixel).xyz);
                float3 p = ComputeWorldSpacePosition(i.uv, LoadSceneDepth(pixel.xy), UNITY_MATRIX_I_VP);
                float3 v = GetWorldSpaceNormalizeViewDir(p);
                SurfaceData surface = (SurfaceData)0;
                surface.albedo = _GenericA.Load(pixel).rgb;
                surface.metallic = mos.r;
                surface.smoothness = mos.b;
                surface.alpha = 1;
                BRDFData brdf;
                InitializeBRDFData(surface, brdf);
                float3 direct = 0;
                if (Receives(layers, _GenericMainMask))
                {
                    Light sun = GetMainLight(TransformWorldToShadowCoord(p), p, half4(1,1,1,1));
                    direct = LightingPhysicallyBased(brdf, sun, n, v);
                }
                #if USE_FORWARD_PLUS
                    InputData inputData = (InputData)0;
                    inputData.positionWS = p;
                    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(i.positionCS);
                    for (uint d = 0; d < min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); ++d)
                    {
                        if (!Receives(layers, _GenericLightMasks[d])) continue;
                        Light light = GetAdditionalLight(d, p, half4(1,1,1,1));
                        direct += GroundShadow(p)*LightingPhysicallyBased(brdf, light, n, v);
                    }
                    LIGHT_LOOP_BEGIN(GetAdditionalLightsCount())
                        if (!Receives(layers, _GenericLightMasks[lightIndex])) continue;
                        Light light = GetAdditionalLight(lightIndex, p, half4(1,1,1,1));
                        float3 term = LightingPhysicallyBased(brdf, light, n, v);
                        #if defined(_LIGHT_COOKIES)
                        if (IsLightCookieEnabled(lightIndex))
                        {
                            #if USE_STRUCTURED_BUFFER_FOR_LIGHT_DATA
                                float3 lamp = _AdditionalLightsBuffer[lightIndex].position.xyz;
                                half3 axis = _AdditionalLightsBuffer[lightIndex].spotDirection.xyz;
                                half2 angles = _AdditionalLightsBuffer[lightIndex].attenuation.zw;
                            #else
                                float3 lamp = _AdditionalLightsPosition[lightIndex].xyz;
                                half3 axis = _AdditionalLightsSpotDir[lightIndex].xyz;
                                half2 angles = _AdditionalLightsAttenuation[lightIndex].zw;
                            #endif
                            [loop] for (int j = 0; j < _GenericCookieCount; ++j)
                            {
                                float4 receiver = _GenericCookiePositions[j];
                                if (!all(receiver.xyz == lamp)) continue;
                                term = brdf.diffuse * light.color * AngleAttenuation(axis, light.direction, angles) * receiver.w;
                                break;
                            }
                        }
                        #endif
                        direct += term;
                    LIGHT_LOOP_END
                #endif
                return float4(direct,1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "HalfDepth"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment HalfDepth
            ENDHLSL
        }
        Pass
        {
            Name "ReduceDepth"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment ReduceDepth
            ENDHLSL
        }
        Pass
        {
            Name "TraceReflection"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment TraceReflection
            ENDHLSL
        }
        Pass
        {
            Name "ResolveReflection"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment ResolveReflection
            ENDHLSL
        }
        Pass
        {
            Name "TaaReflection"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment TaaReflection
            ENDHLSL
        }
        Pass
        {
            Name "BlurReflection"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment BlurReflection
            ENDHLSL
        }
        Pass
        {
            Name "PS464"
            ColorMask RGB Blend One One
            Stencil { Ref 32 ReadMask 34 WriteMask 0 Comp Equal Pass Keep }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment IndirectSpecular
            ENDHLSL
        }
        Pass
        {
            Name "GTAO"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment GTAO
            ENDHLSL
        }
        Pass
        {
            Name "AOHorizontal"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment AOHorizontal
            ENDHLSL
        }
        Pass
        {
            Name "AOVertical"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment AOVertical
            ENDHLSL
        }
        Pass
        {
            Name "AOTemporal"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment AOTemporal
            ENDHLSL
        }
        Pass
        {
            Name "AOApply"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment AOApply
            ENDHLSL
        }
        Pass
        {
            Name "OpaqueSceneDepth"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment SceneDepthCopy
            Texture2D<float> _GenericStageDSV;
            float SceneDepthCopy(Varyings i) : SV_Target
            {
                return _GenericStageDSV.Load(int3(i.positionCS.xy,0));
            }
            ENDHLSL
        }
        Pass
        {
            Name "StageDepthComposite"
            ZWrite On ZTest LEqual
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment CompositeStage
            Texture2D<float4> _StageLit;
            float4 CompositeStage(Varyings i,out float depth:SV_Depth):SV_Target
            {
                depth=LoadSceneDepth(uint2(i.positionCS.xy));
                if(depth<=0)discard;
                return _StageLit.Load(int3(i.positionCS.xy,0));
            }
            ENDHLSL
        }
        Pass
        {
            Name "PlanarDepth"
            ZWrite On ZTest Always ColorMask 0
            Stencil { Ref 2 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment InitPlane
            float InitPlane(Varyings i):SV_Depth { return _GenericHiZ.Load(int3(i.positionCS.xy,0)); }
            ENDHLSL
        }
        Pass
        {
            Name "PlanarVolume"
            Cull Off ZClip Off ZTest LEqual ZWrite Off ColorMask 0
            Stencil { Ref 0 WriteMask 16 Comp Always ZFail Invert }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex VolumePosition
            #pragma fragment VolumeCoverage
            float4 VolumePosition(float3 p:POSITION):SV_POSITION {return TransformObjectToHClip(p);}
            float4 VolumeCoverage():SV_Target {return 0;}
            ENDHLSL
        }
        Pass
        {
            Name "PlanarMask"
            Cull Front ZTest GEqual ZWrite Off ColorMask 0
            Stencil { Ref 4 ReadMask 16 WriteMask 28 Comp Less Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex VolumePosition
            #pragma fragment MaskSurface
            float3 _GenericPlaneNormal;
            float4 VolumePosition(float3 p:POSITION):SV_POSITION {return TransformObjectToHClip(p);}
            float4 MaskSurface(float4 p:SV_POSITION):SV_Target
            {
                float3 v=_GenericGeometry.SampleLevel(sampler_GenericPointClamp,p.xy*_GenericHalf.zw,0).xyz;
                float3 n=floor(normalize(2*v-1)*255)/255;
                clip(dot(n,_GenericPlaneNormal)-0.1);
                return 0;
            }
            ENDHLSL
        }
        Pass
        {
            Name "ClearPlanarVolume"
            ZTest NotEqual ZWrite Off ColorMask 0
            Stencil { Ref 0 ReadMask 16 WriteMask 16 Comp NotEqual Pass Zero }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment ClearSurface
            float4 ClearSurface():SV_Target {return 0;}
            ENDHLSL
        }
        Pass
        {
            Name "TraceUncovered"
            ZTest Always ZWrite Off ColorMask RGB
            Stencil { Ref 2 ReadMask 2 WriteMask 64 Comp Equal Pass Invert }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment TraceReflection
            ENDHLSL
        }
    }
}
