Shader "Gakumas/GenericGpuCrowd"
{
    Properties
    {
        _MainTex("Surface", 2D)="white"{}
        _StarTex("Star", 2D)="white"{}
        _PenImageOne("Projection A", 2D)="black"{}
        _PenImageTwo("Projection B", 2D)="black"{}
        _PenProjection("Use pen projection", Float)=0
        [HideInInspector] _PenDynamic("Dynamic atlas", Float)=0
        _Cull("Cull", Float)=2
        _CrowdRef("Material bits", Float)=35
        _CrowdWriteMask("Write mask", Float)=99
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }
        HLSLINCLUDE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            struct Seat { float4 pos; float4 data; float4 grip; };
            StructuredBuffer<Seat> _Audience;
            StructuredBuffer<float4> _BoneRows;
            StructuredBuffer<float4> _HandRows;
            StructuredBuffer<float4> _SlotRows;
            float4 _UgcAim, _UgcColor[8], _UgcSH[3], _UgcBake;
            float4 _BaseTint, _MinSeat;
            float _Bones, _Mode, _Emission, _Cutoff, _HasProbe;
            TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);
            TEXTURE2D(_StarTex); SAMPLER(sampler_StarTex);
            TEXTURE2D(_PenImageOne); SAMPLER(sampler_PenImageOne);
            TEXTURE2D(_PenImageTwo); SAMPLER(sampler_PenImageTwo);
            float4 _PenProjectionUV, _PenBounds, _PenImageRect, _PenImageMix;
            float _PenProjection, _PenDynamic;
            float4 _PenRectA, _PenRectB, _PenPan, _PenEmission;
            float3 PenColor(float2 originalXZ,float3 tableColor)
            {
                if (_PenProjection<0.5) return tableColor;
                float2 seatUV=saturate((originalXZ-_PenBounds.xy)/_PenBounds.zw);
                float2 uv=(saturate(lerp(_PenProjectionUV.xy,_PenProjectionUV.zw,seatUV))-_PenImageRect.xy)/_PenImageRect.zw;
                if(any(uv<0) || any(uv>1)) return 0;
                if(_PenDynamic>0.5)
                {
                    // Match GenericPanel / UISpriteBlendEmission, including atlas
                    // border filtering and UnityCG GammaToLinearSpace for vertex tint.
                    float2 tile=frac(uv*_PenPan.xy-_PenPan.zw);
                    float3 one=SAMPLE_TEXTURE2D_LOD(_PenImageOne,sampler_PenImageOne,_PenRectA.xy+tile*_PenRectA.zw,0).rgb;
                    float3 two=SAMPLE_TEXTURE2D_LOD(_PenImageTwo,sampler_PenImageTwo,_PenRectB.xy+tile*_PenRectB.zw,0).rgb;
                    half3 g=_PenImageMix.rgb;
                    half3 linearTint=g*(g*(g*0.305306011h+0.682171111h)+0.012522878h);
                    return lerp(two,one,saturate(_PenImageMix.w))*linearTint*_PenEmission.rgb;
                }
                float3 a=SAMPLE_TEXTURE2D_LOD(_PenImageOne,sampler_PenImageOne,uv,0).rgb;
                float3 b=SAMPLE_TEXTURE2D_LOD(_PenImageTwo,sampler_PenImageTwo,uv,0).rgb;
                return lerp(b,a,_PenImageMix.w)*_PenImageMix.rgb;
            }
            struct Input
            {
                float3 pos:POSITION;
                float3 n:NORMAL;
                float2 uv:TEXCOORD0;
                float4 joints:TEXCOORD1;
                float4 weights:TEXCOORD2;
                float4 prop:TEXCOORD3;
                float3 width:TEXCOORD4;
                uint instance:SV_InstanceID;
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float2 uv:TEXCOORD0;
                float3 normal:TEXCOORD1;
                float3 rgb:TEXCOORD2;
                nointerpolation uint kind:TEXCOORD3;
            };
            float2 Turn(float2 p,float2 d)
            {
                return float2(d.y*p.x+d.x*p.y,d.y*p.y-d.x*p.x);
            }
            Output Vert(Input v)
            {
                Output o=(Output)0;
                Seat seat=_Audience[v.instance];
                float3 origin=seat.pos.xyz;
                float2 d=_UgcAim.xy-origin.xz;
                if (_MinSeat.w>0) origin=_MinSeat.xyz+clamp(floor((origin-_MinSeat.xyz)*100),0,65535)*0.01;
                d=dot(d,d)>0?normalize(d):float2(0,1);
                // UpdatePerson: normalize a second time after adding the weighted rotation delta.
                if (_Mode==3) d=normalize(d+seat.grip.z*(seat.grip.xy-d));
                d=floor(saturate(0.5*d+0.5)*65535)*(2.0/65535.0)-1;
                float width=min(7.0,floor(distance(_WorldSpaceCameraPos,origin)*0.1))/7.0;
                float3 p=v.pos;
                uint lane=(uint)seat.data.x;
                o.uv=v.uv;
                if (_Mode==1 || _Mode==2)
                {
                    // Column-major source slots were transposed into rows on load.
                    p.xy*=1+width;
                    uint j=(uint)seat.grip.y*3;
                    float4 vpoint=float4(p,1);
                    vpoint=float4(dot(_SlotRows[j],vpoint),dot(_SlotRows[j+1],vpoint),dot(_SlotRows[j+2],vpoint),1);
                    uint h=(uint)seat.grip.x*4;
                    p=float3(dot(_HandRows[h],vpoint),dot(_HandRows[h+1],vpoint),dot(_HandRows[h+2],vpoint));
                    // VS 188e5e7d: vectors use the same slot and grip bases without translation.
                    float3 localNormal=float3(dot(_SlotRows[j].xyz,v.n),dot(_SlotRows[j+1].xyz,v.n),dot(_SlotRows[j+2].xyz,v.n));
                    o.normal=float3(dot(_HandRows[h].xyz,localNormal),dot(_HandRows[h+1].xyz,localNormal),dot(_HandRows[h+2].xyz,localNormal));
                    o.normal.xz=Turn(o.normal.xz,d);
                    o.kind=(uint)_Mode;
                    o.rgb=_UgcColor[((uint)seat.data.w+(uint)seat.grip.z)&7].rgb*(seat.data.y*v.prop.x);
                }
                else
                {
                    if (_Mode==3 && v.prop.y>0)
                    {
                        // The high-detail rig contains both pen meshes in the body submesh.
                        uint code=(uint)seat.data.z, amount=code>>4, slot=(uint)v.prop.z;
                        bool right=v.prop.x>0;
                        uint kind=(right?code:(code>>2))&3;
                        uint first=amount*(amount+1)/2;
                        bool rigid=v.prop.y==3;
                        if ((_UgcAim.z<1 && _PenProjection<0.5) || kind==0 || (!rigid && kind!=(uint)v.prop.y) || slot<first || slot>first+amount)
                        { o.pos=float4(2,2,2,1); return o; }
                        uint order=slot-first;
                        uint off=right?order:amount-order+(amount==2?1:0);
                        o.kind=rigid?1u:kind;
                        float3 tableColor=_PenProjection>0.5 ? 0 : _UgcColor[(((uint)seat.data.w+off)&7)%(uint)max(1,_UgcAim.z)].rgb;
                        o.rgb=PenColor(seat.pos.xz,tableColor)*(seat.data.y*abs(v.prop.x));
                        p+=v.width*width;
                    }
                    float4 x=0,y=0,z=0;
                    [unroll] for(uint i=0;i<4;++i)
                    {
                        if(v.weights[i]>0)
                        {
                            uint r=(lane*(uint)_Bones+(uint)v.joints[i])*3;
                            x+=_BoneRows[r]*v.weights[i];
                            y+=_BoneRows[r+1]*v.weights[i];
                            z+=_BoneRows[r+2]*v.weights[i];
                        }
                    }
                    float4 q=float4(p,1);
                    p=float3(dot(x,q),dot(y,q),dot(z,q));
                    o.normal=float3(dot(x.xyz,v.n),dot(y.xyz,v.n),dot(z.xyz,v.n));
                    o.normal.xz=Turn(o.normal.xz,d);

                }
                p.xz=Turn(p.xz,d);
                o.pos=TransformWorldToHClip(origin+seat.pos.w*p);
                return o;
            }
            struct Targets
            {
                float4 albedo : SV_Target0;
                float4 material : SV_Target1;
                float4 normal : SV_Target2;
                float4 indirect : SV_Target3;
                float4 emission : SV_Target4;
            };
            float StarMask(Output i)
            {
                if(i.kind!=2)return 1;
                float4 star=SAMPLE_TEXTURE2D(_StarTex,sampler_StarTex,i.uv);
                clip(star.a-_Cutoff);
                return star.r;
            }
            // PS 3113fdcc, 7b55f3b8, 321e572d. SH and emission are separate targets.
            Targets GBuffer(Output i)
            {
                float mask=StarMask(i);
                float3 baseColor=1;
                if(i.kind==0)baseColor=SAMPLE_TEXTURE2D(_MainTex,sampler_MainTex,i.uv).rgb;
                float4 n=float4(dot(i.normal,i.normal)>0?normalize(i.normal):float3(0,0,0),1);
                float3 sh=max(0,float3(dot(_UgcSH[0],n),dot(_UgcSH[1],n),dot(_UgcSH[2],n)));
                float3 emission=i.kind==0?0:i.rgb*mask*(_Mode==3?1:_Emission);
                Targets o;
                o.albedo=float4(baseColor,1);
                o.material=float4(0,1,0,1);
                o.normal=float4(n.xyz,10);
                o.indirect=float4(sh,1);
                o.emission=float4(emission,1);
                return o;
            }
            struct GeometryInfo
            {
                float4 normal : SV_Target0;
                uint layers : SV_Target1;
            };
            GeometryInfo DepthID(Output i)
            {
                StarMask(i);
                GeometryInfo o;
                o.normal=i.kind==0?float4(i.normal*0.5+0.5,0):float4(0.5,1,0.5,0);
                o.layers=10u<<4;
                return o;
            }
        ENDHLSL
        Pass
        {
            Name "CrowdGBuffer"
            Cull [_Cull] ZWrite On ZTest LEqual
            Stencil { Ref [_CrowdRef] WriteMask [_CrowdWriteMask] Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment GBuffer
            ENDHLSL
        }
        // Match the reconstruction's shared DepthID attachment with an equal-depth redraw.
        Pass
        {
            Name "CrowdDepthID"
            Cull [_Cull] ZWrite Off ZTest Equal
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment DepthID
            ENDHLSL
        }
    }
}
