Shader "Hidden/GenericLive/Forward"
{
    Properties
    {
        _BaseMap ("Base", 2D) = "white" {}
        _BumpMap ("AG normal", 2D) = "bump" {}
        _DefMap ("Def", 2D) = "white" {}
        _LocalReflectionTexture ("Local reflection", Cube) = "black" {}
        _LocalReflectionTexture_HDR ("Native HDR", Vector) = (1,1,0,0)
        _BaseColor ("Base", Color) = (1,1,1,1)
        [HDR] _EmissionColor ("Emission", Color) = (0,0,0,1)
        _BumpScale ("Normal scale", Float) = 1
        _DefValue ("Def RGBA", Vector) = (1,1,1,1)
        _Tiling ("UV tiling", Vector) = (1,1,0,0)
        _Offset ("UV offset", Vector) = (0,0,0,0)
        _EmissionAlbedoScale ("Emission albedo", Float) = 0
        _Cutoff ("Cutoff", Float) = 0.5
        _Cull ("Cull", Float) = 2
        _SrcBlend ("Source", Float) = 1
        _DstBlend ("Destination", Float) = 10
        _AlphaSrcBlend ("Alpha source", Float) = 0
        _AlphaDstBlend ("Alpha destination", Float) = 10
        _ZWrite ("Depth write", Float) = 0
        [PerRendererData] _GenericLightmap ("Lightmap", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "GenericBRDF.hlsl"
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
        TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
        TEXTURE2D(_DefMap); SAMPLER(sampler_DefMap);
        TEXTURE2D(_GenericLightmap); SAMPLER(sampler_GenericLightmap);
        TEXTURECUBE(_LocalReflectionTexture); SAMPLER(sampler_LocalReflectionTexture);
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseColor, _EmissionColor, _DefValue, _Tiling, _Offset, _LocalReflectionTexture_HDR;
            float _BumpScale, _EmissionAlbedoScale, _Cutoff;
        CBUFFER_END
        float4 _GenericIndirect;
        float4 _GenericLayerWords;
        float4 _GenericLightmapST;
        float4 _GenericSHAr, _GenericSHAg, _GenericSHAb, _GenericSHBr, _GenericSHBg, _GenericSHBb, _GenericSHC;

        struct Vertex
        {
            float3 positionOS : POSITION;
            float3 normalOS : NORMAL;
            float4 tangentOS : TANGENT;
            float2 uv : TEXCOORD0;
            float2 uv1 : TEXCOORD1;
        };
        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uvLM : TEXCOORD0;
            float4 tangentWS : TEXCOORD1;
            float2 uv : TEXCOORD2;
            float3 positionWS : TEXCOORD3;
            float3 normalWS : TEXCOORD4;
        };
        Varyings Vert(Vertex v)
        {
            Varyings o;
            o.positionWS = TransformObjectToWorld(v.positionOS);
            o.positionCS = TransformWorldToHClip(o.positionWS);
            o.normalWS = TransformObjectToWorldNormal(v.normalOS);
            o.tangentWS = float4(TransformObjectToWorldDir(v.tangentOS.xyz), v.tangentOS.w);
            o.uv = v.uv;
            o.uvLM = v.uv1 * _GenericLightmapST.xy + _GenericLightmapST.zw;
            return o;
        }
        float3 PackedSH(float3 n)
        {
            float4 p = float4(n, 1);
            float4 b = n.xyzz * n.yzzx;
            float3 linearSH = float3(dot(p, _GenericSHAr), dot(p, _GenericSHAg), dot(p, _GenericSHAb));
            float3 quadratic = float3(dot(b, _GenericSHBr), dot(b, _GenericSHBg), dot(b, _GenericSHBb));
            return max(0, linearSH + (quadratic + _GenericSHC.rgb * (n.x * n.x - n.y * n.y)));
        }
        TEXTURE2D(_GenericProbeAtlas);
        TEXTURECUBE(_GenericSky);
        SAMPLER(sampler_GenericLinearClamp);
        SAMPLER(sampler_GenericPointClamp);
        SAMPLER(sampler_GenericTrilinearClamp);

        float4 _GenericProbeUpper[64], _GenericProbeLower[64], _GenericProbeCenter[64], _GenericProbeST[448];
        int _GenericProbeCount, _GenericHasSky, _GenericHasAO;

        float2 Octahedral(float3 r)
        {
            float3 projected = r / max(0.000001, dot(abs(r), float3(1,1,1)));
            float2 signXY = float2(projected.x >= 0 ? 1 : -1, projected.y >= 0 ? 1 : -1);
            float2 oct = projected.xy + signXY * saturate(-projected.z);
            return saturate(oct * 0.5 + 0.5);
        }

        float3 ProbeSample(int tile, float2 oct)
        {
            float4 st = _GenericProbeST[tile];
            return _GenericProbeAtlas.SampleLevel(sampler_GenericLinearClamp, oct * st.xy + st.zw, 0).rgb;
        }

        // PS464。用相机当前场馆的盒子逐个测试，盒外权重为零，无需复用原 GPU 的簇索引。
        float3 EnvironmentLight(float3 p, float3 r, float lod)
        {
            float total = 0;
            float3 env = 0;
            [loop] for (int j = 0; j < _GenericProbeCount && total < 0.99; ++j)
            {
                float4 upper = _GenericProbeUpper[j];
                float3 lower = _GenericProbeLower[j].xyz;
                float3 margin = min(upper.xyz - p, p - lower);
                float edge = min(margin.x, min(margin.y, margin.z));
                if (edge < 0) continue;
                float weight = min(1 - total, upper.w > 0 ? saturate(edge / upper.w) : 1);
                float4 center = _GenericProbeCenter[j];
                float3 dir = r;
                if (center.w > 0)
                {
                    float3 plane = float3(r.x > 0 ? upper.x : lower.x, r.y > 0 ? upper.y : lower.y,
                                          r.z > 0 ? upper.z : lower.z);
                    float3 distanceToPlane = (plane - p) / r;
                    dir = p - center.xyz + r * min(distanceToPlane.x, min(distanceToPlane.y, distanceToPlane.z));
                }
                float2 oct = Octahedral(dir);
                int last = (int)abs(center.w) - 1;
                float level = min(lod, last);
                int lo = (int)floor(level);
                int hi = min(last, lo + 1);
                env += weight * lerp(ProbeSample(7 * j + lo, oct), ProbeSample(7 * j + hi, oct), frac(level));
                total += weight;
            }
            if (total < 0.99 && _GenericHasSky != 0)
            {
                float4 q = _GenericSky.SampleLevel(sampler_GenericTrilinearClamp, r, lod);
                // PS464 b0[3] 原生 BC6H，无 RGBM 包装。
                env += (1 - total) * GenericDecode(q, float4(1,1,0,0));
            }
            return env;
        }


        // P5261 2275791965, PS1aeb7767 b0[134..137]. The opaque fog pass has already run.
        float4 _GenericForwardFog, _GenericForwardFogColor, _GenericForwardSphere, _GenericForwardSphereColor;
        float3 ForwardFog(float3 rgb,float3 p,float deviceDepth)
        {
            float4 f=0;
            if(_GenericForwardFog.x>0)
            {
                float z=LinearEyeDepth(deviceDepth,_ZBufferParams);
                float amount=max(0,1-exp(-z*_GenericForwardFog.x))*max(deviceDepth==0?0:1,_GenericForwardFog.y);
                f=float4(amount*_GenericForwardFogColor.rgb,min(amount,_GenericForwardFogColor.a));
            }
            if(_GenericForwardFog.z>0 && _GenericForwardSphere.w>0)
            {
                float3 ray=p-GetCameraPositionWS();
                float3 origin=(GetCameraPositionWS()-_GenericForwardSphere.xyz)/_GenericForwardSphere.w;
                float b=dot(SafeNormalize(ray),origin);
                float c=dot(origin,origin)-1;
                float d=b*b-c;
                float r=sqrt(max(d,0));
                float lo=max(0,-r-b);
                float hi=min(length(ray)/_GenericForwardSphere.w,r-b);
                if(d>=0 && hi>lo)
                {
                    float integral=lo*(c+lo*(b+lo/3))-hi*(c+hi*(b+hi/3));
                    float density=0.75*integral*_GenericForwardFog.z;
                    f+=float4(density*_GenericForwardSphereColor.rgb,min(density,_GenericForwardSphereColor.a));
                }
            }
            return lerp(rgb,f.rgb,saturate(f.a));
        }
        // P5261 2275791965 PS1aeb7767 CB1. Active environmental lights in this capture use
        // flags 16 (SH modulated) or 17 (SH modulated emission). No cookie SRV in the forward pass.
        int _GenericForwardCount;
        float4 _GenericForwardPosition[256],_GenericForwardAxis[256],_GenericForwardColor[256];
        float4 _GenericForwardAttenuation[256],_GenericForwardControls[256];
        float3 ForwardLights(float3 p,float3 n,float3 v,float3 diffuse,float3 f0,float smoothness,float3 sh)
        {
            float3 sum=0;
            float rough=max((1-smoothness)*(1-smoothness),1.0/128);
            float r2=rough*rough;
            [loop] for(int j=0;j<_GenericForwardCount;j++)
            {
                float3 delta=_GenericForwardPosition[j].xyz-p;
                float d2=max(dot(delta,delta),HALF_MIN);
                float4 attenuation=_GenericForwardAttenuation[j];
                float range=d2*attenuation.x;
                // Spatial bound from the light volume, without the source screen-space cluster list.
                if(range>1)continue;
                float3 l=delta*rsqrt(d2);
                float cone=saturate(dot(_GenericForwardAxis[j].xyz,l)*attenuation.y+attenuation.z);
                float3 radiance=_GenericForwardColor[j].rgb*(cone*cone);
                if(attenuation.w>0)
                {
                    sum+=radiance*(diffuse*sh);
                    continue;
                }
                float4 controls=_GenericForwardControls[j];
                float falloff=max(0,1-range*range);
                radiance*=falloff*falloff/d2;
                float3 brdf=diffuse*sh;
                if(controls.z>0)
                {
                    float3 h=SafeNormalize(l+v);
                    float nh=saturate(dot(n,h)),lh=saturate(dot(l,h));
                    float d=nh*nh*(r2-1)+1.00001;
                    float spec=r2/((4*rough+2)*d*d*max(0.1,lh*lh));
                    brdf+=f0*sh*(spec*controls.z);
                }
                float nl=dot(n,l);
                float3 light=brdf*radiance*(saturate(nl)+max(0,controls.x)*saturate(0.5-0.5*nl));
                sum+=clamp(light,0,100);
            }
            return sum;
        }
        // SH + probes + emission, alpha-premultiplied output. No deferred MRT for transparent glass.
        float4 ForwardColor(Varyings i):SV_Target
        {
            float2 uv=i.uv*_Tiling.xy+_Offset.xy;
            float4 a=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,uv)*_BaseColor;
            float4 mask=SAMPLE_TEXTURE2D(_DefMap,sampler_DefMap,uv)*_DefValue;
            float4 ag=SAMPLE_TEXTURE2D(_BumpMap,sampler_BumpMap,uv);
            float2 xy=2*float2(ag.r*ag.a,ag.g)-1;
            float z=lerp(1,sqrt(1-saturate(dot(xy,xy))),saturate(_BumpScale));
            float3 bitangent=(i.tangentWS.w>0?1:-1)*GetOddNegativeScale()*cross(i.normalWS,i.tangentWS.xyz);
            float3 n=normalize(z*i.normalWS+_BumpScale*(xy.x*i.tangentWS.xyz+xy.y*bitangent));
            float3 v=GetWorldSpaceNormalizeViewDir(i.positionWS);
            float metallic=saturate(mask.r), smoothness=saturate(mask.a);
            float alpha=saturate(a.a);
            float3 diffuse=0.96*(1-metallic)*a.rgb*alpha;
            float3 reflected=EnvironmentLight(i.positionWS,reflect(-v,n),6*GenericMip(1-smoothness));
            float3 spec=GenericSpecular(a.rgb,metallic,smoothness,dot(n,v));
            float3 sh=PackedSH(n);
            float3 color=(diffuse*sh*(diffuse+mask.b*(1-diffuse))+mask.b*spec*reflected)*_GenericIndirect.rgb;
            color+=ForwardLights(i.positionWS,n,v,diffuse,0.04+metallic*(a.rgb-0.04),smoothness,sh);
            color+=max(0,mask.g-0.02)*_EmissionColor.rgb*(1+_EmissionAlbedoScale*(a.rgb-1));
            return float4(ForwardFog(color,i.positionWS,i.positionCS.z)*alpha,alpha);
        }
        ENDHLSL
        Pass
        {
            Name "Universal Forward"
            Tags { "LightMode"="GenericForward" }
            ZWrite [_ZWrite] ZTest LEqual Cull [_Cull]
            Blend [_SrcBlend] [_DstBlend], [_AlphaSrcBlend] [_AlphaDstBlend]
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment ForwardColor
            ENDHLSL
        }
    }
}
