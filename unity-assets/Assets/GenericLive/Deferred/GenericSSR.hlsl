#ifndef GENERIC_LIVE_SSR
#define GENERIC_LIVE_SSR
// 以半分辨率链代替原程序的打包矩形；取样格点和每级尺寸来自 B 1573aef CB1[4..18]。
Texture2D<float> _GenericHiZ;
TEXTURE2D(_GenericGeometry);
SAMPLER(sampler_GenericGeometry);
TEXTURE2D(_GenericTrace);
TEXTURE2D(_GenericRadiance);
TEXTURE2D(_GenericResolved);
TEXTURE2D(_GenericHistory);
TEXTURE2D(_GenericBlurInput);
TEXTURE2D(_GenericReflection);
float4 _GenericHalf, _GenericTaps;
float4x4 _GenericPreviousVP;
int _GenericMaxDepthMip, _GenericSrcMip, _GenericHasHistory;

float4 HalfDepth(Varyings i) : SV_Target
{
    // ebcc2543, pass 11: threadId << 1, one source load. Reduction starts on the next mip.
    return LoadSceneDepth(uint2(i.positionCS.xy) * 2u).xxxx;
}

float4 ReduceDepth(Varyings i) : SV_Target
{
    uint2 p = uint2(i.positionCS.xy) * 2;
    uint2 end = max(1u, (uint2)_GenericHalf.xy >> _GenericSrcMip) - 1u;
    float a = _GenericHiZ.Load(int3(p, _GenericSrcMip));
    float b = _GenericHiZ.Load(int3(min(p + uint2(1,0), end), _GenericSrcMip));
    float c = _GenericHiZ.Load(int3(min(p + uint2(0,1), end), _GenericSrcMip));
    float d = _GenericHiZ.Load(int3(min(p + 1, end), _GenericSrcMip));
    return max(max(a,b), max(c,d)).xxxx;
}

float2 ProjectUV(float4 pos)
{
    return pos.xy / pos.w * float2(0.5, -0.5) + 0.5;
}

// 1573aef Trace SSR。反向深度，首步移至相邻深度格中心，越格后提升层级，命中时下降。
float4 TraceReflection(Varyings i) : SV_Target
{
    float2 uv = i.uv;
    // 1573aef5 samples the normal and flags by UV independently of the reduced depth.
    float4 info = _GenericGeometry.SampleLevel(sampler_GenericGeometry, uv, 0);
    if (((uint)(info.a * 255.5) & 1u) == 0) return 0;
    float3 n = floor(normalize(2 * info.xyz - 1) * 255) / 255;
    float depth = _GenericHiZ.Load(int3(i.positionCS.xy, 0));
    float3 p = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
    float nv = dot(GetWorldSpaceNormalizeViewDir(p), n);
    if (nv <= 0 || nv > 0.75) return 0;
    float3 ray = reflect(normalize(p - _WorldSpaceCameraPos), n);
    float4 q = TransformWorldToHClip(p + ray * 10);
    if (q.w == 0) return 0;
    float3 start = float3(uv, depth);
    float3 delta = q.xyz / abs(q.w) * float3(0.5, -0.5, 1) + float3(0.5,0.5,0) - start;
    if (delta.z == 0 || all(delta.xy == 0)) return 0;
    float3 dir = normalize(delta);
    float3 planes = step(0, dir);
    float3 distances = (planes - start) / dir;
    float3 segment = dir * min(distances.x, min(distances.y, distances.z));
    if (segment.z == 0) return 0;
    float endDepth = start.z + segment.z;
    bool towardEye = dir.z > 0;
    float2 halfPixel = (planes.xy - 0.5) * _GenericHalf.zw;
    float2 next = (floor(uv * _GenericHalf.xy) + planes.xy) * _GenericHalf.zw + halfPixel;
    float2 t = (next - uv) / segment.xy;
    float3 pointOnRay = start + min(t.x, t.y) * segment;
    int mip = 0;
    bool hit = false;
    [loop] for (int iteration = 0; iteration < 96; ++iteration)
    {
        if (towardEye ? pointOnRay.z > endDepth : pointOnRay.z < endDepth) break;
        if (any(pointOnRay.xy < 0) || any(pointOnRay.xy >= 1)) break;
        float2 size = (float2)max(1u, ((uint2)_GenericHalf.xy >> mip));
        float2 cell = floor(pointOnRay.xy * size);
        float z = _GenericHiZ.Load(int3(cell, mip));
        bool behind = z < pointOnRay.z;
        float3 intersect = !towardEye && behind
            ? start + segment * ((z - start.z) / segment.z)
            : pointOnRay;
        bool advance = (mip == 0 && z - pointOnRay.z > 0.0001) || (towardEye && behind)
                     || any(floor(intersect.xy * size) != cell);
        if (advance)
        {
            float2 boundary = (cell + planes.xy) / size + halfPixel * 0.015625;
            t = (boundary - uv) / segment.xy;
            pointOnRay = start + min(t.x, t.y) * segment;
            mip = min(_GenericMaxDepthMip, mip + 1);
        }
        else
        {
            pointOnRay = intersect;
            if (mip == 0) { hit = true; break; }
            --mip;
        }
    }
    float w = hit ? saturate(pointOnRay.z * 204.081635 - 0.020408) * saturate((0.75 - nv) * 6.666667) : 0;
    return float4(pointOnRay.xy, w, 0);
}

