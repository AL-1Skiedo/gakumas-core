Shader "Hidden/FinalStageVfx/Canvas"
{
    Properties { _MainTex("Current movie frame", 2D) = "black" {} _Atlas("Repeat sprites",2D)="black" {} }
    SubShader
    {
        Pass
        {
            ZWrite Off ZTest Always Cull Off
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex, _Atlas;
            float4 _A[6],_B[6],_Pan[6],_Tint[6],_Movie;
            float3 Sprite(float4 rect, float2 uv)
            {
                return tex2Dlod(_Atlas,float4(rect.xy+rect.zw*uv,0,0)).rgb;
            }
            float4 frag(v2f_img i):SV_Target
            {
                float2 px=i.uv*768;
                // The source RawImage is bottom-left [0,335,768,432].
                // Drive the original zero clip-in movie using explicit UVs.
                if(px.y>=335 && px.y<767)
                    return float4(tex2Dlod(_MainTex,float4(i.uv.x,(px.y-335)/432,0,0)).rgb*_Movie.rgb,1);
                if(px.x>=336 || px.y>=144) return float4(0,0,0,1);
                int band=5-(int)floor(px.y/24);
                float2 local=float2(px.x/336,frac(px.y/24));
                float2 uv=frac(local*_Pan[band].xy-_Pan[band].zw);
                float4 tint=_Tint[band];
                // Source image selector is independent of the RGB intensity.
                float3 col=lerp(Sprite(_B[band],uv),Sprite(_A[band],uv),saturate(tint.a));
                // UI/UISpriteBlendEmission PS13 cb1[1], eff_cav_repeat_mat.
                return float4(col*GammaToLinearSpace(tint.rgb)*10.0,1);
            }
            ENDCG
        }
    }
}
