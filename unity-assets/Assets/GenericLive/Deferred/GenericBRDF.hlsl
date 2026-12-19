#ifndef GENERIC_LIVE_BRDF
#define GENERIC_LIVE_BRDF

// B.programs 3a9b29d/283e162（PS548、PS464）共享的镜面和原生 Cube 解码。
float3 GenericSpecular(float3 A, float m, float s, float ndv)
{
    float r = 1 - s;
    float r2 = max(r * r, 1.0 / 128);
    float3 f0 = 0.04 + m * (A - 0.04);
    float g = saturate(1 + s - 0.96 * (1 - m));
    float edge = 1 - saturate(ndv);
    edge *= edge;
    return lerp(f0, g.xxx, edge * edge) / (1 + r2 * r2);
}

float GenericMip(float r)
{
    return r * (1.7 - 0.7 * r);
}

float3 GenericDecode(float4 q, float4 h)
{
    return q.rgb * h.x * pow(max(0, 1 + h.w * (q.a - 1)), h.y);
}
#endif
