Shader "Hidden/CatalogVenue/Beam"
{
    Properties { _BeamNoise("VLB Alpha8",2D)="white"{} }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" }
        Pass
        {
            Name "PS73"
            Blend One One
            Cull Front ZWrite Off ZTest LEqual
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            TEXTURE2D(_BeamNoise);
            Texture2D<float> _GenericTransparentDepth;
            SAMPLER(sampler_BeamNoise);
            float4 _BeamRGB, _BeamCone, _BeamProfile, _BeamGlare, _BeamNoiseTime;
            struct Varyings
            {
                float4 cs:SV_POSITION;
                float3 pos:TEXCOORD0;
                float4 camSide:TEXCOORD1;
                float4 weight:TEXCOORD2;
                float2 eyeBlend:TEXCOORD3;
            };
            float3 ViewRay(float3 ray)
            {
                return unity_OrthoParams.w!=0 ? normalize(TransformWorldToObjectDir(GetViewForwardDir(),false)) : SafeNormalize(ray);
            }
            Varyings Vert(float3 p:POSITION,float4 uv:TEXCOORD0)
            {
                // VS c01de53f。网格纵轴开平方采样，PS 接收以米计的局部位置。
                Varyings o;
                float z=p.z*p.z;
                o.pos=float3(p.xy*lerp(_BeamCone.x,_BeamCone.y,z),_BeamCone.z*z);
                float3 world=TransformObjectToWorld(o.pos);
                o.cs=TransformWorldToHClip(world);
                float3 cam=TransformWorldToObject(_WorldSpaceCameraPos);
                float3 ray=ViewRay(o.pos-cam);
                o.camSide=float4(cam,uv.y);
                float axial=saturate((o.pos.z-_BeamCone.w)/max(_BeamCone.z-_BeamCone.w,1e-5));
                float face=smoothstep(0,1,.5-.5*ray.z);
                float fade=lerp(face,1-face,uv.y)*smoothstep(0,1,5*(1-axial))/(1+25*axial*axial);
                o.weight=float4(uv.z+_BeamNoiseTime.x,uv.w,
                        lerp(_BeamNoiseTime.z,_BeamNoiseTime.w,uv.y),fade);
                // VLBDrawCallSystem.DrawCallJob.GetInsideBeamFactorFromObjectSpacePos +0101..+0143。
                float3 fromTip=cam+float3(0,0,_BeamProfile.x);
                float inside=cam.z<0 ? 0 : saturate((abs(_BeamProfile.z)-length(SafeNormalize(fromTip).xy))/.1);
                float bias=max(.001,o.pos.z)/(.001+_BeamGlare.x*_BeamCone.z);
                o.eyeBlend=float2(-TransformWorldToView(world).z,inside*(1-uv.y)*(1-smoothstep(0,1,bias)));
                return o;
            }
            float4 Frag(Varyings i):SV_Target
            {
                // PS 6b921cf2。两组反绕序面各有带符号法线和独立的视向权重。
                float3 ray=ViewRay(i.pos-i.camSide.xyz);
                float3 axis=SafeNormalize(i.pos+float3(0,0,_BeamProfile.x));
                float3 tangent=SafeNormalize(axis*dot(axis,ray)-ray);
                float side=i.camSide.w;
                float3 normal=(2*side-1)*float3(SafeNormalize(float3(i.pos.xy,0)).xy*_BeamProfile.y,-_BeamProfile.z);
                float edge=smoothstep(0,1,lerp(dot(normal,tangent),dot(normal,-ray),abs(ray.z)));
                float glare=lerp(_BeamGlare.x,_BeamGlare.y,side);
                float exponent=lerp(_BeamProfile.w,min(_BeamProfile.w,1.5*(1-glare)),abs(ray.z));
                float profile=edge>0 ? pow(edge,exponent) : 0;
                profile=lerp(profile,1.001,i.eyeBlend.y*(1-side));
                float raw=SampleSceneDepth(GetNormalizedScreenSpaceUV(i.cs));
                float nearZ=_ProjectionParams.y;
                float scene=unity_OrthoParams.w!=0 ? LinearDepthToEyeDepth(raw) : LinearEyeDepth(raw,_ZBufferParams);
                float diff=max(0,scene-nearZ)-max(0,i.eyeBlend.x-nearZ);
                float depthFade=1;
                if (_BeamGlare.z>0)
                {
                    float k=saturate(abs(i.pos.z)/_BeamGlare.z);
                    depthFade=lerp(1,saturate(diff/max(k*_BeamGlare.z,1e-6)),saturate(100*k));
                }
                float dust=1;
                if (_BeamGlare.w>0)
                {
                    float a=SAMPLE_TEXTURE2D(_BeamNoise,sampler_BeamNoise,i.weight.xy+float2(.2*_BeamNoiseTime.y,0)).a;
                    float b=SAMPLE_TEXTURE2D(_BeamNoise,sampler_BeamNoise,i.weight.xy-float2(.3*_BeamNoiseTime.y,0)).a;
                    dust=lerp(1,a*b,_BeamGlare.w);
                }
                float cameraFade=unity_OrthoParams.w!=0 ? 1 : smoothstep(0,max(1e-6,_BeamRGB.w),abs(i.eyeBlend.x)-nearZ);
                return float4(_BeamRGB.rgb*(i.weight.z*i.weight.w*profile*dust*depthFade*cameraFade),0);
            }
            ENDHLSL
        }
    }
}
