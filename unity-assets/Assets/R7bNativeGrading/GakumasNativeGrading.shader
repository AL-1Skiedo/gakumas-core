// 原归档Uber722合同；CB/P16映射和本地整链仍APPROX_TEMP。无ACES、无二次EV。
Shader "Hidden/Gakumas/NativeGradingR7b" {
SubShader { Tags { "RenderPipeline"="UniversalPipeline" } Pass {
ZTest Always ZWrite Off Cull Off
HLSLPROGRAM
#pragma target 5.0
#pragma multi_compile_local _ GAKUMAS_SOURCE_UV
#pragma vertex Vert
#pragma fragment Frag
Texture2D<float4> _SourceTex : register(t0);
Texture3D<float4> _NativeLut : register(t1);
Texture2D<float4> _BloomInput : register(t2);
SamplerState _NativeLinearClamp : register(s0);
cbuffer NativeUber : register(b0) { float4 _NativeUberCB[148]; };
struct Varyings { float4 position:SV_POSITION;float2 uv:TEXCOORD0; };
Varyings Vert(uint id:SV_VertexID) {
    Varyings o;o.uv=float2((id<<1)&2,id&2);
    o.position=float4(o.uv*float2(2,-2)+float2(-1,1),0,1);return o;
}
float2 Distort(float2 uv) {
#ifdef GAKUMAS_SOURCE_UV
    return uv;
#else
    float4 a=_NativeUberCB[143],b=_NativeUberCB[144];
    // The four-frame offline manifest represents disabled lens distortion
    // with this exact synthetic constant pair. Evaluate its identity limit.
    if (all(a == float4(0,0,1,1)) && all(b == float4(1e-6,1e-6,1,1))) return uv;
    float2 q=(uv-.5)*b.z;
    float2 delta=(q-a.xy)*a.zw;
    float radius=length(delta),factor;
    if(b.w>0)factor=(sin(radius*b.x)/cos(radius*b.x))*(1/(radius*b.y))-1;
    else factor=(b.x/radius)*atan(radius*b.y)-1;
    return mad(delta,factor,q+.5);
#endif
}
struct Stages {
    float4 color:SV_Target0;float4 composed:SV_Target1;
    float4 vignette:SV_Target2;float4 exposure:SV_Target3;
    float4 logc:SV_Target4;float4 lookup:SV_Target5;
};
Stages Frag(Varyings i) {
    Stages o;
    precise float2 uv=Distort(i.uv);
    precise float4 source=_SourceTex.SampleLevel(_NativeLinearClamp,uv,0);
    float2 centered=i.uv*2-1;
    float2 radial=centered*dot(centered,centered)*_NativeUberCB[145].x;
    float2 green=Distort(mad(radial,-1.0/3.0,i.uv));
    float2 blue=Distort(mad(radial,-2.0/3.0,i.uv));
    source.g=_SourceTex.SampleLevel(_NativeLinearClamp,green,0).g;
    source.b=_SourceTex.SampleLevel(_NativeLinearClamp,blue,0).b;
    precise float3 color=source.rgb+_BloomInput.SampleLevel(_NativeLinearClamp,uv,0).rgb;
    o.composed=float4(color,1);
    if(_NativeUberCB[147].z>0) {
        float2 d=abs(uv-_NativeUberCB[147].xy)*_NativeUberCB[147].z;
        d.x*=_NativeUberCB[146].w;
        float f=exp2(log2(max(1-dot(d,d),0))*_NativeUberCB[147].w);
        float3 factor=mad(f,1-_NativeUberCB[146].rgb,_NativeUberCB[146].rgb);
        color*=factor;
    }
    o.vignette=float4(color,1);
    color*=_NativeUberCB[137].w;
    o.exposure=float4(color,1);
    color=min(max(color,0),100);
    // 立即数取原DXBC位型，保留原log2运算次序。
    float3 logarithm=log2(mad(color,asfloat(0x40b1c71du),asfloat(0x3d449774u)));
    float3 logc=min(mad(logarithm,asfloat(0x3d96870eu),asfloat(0x3ec5a683u)),1);
    o.logc=float4(logc,1);
    float3 coordinate=mad(logc*_NativeUberCB[137].y,_NativeUberCB[137].x,_NativeUberCB[137].x*.5);
    float3 graded=_NativeLut.SampleLevel(_NativeLinearClamp,coordinate,0).rgb;
    o.lookup=float4(graded,1);o.color=float4(graded,source.a);return o;
}
ENDHLSL
} } }
