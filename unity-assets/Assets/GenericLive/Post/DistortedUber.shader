Shader "Hidden/GenericLive/DistortedUber"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always Blend Off
        Pass
        {
            Name "DistortedUber"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex UberVertex
            #pragma fragment UberPixel
            #pragma multi_compile_local _ GAKUMAS_SOURCE_UV
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            // Independent translation of Hidden/Universal Render Pipeline/UberPost
            // program 1107, SHA256 e3444f4eee6186c75e08faad466184df2029a6f44f99d6d654cf6c0d5b1cf30c.
            cbuffer NativeUber
            {
                float4 _GenericUberCB[148];
            };
            Texture2D<float4> _SourceTex;
            Texture3D<float4> _NativeLut;
            Texture2D<float4> _BloomInput;
            SamplerState sampler_DistortedUberLinearClamp;

            struct Screen { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            Screen UberVertex(uint id : SV_VertexID)
            {
                Screen o;
                o.pos=GetFullScreenTriangleVertexPosition(id);
                o.uv=GetFullScreenTriangleTexCoord(id);
                return o;
            }

            // DXBC 1107 lines 43..64, including the reciprocal branch for |x| > 1.
            float UberAtan(float x)
            {
                float a=abs(x);
                float t=min(a,1.0)*(1.0/max(a,1.0));
                float t2=t*t;
                float p=t2*0.02083509974181652-0.08513300120830536;
                p=t2*p+0.18014100193977356;
                p=t2*p-0.3302994966506958;
                p=t2*p+0.9998660087585449;
                float v=t*p;
                if (a>1.0) v+=1.5707963705062866-2.0*v;
                return x<0.0 ? -v : v;
            }

            // Each chromatic tap is transformed independently, in source UV space.
            float2 UberDistort(float2 uv)
            {
                float4 axis=_GenericUberCB[143];
                float4 lens=_GenericUberCB[144];
                float2 c=(uv-0.5)*lens.z;
                float2 delta=(c-axis.xy)*axis.zw;
                float r=length(delta);
                float2 anchor=c+0.5;
                if (r==0.0) return anchor;
                float gain;
                if (lens.w>0.0)
                {
                    float sine,cosine;
                    sincos(r*lens.x,sine,cosine);
                    gain=(sine/cosine)*(1.0/(r*lens.y));
                }
                else
                    gain=((1.0/r)*lens.x)*UberAtan(r*lens.y);
                return anchor+delta*(gain-1.0);
            }

            struct Result
            {
                float4 graded : SV_Target0;
                // Extra diagnostic attachments used only when MRTs are bound.
                float4 source : SV_Target1;
                float4 bloom : SV_Target2;
                float4 exposed : SV_Target3;
            };

            Result UberPixel(Screen i)
            {
                // DXBC lines 66..147. All three resources have one mip.
                float2 uv=i.uv;
                float2 coord=uv*2.0-1.0;
                float2 shift=(coord*dot(coord,coord))*_GenericUberCB[145].x;
                float2 redUV=UberDistort(uv);
                float2 greenUV=UberDistort(uv-shift*0.3333333432674408);
                float2 blueUV=UberDistort(uv-shift*0.6666666865348816);
                float4 red=_SourceTex.SampleLevel(sampler_DistortedUberLinearClamp,redUV,0);
                float green=_SourceTex.SampleLevel(sampler_DistortedUberLinearClamp,greenUV,0).g;
                float blue=_SourceTex.SampleLevel(sampler_DistortedUberLinearClamp,blueUV,0).b;
                float3 source=float3(red.r,green,blue);
                float3 bloom=_BloomInput.SampleLevel(sampler_DistortedUberLinearClamp,redUV,0).rgb;
                float3 color=source+bloom;

                // DXBC lines 148..165. Vignette also uses the first distorted UV.
                float4 v=_GenericUberCB[147];
                float4 tint=_GenericUberCB[146];
                if (v.z>0.0)
                {
                    float2 d=abs(redUV-v.xy)*v.z;
                    d.x*=tint.w;
                    float w=exp2(log2(max(0.0,1.0-dot(d,d)))*v.w);
                    color*=tint.xyz+w*(1.0-tint.xyz);
                }
                float4 settings=_GenericUberCB[137];
                float3 exposed=clamp(color*settings.w,0.0,100.0);
                // DXBC lines 166..175. The LUT uses LogC coordinates, never screen UV.
                float3 logC=log2(exposed*5.555555820465088+0.047995999455451965)
                           *0.07349978387355804+0.3860360085964203;
                float3 lutUV=(min(logC,1.0)*settings.y)*settings.x+0.5*settings.x;
                Result o;
                o.graded=float4(_NativeLut.SampleLevel(sampler_DistortedUberLinearClamp,lutUV,0).xyz,red.a);
                o.source=float4(source,red.a);
                o.bloom=float4(bloom,red.a);
                o.exposed=float4(exposed,red.a);
                return o;
            }
            ENDHLSL
        }
    }
    Fallback Off
}
