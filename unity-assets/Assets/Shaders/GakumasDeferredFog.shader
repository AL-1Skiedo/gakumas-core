Shader "Hidden/Gakumas/DeferredFog"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

        float4 _GakumasNativeFogParams, _GakumasNativeFogColor;
        float4 _GakumasNativeFogSphere, _GakumasNativeFogSphereColor;
        TEXTURE2D_X(_GakumasNativeFogActorMask);

        struct Varyings { float4 positionCS : SV_POSITION; };
        Varyings Fullscreen(uint id : SV_VertexID)
        {
            Varyings o;
            o.positionCS = GetFullScreenTriangleVertexPosition(id);
            return o;
        }

        // Integral of (1 - radiusSquared) along a ray, in units of sphere radii.
        float IntegratedSphere(float3 camera, float3 worldPosition)
        {
            float radius = _GakumasNativeFogSphere.w;
            float3 ray = worldPosition - camera;
            float distanceToPoint = length(ray);
            if (radius <= 0.0 || distanceToPoint <= 0.0) return 0.0;
            float3 offset = (camera - _GakumasNativeFogSphere.xyz) / radius;
            float b = dot(ray / distanceToPoint, offset);
            float c = dot(offset, offset) - 1.0;
            float discriminant = b*b - c;
            if (discriminant <= 0.0) return 0.0;
            float root = sqrt(discriminant);
            float entry = max(0.0, -b - root);
            float exitDistance = min(distanceToPoint / radius, -b + root);
            if (exitDistance <= entry) return 0.0;
            float integral = -c - b*(entry + exitDistance)
                - (entry*entry + entry*exitDistance + exitDistance*exitDistance)/3.0;
            return max(0.0, 0.75 * (exitDistance-entry) * integral);
        }

        float4 Fog(Varyings i) : SV_Target
        {
            uint2 pixel = uint2(i.positionCS.xy);
            if (LOAD_TEXTURE2D_X(_GakumasNativeFogActorMask, pixel).r > 0.0) return 0.0;
            float reversedDepth = LoadSceneDepth(pixel);
            #if !UNITY_REVERSED_Z
                reversedDepth = 1.0 - reversedDepth;
            #endif
            // Match the original AdditionalInfo.z FP16 write, then the fog PS unpack.
            float packed = f16tof32(f32tof16(sqrt(saturate(reversedDepth)) * 16376.0));
            float rootDepth = packed / 16376.0;
            reversedDepth = rootDepth * rootDepth;
            float deviceDepth = reversedDepth;
            #if !UNITY_REVERSED_Z
                deviceDepth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, 1.0-reversedDepth);
            #endif
            float2 uv = i.positionCS.xy / GetScaledScreenParams().xy;
            float3 worldPosition = ComputeWorldSpacePosition(uv, deviceDepth, UNITY_MATRIX_I_VP);
            float eyeDepth = -TransformWorldToView(worldPosition).z;
            float4 fog = 0.0;
            if (_GakumasNativeFogParams.x > 0.0)
            {
                float weight = max(0.0, 1.0-exp(-eyeDepth * _GakumasNativeFogParams.x))
                    * max(reversedDepth != 0.0 ? 1.0 : 0.0, _GakumasNativeFogParams.y);
                fog += float4(weight * _GakumasNativeFogColor.rgb, min(weight, _GakumasNativeFogColor.a));
            }
            if (_GakumasNativeFogParams.z > 0.0)
            {
                float weight = _GakumasNativeFogParams.z * IntegratedSphere(_WorldSpaceCameraPos, worldPosition);
                fog += float4(weight * _GakumasNativeFogSphereColor.rgb, min(weight, _GakumasNativeFogSphereColor.a));
            }
            fog.a = saturate(fog.a);
            return float4(fog.rgb * fog.a, fog.a);
        }

        struct CoverageVertex
        {
            float3 positionOS : POSITION;
            float4 tangentOS : TANGENT;
            float4 color : COLOR;
        };
        Varyings ActorCoverage(CoverageVertex i)
        {
            Varyings o;
            o.positionCS = TransformWorldToHClip(TransformObjectToWorld(i.positionOS));
            return o;
        }
        float4 _CameraPos, _OutlineDistFade;
        Varyings OutlineCoverage(CoverageVertex i)
        {
            // Reproduce the frozen actor outline position for the depth-equality test.
            float hi = floor(i.color.z * 15.9375 + 0.03125);
            float width = (i.color.z * 255.0 - 16.0 * hi) / 15.0;
            float dist = length(TransformObjectToWorld(i.positionOS) - _CameraPos.xyz);
            float scale = 0.01 * lerp(_OutlineDistFade.x, _OutlineDistFade.y,
                                       saturate(dist * _OutlineDistFade.z * _OutlineDistFade.w));
            Varyings o;
            o.positionCS = TransformWorldToHClip(TransformObjectToWorld(i.positionOS + i.tangentOS.xyz * (scale * width)));
            o.positionCS.z -= hi * 6.66666747e-5;
            return o;
        }
        float4 Covered(Varyings i) : SV_Target { return 1.0; }
        ENDHLSL

        Pass
        {
            Name "Deferred Fog"
            Cull Off ZWrite Off ZTest Always
            ColorMask RGB
            Blend One OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Fullscreen
            #pragma fragment Fog
            ENDHLSL
        }
        Pass
        {
            Name "Visible Actor"
            Cull Off ZWrite Off ZTest Equal
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ActorCoverage
            #pragma fragment Covered
            ENDHLSL
        }
        Pass
        {
            Name "Visible Actor Outline"
            Cull Front ZWrite Off ZTest Equal
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex OutlineCoverage
            #pragma fragment Covered
            ENDHLSL
        }
    }
}
