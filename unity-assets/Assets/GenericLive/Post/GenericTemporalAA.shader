Shader "Hidden/GenericLive/TemporalAA"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always Blend Off
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

        struct Screen { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        Screen Fullscreen(uint id:SV_VertexID)
        {
            Screen o;
            o.pos=GetFullScreenTriangleVertexPosition(id);
            o.uv=GetFullScreenTriangleTexCoord(id);
            return o;
        }
        float4x4 _TaaPreviousVP, _TaaCurrentVP, _TaaPreviousObject;
        float _TaaObjectFlags;
        Texture2D<uint> _GenericLayers;
        StructuredBuffer<float3> _TaaPositions;
        #include "../Actor/GenericActorCoverage.hlsl"
        float4 CameraMotion(Screen i):SV_Target
        {
            uint2 pixel=(uint2)i.pos.xy;
            float raw=LoadSceneDepth(pixel);
            float3 world=ComputeWorldSpacePosition(i.uv,raw,UNITY_MATRIX_I_VP);
            float2 velocity=GenericScreenVelocity(mul(_TaaCurrentVP,float4(world,1)),mul(_TaaPreviousVP,float4(world,1)));
            uint flags=(_GenericLayers.Load(int3(pixel,0))>>4u)&255u;
            return float4(velocity,sqrt(saturate(raw))*16376.0,flags);
        }
        struct ObjectInfo
        {
            float4 pos : SV_POSITION;
            float4 now : TEXCOORD0;
            float4 prev : TEXCOORD1;
        };
        ObjectInfo ProjectPair(float3 position,float3 previous)
        {
            ObjectInfo o;
            float4 ws=float4(TransformObjectToWorld(position),1);
            o.pos=TransformWorldToHClip(ws.xyz);
            o.now=mul(_TaaCurrentVP,ws);
            o.prev=mul(_TaaPreviousVP,mul(_TaaPreviousObject,float4(previous,1)));
            return o;
        }
        ObjectInfo Rigid(float3 position:POSITION) { return ProjectPair(position,position); }
        ObjectInfo Skinned(float3 position:POSITION,uint id:SV_VertexID) { return ProjectPair(position,_TaaPositions[id]); }
        float4 ObjectMotion(ObjectInfo i):SV_Target
        {
            return float4(GenericScreenVelocity(i.now,i.prev),sqrt(saturate(i.pos.z))*16376.0,_TaaObjectFlags);
        }
        Texture2D<float4> _TaaCurrent, _TaaAdditional, _TaaHistory;
        SamplerState sampler_TaaPointClamp, sampler_TaaLinearClamp;
        float4 _TaaTexel, _TaaParams, _TaaJitter;

        // c5783a18。两次 gather4 的遍历顺序决定深度相等时的选点，右下组同深度优先。
        float2 DilatedVelocity(float2 uv)
        {
            float2 texel=_TaaTexel.xy;
            float4 a=_TaaAdditional.GatherBlue(sampler_TaaLinearClamp,uv-0.5*texel);
            float4 b=_TaaAdditional.GatherBlue(sampler_TaaLinearClamp,uv+0.5*texel);
            float3 m=a.x>0 ? float3(a.x,-1,0) : 0;
            if (a.y>m.x) m=float3(a.y,0,0);
            if (a.z>m.x) m=float3(a.z,0,-1);
            if (a.w>m.x) m=float3(a.w,-1,-1);
            float3 n=b.x>0 ? float3(b.x,0,1) : 0;
            if (b.y>n.x) n=float3(b.y,1,1);
            if (b.z>n.x) n=float3(b.z,1,0);
            if (b.w>n.x) n=float3(b.w,0,0);
            float2 offset=m.x>n.x ? m.yz : n.yz;
            return _TaaAdditional.SampleLevel(sampler_TaaLinearClamp,uv+texel*offset,0).xy;
        }
        float3 CurrentSample(float2 uv)
        {
            return _TaaCurrent.SampleLevel(sampler_TaaPointClamp,uv,0).rgb;
        }
        void Tap(float2 uv,inout float3 sum,inout float3 squares,inout float3 lo,inout float3 hi)
        {
            float3 c=CurrentSample(uv);
            sum+=c;
            squares=mad(c,c,squares);
            lo=min(lo,c);
            hi=max(hi,c);
        }
        float4 Accumulate(Screen i):SV_Target
        {
            float2 uv=i.uv;
            uint flags=(uint)_TaaAdditional.SampleLevel(sampler_TaaPointClamp,uv,0).w;
            float3 current=CurrentSample(uv);
            if ((flags&6u)!=0u)
            {
                if ((flags&4u)!=0u) return float4(current,1);
                return _TaaCurrent.SampleLevel(sampler_TaaLinearClamp,uv+_TaaJitter.zw,0);
            }
            float2 dx=float2(_TaaTexel.x,0),dy=float2(0,_TaaTexel.y);
            float3 up=CurrentSample(uv-dy);
            float3 sum=up+current, squares=mad(current,current,up*up);
            float3 lo=min(current,up),hi=max(current,up);
            Tap(uv-dx,sum,squares,lo,hi);
            Tap(uv+dx,sum,squares,lo,hi);
            Tap(uv+dy,sum,squares,lo,hi);
            Tap(uv-_TaaTexel.xy,sum,squares,lo,hi);
            Tap(uv+float2(dx.x,-dy.y),sum,squares,lo,hi);
            Tap(uv+float2(-dx.x,dy.y),sum,squares,lo,hi);
            Tap(uv+_TaaTexel.xy,sum,squares,lo,hi);
            const float ninth=1.0/9.0;
            float3 mean=sum*ninth;
            float3 sigma=sqrt(abs(mad(squares,ninth,-mean*mean)))*_TaaParams.z;
            lo=max(lo,mad(sum,ninth,-sigma));
            hi=min(hi,mad(sum,ninth,sigma));
            float2 motion=DilatedVelocity(uv);
            float3 history=_TaaHistory.SampleLevel(sampler_TaaLinearClamp,uv-motion,0).rgb;
            float3 centre=(lo+hi)*0.5;
            float3 delta=history-centre;
            float3 unit=abs(delta/max((hi-lo)*0.5,0.00006103515625));
            float radius=max(max(unit.x,unit.y),unit.z);
            if (radius>1) history=centre+delta/radius;
            float influence=any(abs((uv-0.5)-motion)>0.5) ? 1 : _TaaParams.y;
            // DXBC 三个 dp3 立即数 0x3e59c6ed、0x3f371437、0x3d93d07d。
            const float3 luma=float3(0.2126729041337967,0.7151522040367126,0.07217500358819962);
            history*=rcp(1+dot(history,luma));
            current*=rcp(1+dot(current,luma));
            float3 result=mad(influence,current-history,history);
            return float4(max(result*rcp(1-dot(result,luma)),0),1);
        }
        // a7e47601 仅复制 RGB 并将 alpha 设为 1。历史和输入均为 R11G11B10_FLOAT。
        float4 CopyHistory(Screen i):SV_Target { return float4(CurrentSample(i.uv),1); }
        ENDHLSL
        Pass
        {
            Name "CameraMotion"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment CameraMotion
            ENDHLSL
        }
        Pass
        {
            Name "RigidMotion"
            ZTest Equal ColorMask RG
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Rigid
            #pragma fragment ObjectMotion
            ENDHLSL
        }
        Pass
        {
            Name "SkinnedMotion"
            ZTest Equal
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Skinned
            #pragma fragment ObjectMotion
            ENDHLSL
        }
        Pass
        {
            Name "Temporal Accumulation"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment Accumulate
            ENDHLSL
        }
        Pass
        {
            Name "Copy History"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Fullscreen
            #pragma fragment CopyHistory
            ENDHLSL
        }
    }
}
