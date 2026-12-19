Shader "Hidden/GenericLive/Punctual"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        ZWrite Off ZClip Off
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        TEXTURE2D(_GenericA);
        TEXTURE2D(_GenericMOS);
        TEXTURE2D(_GenericN);
        TEXTURE2D(_GenericL);
        TEXTURE2D(_GenericAO);
        TEXTURE2D(_Gobo);
        SAMPLER(sampler_GenericLinearClamp);
        float4 _Volume, _LampPosition, _LampAxis, _LampColor, _LampAttenuation, _LampControls, _GoboSize;
        float4x4 _CookieProjection;
        TEXTURE2D_SHADOW(_LocalShadowMap);
        SAMPLER_CMP(sampler_LocalShadowMap);
        float4x4 _LocalShadowVP;
        float4 _LocalShadowParams;
        float SpotVisibility(float3 positionWS)
        {
            if(_LocalShadowParams.x<=0)return 1;
            float4 clip=mul(_LocalShadowVP,float4(positionWS,1));
            if(clip.w<=0)return 1;
            float3 uv=clip.xyz/clip.w;
            if(any(uv<=0)||any(uv>=1))return 1;
            float sum=0;
            [unroll] for(int k=0;k<4;k++)
            {
                float2 offset=float2((k&1)-.5,(k>>1)-.5)*_LocalShadowParams.y;
                sum+=.25*SAMPLE_TEXTURE2D_SHADOW(_LocalShadowMap,sampler_LocalShadowMap,float3(uv.xy+offset,uv.z));
            }
            return lerp(1,sum,_LocalShadowParams.x);
        }
        int _GenericHasAO;
        float4 Volume(float3 p:POSITION) : SV_POSITION
        {
            // 原点光 VS eda10df6；球冠 VS d12ebbd4 与 9aca171f 形变相同。
            if (_Volume.w>0 && dot(p,p)>0)
            {
                float3 center=float3(0,0,_Volume.y);
                float3 dir=normalize(p*float3(_Volume.xx,1-_Volume.y)+center);
                p=((dir-center)*_Volume.z+center)*_Volume.w;
            }
            return TransformObjectToHClip(p);
        }
        float4 Mark() : SV_Target { return 0; }
        float4 Direct(float4 screen:SV_POSITION) : SV_Target
        {
            int3 pixel=int3(screen.xy,0);
            float4 norm=_GenericN.Load(pixel);
            if ((((uint)norm.w|1u)&(((uint)_LampControls.w>>4)&255u))==0u) return 0;
            float2 uv=GetNormalizedScreenSpaceUV(screen);
            float3 p=ComputeWorldSpacePosition(uv,LoadSceneDepth(pixel.xy),UNITY_MATRIX_I_VP);
            float3 delta=_LampPosition.xyz-p;
            float d2=max(dot(delta,delta),HALF_MIN);
            float3 l=delta*rsqrt(d2);
            float angle=saturate(dot(_LampAxis.xyz,l)*_LampAttenuation.y+_LampAttenuation.z);
            float3 color=_LampColor.rgb;
            if(_GoboSize.z>0)
            {
                float4 q=mul(_CookieProjection,float4(p,1));
                float2 localUV=saturate(.5+.5*q.xy/q.w);
                float2 sampleUV=localUV*(1-_GoboSize.xy)+.5*_GoboSize.xy;
                color*=_Gobo.SampleLevel(sampler_GenericLinearClamp,sampleUV,0).rgb;
            }
            float2 ao=_GenericAO.SampleLevel(sampler_GenericLinearClamp,uv,0).rg;
            float shadow=1+max(_LampControls.y,0)*(ao.r-1);
            shadow*=SpotVisibility(p);
            float3 a=_GenericA.Load(pixel).rgb;
            float2 ms=_GenericMOS.Load(pixel).xz;
            float3 diffuse=(.96-.96*ms.x)*a;
            // 原始 t5（带 Cookie 时 t6）就是 GBuffer3，保留采样结果，不重复乘间接光色。
            color*=_GenericL.Load(pixel).rgb*(angle*angle*shadow);
            if(_LampAttenuation.w>0) return float4(diffuse*color,1); // PS209 无距离、法线和镜面
            float f=d2*_LampAttenuation.x;
            float falloff=max(0,1-f*f);
            color*=falloff*falloff/d2*(1+.25*(ao.g-1));
            float3 n=normalize(norm.xyz);
            float3 nd=diffuse;
            if (_LampControls.z>0)
            {
                float3 h=SafeNormalize(l+GetWorldSpaceNormalizeViewDir(p));
                float nh=saturate(dot(n,h)), lh=saturate(dot(l,h));
                float r=max((1-ms.y)*(1-ms.y),1.0/128);
                float den=nh*nh*(r*r-1)+1.00001;
                float spec=r*r/((4*r+2)*den*den*max(.1,lh*lh));
                nd+=(.04+ms.x*(a-.04))*spec*_LampControls.z;
            }
            float nl=dot(n,l);
            return float4(color*nd*(saturate(nl)+max(0,_LampControls.x)*saturate(.5-.5*nl)),1);
        }
        ENDHLSL
        // GPA Stencil Volume：深度失败翻转 bit 4。连同冻结演员 bit 6 一并检查，避免残留位。
        Pass
        {
            Name "StencilVolume"
            ZTest LEqual Cull Off ColorMask 0
            Stencil { Ref 32 ReadMask 96 WriteMask 16 Comp Equal ZFail Invert }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Volume
            #pragma fragment Mark
            ENDHLSL
        }
        Pass
        {
            Name "PS44_45_49_209"
            ZTest GEqual Cull Front Blend One One, Zero One
            Stencil { Ref 48 ReadMask 112 WriteMask 16 Comp Equal Pass Zero }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Volume
            #pragma fragment Direct
            ENDHLSL
        }
        // CampusDecalLight PS16 (9b7276bc), PS18 (b4361bdf). Both read
        // scene depth and the first three GBuffer targets, plus CanvasRT0.
        Pass
        {
            Name "CampusDecalLight"
            ZTest GEqual Cull Front Blend One One, Zero One
            Stencil { Ref 32 ReadMask 96 WriteMask 0 Comp Equal }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DecalVertex
            #pragma fragment DecalFragment
            TEXTURE2D(_DecalAtlas); SAMPLER(sampler_DecalAtlas);
            float4 _DecalOrigin,_DecalArea,_DecalRadiance,_DecalUV;
            float4 DecalVertex(float3 p:POSITION):SV_POSITION {return TransformObjectToHClip(p);}
            float4 DecalFragment(float4 screen:SV_POSITION):SV_Target
            {
                int3 pixel=int3(screen.xy,0);
                float3 p=ComputeWorldSpacePosition(GetNormalizedScreenSpaceUV(screen),LoadSceneDepth(pixel.xy),UNITY_MATRIX_I_VP);
                float3 delta=_DecalOrigin.xyz-p;
                float2 atlas=_DecalUV.zw;
                float edge=1;
                if(_DecalArea.w<.5)
                {
                    // The captured box basis is (right,-forward,up).
                    // The Unity cube submitted here uses (right,up,forward).
                    float3 q=TransformWorldToObject(p);
                    float2 span=lerp(_DecalArea.xy,1,q.z+.5);
                    float2 projected=q.xy/max(span,HALF_MIN);
                    float extent=max(abs(projected.x),abs(projected.y));
                    clip(.5-max(abs(q.z),extent));
                    edge=saturate(1-2*extent);
                    atlas+=projected*float2(-1,1)*_DecalUV.xy;
                    float2 anchor=q.xy*lerp(_DecalArea.xy,1,.5-q.z)*float2(1,_DecalArea.y);
                    delta+=mul((float3x3)GetObjectToWorldMatrix(),float3(anchor,0));
                }
                float d2=max(dot(delta,delta),HALF_MIN);
                float f=d2*_DecalOrigin.w;
                clip(1-f);
                float fade=max(0,1-f*f);
                float3 l=delta*rsqrt(d2), n=normalize(_GenericN.Load(pixel).xyz);
                float3 a=_GenericA.Load(pixel).rgb;
                float2 ms=_GenericMOS.Load(pixel).xz;
                float3 brdf=(.96-.96*ms.x)*a;
                if(_DecalArea.z>.5)
                {
                    float3 h=SafeNormalize(l+GetWorldSpaceNormalizeViewDir(p));
                    float nh=saturate(dot(n,h)), lh=saturate(dot(l,h));
                    float r=max((1-ms.y)*(1-ms.y),1.0/128);
                    float den=nh*nh*(r*r-1)+1.00001;
                    brdf+=(.04+ms.x*(a-.04))*(r*r/((4*r+2)*den*den*max(.1,lh*lh)));
                }
                float3 color=_DecalRadiance.rgb;
                if(_DecalRadiance.w<.5)color*=_DecalAtlas.Sample(sampler_DecalAtlas,atlas).rgb;
                return float4(brdf*color*(saturate(dot(n,l))*edge*fade*fade/d2),1);
            }
            ENDHLSL
        }
    }
}
