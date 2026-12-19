Shader "Hidden/FinalStageVfx/Flare"
{
    Properties { _MainTex("Source BC1", 2D) = "black" {} }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Transparent" "Queue"="Overlay+90" }
        Pass
        {
            Name "ObservedDrawFlare"
            Blend One One
            ZWrite Off ZTest Always Cull Off ColorMask RGB
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            // graphics-unity/{vs,ps}-DrawFlare.asm. Each source element is
            // followed by its slot's exact two process outputs, *not* a new
            // depth test or a cut-dependent temporal simulation.
            struct Element
            {
                uint slot;
                uint rgba;
                float2 halfSize;
                float3 center;
                float rotation;
                float4 uv;
                float2 factors;
            };
            StructuredBuffer<Element> _Observed;
            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            struct Varyings { float4 clip:SV_POSITION; float2 uv:TEXCOORD0; float3 tint:TEXCOORD1; };
            Varyings Vert(uint id : SV_VertexID)
            {
                Varyings o;
                Element e = _Observed[id>>2];
                float2 q = float2((id>>1)&1u, id&1u);
                float2 p = (1-2*q)*e.halfSize*e.factors.x;
                float sn, cs;
                sincos(radians(e.rotation),sn,cs);
                p = e.center.xy + float2(cs*p.x-sn*p.y, sn*p.x+cs*p.y);
                o.clip = float4(p.x*(1634.0/3840.0),p.y*_ProjectionParams.x,0.5,1);
                o.uv = lerp(e.uv.zw,e.uv.xy,q);
                float4 tint = float4(e.rgba&255u,(e.rgba>>8)&255u,(e.rgba>>16)&255u,e.rgba>>24)/255.0;
                o.tint = tint.rgb * (3.0*tint.a*e.factors.y);
                return o;
            }
            float4 Frag(Varyings i):SV_Target
            {
                return float4(SAMPLE_TEXTURE2D(_MainTex,sampler_MainTex,i.uv).rgb*i.tint,0);
            }
            ENDHLSL
        }
    }
}
