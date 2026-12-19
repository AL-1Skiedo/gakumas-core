Shader "Hidden/GenericLive/DepthOfField"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        // URP 17 Core.hlsl already declares sampler_LinearClamp.
        Texture2D<float4> _VLInput, _VLSharp, _VLNear, _VLMask;
        Texture2D<float> _GakumasNativeFogActorMask;
        float4 _VLSize, _VLLens, _VLExtra, _VLBias, _VLKernel[21];
        #define RADIUS _VLLens.w
        #define TEXEL _VLSize.xy
        #define READ(p) _VLInput.SampleLevel(sampler_LinearClamp,(p),0)
        struct V { float4 pos:SV_POSITION; float2 uv:TEXCOORD0; };
        V Vert(uint id:SV_VertexID)
        {
            V o;
            o.pos=GetFullScreenTriangleVertexPosition(id);
            o.uv=GetFullScreenTriangleTexCoord(id);
            return o;
        }
        bool subject(int2 p)
        {
            return _VLExtra.z>0 && _GakumasNativeFogActorMask.Load(int3(p,0))>0;
        }
        float coc(int2 p)
        {
            if(subject(p)) return 0;
            float z=LinearEyeDepth(LoadSceneDepth(p),_ZBufferParams);
            float dist=z-_VLLens.x;
            float c;
            if(_VLExtra.x>0)
            {
                float lens=(1-_VLLens.x/z)*_VLExtra.x;
                c=saturate(lens)-saturate(-lens*_VLExtra.y);
            }
            else
            {
                float2 d=float2(dist,-dist)-_VLBias.xy;
                float2 radii=saturate(saturate(d*_VLLens.y)+_VLBias.zw);
                c=radii.x-radii.y;
            }
            return round((c*.5+.5)*65535)*(2./65535.)-1;
        }
        float4 CopyScene(V i):SV_Target { return _VLInput.Load(int3(i.pos.xy,0)); }
        float4 prefilter(V i,bool front)
        {
            int2 origin=int2(i.pos.xy)*2;
            float3 sum=0; float n=0,r=0;
            [unroll] for(int j=0;j<4;j++)
            {
                int2 p=origin+int2(j%2,j/2);
                float c=max(0,coc(p)*(front?-1:1))*RADIUS;
                float w=front ? 1 : smoothstep(0,1./540.,c);
                sum+=_VLInput.Load(int3(p,0)).rgb*w;
                n+=w; r=max(r,c);
            }
            return float4(sum/(n<.004?1:n),r);
        }
        float4 PreFar(V i):SV_Target {return prefilter(i,false);}
        float4 PreNear(V i):SV_Target {return prefilter(i,true);}
        float4 gatherLens(V i,bool front)
        {
            float4 center=READ(i.uv);
            if(front ? _VLMask.SampleLevel(sampler_LinearClamp,i.uv,0).r<=0 : center.a<=0) return 0;
            float scale=front ? RADIUS*(7./12.) : center.a*(7./6.);
            float3 sum=center.rgb;
            float count=1;
            [unroll] for(int j=0;j<21;j++)
            {
                float3 offset=_VLKernel[j].xyz*scale;
                float4 other=READ(i.uv+offset.xy);
                float r=front ? max(center.a,other.a) : min(center.a,other.a);
                float w=saturate(1+(r-offset.z)*270);
                sum+=other.rgb*w;
                count+=w;
            }
            float a=saturate(count/22.*_VLExtra.w);
            return front ? float4(sum*(a/count),a) : float4(sum/count,center.a);
        }
        float4 GatherFar(V i):SV_Target {return gatherLens(i,false);}
        float4 GatherNear(V i):SV_Target {return gatherLens(i,true);}
        float4 Flood(V i):SV_Target
        {
            float4 c=READ(i.uv);
            if(c.a<.001) return c;
            [unroll] for(int j=0;j<7;j++)
            {
                float4 s=READ(i.uv+_VLKernel[j].xy*(.5*c.a));
                if(c.a-s.a<=.1*RADIUS) c.rgb=max(c.rgb,s.rgb);
            }
            return c;
        }
        float2 corner(int j) {return float2(j%2,j/2)*2-1;}
        float4 FarPost(V i):SV_Target
        {
            float4 c=READ(i.uv);
            if(c.a<=0) return 0;
            [unroll] for(int j=0;j<4;j++)
            {
                float4 s=READ(i.uv+corner(j)*TEXEL);
                if(c.a-s.a<=.1*RADIUS) c.rgb=max(c.rgb,s.rgb);
            }
            return c;
        }
        float inflate(V i,bool second)
        {
            float m=0;
            [unroll] for(int j=0;j<4;j++)
            {
                float2 uv=i.uv+corner(j)*TEXEL*(second?8:4);
                float4 g=second ? _VLInput.GatherRed(sampler_LinearClamp,uv) : _VLInput.GatherAlpha(sampler_LinearClamp,uv);
                // Omit the outside corner in each quadrant.
                g[j<2?3-j:j-2]=0;
                m=max(m,max(max(g.x,g.y),max(g.z,g.w)));
            }
            return m;
        }
        float Mask4(V i):SV_Target {return inflate(i,false);}
        float Mask8(V i):SV_Target {return inflate(i,true);}
        float4 NearPost(V i):SV_Target
        {
            if(_VLMask.SampleLevel(sampler_LinearClamp,i.uv,0).r<=0) return 0;
            float4 sum=0;
            [unroll] for(int j=0;j<4;j++) sum+=READ(i.uv+corner(j)*TEXEL);
            return .25*sum;
        }
        float4 Composite(V i):SV_Target
        {
            int2 p=int2(i.pos.xy);
            float4 result=_VLSharp.Load(int3(p,0));
            if(subject(p)) return result;
            float c=saturate(coc(p));
            float w=smoothstep(1./540.,1./270.,c*RADIUS);
            if(w>0)
            {
                float4 gap=saturate(c-_VLInput.GatherAlpha(sampler_LinearClamp,i.uv)/RADIUS);
                float2 uv=i.uv;
                if(any(gap>=.75*c))
                {
                    float best=min(min(gap.x,gap.y),min(gap.z,gap.w));
                    float2 d=gap.x==best ? float2(-1,1) : gap.y==best ? float2(1,1) : gap.z==best ? float2(1,-1) : float2(-1,-1);
                    uv+=d*TEXEL;
                }
                result.rgb=lerp(result.rgb,READ(uv).rgb,w);
            }
            if(_VLExtra.w>0)
            {
                float4 foreground=_VLNear.SampleLevel(sampler_LinearClamp,i.uv,0);
                result.rgb=result.rgb*(1-foreground.a)+foreground.rgb;
            }
            return result;
        }
        ENDHLSL
        Pass
        {
            Name "CopyScene"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment CopyScene
            ENDHLSL
        }
        Pass
        {
            Name "PreFar"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment PreFar
            ENDHLSL
        }
        Pass
        {
            Name "GatherFar"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment GatherFar
            ENDHLSL
        }
        Pass
        {
            Name "Flood"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Flood
            ENDHLSL
        }
        Pass
        {
            Name "FarPost"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment FarPost
            ENDHLSL
        }
        Pass
        {
            Name "PreNear"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment PreNear
            ENDHLSL
        }
        Pass
        {
            Name "Mask4"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Mask4
            ENDHLSL
        }
        Pass
        {
            Name "Mask8"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Mask8
            ENDHLSL
        }
        Pass
        {
            Name "GatherNear"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment GatherNear
            ENDHLSL
        }
        Pass
        {
            Name "NearPost"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment NearPost
            ENDHLSL
        }
        Pass
        {
            Name "Composite"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Composite
            ENDHLSL
        }
        Pass
        {
            Name "EncodeAdditional"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment EncodeAdditional
            // Native CalcCoc samples blue only. Match GenericTemporalAA.CameraMotion
            // on the first sample, before there is any motion history.
            float4 EncodeAdditional(V i):SV_Target
            {
                float raw=LoadSceneDepth((uint2)i.pos.xy);
                return float4(0,0,sqrt(saturate(raw))*16376.0,0);
            }
            ENDHLSL
        }
    }
}
