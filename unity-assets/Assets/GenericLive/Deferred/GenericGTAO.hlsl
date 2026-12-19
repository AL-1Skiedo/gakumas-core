#ifndef GENERIC_GTAO
#define GENERIC_GTAO
// 原生记录和指令索引见 fix_generic_02/ao/calls.json。cb0[155] 由当前机位投影恢复。
// 深度按相机远裁面归一，原程序的 65504 是 FP16 最大值。AO 不参与演员前向着色。
Texture2D<float2> _GenericAOInput;
Texture2D<float4> _GenericAOPrev;
float4 _GenericAOPhase;

float AOFade(float eye) { return saturate((eye - 50) * 0.02); }
float AODevice(float d) { return (rcp(max(d, 1e-10)) - _ZBufferParams.y) / _ZBufferParams.x; }
float AOProjection() { return _GenericHalf.y * abs(UNITY_MATRIX_P._m11) * 0.25; }
float AONoise(float2 pixel)
{
    return frac(52.982918 * frac(dot(floor(pixel), float2(0.06711056,0.00583715)))) + _GenericAOPhase.x;
}
float AOQuartile(int2 p) { return ((p.y - p.x) & 3) * 0.25; }
float3 AOPosition(float2 uv, float device)
{
    float2 scale = rcp(abs(float2(UNITY_MATRIX_P._m00, UNITY_MATRIX_P._m11)));
    return float3((2 * uv - 1) * scale, 1) * LinearEyeDepth(device, _ZBufferParams);
}

// cef1718b。第一对取相机深度，第二对取压缩深度图。所核对 Present 的 cb0[157].zw 为零，取第零级。
float AOHorizon(float2 uv, float3 p, float3 v, float falloff, float previous, bool first)
{
    float d = first ? SampleSceneDepth(uv) : _GenericHiZ.SampleLevel(sampler_GenericPointClamp, uv, 0);
    float3 delta = AOPosition(uv, d) - p;
    float dist2 = dot(delta, delta);
    float h = dot(delta, v) * rsqrt(dist2 + 0.0001);
    h = lerp(h, previous, saturate(dist2 * falloff));
    return h > previous ? h : lerp(h, previous, 0.98);
}

float AOSlice(float2 uv, float3 p, float3 n, float3 v, float2 dir, float2 steps, float falloff)
{
    float2 inc = dir * _GenericHalf.zw;
    float2 h;
    [unroll] for (int j = 0; j < 2; ++j)
    {
        float2 signInc = j == 0 ? inc : -inc;
        float prev = AOHorizon(uv + steps.x * signInc, p, v, falloff, -1, true);
        h[j] = AOHorizon(uv + steps.y * signInc, p, v, falloff, prev, false);
    }
    float3 axis = cross(v, float3(dir, 0));
    float correction = dot(v.xy,v.xy) * dot(n,axis);
    float3 ortho = -normalize(axis);
    float3 projected = n - ortho * dot(n,ortho);
    float magnitude = length(projected) + 0.0001;
    float c = clamp(dot(projected,v) / magnitude, -1, 1);
    float angle = -sign(dot(projected,cross(v,ortho))) * acos(c);
    float2 limits = acos(clamp(h, -1, 1)) * float2(-1,1);
    limits = angle + float2(max(limits.x-angle,-HALF_PI),min(limits.y-angle,HALF_PI));
    float2 integral = c - cos(2 * limits - angle) + 2 * limits * sin(angle);
    return (integral.x + integral.y + 0.0025) * (magnitude + correction * correction) * 0.25;
}

