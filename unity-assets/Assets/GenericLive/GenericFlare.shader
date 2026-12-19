Shader "Hidden/GenericLive/Flare"
{
    Properties { _MainTex("Flare atlas",2D)="black"{} }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Name "DrawFlare"
            Blend One One, Zero One
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            // P2594 事件 823367625、P4915 事件 2070247641。
            // 展开索引为两个三角形，保留原 DXBC 的 t0/t1 结构体布局。
            struct Quad
            {
                uint slot; uint color; float2 size;
                float3 position; float angle; float4 uv;
            };
            StructuredBuffer<Quad> _FlareQuads;
            StructuredBuffer<float2> _FlareFactors;
            float _FlareInverseAspect;
            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            struct Varyings { float4 position:SV_POSITION; float2 uv:TEXCOORD0; float4 tint:TEXCOORD1; };
            Varyings Vert(uint id:SV_VertexID)
            {
                Varyings o;
                Quad q=_FlareQuads[id/6u];
                uint k=id%6u;
                uint corner=k<3u?k:((k==3u)?2u:((k==4u)?1u:3u));
                float2 uv=float2(corner>>1,corner&1u);
                float2 factor=_FlareFactors[q.slot];
                float2 p=(1-2*uv)*q.size*factor.x;
                float sn,cs;
                sincos(radians(q.angle),sn,cs);
                p=q.position.xy+float2(cs*p.x-sn*p.y,sn*p.x+cs*p.y);
                o.position=float4(p.x*_FlareInverseAspect,p.y*_ProjectionParams.x,0.5,1);
                o.uv=lerp(q.uv.zw,q.uv.xy,uv);
                float4 c=float4(q.color&255u,(q.color>>8)&255u,(q.color>>16)&255u,q.color>>24)/255.0;
                c.a*=factor.y;
                o.tint=c*(3*c.a);
                return o;
            }
            float4 Frag(Varyings i):SV_Target
            {
                return SAMPLE_TEXTURE2D(_MainTex,sampler_MainTex,i.uv)*i.tint;
            }
            ENDHLSL
        }
    }
}
