Shader "Hidden/GenericLive/Transparent"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZTest Always
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        Texture2D<float> _GenericTransparentDepth;
        Texture2D<float4> _GenericTransparent;
        SamplerState sampler_GenericPointClamp, sampler_GenericLinearClamp;
        struct Interpolators { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        Interpolators Vert(uint index : SV_VertexID)
        {
            Interpolators o;
            o.pos=GetFullScreenTriangleVertexPosition(index);
            o.uv=GetFullScreenTriangleTexCoord(index);
            return o;
        }
        // 64e42659 / 95c5f129 先写 AdditionalInfo.z 的 FP16，67167d6a / 832367b2 再解码。
        // 原始除数的 DXBC 立即数为 0x38801002，来自 1 / (65504 / 4)。
        float TransparentDepth(float2 uv)
        {
            float raw=SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture,sampler_GenericPointClamp,uv,0).r;
            float encoded=f16tof32(f32tof16(sqrt(saturate(raw))*16376.0));
            float root=encoded*(1.0/16376.0);
            return root*root;
        }
        ENDHLSL
        Pass
        {
            Name "CopyDepth"
            ZWrite On ColorMask R
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment CopyDepth
            // 半分辨率中心点采样与 1926d207 的深度复制合并，保留独立 SRV 供 PS73 和回填读取。
            float CopyDepth(Interpolators i,out float depth:SV_Depth) : SV_Target0
            {
                depth=TransparentDepth(i.uv);
                return depth;
            }
            ENDHLSL
        }
        Pass
        {
            Name "ApplyDownscaleTransparent"
            ZWrite Off Blend Off
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Apply
            // 832367b27。没有写入折射偏移的粒子和光束时，原式化为 dst * saturate(alpha) + src。
            Texture2D<float4> _GenericOpaqueHDR;
            Texture2D<float2> _GenericDistortion;
            int _GenericHasDistortion;
            float4 Layer(Interpolators i,out float2 offset)
            {
                offset=0;
                float z=LinearEyeDepth(TransparentDepth(i.uv),_ZBufferParams);
                float4 nearby=_GenericTransparentDepth.GatherRed(sampler_GenericLinearClamp,i.uv);
                float4 delta=abs(rcp(nearby*_ZBufferParams.z+_ZBufferParams.w)-z);
                if (all(delta<0.1*z))
                {
                    if(_GenericHasDistortion)offset=_GenericDistortion.SampleLevel(sampler_GenericLinearClamp,i.uv,0);
                    return _GenericTransparent.SampleLevel(sampler_GenericLinearClamp,i.uv,0);
                }
                float2 dir=float2(-1,1);
                float best=delta.x;
                if (delta.y<best) { best=delta.y;dir=float2(1,1); }
                if (delta.z<best) { best=delta.z;dir=float2(1,-1); }
                if (delta.w<best) dir=float2(-1,-1);
                float2 q=i.uv+dir/GetScaledScreenParams().xy;
                if(_GenericHasDistortion)offset=_GenericDistortion.SampleLevel(sampler_GenericPointClamp,q,0);
                return _GenericTransparent.SampleLevel(sampler_GenericPointClamp,q,0);
            }
            float4 Apply(Interpolators i):SV_Target
            {
                float2 offset;
                float4 layer=Layer(i,offset);
                float4 background=_GenericOpaqueHDR.Load(int3(i.pos.xy,0));
                if(_GenericHasDistortion && any(offset!=0))
                {
                    // Hidden/VL/Downscale Buffer, Apply Downscale Transparent PS39.
                    float2 q=i.uv+offset;
                    float2 w=saturate(50.0-50.0*abs(2.0*q-1.0));
                    w=w*w*(3.0-2.0*w);
                    background.rgb=lerp(background.rgb,_GenericOpaqueHDR.SampleLevel(sampler_GenericLinearClamp,q,0).rgb,w.x*w.y);
                }
                float transmission=saturate(layer.a);
                return float4(mad(background.rgb,transmission,layer.rgb),max(1-transmission,background.a));
            }
            ENDHLSL
        }
    }
}
