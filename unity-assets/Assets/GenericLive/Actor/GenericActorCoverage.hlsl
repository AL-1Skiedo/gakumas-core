#ifndef GENERIC_ACTOR_COVERAGE_INCLUDED
#define GENERIC_ACTOR_COVERAGE_INCLUDED
// Keep projected coverage identical in the visible and depth-equal velocity passes.
float ActorSurfaceAlpha(float baseAlpha,float multiplier,float cutoff)
{
    float a=baseAlpha*multiplier;
    #if defined(_ALPHATEST_ON)
        clip(a-cutoff);
    #endif
    return a;
}
float3 ActorOutlinePosition(float3 p,float3 tangent,float4 packedColor,float3 world,float3 eye,float4 fade,out float depth)
{
    float hi=floor(packedColor.z*15.9375+0.03125);
    float lo=packedColor.z*255.0-16.0*hi;
    depth=hi*6.66666747e-5;
    float dist=length(world-eye);
    float w=0.01*lerp(fade.x,fade.y,saturate(dist*fade.z*fade.w));
    return p+tangent*(w*(lo*(1.0/15.0)));
}
        float2 GenericScreenVelocity(float4 now, float4 prev)
        {
            // 64e42659 / 95c5f129 / 4b12edfc。前后帧均为未抖动 VP，光栅覆盖仍取抖动 VP。
            if (prev.w<=0 || now.w<=0) return float2(2,2); // 强制落到历史采样域外。
            return (now.xy/now.w-prev.xy/prev.w)*float2(0.5,-0.5);
        }

#ifdef GENERIC_ACTOR_VELOCITY
StructuredBuffer<float3> _TaaPositions;
StructuredBuffer<float4> _TaaTangents;
float4x4 _TaaPreviousObject, _TaaCurrentVP, _TaaPreviousVP;
float4 _TaaPreviousEye, _TaaPreviousFade, _CameraPos, _OutlineDistFade;
float _TaaObjectFlags;
TEXTURE2D(_BaseMap);
SAMPLER(sampler_BaseMap);
float4 _MultiplyColor;
float _Cutoff;
struct ActorMotionVertex
{
    float3 position:POSITION;
    float4 tangent:TANGENT;
    float4 color:COLOR;
    float2 uv:TEXCOORD0;
    uint id:SV_VertexID;
};
struct ActorMotionInfo
{
    float4 pos:SV_POSITION;
    float4 current:TEXCOORD0;
    float4 previous:TEXCOORD1;
    float2 uv:TEXCOORD2;
};
ActorMotionInfo ActorVelocityVertex(ActorMotionVertex v)
{
    ActorMotionInfo o;
    float3 previous=_TaaPositions[v.id];
    float3 current=v.position;
    float depth=0;
    #if defined(GENERIC_OUTLINE_VELOCITY)
        float previousDepth;
        previous=ActorOutlinePosition(previous,_TaaTangents[v.id].xyz,v.color,
            mul(_TaaPreviousObject,float4(previous,1)).xyz,_TaaPreviousEye.xyz,_TaaPreviousFade,previousDepth);
        current=ActorOutlinePosition(current,v.tangent.xyz,v.color,TransformObjectToWorld(current),
            _CameraPos.xyz,_OutlineDistFade,depth);
    #endif
    float3 ws=TransformObjectToWorld(current);
    o.pos=TransformWorldToHClip(ws);
    o.pos.z-=depth;
    o.current=mul(_TaaCurrentVP,float4(ws,1));
    o.previous=mul(_TaaPreviousVP,mul(_TaaPreviousObject,float4(previous,1)));
    o.uv=v.uv;
    return o;
}
float4 ActorVelocityFragment(ActorMotionInfo i):SV_Target
{
    #if defined(_ALPHATEST_ON) && !defined(GENERIC_OUTLINE_VELOCITY)
        ActorSurfaceAlpha(SAMPLE_TEXTURE2D_BIAS(_BaseMap,sampler_BaseMap,i.uv,-1.0).a,_MultiplyColor.a,_Cutoff);
    #endif
    return float4(GenericScreenVelocity(i.current,i.previous),sqrt(saturate(i.pos.z))*16376.0,_TaaObjectFlags);
}
#endif
#endif