float2 GTAO(Varyings i) : SV_Target
{
    float2 uv = i.uv - 0.25 * _GenericHalf.zw;
    float raw = SampleSceneDepth(uv);
    float3 p = AOPosition(uv, raw);
    float fade = AOFade(p.z);
    if (raw <= 0.000001 || (1 - fade) * 0.7 < 0.0001) return float2(1,65504);
    float3 normal = 2 * _GenericGeometry.SampleLevel(sampler_GenericPointClamp,uv,0).xyz - 1;
    float3 n = normalize(mul((float3x3)UNITY_MATRIX_V,normal));
    n.z = -abs(n.z);
    float3 v = -normalize(p);
    float radius = lerp(1,2,fade);
    float stride = clamp(radius * AOProjection() / p.z,2,512) / 3;
    float start = frac(AOQuartile((int2)i.positionCS.xy) + _GenericAOPhase.y);
    float2 steps = max(float2(1,2), (start + float2(0,1)) * stride);
    float2 dir;
    sincos(AONoise(i.positionCS.xy) * HALF_PI, dir.y, dir.x);
    float falloff = 2 / (radius * radius);
    float a = AOSlice(i.uv,p,n,v,dir,steps,falloff);
    float b = AOSlice(i.uv,p,n,v,float2(-dir.y,dir.x),steps,falloff);
    return float2(saturate(0.5 * (a + b)),65504 * Linear01Depth(raw,_ZBufferParams));
}

// 6f4bb10c / 5e5816a5。空间权重 exp2(-k²/18)，深度权重随中心距离变化。
float2 AOSpatial(float2 uv, float2 stepUV)
{
    float2 center = _GenericAOInput.SampleLevel(sampler_GenericLinearClamp,uv,0);
    float sharpness = (saturate(1 - center.y * (_ProjectionParams.z / 65504)) + 0.01)
                    * (1500 * _ProjectionParams.z / 65504);
    float2 accum = float2(center.x,1);
    [unroll] for (int k=1;k<=3;++k)
    {
        float2 tap = stepUV * (k == 1 ? 1 : (k == 2 ? 2.2 : 3.5));
        [unroll] for (int j=0;j<2;++j)
        {
            float2 sampleAO = _GenericAOInput.SampleLevel(sampler_GenericLinearClamp,uv + (j == 0 ? tap : -tap),0);
            float dz = (center.y - sampleAO.y) * sharpness;
            accum += float2(sampleAO.x,1) * exp2(-k*k/18.0 - dz*dz);
        }
    }
    return float2(accum.x / accum.y,center.y);
}
float2 AOHorizontal(Varyings i) : SV_Target { return AOSpatial(i.uv,float2(_GenericHalf.z,0)); }
float2 AOVertical(Varyings i) : SV_Target { return AOSpatial(i.uv,float2(0,_GenericHalf.w)); }

float DecodeAOZ(float4 q) { return AODevice(q.y + q.z / 255); }

