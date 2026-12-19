#ifndef GENERIC_VENUE_PROJECTORS
#define GENERIC_VENUE_PROJECTORS
// Only baked receivers participate. The zero default keeps the unconfigured path inert.
float _VenueVolumeCount;
float4x4 _VenueInverse[256];
float4 _VenueUV[256],_VenueTint[256],_VenueEmission[256],_VenueSurface[256],_VenueBlend[256],_VenueState[256];
TEXTURE2D(_VenueColor0); TEXTURE2D(_VenueNormal0); TEXTURE2D(_VenueDef0);
TEXTURE2D(_VenueColor1); TEXTURE2D(_VenueNormal1); TEXTURE2D(_VenueDef1);
TEXTURE2D(_VenueColor2); TEXTURE2D(_VenueNormal2); TEXTURE2D(_VenueDef2);
TEXTURE2D(_VenueColor3); TEXTURE2D(_VenueNormal3); TEXTURE2D(_VenueDef3);
TEXTURE2D(_VenueColor4); TEXTURE2D(_VenueNormal4); TEXTURE2D(_VenueDef4);
TEXTURE2D(_VenueColor5); TEXTURE2D(_VenueNormal5); TEXTURE2D(_VenueDef5);
TEXTURE2D(_VenueColor6); TEXTURE2D(_VenueNormal6); TEXTURE2D(_VenueDef6);
TEXTURE2D(_VenueColor7); TEXTURE2D(_VenueNormal7); TEXTURE2D(_VenueDef7);
SAMPLER(sampler_VenueColor0);
#define VENUE_SAMPLE(T) T.SampleGrad(sampler_VenueColor0,uv,gx,gy)
#define VENUE_TEXTURE(T) (slot==0?VENUE_SAMPLE(T##0):slot==1?VENUE_SAMPLE(T##1):slot==2?VENUE_SAMPLE(T##2):slot==3?VENUE_SAMPLE(T##3):slot==4?VENUE_SAMPLE(T##4):slot==5?VENUE_SAMPLE(T##5):slot==6?VENUE_SAMPLE(T##6):VENUE_SAMPLE(T##7))
float3 ApplyVenueDecals(float3 world,uint layer,inout float3 albedo,inout float4 def,inout float3 n)
{
    float3 emission=0;
    float3 dx=ddx(world),dy=ddy(world);
    [loop] for(int i=0;i<(int)_VenueVolumeCount;i++)
    {
        float4 settings=_VenueState[i];
        uint mask=(uint)settings.z|((uint)settings.w<<16);
        if(settings.x<=0||(mask&layer)==0)continue;
        float4x4 inv=_VenueInverse[i];
        float3 q=mul(inv,float4(world,1)).xyz;
        if(any(abs(q)>0.5))continue;
        int slot=(int)settings.y;
        float4 st=_VenueUV[i];
        float2 uv=(q.xy+0.5)*st.xy+st.zw;
        float2 gx=mul((float3x3)inv,dx).xy*st.xy,gy=mul((float3x3)inv,dy).xy*st.xy;
        // Environment/Decal/MAOS writes only GBuffer1.rgb (metal, occlusion, smoothness).
        if (_VenueBlend[i].w > 0.5)
        {
            float4 maos = VENUE_TEXTURE(_VenueDef) * _VenueSurface[i];
            float alpha = maos.a * _VenueBlend[i].y * saturate(settings.x);
            maos.rb = saturate(maos.rb);
            def.rba = lerp(def.rba, maos.rgb, alpha);
            continue;
        }
        float4 c=VENUE_TEXTURE(_VenueColor)*_VenueTint[i];
        float a=saturate(c.a*settings.x);
        albedo=lerp(albedo,c.rgb,a);
        emission=lerp(emission,c.rgb*_VenueEmission[i].rgb,a);
        float3 weights=_VenueBlend[i].xyz;
        if(weights.y>0)def=lerp(def,VENUE_TEXTURE(_VenueDef)*_VenueSurface[i],a*weights.y);
        if(weights.x>0)
        {
            float4 ag=VENUE_TEXTURE(_VenueNormal);
            float2 xy=(float2(ag.r*ag.a,ag.g)*2-1)*weights.z;
            float3 normal=normalize(inv[0].xyz)*xy.x+normalize(inv[1].xyz)*xy.y-normalize(inv[2].xyz)*sqrt(saturate(1-dot(xy,xy)));
            n=normalize(lerp(n,normal,a*weights.x));
        }
    }
    return emission;
}
#undef VENUE_SAMPLE
#undef VENUE_TEXTURE
#endif
