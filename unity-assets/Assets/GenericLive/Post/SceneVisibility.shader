Shader "Hidden/GenericLive/SceneVisibility"
{
    SubShader
    {
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            ColorMask RGB
            Blend Zero SrcAlpha
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            float _Visibility;
            float4 vert(uint id:SV_VertexID):SV_POSITION
            {
                return float4((id==1?3:-1),(id==2?3:-1),0,1);
            }
            float4 frag():SV_Target {return float4(0,0,0,_Visibility);}
            ENDHLSL
        }
    }
}
