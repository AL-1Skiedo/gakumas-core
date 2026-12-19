Shader "Hidden/Gakumas/VLParaffin"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off
        ZWrite Off
        ZTest Always
        Blend One One
        BlendOp Add
        HLSLINCLUDE
        float4 _Flare_Settings, _Flare_Color0, _Flare_Color1;
        struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
        Varyings Vert(uint id : SV_VertexID)
        {
            Varyings output;
            float2 xy = float2((id << 1) & 2, id & 2);
            output.position = float4(xy * 2 - 1, 1, 1);
            output.uv = float2(xy.x, 1 - xy.y);
            return output;
        }
        float Radius(float2 uv)
        {
            return min(1.0, length((uv + _Flare_Settings.xy - 0.5) * _Flare_Settings.zw));
        }
        float4 Ellipse(Varyings i) : SV_Target
        {
            float r = Radius(i.uv);
            return float4((1-r) * lerp(_Flare_Color0.rgb, _Flare_Color1.rgb, r), 1-r);
        }
        float4 EllipseInv(Varyings i) : SV_Target
        {
            float r = Radius(i.uv);
            return float4(r * lerp(_Flare_Color1.rgb, _Flare_Color0.rgb, r), r);
        }
        float4 Fill(Varyings i) : SV_Target { return float4(_Flare_Color0.rgb, 1); }
        float4 Square(Varyings i) : SV_Target
        {
            float2 q = abs(i.uv - 0.5) * float2(_Flare_Settings.y, 1) * 2 - _Flare_Settings.zw + _Flare_Settings.x;
            float a = max(0.0, length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - _Flare_Settings.x);
            return float4(a * max(a * _Flare_Color0.rgb, 1.0), a);
        }
        ENDHLSL
        Pass
        {
            Name "Ellipse"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Ellipse
            ENDHLSL
        }
        Pass
        {
            Name "EllipseInv"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment EllipseInv
            ENDHLSL
        }
        Pass
        {
            Name "Fill"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Fill
            ENDHLSL
        }
        Pass
        {
            Name "Square"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Square
            ENDHLSL
        }
    }
    Fallback Off
}
