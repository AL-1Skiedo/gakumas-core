Shader "Hidden/Gakumas/VLBloom"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off
        HLSLINCLUDE
        #pragma target 4.5
        Texture2D<float4> _BloomSource, _BloomSkip;
        SamplerState sampler_LinearClamp;
        float4 _BloomTexel, _BloomSettings, _BloomTint;
        float4 _EllipseTransform, _EllipseInner, _EllipseOuter;
        struct VertexOutput { float4 position:SV_POSITION; float2 uv:TEXCOORD0; };
        VertexOutput Vert(uint id:SV_VertexID)
        {
            VertexOutput o;
            o.uv=float2((id<<1)&2,id&2);
            o.position=float4(o.uv*float2(2,-2)+float2(-1,1),0,1);
            return o;
        }
        float4 FourTaps(float2 uv,float2 offset)
        {
            precise float4 total=_BloomSource.SampleLevel(sampler_LinearClamp,uv+offset,0);
            total+=_BloomSource.SampleLevel(sampler_LinearClamp,uv+float2(offset.x,-offset.y),0);
            total+=_BloomSource.SampleLevel(sampler_LinearClamp,uv+float2(-offset.x,offset.y),0);
            total+=_BloomSource.SampleLevel(sampler_LinearClamp,uv-offset,0);
            return total*.25;
        }
        float4 Prefilter(VertexOutput i):SV_Target
        {
            float4 c=min(FourTaps(i.uv,_BloomTexel.xy),65504);
            float peak=max(c.r,max(c.g,c.b));
            return c*(max(peak-_BloomSettings.x,0)/max(peak,.0001));
        }
        float4 Downsample(VertexOutput i):SV_Target { return FourTaps(i.uv,_BloomTexel.xy); }
        float4 Upsample(VertexOutput i):SV_Target
        {
            float4 coarse=FourTaps(i.uv,_BloomTexel.xy*(_BloomSettings.y*.5));
            return coarse+_BloomSkip.SampleLevel(sampler_LinearClamp,i.uv,0);
        }
        float4 FinalUpsample(VertexOutput i):SV_Target
        {
            float4 c=Upsample(i);
            return float4(c.rgb*(_BloomSettings.z*_BloomTint.rgb),c.a);
        }
        float4 Ellipse(VertexOutput i):SV_Target
        {
            float d=saturate(length(((i.uv+_EllipseTransform.xy)-.5)*_EllipseTransform.zw));
            return float4(lerp(_EllipseInner.rgb,_EllipseOuter.rgb,d)*(1-d),1-d);
        }
        ENDHLSL
        Pass { Name "Prefilter"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Prefilter
            ENDHLSL
        }
        Pass { Name "Downsample"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Downsample
            ENDHLSL
        }
        Pass { Name "Upsample"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Upsample
            ENDHLSL
        }
        Pass { Name "FinalUpsample"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FinalUpsample
            ENDHLSL
        }
        Pass { Name "Ellipse" Blend One One
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Ellipse
            ENDHLSL
        }
    }
}
