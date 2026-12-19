Shader "Hidden/GenericLive/Panel"
{
    Properties { _AtlasA("A",2D)="black"{} _AtlasB("B",2D)="black"{} }
    SubShader
    {
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off ZTest Always Cull Off
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma multi_compile_local _ GENERIC_MOVIE GENERIC_TARGET
            #include "UnityCG.cginc"
            sampler2D _AtlasA,_AtlasB;
            float4 _A,_B,_Pan,_Tint,_Emission;
            float4 frag(v2f_img i):SV_Target
            {
                #if defined(GENERIC_TARGET)
                return float4(tex2Dlod(_AtlasA,float4(i.uv,0,0)).rgb*_Tint.rgb,_Tint.a);
                #elif defined(GENERIC_MOVIE)
                return float4(tex2Dlod(_AtlasA,float4(i.uv,0,0)).rgb*_Tint.rgb,1);
                #else
                // UI/UISpriteBlendEmission PS13，通过组件 alpha 在两个图集区域之间切换。
                float2 uv=frac(i.uv*_Pan.xy-_Pan.zw);
                float3 a=tex2Dlod(_AtlasA,float4(_A.xy+_A.zw*uv,0,0)).rgb;
                float3 b=tex2Dlod(_AtlasB,float4(_B.xy+_B.zw*uv,0,0)).rgb;
                return float4(lerp(b,a,saturate(_Tint.a))*GammaToLinearSpace(_Tint.rgb)*_Emission.rgb,1);
                #endif
            }
            ENDCG
        }
    }
}