// Original f182a38d and bae8f222, cb0[88..95]. Reconstruct with the raster
// inverse VP, but compute motion using two unjittered view projections.
float4x4 _SSRStableVP, _SSRLastStableVP;
float4 _SSRHistoryOffset;
float2 PreviousUV(float2 uv, float z)
{
    float4 world=float4(ComputeWorldSpacePosition(uv,z,UNITY_MATRIX_I_VP),1);
    float4 prev=mul(_SSRLastStableVP,world);
    float4 now=mul(_SSRStableVP,world);
    if(prev.w<=0 || now.w<=0)return -1;
    return uv + (prev.xy/prev.w-now.xy/now.w)*float2(0.5,-0.5);
}

// f182a38d Resolve Reflection。历史不连续时用当前颜色，未命中像素绝不沿用之前的反射。
float4 ResolveReflection(Varyings i) : SV_Target
{
    float4 hit = _GenericTrace.Load(int3(i.positionCS.xy, 0));
    if (hit.w > 0) return hit;
    if (hit.z < 0.001) return 0;
    float2 uv = hit.xy;
    if (_GenericHasHistory != 0)
    {
        float z = _GenericHiZ.Load(int3(uv * _GenericHalf.xy, 0));
        uv = PreviousUV(uv, z);
    }
    float edge = max(abs(uv.x - 0.5), abs(uv.y - 0.5));
    if (edge > 0.49) return 0;
    return float4(_GenericRadiance.SampleLevel(sampler_GenericLinearClamp, uv, 0).rgb,
                  hit.z * (1 - saturate(edge * 10 - 4)));
}

// bae8f222 Taa Reflection。b0[155].w 四帧同为 0.05，历史先按当前十字邻域钳制。
float4 TaaReflection(Varyings i) : SV_Target
{
    float4 current = _GenericResolved.Load(int3(i.positionCS.xy, 0));
    if (_GenericHasHistory == 0) return current;
    float z = _GenericHiZ.Load(int3(i.positionCS.xy, 0));
    // Only the reflection history sample includes cb0[155].xy.
    float2 previous = PreviousUV(i.uv, z) + _SSRHistoryOffset.xy;
    if (any(abs(previous - 0.5) > 0.5)) return current;
    float4 old = _GenericHistory.SampleLevel(sampler_GenericLinearClamp, previous, 0);
    float2 dx = float2(_GenericHalf.z, 0), dy = float2(0, _GenericHalf.w);
    float4 n = _GenericResolved.SampleLevel(sampler_GenericLinearClamp, i.uv - dy, 0);
    float4 w = _GenericResolved.SampleLevel(sampler_GenericLinearClamp, i.uv - dx, 0);
    float4 e = _GenericResolved.SampleLevel(sampler_GenericLinearClamp, i.uv + dx, 0);
    float4 s = _GenericResolved.SampleLevel(sampler_GenericLinearClamp, i.uv + dy, 0);
    float4 lo = min(min(min(current,n),w),min(e,s));
    float4 hi = max(max(max(current,n),w),max(e,s));
    return max(0, lerp(clamp(old, lo, hi), current, 0.05));
}

// 78ed1b3e Blur Reflection，两级各先纵后横。
float4 BlurReflection(Varyings i) : SV_Target
{
    float4 c = _GenericBlurInput.SampleLevel(sampler_GenericLinearClamp, i.uv, _GenericSrcMip);
    float4 a = _GenericBlurInput.SampleLevel(sampler_GenericLinearClamp, i.uv + _GenericTaps.xy, _GenericSrcMip)
             + _GenericBlurInput.SampleLevel(sampler_GenericLinearClamp, i.uv - _GenericTaps.xy, _GenericSrcMip);
    float4 b = _GenericBlurInput.SampleLevel(sampler_GenericLinearClamp, i.uv + _GenericTaps.zw, _GenericSrcMip)
             + _GenericBlurInput.SampleLevel(sampler_GenericLinearClamp, i.uv - _GenericTaps.zw, _GenericSrcMip);
    return 0.227027 * c + 0.316216 * a + 0.070270 * b;
}
#endif
