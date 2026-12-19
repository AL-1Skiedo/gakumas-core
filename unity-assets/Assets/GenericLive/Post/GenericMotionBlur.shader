Shader "Hidden/GenericLive/MotionBlur"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always Blend Off
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        // Shipped Hidden/VL/PostEffect/VLMotionBlur, globalgamemanagers.assets:55.
        // All input views are mip 0. Explicit LOD avoids an extra URP mip bias.
        Texture2D<float4> _TaaAdditional, _MBInput, _MBPacked, _MBNeighbour;
        SamplerState sampler_MBPointClamp, sampler_MBLinearClamp;
        float4 _MBFull;       // 1/W,1/H,W,H
        float4 _MBSource;     // inverse size and dimensions of this draw's t0
        float4 _MBParams;     // shutterAngle/360, maxRadiusPixels, tileLoop, samplePairs
        float4 _MBTile;       // inverse neighbour texture size in xy

        struct MBScreen { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        MBScreen MBVertex(uint id : SV_VertexID)
        {
            MBScreen o;
            o.pos=GetFullScreenTriangleVertexPosition(id);
            o.uv=GetFullScreenTriangleTexCoord(id);
            return o;
        }

        // PS2, 842f8270. The blue channel is sqrt(deviceZ) times 16376.
        float4 MBVelocity(MBScreen i) : SV_Target
        {
            float4 data=_TaaAdditional.SampleLevel(sampler_MBPointClamp,i.uv,0);
            float2 v=((0.5*_MBParams.x)*_MBFull.zw)*data.xy;
            float z=data.z*(1.0/16376.0);
            float d=1.0/(_ZBufferParams.x*(z*z)+_ZBufferParams.y);
            float invRadius=1.0/_MBParams.y;
            v/=max(1.0,length(v)*invRadius);
            return float4((v*invRadius+1.0)*0.5,d,0);
        }

        float2 MBDecode(float2 v) { return (2.0*v-1.0)*_MBParams.y; }
        float2 MBMax(float2 a,float2 b)
        {
            // Strict comparison. First argument wins exact ties.
            return dot(a,a)<dot(b,b) ? b : a;
        }
        float2 MBRead(float2 uv) { return _MBInput.SampleLevel(sampler_MBPointClamp,uv,0).xy; }
        float2 MBReduce(float2 uv,bool decode)
        {
            float2 h=0.5*_MBSource.xy;
            float2 a=MBRead(uv-h);
            float2 b=MBRead(uv+float2(h.x,-h.y));
            float2 c=MBRead(uv+float2(-h.x,h.y));
            float2 d=MBRead(uv+h);
            if (decode) { a=MBDecode(a); b=MBDecode(b); c=MBDecode(c); d=MBDecode(d); }
            return MBMax(MBMax(MBMax(a,b),c),d);
        }
        // PS3, 8543762a. Decode normalized velocity before the first comparison.
        float4 MBFirst(MBScreen i) : SV_Target { return float4(MBReduce(i.uv,true),0,0); }
        // PS4, 8c15df40. Run twice.
        float4 MBReducePass(MBScreen i) : SV_Target { return float4(MBReduce(i.uv,false),0,0); }

        // PS5, d4d7e4af. X outermost, Y innermost, preserving tie order.
        float4 MBTileMax(MBScreen i) : SV_Target
        {
            int side=(int)_MBParams.z;
            float2 stepUV=_MBSource.xy;
            float2 start=i.uv+stepUV*((1.0-side)*0.5);
            float2 best=0;
            [loop] for (int x=0;x<side;++x)
            {
                float2 baseUV=start+float2(stepUV.x*x,0);
                [loop] for (int y=0;y<side;++y)
                    best=MBMax(best,MBRead(baseUV+float2(0,stepUV.y*y)));
            }
            return float4(best,0,0);
        }

        // PS6, 4fc56a68. Match the comparator tree, including the 1% centre bias.
        float4 MBNeighbourMax(MBScreen i) : SV_Target
        {
            float2 uv=i.uv;
            float2 x=float2(_MBSource.x,0), y=float2(0,_MBSource.y);
            float2 bottom=MBMax(MBRead(uv-x+y),MBMax(MBRead(uv+y),MBRead(uv+x+y)));
            float2 middle=MBMax(MBRead(uv-x),MBMax(1.01*MBRead(uv),MBRead(uv+x)));
            float2 top=MBMax(MBRead(uv-x-y),MBMax(MBRead(uv-y),MBRead(uv+x-y)));
            return float4(MBMax(top,MBMax(middle,bottom))*0.9900990128517151,0,0);
        }

        float MBNoise(float2 uv)
        {
            float2 pixel=floor(uv*_MBFull.zw);
            return frac(52.98291778564453*frac(dot(float2(0.0671105608344078,0.005837149918079376),pixel)));
        }
        // PS7, 6d3ca88a. t0 is the sharp/DoF colour, t1 packed velocity-depth,
        // t2 neighbour max. Preserve the original loop, varying support and division.
        float4 MBReconstruct(MBScreen i) : SV_Target
        {
            float2 uv=i.uv;
            float4 center=_MBInput.SampleLevel(sampler_MBLinearClamp,uv,0);
            float theta=MBNoise(uv+float2(2,0))*6.2831854820251465;
            float sine,cosine;
            sincos(theta,sine,cosine);
            float2 tileUV=uv+(float2(cosine,sine)*_MBTile.xy)*0.25;
            float2 major=_MBNeighbour.SampleLevel(sampler_MBPointClamp,tileUV,0).xy;
            float radius=length(major);
            if (radius<2.0) return center;

            float3 packedCenter=_MBPacked.SampleLevel(sampler_MBPointClamp,uv,0).xyz;
            float2 velocity=MBDecode(packedCenter.xy);
            float localSpeed=length(velocity);
            float safeSpeed=max(localSpeed,0.5);
            float reach=max(localSpeed,1.0);
            float invDepth=1.0/packedCenter.z;
            float2 alternate=radius<2.0*safeSpeed ? velocity*(radius/safeSpeed) : major;
            float pairs=floor(min(0.5*radius,_MBParams.w));
            float spacing=1.0/pairs;
            float jitter=MBNoise(uv)-0.5;
            float t=1.0-0.5*spacing;
            float tap=0;
            float4 sum=0;
            [loop] while (t>0.25*spacing)
            {
                bool alt=frac(0.25*tap)>0.499;
                bool reverse=frac(0.5*tap)>0.499;
                float signedT=(reverse ? -t : t)+jitter*spacing;
                float2 delta=(alt ? alternate : major)*signedT;
                float3 color=_MBInput.SampleLevel(sampler_MBLinearClamp,uv+delta*_MBSource.xy,0).xyz;
                float3 packedTap=_MBPacked.SampleLevel(sampler_MBPointClamp,uv+delta*_MBFull.xy,0).xyz;
                float nearWeight=saturate(((packedCenter.z-packedTap.z)*invDepth)*20.0);
                float speed=length(MBDecode(packedTap.xy));
                float support=reach+nearWeight*(speed-reach);
                float weight=(1.2-t)*(saturate(support-radius*abs(signedT))/support);
                sum+=float4(color,1)*weight;
                reach=max(reach,support);
                if (reverse) t-=spacing;
                tap+=1.0;
            }
            sum+=float4(center.xyz,1)*(1.2/(reach*pairs+reach*pairs));
            return float4(sum.xyz/sum.w,center.w);
        }
        ENDHLSL
        Pass
        {
            Name "MBVelocity"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBVelocity
            ENDHLSL
        }
        Pass
        {
            Name "MBFirst"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBFirst
            ENDHLSL
        }
        Pass
        {
            Name "MBReducePass"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBReducePass
            ENDHLSL
        }
        Pass
        {
            Name "MBTileMax"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBTileMax
            ENDHLSL
        }
        Pass
        {
            Name "MBNeighbourMax"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBNeighbourMax
            ENDHLSL
        }
        Pass
        {
            Name "MBReconstruct"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MBVertex
            #pragma fragment MBReconstruct
            ENDHLSL
        }
    }
    Fallback Off
}
