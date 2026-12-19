Shader "Hidden/Gakumas/NativeGradingR7" {
SubShader { Tags { "RenderPipeline"="UniversalPipeline" } Pass {
ZTest Always ZWrite Off Cull Off
HLSLPROGRAM
#pragma target 5.0
#pragma vertex Vert
#pragma fragment Frag
Texture2D<float4> _SourceTex : register(t0);
Texture3D<float4> _NativeLut : register(t1);
Texture2D<float4> _BloomInput : register(t2);
SamplerState _NativeLinearClamp : register(s0);
cbuffer NativeUber : register(b0) { float4 _NativeUberCB[148]; };
struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
Varyings Vert(uint id : SV_VertexID) {
    Varyings o; o.uv=float2((id<<1)&2,id&2);
    o.position=float4(o.uv*float2(2,-2)+float2(-1,1),0,1);return o;
}
struct StageOutput {
    float4 color:SV_Target0;float4 composed:SV_Target1;
    float4 vignette:SV_Target2;float4 exposure:SV_Target3;
    float4 logc:SV_Target4;float4 lookup:SV_Target5;
};
StageOutput Frag(Varyings input) {
    StageOutput result=(StageOutput)0;
    precise float4 r0=0,r1=0,r2=0,r3=0,r4=0,r5=0;
    float4 uvRegister=float4(input.uv,0,0);
    // 原汇编行 28: add r0.xy, v1.xyxx, l(-0.500000, -0.500000, 0.000000, 0.000000)
    r0.xy = (uvRegister.xyxx).xy + (asfloat(uint4(0xbf000000u,0xbf000000u,0x00000000u,0x00000000u))).xy;
    // 原汇编行 29: mad r0.zw, r0.xxxy, cb0[144].zzzz, l(0.000000, 0.000000, 0.500000, 0.500000)
    r0.zw = mad((r0.xxxy).xy,(_NativeUberCB[144].zzzz).xy,(asfloat(uint4(0x00000000u,0x00000000u,0x3f000000u,0x3f000000u))).xy);
    // 原汇编行 30: mad r0.xy, r0.xyxx, cb0[144].zzzz, -cb0[143].xyxx
    r0.xy = mad((r0.xyxx).xy,(_NativeUberCB[144].zzzz).xy,(-_NativeUberCB[143].xyxx).xy);
    // 原汇编行 31: mul r0.xy, r0.xyxx, cb0[143].zwzz
    r0.xy = (r0.xyxx).xy * (_NativeUberCB[143].zwzz).xy;
    // 原汇编行 32: dp2 r1.x, r0.xyxx, r0.xyxx
    r1.x = dot((r0.xyxx).xy,(r0.xyxx).xy);
    // 原汇编行 33: sqrt r1.x, r1.x
    r1.x = sqrt((r1.x).x);
    // 原汇编行 34: lt r1.y, l(0.000000), cb0[144].w
    r1.y = asfloat(-int((asfloat(0x00000000u)).x < (_NativeUberCB[144].w).x));
    // 原汇编行 35: if_nz r1.y
    if (asuint(r1.y) != 0u) {
    // 原汇编行 36: mul r1.zw, r1.xxxx, cb0[144].xxxy
    r1.zw = (r1.xxxx).xy * (_NativeUberCB[144].xxxy).xy;
    // 原汇编行 37: sincos r2.x, r3.x, r1.z
    r2.x = sin((r1.z).x); r3.x = cos((r1.z).x);
    // 原汇编行 38: div r1.z, r2.x, r3.x
    r1.z = (r2.x).x / (r3.x).x;
    // 原汇编行 39: div r1.w, l(1.000000, 1.000000, 1.000000, 1.000000), r1.w
    r1.w = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r1.w).x;
    // 原汇编行 40: mad r1.z, r1.z, r1.w, l(-1.000000)
    r1.z = mad((r1.z).x,(r1.w).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 41: mad r1.zw, r0.xxxy, r1.zzzz, r0.zzzw
    r1.zw = mad((r0.xxxy).xy,(r1.zzzz).xy,(r0.zzzw).xy);
    // 原汇编行 42: else
    } else {
    // 原汇编行 43: div r2.x, l(1.000000, 1.000000, 1.000000, 1.000000), r1.x
    r2.x = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r1.x).x;
    // 原汇编行 44: mul r2.x, r2.x, cb0[144].x
    r2.x = (r2.x).x * (_NativeUberCB[144].x).x;
    // 原汇编行 45: mul r1.x, r1.x, cb0[144].y
    r1.x = (r1.x).x * (_NativeUberCB[144].y).x;
    // 原汇编行 46: min r2.y, |r1.x|, l(1.000000)
    r2.y = min((abs(r1.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 47: max r2.z, |r1.x|, l(1.000000)
    r2.z = max((abs(r1.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 48: div r2.z, l(1.000000, 1.000000, 1.000000, 1.000000), r2.z
    r2.z = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r2.z).x;
    // 原汇编行 49: mul r2.y, r2.z, r2.y
    r2.y = (r2.z).x * (r2.y).x;
    // 原汇编行 50: mul r2.z, r2.y, r2.y
    r2.z = (r2.y).x * (r2.y).x;
    // 原汇编行 51: mad r2.w, r2.z, l(0.020835), l(-0.085133)
    r2.w = mad((r2.z).x,(asfloat(0x3caaae5fu)).x,(asfloat(0xbdae5a36u)).x);
    // 原汇编行 52: mad r2.w, r2.z, r2.w, l(0.180141)
    r2.w = mad((r2.z).x,(r2.w).x,(asfloat(0x3e3876e2u)).x);
    // 原汇编行 53: mad r2.w, r2.z, r2.w, l(-0.330299)
    r2.w = mad((r2.z).x,(r2.w).x,(asfloat(0xbea91d04u)).x);
    // 原汇编行 54: mad r2.z, r2.z, r2.w, l(0.999866)
    r2.z = mad((r2.z).x,(r2.w).x,(asfloat(0x3f7ff738u)).x);
    // 原汇编行 55: mul r2.w, r2.z, r2.y
    r2.w = (r2.z).x * (r2.y).x;
    // 原汇编行 56: lt r3.x, l(1.000000), |r1.x|
    r3.x = asfloat(-int((asfloat(0x3f800000u)).x < (abs(r1.x)).x));
    // 原汇编行 57: mad r2.w, r2.w, l(-2.000000), l(1.570796)
    r2.w = mad((r2.w).x,(asfloat(0xc0000000u)).x,(asfloat(0x3fc90fdbu)).x);
    // 原汇编行 58: and r2.w, r3.x, r2.w
    r2.w = asfloat(asuint((r3.x).x) & asuint((r2.w).x));
    // 原汇编行 59: mad r2.y, r2.y, r2.z, r2.w
    r2.y = mad((r2.y).x,(r2.z).x,(r2.w).x);
    // 原汇编行 60: min r1.x, r1.x, l(1.000000)
    r1.x = min((r1.x).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 61: lt r1.x, r1.x, -r1.x
    r1.x = asfloat(-int((r1.x).x < (-r1.x).x));
    // 原汇编行 62: movc r1.x, r1.x, -r2.y, r2.y
    r1.x = (asuint((r1.x).x) != 0u) ? (-r2.y).x : (r2.y).x;
    // 原汇编行 63: mad r1.x, r2.x, r1.x, l(-1.000000)
    r1.x = mad((r2.x).x,(r1.x).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 64: mad r1.zw, r0.xxxy, r1.xxxx, r0.zzzw
    r1.zw = mad((r0.xxxy).xy,(r1.xxxx).xy,(r0.zzzw).xy);
    // 原汇编行 65: endif
    }
    // 原汇编行 66: mad r0.xyzw, v1.xyxy, l(2.000000, 2.000000, 2.000000, 2.000000), l(-1.000000, -1.000000, -1.000000, -1.000000)
    r0.xyzw = mad((uvRegister.xyxy),(asfloat(uint4(0x40000000u,0x40000000u,0x40000000u,0x40000000u))),(asfloat(uint4(0xbf800000u,0xbf800000u,0xbf800000u,0xbf800000u))));
    // 原汇编行 67: dp2 r1.x, r0.zwzz, r0.zwzz
    r1.x = dot((r0.zwzz).xy,(r0.zwzz).xy);
    // 原汇编行 68: mul r0.xyzw, r0.xyzw, r1.xxxx
    r0.xyzw = (r0.xyzw) * (r1.xxxx);
    // 原汇编行 69: mul r0.xyzw, r0.xyzw, cb0[145].xxxx
    r0.xyzw = (r0.xyzw) * (_NativeUberCB[145].xxxx);
    // 原汇编行 70: sample_b r2.xyzw, r1.zwzz, t0.xyzw, s0, cb0[5].x
    r2.xyzw = _SourceTex.SampleLevel(_NativeLinearClamp,(r1.zwzz).xy,0).xyzw;
    // 原汇编行 71: mad r0.xyzw, r0.xyzw, l(-0.333333, -0.333333, -0.666667, -0.666667), v1.xyxy
    r0.xyzw = mad((r0.xyzw),(asfloat(uint4(0xbeaaaaabu,0xbeaaaaabu,0xbf2aaaabu,0xbf2aaaabu))),(uvRegister.xyxy));
    // 原汇编行 72: add r0.xyzw, r0.xyzw, l(-0.500000, -0.500000, -0.500000, -0.500000)
    r0.xyzw = (r0.xyzw) + (asfloat(uint4(0xbf000000u,0xbf000000u,0xbf000000u,0xbf000000u)));
    // 原汇编行 73: mad r3.xyzw, r0.xyzw, cb0[144].zzzz, l(0.500000, 0.500000, 0.500000, 0.500000)
    r3.xyzw = mad((r0.xyzw),(_NativeUberCB[144].zzzz),(asfloat(uint4(0x3f000000u,0x3f000000u,0x3f000000u,0x3f000000u))));
    // 原汇编行 74: mad r0.xyzw, r0.xyzw, cb0[144].zzzz, -cb0[143].xyxy
    r0.xyzw = mad((r0.xyzw),(_NativeUberCB[144].zzzz),(-_NativeUberCB[143].xyxy));
    // 原汇编行 75: mul r0.xyzw, r0.xyzw, cb0[143].zwzw
    r0.xyzw = (r0.xyzw) * (_NativeUberCB[143].zwzw);
    // 原汇编行 76: dp2 r1.x, r0.xyxx, r0.xyxx
    r1.x = dot((r0.xyxx).xy,(r0.xyxx).xy);
    // 原汇编行 77: sqrt r1.x, r1.x
    r1.x = sqrt((r1.x).x);
    // 原汇编行 78: if_nz r1.y
    if (asuint(r1.y) != 0u) {
    // 原汇编行 79: mul r2.yz, r1.xxxx, cb0[144].xxyx
    r2.yz = (r1.xxxx).xy * (_NativeUberCB[144].xxyx).xy;
    // 原汇编行 80: sincos r4.x, r5.x, r2.y
    r4.x = sin((r2.y).x); r5.x = cos((r2.y).x);
    // 原汇编行 81: div r2.y, r4.x, r5.x
    r2.y = (r4.x).x / (r5.x).x;
    // 原汇编行 82: div r2.z, l(1.000000, 1.000000, 1.000000, 1.000000), r2.z
    r2.z = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r2.z).x;
    // 原汇编行 83: mad r2.y, r2.y, r2.z, l(-1.000000)
    r2.y = mad((r2.y).x,(r2.z).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 84: mad r2.yz, r0.xxyx, r2.yyyy, r3.xxyx
    r2.yz = mad((r0.xxyx).xy,(r2.yyyy).xy,(r3.xxyx).xy);
    // 原汇编行 85: else
    } else {
    // 原汇编行 86: div r4.x, l(1.000000, 1.000000, 1.000000, 1.000000), r1.x
    r4.x = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r1.x).x;
    // 原汇编行 87: mul r4.x, r4.x, cb0[144].x
    r4.x = (r4.x).x * (_NativeUberCB[144].x).x;
    // 原汇编行 88: mul r1.x, r1.x, cb0[144].y
    r1.x = (r1.x).x * (_NativeUberCB[144].y).x;
    // 原汇编行 89: min r4.y, |r1.x|, l(1.000000)
    r4.y = min((abs(r1.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 90: max r4.z, |r1.x|, l(1.000000)
    r4.z = max((abs(r1.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 91: div r4.z, l(1.000000, 1.000000, 1.000000, 1.000000), r4.z
    r4.z = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r4.z).x;
    // 原汇编行 92: mul r4.y, r4.z, r4.y
    r4.y = (r4.z).x * (r4.y).x;
    // 原汇编行 93: mul r4.z, r4.y, r4.y
    r4.z = (r4.y).x * (r4.y).x;
    // 原汇编行 94: mad r4.w, r4.z, l(0.020835), l(-0.085133)
    r4.w = mad((r4.z).x,(asfloat(0x3caaae5fu)).x,(asfloat(0xbdae5a36u)).x);
    // 原汇编行 95: mad r4.w, r4.z, r4.w, l(0.180141)
    r4.w = mad((r4.z).x,(r4.w).x,(asfloat(0x3e3876e2u)).x);
    // 原汇编行 96: mad r4.w, r4.z, r4.w, l(-0.330299)
    r4.w = mad((r4.z).x,(r4.w).x,(asfloat(0xbea91d04u)).x);
    // 原汇编行 97: mad r4.z, r4.z, r4.w, l(0.999866)
    r4.z = mad((r4.z).x,(r4.w).x,(asfloat(0x3f7ff738u)).x);
    // 原汇编行 98: mul r4.w, r4.z, r4.y
    r4.w = (r4.z).x * (r4.y).x;
    // 原汇编行 99: lt r5.x, l(1.000000), |r1.x|
    r5.x = asfloat(-int((asfloat(0x3f800000u)).x < (abs(r1.x)).x));
    // 原汇编行 100: mad r4.w, r4.w, l(-2.000000), l(1.570796)
    r4.w = mad((r4.w).x,(asfloat(0xc0000000u)).x,(asfloat(0x3fc90fdbu)).x);
    // 原汇编行 101: and r4.w, r5.x, r4.w
    r4.w = asfloat(asuint((r5.x).x) & asuint((r4.w).x));
    // 原汇编行 102: mad r4.y, r4.y, r4.z, r4.w
    r4.y = mad((r4.y).x,(r4.z).x,(r4.w).x);
    // 原汇编行 103: min r1.x, r1.x, l(1.000000)
    r1.x = min((r1.x).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 104: lt r1.x, r1.x, -r1.x
    r1.x = asfloat(-int((r1.x).x < (-r1.x).x));
    // 原汇编行 105: movc r1.x, r1.x, -r4.y, r4.y
    r1.x = (asuint((r1.x).x) != 0u) ? (-r4.y).x : (r4.y).x;
    // 原汇编行 106: mad r1.x, r4.x, r1.x, l(-1.000000)
    r1.x = mad((r4.x).x,(r1.x).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 107: mad r2.yz, r0.xxyx, r1.xxxx, r3.xxyx
    r2.yz = mad((r0.xxyx).xy,(r1.xxxx).xy,(r3.xxyx).xy);
    // 原汇编行 108: endif
    }
    // 原汇编行 109: sample_b r4.xyzw, r2.yzyy, t0.xyzw, s0, cb0[5].x
    r4.xyzw = _SourceTex.SampleLevel(_NativeLinearClamp,(r2.yzyy).xy,0).xyzw;
    // 原汇编行 110: dp2 r0.x, r0.zwzz, r0.zwzz
    r0.x = dot((r0.zwzz).xy,(r0.zwzz).xy);
    // 原汇编行 111: sqrt r0.x, r0.x
    r0.x = sqrt((r0.x).x);
    // 原汇编行 112: if_nz r1.y
    if (asuint(r1.y) != 0u) {
    // 原汇编行 113: mul r1.xy, r0.xxxx, cb0[144].xyxx
    r1.xy = (r0.xxxx).xy * (_NativeUberCB[144].xyxx).xy;
    // 原汇编行 114: sincos r1.x, r3.x, r1.x
    r1.x = sin((r1.x).x); r3.x = cos((r1.x).x);
    // 原汇编行 115: div r0.y, r1.x, r3.x
    r0.y = (r1.x).x / (r3.x).x;
    // 原汇编行 116: div r1.x, l(1.000000, 1.000000, 1.000000, 1.000000), r1.y
    r1.x = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r1.y).x;
    // 原汇编行 117: mad r0.y, r0.y, r1.x, l(-1.000000)
    r0.y = mad((r0.y).x,(r1.x).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 118: mad r1.xy, r0.zwzz, r0.yyyy, r3.zwzz
    r1.xy = mad((r0.zwzz).xy,(r0.yyyy).xy,(r3.zwzz).xy);
    // 原汇编行 119: else
    } else {
    // 原汇编行 120: div r0.y, l(1.000000, 1.000000, 1.000000, 1.000000), r0.x
    r0.y = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r0.x).x;
    // 原汇编行 121: mul r0.y, r0.y, cb0[144].x
    r0.y = (r0.y).x * (_NativeUberCB[144].x).x;
    // 原汇编行 122: mul r0.x, r0.x, cb0[144].y
    r0.x = (r0.x).x * (_NativeUberCB[144].y).x;
    // 原汇编行 123: min r2.y, |r0.x|, l(1.000000)
    r2.y = min((abs(r0.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 124: max r2.z, |r0.x|, l(1.000000)
    r2.z = max((abs(r0.x)).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 125: div r2.z, l(1.000000, 1.000000, 1.000000, 1.000000), r2.z
    r2.z = (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x3f800000u))).x / (r2.z).x;
    // 原汇编行 126: mul r2.y, r2.z, r2.y
    r2.y = (r2.z).x * (r2.y).x;
    // 原汇编行 127: mul r2.z, r2.y, r2.y
    r2.z = (r2.y).x * (r2.y).x;
    // 原汇编行 128: mad r3.x, r2.z, l(0.020835), l(-0.085133)
    r3.x = mad((r2.z).x,(asfloat(0x3caaae5fu)).x,(asfloat(0xbdae5a36u)).x);
    // 原汇编行 129: mad r3.x, r2.z, r3.x, l(0.180141)
    r3.x = mad((r2.z).x,(r3.x).x,(asfloat(0x3e3876e2u)).x);
    // 原汇编行 130: mad r3.x, r2.z, r3.x, l(-0.330299)
    r3.x = mad((r2.z).x,(r3.x).x,(asfloat(0xbea91d04u)).x);
    // 原汇编行 131: mad r2.z, r2.z, r3.x, l(0.999866)
    r2.z = mad((r2.z).x,(r3.x).x,(asfloat(0x3f7ff738u)).x);
    // 原汇编行 132: mul r3.x, r2.z, r2.y
    r3.x = (r2.z).x * (r2.y).x;
    // 原汇编行 133: lt r3.y, l(1.000000), |r0.x|
    r3.y = asfloat(-int((asfloat(0x3f800000u)).x < (abs(r0.x)).x));
    // 原汇编行 134: mad r3.x, r3.x, l(-2.000000), l(1.570796)
    r3.x = mad((r3.x).x,(asfloat(0xc0000000u)).x,(asfloat(0x3fc90fdbu)).x);
    // 原汇编行 135: and r3.x, r3.y, r3.x
    r3.x = asfloat(asuint((r3.y).x) & asuint((r3.x).x));
    // 原汇编行 136: mad r2.y, r2.y, r2.z, r3.x
    r2.y = mad((r2.y).x,(r2.z).x,(r3.x).x);
    // 原汇编行 137: min r0.x, r0.x, l(1.000000)
    r0.x = min((r0.x).x,(asfloat(0x3f800000u)).x);
    // 原汇编行 138: lt r0.x, r0.x, -r0.x
    r0.x = asfloat(-int((r0.x).x < (-r0.x).x));
    // 原汇编行 139: movc r0.x, r0.x, -r2.y, r2.y
    r0.x = (asuint((r0.x).x) != 0u) ? (-r2.y).x : (r2.y).x;
    // 原汇编行 140: mad r0.x, r0.y, r0.x, l(-1.000000)
    r0.x = mad((r0.y).x,(r0.x).x,(asfloat(0xbf800000u)).x);
    // 原汇编行 141: mad r1.xy, r0.zwzz, r0.xxxx, r3.zwzz
    r1.xy = mad((r0.zwzz).xy,(r0.xxxx).xy,(r3.zwzz).xy);
    // 原汇编行 142: endif
    }
    // 原汇编行 143: sample_b r0.xyzw, r1.xyxx, t0.xyzw, s0, cb0[5].x
    r0.xyzw = _SourceTex.SampleLevel(_NativeLinearClamp,(r1.xyxx).xy,0).xyzw;
    // 原汇编行 144: sample_b r3.xyzw, r1.zwzz, t2.xyzw, s0, cb0[5].x
    r3.xyzw = _BloomInput.SampleLevel(_NativeLinearClamp,(r1.zwzz).xy,0).xyzw;
    // 原汇编行 145: mov r0.x, r2.x
    r0.x = (r2.x).x;
    // 原汇编行 146: mov r0.y, r4.y
    r0.y = (r4.y).x;
    // 原汇编行 147: add r0.xyz, r3.xyzx, r0.xyzx
    r0.xyz = (r3.xyzx).xyz + (r0.xyzx).xyz;
    result.composed = float4(r0.xyz,1);
    // 原汇编行 148: lt r0.w, l(0.000000), cb0[147].z
    r0.w = asfloat(-int((asfloat(0x00000000u)).x < (_NativeUberCB[147].z).x));
    // 原汇编行 149: if_nz r0.w
    if (asuint(r0.w) != 0u) {
    // 原汇编行 150: add r1.xy, r1.zwzz, -cb0[147].xyxx
    r1.xy = (r1.zwzz).xy + (-_NativeUberCB[147].xyxx).xy;
    // 原汇编行 151: mul r1.yz, |r1.xxyx|, cb0[147].zzzz
    r1.yz = (abs(r1.xxyx)).xy * (_NativeUberCB[147].zzzz).xy;
    // 原汇编行 152: mul r1.x, r1.y, cb0[146].w
    r1.x = (r1.y).x * (_NativeUberCB[146].w).x;
    // 原汇编行 153: dp2 r0.w, r1.xzxx, r1.xzxx
    r0.w = dot((r1.xzxx).xy,(r1.xzxx).xy);
    // 原汇编行 154: add r0.w, -r0.w, l(1.000000)
    r0.w = (-r0.w).x + (asfloat(0x3f800000u)).x;
    // 原汇编行 155: max r0.w, r0.w, l(0.000000)
    r0.w = max((r0.w).x,(asfloat(0x00000000u)).x);
    // 原汇编行 156: log r0.w, r0.w
    r0.w = log2((r0.w).x);
    // 原汇编行 157: mul r0.w, r0.w, cb0[147].w
    r0.w = (r0.w).x * (_NativeUberCB[147].w).x;
    // 原汇编行 158: exp r0.w, r0.w
    r0.w = exp2((r0.w).x);
    // 原汇编行 159: add r1.xyz, -cb0[146].xyzx, l(1.000000, 1.000000, 1.000000, 0.000000)
    r1.xyz = (-_NativeUberCB[146].xyzx).xyz + (asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x00000000u))).xyz;
    // 原汇编行 160: mad r1.xyz, r0.wwww, r1.xyzx, cb0[146].xyzx
    r1.xyz = mad((r0.wwww).xyz,(r1.xyzx).xyz,(_NativeUberCB[146].xyzx).xyz);
    // 原汇编行 161: mul r0.xyz, r0.xyzx, r1.xyzx
    r0.xyz = (r0.xyzx).xyz * (r1.xyzx).xyz;
    // 原汇编行 162: endif
    }
    result.vignette = float4(r0.xyz,1);
    // 原汇编行 163: mul r0.xyz, r0.xyzx, cb0[137].wwww
    r0.xyz = (r0.xyzx).xyz * (_NativeUberCB[137].wwww).xyz;
    result.exposure = float4(r0.xyz,1);
    // 原汇编行 164: max r0.xyz, r0.xyzx, l(0.000000, 0.000000, 0.000000, 0.000000)
    r0.xyz = max((r0.xyzx).xyz,(asfloat(uint4(0x00000000u,0x00000000u,0x00000000u,0x00000000u))).xyz);
    // 原汇编行 165: min r0.xyz, r0.xyzx, l(100.000000, 100.000000, 100.000000, 0.000000)
    r0.xyz = min((r0.xyzx).xyz,(asfloat(uint4(0x42c80000u,0x42c80000u,0x42c80000u,0x00000000u))).xyz);
    // 原汇编行 166: mad r0.xyz, r0.xyzx, l(5.555556, 5.555556, 5.555556, 0.000000), l(0.047996, 0.047996, 0.047996, 0.000000)
    r0.xyz = mad((r0.xyzx).xyz,(asfloat(uint4(0x40b1c71du,0x40b1c71du,0x40b1c71du,0x00000000u))).xyz,(asfloat(uint4(0x3d449774u,0x3d449774u,0x3d449774u,0x00000000u))).xyz);
    // 原汇编行 167: log r0.xyz, r0.xyzx
    r0.xyz = log2((r0.xyzx).xyz);
    // 原汇编行 168: mad r0.xyz, r0.xyzx, l(0.073500, 0.073500, 0.073500, 0.000000), l(0.386036, 0.386036, 0.386036, 0.000000)
    r0.xyz = mad((r0.xyzx).xyz,(asfloat(uint4(0x3d96870eu,0x3d96870eu,0x3d96870eu,0x00000000u))).xyz,(asfloat(uint4(0x3ec5a683u,0x3ec5a683u,0x3ec5a683u,0x00000000u))).xyz);
    // 原汇编行 169: min r0.xyz, r0.xyzx, l(1.000000, 1.000000, 1.000000, 0.000000)
    r0.xyz = min((r0.xyzx).xyz,(asfloat(uint4(0x3f800000u,0x3f800000u,0x3f800000u,0x00000000u))).xyz);
    result.logc = float4(r0.xyz,1);
    // 原汇编行 170: mul r0.xyz, r0.xyzx, cb0[137].yyyy
    r0.xyz = (r0.xyzx).xyz * (_NativeUberCB[137].yyyy).xyz;
    // 原汇编行 171: mul r0.w, cb0[137].x, l(0.500000)
    r0.w = (_NativeUberCB[137].x).x * (asfloat(0x3f000000u)).x;
    // 原汇编行 172: mad r0.xyz, r0.xyzx, cb0[137].xxxx, r0.wwww
    r0.xyz = mad((r0.xyzx).xyz,(_NativeUberCB[137].xxxx).xyz,(r0.wwww).xyz);
    // 原汇编行 173: sample_l r0.xyzw, r0.xyzx, t1.xyzw, s0, l(0.000000)
    r0.xyzw = _NativeLut.SampleLevel(_NativeLinearClamp,(r0.xyzx).xyz,0).xyzw;
    result.lookup = float4(r0.xyz,1);
    // 原汇编行 174: mov o0.xyz, r0.xyzx
    result.color.xyz = (r0.xyzx).xyz;
    // 原汇编行 175: mov o0.w, r2.w
    result.color.w = (r2.w).x;
    // 原汇编行 176: ret
    return result;
}
ENDHLSL
} } }