// 1837c200。断帧、切镜和更换相机时只打包当前帧，不用前一镜的遮蔽。
float4 AOTemporal(Varyings i) : SV_Target
{
    float2 q = _GenericAOInput.SampleLevel(sampler_GenericPointClamp,i.uv,0);
    if (q.y >= 65504) return 1;
    float depth01 = q.y / 65504;
    float device = AODevice(depth01);
    float2 packed = frac(depth01 * float2(1,255));
    packed.x -= packed.y / 255;
    float4 result = float4(q.x*q.x, packed, 0);
    if (_GenericHasHistory == 0) return result;
    float3 world = ComputeWorldSpacePosition(i.uv, device, UNITY_MATRIX_I_VP);
    float4 clip = mul(_GenericPreviousVP,float4(world,1));
    if (clip.w <= 0) return result;
    float2 prev = ProjectUV(clip);
    if (any(prev < 0) || any(prev > 1)) return result;
    float4 past = _GenericAOPrev.SampleLevel(sampler_GenericLinearClamp,prev,0);
    float old = sqrt(past.x);
    float z = depth01 * _ProjectionParams.z;
    const float t = 0.26; // cb0[140].x
    float disocclusion = saturate(z * (20*t+1) * abs(device-DecodeAOZ(past)) - 0.02);
    float radius = clamp((1 + AOFade(z)) * AOProjection() * 0.5 / z,2,512);
    float2 dir;
    sincos(AONoise(i.positionCS.xy)*PI,dir.y,dir.x);
    float2 shift = dir * _GenericHalf.zw * (2 + AOQuartile((int2)i.positionCS.xy) * radius);
    float low = min(_GenericAOPrev.SampleLevel(sampler_GenericLinearClamp,i.uv-shift,0).a,
                    _GenericAOPrev.SampleLevel(sampler_GenericLinearClamp,i.uv+shift,0).a);
    float trust = lerp(past.w,min(low,past.w),0.5+0.5*t);
    float2 moments = 0;
    [unroll] for (int k=0;k<4;++k)
    {
        float2 offset = (k<2 ? float2(1,0) : float2(0,1)) * (k%2 ? -1 : 1);
        float2 tap = _GenericAOInput.SampleLevel(sampler_GenericPointClamp,i.uv+offset*_GenericHalf.zw,0);
        float w = saturate(rcp(abs(AODevice(tap.y/65504)-device)*(1000*t+200)+0.1));
        float value = lerp(q.x,tap.x,w*w);
        moments += float2(value,value*value) * 0.25;
    }
    float sigma = sqrt(max(0,moments.y-moments.x*moments.x));
    float extent = sigma * (1.5-t)*7*(1-disocclusion)*trust;
    float2 bounds = saturate(moments.x + float2(-1,0.75)*extent);
    float farthest = max(abs(old-bounds.x),abs(old-bounds.y));
    float clipped = lerp(clamp(old,bounds.x,bounds.y),old,saturate(farthest*3.5-0.03));
    float2 motion = (i.uv-prev)*_GenericHalf.xy;
    float weight = clamp(trust*(1-saturate(0.0005*t*dot(motion,motion)))-disocclusion,0,0.96);
    float value = lerp(q.x,lerp(clipped,old,0.794),weight);
    float change = saturate(abs(value-old)*(t+0.3));
    value = lerp(value,q.x,change);
    result.x = saturate(value*value);
    result.w = max(0,min(saturate(trust+1.0/6),(1-disocclusion)*(1-disocclusion))-min(change*change,1.0/7));
    return result;
}

// b25a5a54: project the actor caster map into R, filtered GTAO into G.
float2 AOApply(Varyings i) : SV_Target
{
    float raw = _GenericHiZ.Load(int3(i.positionCS.xy,0));
    float fade = AOFade(LinearEyeDepth(raw,_ZBufferParams));
    if(raw <= 0.000001) return 1;
    float visibility=GroundShadow(ComputeWorldSpacePosition(i.uv,raw,UNITY_MATRIX_I_VP));
    if(_GenericHasAO==0 || (1-fade)*0.7 < 0.0001) return float2(visibility,1);
    float2 pos = i.uv * _GenericHalf.xy;
    float2 f = frac(pos);
    float2 uv = (floor(pos)+0.5)*_GenericHalf.zw;
    float4 spatial = float4(0.5+f.x*f.y,1-f.x,f.x,0.8);
    float2 accum = 0;
    [unroll] for (int k=0;k<4;++k)
    {
        float2 offset = k==3 ? float2(0,f.y < 0.5 ? -1 : 1) : float2(k==0 ? 0 : (k==1 ? -1 : 1),0);
        float4 sampleAO = _GenericAOPrev.SampleLevel(sampler_GenericPointClamp,uv+offset*_GenericHalf.zw,0);
        float w = saturate(rcp(32768 * abs(DecodeAOZ(sampleAO)-raw)+0.95));
        accum += float2(sqrt(sampleAO.x),1) * (w*w*spatial[k]);
    }
    float a = accum.y > 0 ? saturate(accum.x/accum.y) : 1;
    return float2(visibility,lerp(1,pow(a,lerp(1.8,1,fade)),0.7*(1-fade)));
}
#endif
