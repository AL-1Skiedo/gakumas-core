Shader "Hidden/FinalPropsEnvParticles"
{
    Properties { _BaseMap("Base map", 2D)="white"{} _Dst("Dst",Float)=1 _Gain("Gain",Float)=1 }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Blend SrcAlpha [_Dst]
            Cull Off ZWrite Off ZTest LEqual
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            struct Attrib {float4 p:POSITION; half4 color:COLOR; float2 uv:TEXCOORD0;};
            struct Varying {float4 p:SV_POSITION; half4 color:COLOR; float2 uv:TEXCOORD0;};
            TEXTURE2D(_BaseMap);SAMPLER(sampler_BaseMap);
            float _Gain;
            Varying vert(Attrib i)
            {
                Varying o;
                o.p=TransformObjectToHClip(i.p.xyz);o.color=i.color;o.uv=i.uv;
                return o;
            }
            half4 frag(Varying i):SV_Target
            {
                half4 c=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,i.uv)*i.color;
                c.rgb*=_Gain;
                return c;
            }
            ENDHLSL
        }
    }
}
