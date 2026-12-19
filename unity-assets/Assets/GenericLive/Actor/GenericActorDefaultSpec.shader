// =============================================================================
// Campus/Actor/Default — Mod2 v2 深度逆向复刻 (蓝图 MOD2-V2-ACTOR-SHADER-BLUEPRINT §2)
// -----------------------------------------------------------------------------
// 依据: 88210a977ab1.hlsl / e99259fdda5d.hlsl / d8667907b4be.hlsl 反编译
// 修正 (对照蓝图 §1 根因表):
//   G1 _RampMap = 1024x4 1D 珊瑚红阴影 LUT (U=shadowMask, V=0), 非 2D 每像素阈值图
//   G2 皮肤暖玫红/珊瑚次表面阴影链: _ShadeMap.a 插值 + _RampMap.rgb 乘算 + _SkinSaturation
//   G3 V=视线方向(世界), L=主光方向(相机/世界空间), 反射 reflect(-V,N), 菲涅尔 NdotV
//   G4 _DefMap: R=阴影偏移阈值, G=光滑度, B=金属度, A=高光掩码
//   G5 头发高光 UV 掩码: 非右上角(uv>0.75)才是发丝, 发丝区关闭 GGX
//   G6 描边解包 COLOR0 12-bit 颜色 + 4-bit 线宽 + 4-bit 深度偏移
//   G9 视角空间 Rim: _MatCapRimLight.xyz + .w=rimPower, _MatCapRimColor.a=rimBaseColorRatio
//   G11 _RampAddMap(顶点色 lo.y 行坐标) + _LayerMap(UV1 左右半幅)
//
// 全局变量 (C# Shader.SetGlobal* 每帧填充):
//   _MatCapMainLight  (float4): .xyz=主光方向, .w=space(0=CameraSpace, 1=WorldSpace)
//   _MatCapRimLight   (float4): .xyz=rim方向(视角空间), .w=rimPower
//   _MatCapRimColor   (float4): .rgb=rimColor, .a=rimBaseColorRatio
//   _MatCapLightColor (float4): 主光颜色(舞台灯合成)
//   _MatCapParam      (float4): .x=matCapOffset, .y=matCapSmoothScale, .z=shadeApplyRatio
//   _ShadeMultiplyColor, _ShadeAdditiveColor, _SkinSaturation, _EyeHighlightColor
//   _GlobalLightParameter (.x=giScale), _VLSpecColor, _VLSpecCube, _VLEyeSpecCube, _VLEyeSpecColor
// =============================================================================

Shader "GenericLive/Actor/DefaultSpec"
{
    Properties
    {
        _BaseMap            ("Base Map",            2D)    = "white" {}
        _ShadeMap           ("Shade Map",           2D)    = "white" {}
        _RampMap            ("Ramp Map (1D LUT)",   2D)    = "white" {}   // 1024x4 珊瑚红阴影 LUT
        _HighlightMap       ("Highlight Map",       2D)    = "black" {}
        _DefMap             ("Def Map",             2D)    = "white" {}   // R=阴影偏移 G=光滑 B=金属 A=高光掩码
        _LayerMap           ("Layer Map",           2D)    = "white" {}   // 脸颊/表情层 (UV1)
        _BumpMap            ("Bump Map",            2D)    = "bump" {}
        _AnisotropicMap     ("Anisotropic Map",     2D)    = "black" {}
        _RampAddMap         ("Ramp Add Map",        2D)    = "white" {}
        _EmissionMap        ("Emission Map",        2D)    = "black" {}
        _ReflectionSphereMap("Reflection Sphere Map", 2D) = "black" {}

        _BaseColor          ("Base Color",          Vector)  = (1,1,1,1)
        _ShadeColor         ("Shade Color",         Color)  = (0.5,0.5,0.5,1)
        _SpecColor          ("Spec Color",          Color)  = (0.2,0.2,0.2,1)
        _SpecularThreshold  ("Specular Threshold",  Vector) = (0.25,0,0,0)   // m_hir=(0.25,0,0,0)
        _RimColor           ("Rim Color",           Color)  = (0,0,0,0)
        _OutlineColor       ("Outline Color",       Color)  = (0,0,0,0)
        _MultiplyColor      ("Multiply Color",      Color)  = (1,1,1,1)
        _MultiplyOutlineColor("Multiply Outline Color", Color) = (1,1,1,1)
        [HideInInspector] _HeadXAxis ("Head X Axis", Vector) = (1,0,0,0)
        _HeadDirection      ("Head Direction",      Vector) = (0,0,0,1)
        _HeadUpDirection    ("Head Up Direction",   Vector) = (0,0,0,1)
        _HighlightRotation  ("Highlight Rotation",  Vector) = (1,0,0,1)
        _FadeParam          ("Fade Param",          Vector) = (0.75,2,0.4,4)
        _DefValue           ("Def Value",           Vector) = (0.5,0,1,0)
        _RampAddColor       ("Ramp Add Color",      Color)  = (1,1,1,1)
        _LayerWeight        ("Layer Weight",        Float)  = 1
        _EnableLayerMap     ("Enable Layer Map",    Float)  = 0

        _ColorMask          ("Color Mask",          Float)  = 15
        _ShaderType         ("Shader Type",         Float)  = 0
        _ActorIndex         ("Actor Index",         Float)  = 15
        _VertexColor        ("Vertex Color",        Float)  = 1
        _AnisotropicScale   ("Anisotropic Scale",   Float)  = 1
        _AnisoDefTint       ("Aniso Def Tint",      Color)  = (1,1,1,1)
        _AnisoColor         ("Aniso Color",         Color)  = (0,0,0,1)
        _AnisoDesaturate    ("Aniso Desaturate",     Float)  = 1
        _HighlightBand      ("Highlight Band",      Vector) = (0.8,0.2,0,0)
        [Toggle(_SHADOW_ON)] _ShadowOn ("Receive Shadows", Float) = 1
        [Toggle(_ACTOR_SHADOWS_OFF)] _ActorShadowsOff ("Actor Shadows Off", Float) = 0
        _Cutoff             ("Alpha Cutoff", Float) = 0.5
        _Cull               ("Cull",                Float)  = 2
        _ZWrite             ("ZWrite",              Float)  = 1
        _StencilRef         ("Stencil Ref",         Float)  = 64
        _SrcBlend           ("Src Blend",           Float)  = 1
        _DstBlend           ("Dst Blend",           Float)  = 0
        _SrcAlphaBlend      ("Src Alpha Blend", Float) = 1
        _DstAlphaBlend      ("Dst Alpha Blend", Float) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry" }

        // =====================================================================
        // Pass 0: 主渲染 (前向) — Mod2 v2 精确复刻
        // =====================================================================
        Pass
        {
            Name "MainRender"
            Tags { "LightMode" = "UniversalForward" }

            Cull [_Cull]
            ZWrite [_ZWrite]
            ColorMask [_ColorMask]
            Blend [_SrcBlend] [_DstBlend], [_SrcAlphaBlend] [_DstAlphaBlend]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ _VERTEXCOLOR_ON
            #pragma multi_compile _ _CULL_OFF
            #pragma multi_compile_fragment _ TASK004_R3_PROBE
            #pragma multi_compile_fragment _ _ADDITIONAL_ACTOR_LIGHTS
            #pragma multi_compile_fragment _ _ACTOR_SHADOWS
            #pragma shader_feature _SHADOW_ON
            #pragma shader_feature _ALPHATEST_ON
            #pragma shader_feature _ALPHAPREMULTIPLY_ON
            #pragma shader_feature _ACTOR_SHADOWS_OFF
            #pragma shader_feature _LAYERMAP_ON
            #pragma shader_feature _RAMPADD_ON
            #pragma shader_feature _ _USE_REFLECTION_TEXTURE _USE_EYE_REFLECTION_TEXTURE _USE_REFLECTION_SPHERE
            #pragma shader_feature _DEFMAP_OFF
            #pragma shader_feature _SHADEMAP_OFF
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma target 4.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"   // SampleSH
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            // ---- 贴图 ----
            TEXTURE2D(_BaseMap);        SAMPLER(sampler_BaseMap);
            TEXTURE2D(_ShadeMap);       SAMPLER(sampler_ShadeMap);
            TEXTURE2D(_RampMap);        SAMPLER(sampler_RampMap);        // 1D 珊瑚红阴影 LUT
            TEXTURE2D(_DefMap);         SAMPLER(sampler_DefMap);
            TEXTURE2D(_LayerMap);       SAMPLER(sampler_LayerMap);
            TEXTURE2D(_RampAddMap);     SAMPLER(sampler_RampAddMap);
            TEXTURE2D(_ReflectionSphereMap); SAMPLER(sampler_ReflectionSphereMap);
            float4 _ReflectionSphereMap_HDR;
            TEXTURE2D(_HighlightMap);   SAMPLER(sampler_HighlightMap);
            TEXTURE2D(_AnisotropicMap); SAMPLER(sampler_AnisotropicMap);
            TEXTURECUBE(_VLSpecCube);   SAMPLER(sampler_VLSpecCube);
            TEXTURECUBE(_VLEyeSpecCube); SAMPLER(sampler_VLEyeSpecCube);

            // ---- 全局光照 (C# 每帧 SetGlobal) ----
            float4 _MatCapMainLight;      // .xyz=主光方向, .w=space(0=camera,1=world)
            float4 _MatCapRimLight;       // .xyz=rim方向(视角空间), .w=rimPower
            float4 _MatCapRimColor;       // .rgb=rimColor, .a=rimBaseColorRatio
            float4 _MatCapLightColor;     // 主光颜色
            float4 _MatCapParam;          // .x=matCapOffset, .y=smoothScale, .z=shadeApplyRatio
            float4 _ShadeMultiplyColor;
            float4 _ShadeAdditiveColor;
            float  _SkinSaturation;
            float4 _EyeHighlightColor;
            float4 _GlobalLightParameter; // giScale, additiveLightScale, additiveLightSpecularScale, 0
            float4 _VLSpecColor;
            float4 _VLEyeSpecColor;
            float4 _CameraPos;
            float4 _ColorScale;
            float4 _OutlineBaseColor;
            float4 _OutlineDistFade;
            float  _ShadowStrength;
            TEXTURE2D_SHADOW(_ActorShadowmapTexture); SAMPLER_CMP(sampler_ActorShadowmapTexture);
            float4x4 _WorldToActorShadow;
            float4 _ActorShadowOffset0,_ActorShadowOffset1,_ActorShadowParams,_ActorShadowParams2;
            float ShadowTap(float3 uv,float2 offset)
            {
                return SAMPLE_TEXTURE2D_SHADOW(_ActorShadowmapTexture,sampler_ActorShadowmapTexture,float3(uv.xy+offset,uv.z));
            }
            float ActorShadow(float3 p,float def)
            {
                float3 uv=mul(_WorldToActorShadow,float4(p,1)).xyz;
                if(any(uv<0)||any(uv>1))return 1;
                float raw=0.25*(ShadowTap(uv,_ActorShadowOffset0.xy)+ShadowTap(uv,_ActorShadowOffset0.zw)+
                    ShadowTap(uv,_ActorShadowOffset1.xy)+ShadowTap(uv,_ActorShadowOffset1.zw));
                float3 v=p-_WorldSpaceCameraPos;
                float fade=saturate(dot(v,v)*_ActorShadowParams.z+_ActorShadowParams.w);
                float strength=_ActorShadowParams.x;
                #ifdef _ACTOR_SHADOWS_OFF
                strength*=_ActorShadowParams2.x;
                #endif
                float x=lerp(1,lerp(raw,1,fade*fade)+max(def,0)*_ActorShadowParams.y,strength);
                return saturate(x*(3+x*(4*x-6)));
            }

            // ---- 材质属性 ----
            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float4 _ShadeColor;
                float4 _SpecColor;
                float4 _SpecularThreshold;
                float4 _RimColor;
                float4 _OutlineColor;
                float4 _MultiplyColor;
                float4 _MultiplyOutlineColor;
                float4 _HeadXAxis;
                float4 _HeadDirection;
                float4 _HeadUpDirection;
                float4 _HighlightRotation;
                float4 _FadeParam;
                float4 _DefValue;
                float4 _RampAddColor;
                float4 _AnisoDefTint;
                float4 _AnisoColor;
                float4 _HighlightBand;
                float  _AnisotropicScale;
                float  _AnisoDesaturate;
                float  _LayerWeight;
                float  _EnableLayerMap;
                float  _ColorMask;
                float  _ShaderType;
                float  _Cutoff;
                float  _ActorIndex;
                float  _VertexColor;
            CBUFFER_END

            #ifdef TASK004_R3_PROBE
            int _Task004R3Mode;
            float _Task004R3Slot;
            uint ActiveKeywordMask()
            {
                uint mask = 0u;
                #ifdef _VERTEXCOLOR_ON
                    mask |= 1u;
                #endif
                #ifdef _CULL_OFF
                    mask |= 2u;
                #endif
                #ifdef _ALPHATEST_ON
                    mask |= 4u;
                #endif
                #ifdef _ALPHAPREMULTIPLY_ON
                    mask |= 8u;
                #endif
                #ifdef _ACTOR_SHADOWS_OFF
                    mask |= 16u;
                #endif
                #ifdef _LAYERMAP_ON
                    mask |= 32u;
                #endif
                #ifdef _RAMPADD_ON
                    mask |= 64u;
                #endif
                #ifdef _USE_REFLECTION_TEXTURE
                    mask |= 128u;
                #endif
                #ifdef _USE_EYE_REFLECTION_TEXTURE
                    mask |= 256u;
                #endif
                #ifdef _USE_REFLECTION_SPHERE
                    mask |= 512u;
                #endif
                #ifdef _DEFMAP_OFF
                    mask |= 1024u;
                #endif
                #ifdef _SHADEMAP_OFF
                    mask |= 2048u;
                #endif
                #ifdef _ADDITIONAL_ACTOR_LIGHTS
                    mask |= 4096u;
                #endif
                #ifdef _SHADOW_ON
                    mask |= 8192u;
                #endif
                return mask;
            }
            #endif

            float _Task004UseVenueSH;
            float4 _Task004VenueSH[7];

            // 原像素程序在归一化世界法线上求完整 SH9。M5 用共用 Head 插值覆盖 UnityPerDraw。
            float3 ActorSH9(float3 normal)
            {
                float4 a = float4(normal, 1.0);
                float4 b = normal.xyzz * normal.yzzx;
                float3 linearSH = float3(dot(unity_SHAr, a), dot(unity_SHAg, a), dot(unity_SHAb, a));
                float3 quadraticSH = float3(dot(unity_SHBr, b), dot(unity_SHBg, b), dot(unity_SHBb, b));
                float3 last = unity_SHC.rgb;
                if (_Task004UseVenueSH > 0.5)
                {
                    linearSH = float3(dot(_Task004VenueSH[0], a), dot(_Task004VenueSH[1], a), dot(_Task004VenueSH[2], a));
                    quadraticSH = float3(dot(_Task004VenueSH[3], b), dot(_Task004VenueSH[4], b), dot(_Task004VenueSH[5], b));
                    last = _Task004VenueSH[6].rgb;
                }
                return max(0.0, linearSH + quadraticSH + last * (normal.x * normal.x - normal.y * normal.y));
            }

            #ifdef _ADDITIONAL_ACTOR_LIGHTS
            TEXTURE2D(_GenericActorCookie0);
            TEXTURE2D(_GenericActorCookie1);
            TEXTURE2D(_GenericActorCookie2);
            TEXTURE2D(_GenericActorCookie3);
            TEXTURE2D(_GenericActorCookie4);
            TEXTURE2D(_GenericActorCookie5);
            TEXTURE2D(_GenericActorCookie6);
            TEXTURE2D(_GenericActorCookie7);
            SAMPLER(sampler_ActorCookie_Linear_Clamp);
            float4x4 _GenericActorCookieUV[8];
            float4 _GenericActorCookieSize[8];
            float3 SampleActorCookie(uint slot,float3 positionWS)
            {
                float4 p=mul(_GenericActorCookieUV[slot],float4(positionWS,1));
                if(p.w<=0)return 0;
                float2 texel=_GenericActorCookieSize[slot].xy;
                float2 uv=saturate(.5+.5*p.xy/p.w)*(1-texel)+.5*texel;
                if(slot==0u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie0,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==1u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie1,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==2u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie2,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==3u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie3,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==4u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie4,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==5u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie5,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==6u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie6,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==7u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie7,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                return 0;
            }
            CBUFFER_START(ShaderVariablesActorLighting)
                uint4 _LightData;
                float4 _LightPositions[8];
                float4 _LightColors[8];
                float4 _LightAttenuations[8];
                float4 _LightDirections[8];
            CBUFFER_END

            // Forward e70acb5a 的 278–749 行。基础颜色已包含 D、主高光和材质自发光。
            float3 ActorAdditionalLighting(float3 worldPos, float3 normal, float3 view, float3 surface,
                float3 f0, float roughness, float specMask)
            {
                uint actor = (uint)_ActorIndex;
                uint mask = (_LightData[min(actor >> 2u, 3u)] >> ((actor & 3u) * 8u)) & 255u;
                float3 sum = 0.0;
                [unroll] for (uint slot = 0u; slot < 8u; ++slot)
                {
                    #ifdef TASK004_R3_PROBE
                        if (_Task004R3Mode >= 30 && _Task004R3Mode < 38 && slot != (uint)(_Task004R3Mode - 30)) continue;
                    #endif
                    if ((mask & (1u << slot)) == 0u) continue;
                    float4 position = _LightPositions[slot];
                    float4 direction = _LightDirections[slot];
                    float4 attenuation = _LightAttenuations[slot];
                    float3 toLight = position.xyz - worldPos * position.w;
                    float distanceSq = max(dot(toLight, toLight), 0.00006103515625);
                    float3 light = toLight * rsqrt(distanceSq);
                    float cone = saturate(dot(direction.xyz, light) * attenuation.z + attenuation.w);
                    float3 radiance = _LightColors[slot].rgb * (cone * cone);
                    if (_LightColors[slot].w >= 0)radiance*=SampleActorCookie(slot,worldPos);
                    if (direction.w == 1.0)
                    {
                        sum += radiance * surface;
                        continue;
                    }
                    float scaledDistance = distanceSq * attenuation.x;
                    float fade = max(0.0, 1.0 - scaledDistance * scaledDistance);
                    float nl = max(0.0, dot(normal, light));
                    float wrap = nl * 0.5 + 0.5;
                    float u = saturate((wrap * wrap * 2.356194496 - (_MatCapParam.x - 0.0004883)) * 1024.17041015625);
                    float gate = saturate(u * u * (3.0 - 2.0 * u) + _MatCapParam.z);
                    radiance *= (fade * fade / distanceSq) * gate;

                    float3 halfDir = normalize(light + view);
                    float nh = saturate(dot(normal, halfDir));
                    float lh = saturate(dot(light, halfDir));
                    float a2 = roughness * roughness;
                    float d = nh * nh * (a2 - 1.0) + 1.00001;
                    float spec = a2 / (d * d * max(0.1, lh * lh) * (roughness * 4.0 + 2.0));
                    sum += radiance * (surface + f0 * (spec * saturate(nl) * specMask * _GlobalLightParameter.z));
                }
                return sum * _GlobalLightParameter.y;
            }
            #endif

            // ---- 顶点输入/输出 ----
            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                float2 uv1        : TEXCOORD1;   // 第二套 UV (LayerMap)
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 uv          : TEXCOORD0;   // .xy=baseUV, .zw=uv1
                float3 positionWS  : TEXCOORD1;
                float3 normalWS    : TEXCOORD2;
                float3 headMirrorWS   : TEXCOORD3;
                float4 shadowCoord : TEXCOORD4;
                float  rimMaskV    : TEXCOORD5;   // 顶点 A_hi/15 → Rim 掩码
                float  rampAddV    : TEXCOORD6;   // 顶点 G_lo/15 → RampAdd 行坐标
                float4 positionHCS : SV_POSITION;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);

                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                o.positionWS = posWS;
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                // Original VS reflects the skinned normal, independent of outline tangents.
                o.headMirrorWS = reflect(o.normalWS, _HeadXAxis.xyz);
                o.shadowCoord = TransformWorldToShadowCoord(posWS);
                o.uv = float4(input.uv, input.uv1);

                // ---- [§2.0] 顶点色 UNorm8 解包 (12-bit 颜色 / 4-bit 线宽 / 4-bit 深度 / rim 掩码 / rampAdd 行) ----
                float4 vcol;
                #ifdef _VERTEXCOLOR_ON
                    vcol = input.color;
                #else
                    vcol = float4(0.2, 0.2, 0.2, 1.0);
                #endif
                float4 hi = floor(vcol * 15.9375 + 0.03125);      // 高 4-bit
                float4 lo = vcol * 255.0 - 16.0 * hi;             // 低 4-bit
                o.rimMaskV = hi.w * (1.0 / 15.0);                 // A_hi → rim 掩码
                o.rampAddV = lo.y * (1.0 / 15.0);                 // G_lo → rampAdd 行

                o.positionHCS = TransformWorldToHClip(posWS);
                return o;
            }

            #include "GenericActorCoverage.hlsl"
            float4 frag(Varyings input, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                float2 baseUV = input.uv.xy;
                float2 uv1    = input.uv.zw;
                float3 worldPos = input.positionWS;
                float3 probeNormal = normalize(input.normalWS);
                float3 N = probeNormal;

                #ifdef _CULL_OFF
                    N *= isFrontFace ? 1.0 : -1.0;
                #endif

                // ---- [§2.0 模块①] 相机正交基 {camRight, camUp, V} ----
                float3 perspectiveView = normalize(_CameraPos.xyz - worldPos);
                float3 V = unity_OrthoParams.w == 0.0 ? perspectiveView : UNITY_MATRIX_V[2].xyz;
                float3 camUpHint = normalize(float3(unity_MatrixV[1].x, unity_MatrixV[1].y, unity_MatrixV[1].z));
                float3 camRight = cross(V, camUpHint);
                float3 camUp = cross(camRight, V);
                float3 N_camBasis = float3(dot(camRight, N), dot(camUp, N), dot(V, N));

                float3 L_cam = _MatCapMainLight.xyz;
                float3 lightBasis = _MatCapMainLight.w > 0.5 ? N : N_camBasis;
                float NdotL_main = dot(lightBasis, L_cam);

                // ---- 实时阴影 ----
                float shadow=1.0;
                // ---- [§2.0 模块①] DefMap: R=阴影偏移阈值, G=光滑度, B=金属度, A=高光掩码 ----
                #ifdef _DEFMAP_OFF
                    float4 defMap = _DefValue;
                #else
                    float4 defMap = SAMPLE_TEXTURE2D_BIAS(_DefMap, sampler_DefMap, baseUV, -1.0);
                #endif

                // ---- [§2.0 模块①] LayerMap 腮红/表情层 (UV1 左右半幅) ----
                float4 baseTex = SAMPLE_TEXTURE2D_BIAS(_BaseMap, sampler_BaseMap, baseUV, -1.0);
                #ifdef _SHADEMAP_OFF
                    float4 shadeMap = 0.0;
                #else
                    float4 shadeMap = SAMPLE_TEXTURE2D_BIAS(_ShadeMap, sampler_ShadeMap, baseUV, -1.0);
                #endif
                #ifdef TASK004_R3_PROBE
                    float4 originalDef = defMap, layerColorSample = 0, layerDefSample = 0, rampAddSample = 0;
                    float sampledWeight = 0;
                #endif
                float3 baseColor0 = baseTex.rgb;
                float faceLayerMetallic = 0.0;
                float originalDefBlue = defMap.b;
                float3 shadeMap0 = shadeMap.rgb;
                float  shadeMapA = shadeMap.a;   // 皮肤次表面权重 (fce_sdw meanA=0.874)
            #ifdef _LAYERMAP_ON
                if (_LayerWeight != 0.0)
                {
                    float4 layerCol = SAMPLE_TEXTURE2D_BIAS(_LayerMap, sampler_LayerMap, uv1 * float2(0.5, 1.0), -2.0);
                    float  lw = _LayerWeight * layerCol.a;
                    baseColor0 = lerp(baseColor0, layerCol.rgb, lw);
                    float4 layerDef = SAMPLE_TEXTURE2D_BIAS(_LayerMap, sampler_LayerMap, uv1 * float2(0.5, 1.0) + float2(0.5, 0.0), -2.0);
                    #ifdef TASK004_R3_PROBE
                        layerColorSample = layerCol;
                        layerDefSample = layerDef;
                        sampledWeight = lw;
                    #endif
                    faceLayerMetallic = layerDef.b * lw;
                    defMap = lerp(defMap, layerDef, lw);
                }
            #endif

                bool excludedHairUV = baseUV.x > 0.75 && baseUV.y > 0.75;
                if (_ShaderType == 8.0)
                {
                    float3 halfDirection = normalize(float3(0, 0, 1) + _MatCapMainLight.xyz);
                    float nh = saturate(dot(N_camBasis, halfDirection));
                    float nh2 = nh * nh;
                    float low = _SpecularThreshold.x - _SpecularThreshold.y;
                    float high = _SpecularThreshold.x + _SpecularThreshold.y;
                    // DXBC 在零宽处也执行 rcp 和 mul_sat（NaN 经 saturate 得 0）。
                    precise float u = saturate((nh2 * nh2 - low) * rcp(high - low));
                    float weight = excludedHairUV ? 0.0 : min(1.0, defMap.a) * u * u * (3.0 - 2.0 * u);
                    float3 highlight = SAMPLE_TEXTURE2D_BIAS(_HighlightMap, sampler_HighlightMap, baseUV, -1.0).rgb;
                    baseColor0 = lerp(baseColor0, highlight, weight);
                    float frontFade = saturate((_FadeParam.x - dot(_HeadDirection.xyz, V)) * _FadeParam.y);
                    float upFade = saturate((abs(dot(_HeadUpDirection.xyz, V)) - _FadeParam.z) * _FadeParam.w);
                    baseTex.a = 1.0 + baseTex.a * (max(frontFade, upFade) - 1.0);
                }

                #ifdef _RAMPADD_ON
                    float2 uvAdd = float2(saturate(N_camBasis.z + defMap.r * 2.0 - 1.0), input.rampAddV);
                    float4 rma = SAMPLE_TEXTURE2D(_RampAddMap, sampler_RampMap, uvAdd);
                    #ifdef TASK004_R3_PROBE
                        rampAddSample = rma;
                    #endif
                    float3 add = _RampAddColor.rgb * rma.rgb * (1.0 - rma.a);
                    baseColor0 += add;
                    shadeMap0 += add;
                #endif
                // ---- [§2.0 模块①] DefMap 阈值与阴影 U 坐标 ----
                float defBias = _MatCapParam.x - (defMap.r * 2.0 - 1.0);
                float normalRamp = saturate(0.5 * NdotL_main + 0.5 - 0.5 * defBias);
                float rampU = normalRamp;
                if (_ShaderType == 9.0)
                {
                    float3 reflected = input.headMirrorWS;
                    float3 reflectedBasis = float3(dot(camRight, reflected), dot(camUp, reflected), dot(V, reflected));
                    float reflectedLight = dot(_MatCapMainLight.w > 0.5 ? reflected : reflectedBasis, L_cam);
                    float reflectedRamp = saturate(0.5 * reflectedLight + 0.5 - 0.5 * defBias);
                    rampU = lerp(normalRamp, max(normalRamp, reflectedRamp), originalDefBlue);
                }
                #if defined(_ACTOR_SHADOWS)
                shadow=ActorShadow(worldPos,defMap.r*2-1);
                #endif
                float shadowMask = min(shadow, rampU);

                // ---- [§2.0 模块①] 珊瑚红阴影 LUT (1D) + 皮肤次表面乘算链 (精确对齐 88210a977ab1.hlsl L194-205) ----
                float4 ramp = SAMPLE_TEXTURE2D(_RampMap, sampler_RampMap, float2(saturate(shadowMask), 0.0));
                float shadeRatio = _MatCapParam.z;   // shadeApplyRatio (cb0[138].z)
                float3 shadeDirect = lerp(baseColor0, shadeMap0 * _ShadeMultiplyColor.rgb, ramp.a * shadeRatio);
                float3 rampMul = (lerp(ramp.rgb, ramp.rgb * _ShadeMultiplyColor.rgb, ramp.a) - 1.0) * shadeRatio + 1.0;
                // 皮肤区 shadeMap.a≈0.874 → 走暖珊瑚红乘算
                float3 litAlbedo = lerp(shadeDirect, rampMul * baseColor0, shadeMapA);

                // 皮肤饱和度 (_SkinSaturation, cb0[159].x)
                float luma = dot(litAlbedo, float3(0.2126729, 0.7151522, 0.0721750));
                litAlbedo = lerp(luma.xxx, litAlbedo, lerp(1.0, _SkinSaturation, shadeMapA));
                #ifdef _SHADEMAP_OFF
                    litAlbedo = baseColor0;
                    ramp.a = 0.0;
                #endif
                litAlbedo *= _BaseColor.rgb;
                if (_ShaderType == 5.0) litAlbedo *= _EyeHighlightColor.rgb;


                // ---- [§2.0 模块④] 金属反射链 (reflect(-V,N) + _DefMap.b 金属度 + _DefMap.a 高光掩码) ----
                float smoothness = min(1.0, defMap.g);
                float perceptualRoughness = 1.0 - smoothness;
                float roughness = max(0.0078125, perceptualRoughness * perceptualRoughness);
                float roughness2 = roughness * roughness;
                float metallic = (_ShaderType == 9.0) ? faceLayerMetallic : defMap.b;
                float oneMinusReflectivity = (1.0 - metallic) * 0.96;
                float3 diffuseColor = (_ShaderType == 4.0) ? (litAlbedo * 0.96) : (litAlbedo * oneMinusReflectivity);
                float3 F0 = (_ShaderType == 4.0) ? litAlbedo : lerp(0.04.xxx, litAlbedo, metallic);
                float grazingTerm = saturate(smoothness + (_ShaderType == 4.0 ? 0.04 : 1.0 - oneMinusReflectivity));

                float3 reflDir = reflect(-perspectiveView, N);
                float reflMip = 6.0 * perceptualRoughness * (1.7 - 0.7 * perceptualRoughness);
                float3 envSpec;
            #if defined(_USE_REFLECTION_TEXTURE) || defined(_USE_EYE_REFLECTION_TEXTURE)
                if (_ShaderType == 4.0)
                    envSpec = SAMPLE_TEXTURECUBE_LOD(_VLEyeSpecCube, sampler_VLEyeSpecCube, reflDir, reflMip).rgb * _VLEyeSpecColor.rgb;
                else
                    envSpec = SAMPLE_TEXTURECUBE_LOD(_VLSpecCube, sampler_VLSpecCube, reflDir, reflMip).rgb * _VLSpecColor.rgb;
            #else
                #ifdef _USE_REFLECTION_SPHERE
                    float4 sphere = SAMPLE_TEXTURE2D(_ReflectionSphereMap, sampler_ReflectionSphereMap, N_camBasis.xy * 0.5 + 0.5);
                    float ah = max(0.0, (sphere.a - 1.0) * _ReflectionSphereMap_HDR.w + 1.0);
                    envSpec = sphere.rgb * (_ReflectionSphereMap_HDR.x * pow(ah, _ReflectionSphereMap_HDR.y));
                #else
                    envSpec = float3(0, 0, 0);
                #endif
            #endif
                float fresnel = pow(1.0 - saturate(dot(V, N)), 4.0);
                float3 specBRDF = lerp(F0, grazingTerm.xxx, fresnel) / (1.0 + roughness2);

                // 直接高光 GGX-Toon (H = normalize((0,0,1) + L_cam)，用相机空间光方向 + N_camBasis)
                float3 H = normalize(float3(0.0, 0.0, 1.0) + L_cam);
                float NdotH = saturate(dot(N_camBasis, H));
                float LdotH = saturate(dot(L_cam, H));
                float d = NdotH * NdotH * (roughness2 - 1.0) + 1.00001;
                float specDirect = roughness2 / (max(0.1, LdotH * LdotH) * (d * d) * (roughness * 4.0 + 2.0));
                // Forward PS e70acb5a: direct specular stays in the view basis for both light spaces.
                specDirect *= saturate(dot(N_camBasis,L_cam));

                // 高光掩码 specMask = min(1, _DefMap.a)
                float specMask = (_ShaderType == 8.0 && !excludedHairUV) ? 0.0 : min(1.0, defMap.a);
                float3 specularTotal = specBRDF * (envSpec + specDirect) * specMask;

                // ---- [§2.0 模块②] 视角空间 Rim 光 (暖金白背光) ----
                float3 normalVS = mul((float3x3)unity_MatrixV, N);
                float rimMask = input.rimMaskV * min(1.0, defMap.r * 2.0);
                float rimTerm = min(1.0, pow(saturate(1.0 - dot(normalVS, _MatCapRimLight.xyz)), _MatCapRimLight.w));
                float3 rimFinal = _MatCapRimColor.rgb * lerp(1.0, litAlbedo, _MatCapRimColor.a) * (rimTerm * rimMask);

                // ---- SH 球谐环境光 ----
                // c4fca615 的双面眼先求 SH，再按 frontFace 翻转材质法线。
                float3 giSH = ActorSH9(probeNormal) * _GlobalLightParameter.x;

                // ---- 合成 ----
                if (_ShaderType == 6.0 && baseUV.x > 0.96875 && baseUV.y > 0.96875)
                    specularTotal += 2.0 * litAlbedo;
                float3 color = (diffuseColor + specularTotal) * _MatCapLightColor.rgb + diffuseColor * giSH;
                color += rimFinal + _ShadeAdditiveColor.rgb * ramp.a;
                #ifdef _ADDITIONAL_ACTOR_LIGHTS
                    float3 additional = ActorAdditionalLighting(worldPos, N, V, diffuseColor + specularTotal,
                        F0, roughness, specMask);
                    color += additional;
                #elif defined(TASK004_R3_PROBE)
                    float3 additional = 0;
                #endif
                
                // 输出 HDR
                float3 colorScaled = color * _ColorScale.rgb * _MultiplyColor.rgb;
                float alpha = ActorSurfaceAlpha(baseTex.a,_MultiplyColor.a,_Cutoff);
                #ifdef _ALPHAPREMULTIPLY_ON
                    colorScaled *= alpha;
                #endif
                float4 fragment = float4(clamp(colorScaled, 0.00001, 100.0), alpha);
                #ifdef TASK004_R3_PROBE
                    // 同一 MainRender 的插值器、采样器、分支及局部值。脱离混合的逐槽输出只写独立浮点目标。
                    if (_Task004R3Mode == 1) return float4(_Task004R3Slot, -TransformWorldToView(worldPos).z, alpha, isFrontFace);
                    if (_Task004R3Mode == 2) return float4(baseUV, uv1);
                    if (_Task004R3Mode == 3) return float4(_BaseMap.CalculateLevelOfDetail(sampler_BaseMap, baseUV)-1,
                        _DefMap.CalculateLevelOfDetail(sampler_DefMap, baseUV)-1,
                        _ShadeMap.CalculateLevelOfDetail(sampler_ShadeMap, baseUV)-1,
                        _LayerMap.CalculateLevelOfDetail(sampler_LayerMap, uv1 * float2(0.5,1))-2);
                    if (_Task004R3Mode == 4) return SAMPLE_TEXTURE2D_BIAS(_BaseMap, sampler_BaseMap, baseUV, -1);
                    if (_Task004R3Mode == 5) return originalDef;
                    if (_Task004R3Mode == 6) return shadeMap;
                    if (_Task004R3Mode == 7) return ramp;
                    if (_Task004R3Mode == 8) return rampAddSample;
                    if (_Task004R3Mode == 9) return layerColorSample;
                    if (_Task004R3Mode == 10) return layerDefSample;
                    if (_Task004R3Mode == 11) return float4(_LayerWeight, sampledWeight, metallic, _ActorIndex);
                    if (_Task004R3Mode == 12) return float4(litAlbedo, specMask);
                    if (_Task004R3Mode == 13) return float4(diffuseColor, roughness);
                    if (_Task004R3Mode == 14) return float4(F0, reflMip);
                    if (_Task004R3Mode == 15) return float4(specBRDF * envSpec * specMask, 1);
                    if (_Task004R3Mode == 16) return float4(specBRDF * specDirect * specMask, 1);
                    if (_Task004R3Mode == 17) return float4((diffuseColor + specularTotal) * _MatCapLightColor.rgb, 1);
                    if (_Task004R3Mode == 18) return float4(diffuseColor * giSH, 1);
                    if (_Task004R3Mode == 19) return float4(rimFinal, rimMask);
                    if (_Task004R3Mode == 20) return float4(_ShadeAdditiveColor.rgb * ramp.a, 1);
                    if (_Task004R3Mode == 21) return float4(additional, 1);
                    if (_Task004R3Mode == 22) return float4(color, 1);
                    if (_Task004R3Mode == 23) return float4(_ColorScale.rgb * _MultiplyColor.rgb, alpha);
                    if (_Task004R3Mode == 24) return fragment;
                    if (_Task004R3Mode == 25) return float4(ActiveKeywordMask(), _ShaderType, _Task004R3Slot, _Task004UseVenueSH);
                    if (_Task004R3Mode == 26) return float4(worldPos, 1);
                    if (_Task004R3Mode == 27) return float4(N, 1);
                    if (_Task004R3Mode == 28) return float4(input.rampAddV, input.rimMaskV, shadowMask, defMap.r);
                    if (_Task004R3Mode == 29) return float4(giSH, 1);
                    if (_Task004R3Mode >= 30 && _Task004R3Mode < 38) return float4(additional, 1);
                    if (_Task004R3Mode == 38) return float4(_SkinSaturation, _Task004R3Slot, _ShaderType, shadeMapA);
                #endif
                return fragment;
            }
            ENDHLSL
        }

        // =====================================================================
        // Pass 0.5: ShadowCaster
        // =====================================================================
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma shader_feature _ALPHATEST_ON
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #pragma target 4.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"   // SampleSH
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float  _Cull;
            CBUFFER_END

            struct AttributesShadow
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct VaryingsShadow
            {
                float2 uv         : TEXCOORD0;
                float4 positionCS : SV_POSITION;
            };

            float3 _LightDirection;
            float3 _LightPosition;

            VaryingsShadow vertShadow(AttributesShadow input)
            {
                VaryingsShadow o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);
                float3 lightDir = _LightDirection;
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    lightDir = normalize(_LightPosition - posWS);
                #endif
                o.uv = input.uv;
                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(posWS, normalWS, lightDir));
                #if UNITY_REVERSED_Z
                    positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                o.positionCS = positionCS;
                return o;
            }

            half4 fragShadow(VaryingsShadow input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    half4 baseTex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                    clip(baseTex.a - 0.5);
                #endif
                return 0;
            }
            ENDHLSL
        }

        // =====================================================================
                Pass
        {
            Name "ActorDepth"
            Tags { "LightMode" = "ActorDepth" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma shader_feature _ALPHATEST_ON
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #pragma target 4.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"   // SampleSH
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float  _Cull;
            CBUFFER_END

            struct AttributesShadow
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct VaryingsShadow
            {
                float2 uv         : TEXCOORD0;
                float4 positionCS : SV_POSITION;
            };

            float3 _LightDirection;
            float4x4 _GenericCasterVP;
            float3 _LightPosition;

            VaryingsShadow vertShadow(AttributesShadow input)
            {
                VaryingsShadow o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);
                float3 lightDir = _LightDirection;
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    lightDir = normalize(_LightPosition - posWS);
                #endif
                o.uv = input.uv;
                float4 positionCS = mul(_GenericCasterVP,float4(ApplyShadowBias(posWS, normalWS, lightDir),1));
                #if UNITY_REVERSED_Z
                    positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                o.positionCS = positionCS;
                return o;
            }

            half4 fragShadow(VaryingsShadow input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    half4 baseTex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                    clip(baseTex.a - 0.5);
                #endif
                return 0;
            }
            ENDHLSL
        }

        // Pass 1: 描边 (顶点色 12-bit 颜色 + 4-bit 线宽 + 4-bit 深度偏移)
        // =====================================================================
        Pass
        {
            Name "Outline"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            Cull Front
            ZWrite On
            Blend Off

            HLSLPROGRAM
            #pragma vertex vertOutline
            #pragma fragment fragOutline
            #pragma target 4.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            float4 _CameraPos;
            float4 _OutlineDistFade;
            float4 _OutlineBaseColor;
            float4 _MatCapLightColor;
            CBUFFER_START(UnityPerMaterial)
                float4 _OutlineColor;
                float4 _MultiplyOutlineColor;
                float4 _MultiplyColor;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float4 tangentOS  : TANGENT;
                float4 color      : COLOR;   // 顶点色 12-bit 颜色 + 4-bit 线宽 + 4-bit 深度
            };

            struct Varyings
            {
                float4 color      : COLOR0;
                float4 positionCS : SV_POSITION;
            };

            #include "GenericActorCoverage.hlsl"
            Varyings vertOutline(Attributes input)
            {
                Varyings o;

                // ---- [§2.0] 顶点色解包: 12-bit 颜色 + 4-bit 线宽 + 4-bit 深度 ----
                float4 hi = floor(input.color * 15.9375 + 0.03125);
                float4 lo = input.color * 255.0 - 16.0 * hi;
                float3 outlineColorV = float3(hi.x, lo.x, hi.y) * (1.0 / 15.0);
                float outlineDepth;
                float3 posOS=ActorOutlinePosition(input.positionOS.xyz,input.tangentOS.xyz,input.color,
                    TransformObjectToWorld(input.positionOS.xyz),_CameraPos.xyz,_OutlineDistFade,outlineDepth);
                float3 expandedWS = TransformObjectToWorld(posOS);
                float4 cs = TransformWorldToHClip(expandedWS);
                cs.z -= outlineDepth;   // 4-bit 深度偏移

                o.positionCS = cs;
                o.color = float4(min(1.0, _MatCapLightColor.rgb) * outlineColorV, 1.0);
                return o;
            }

            float4 fragOutline(Varyings input) : SV_Target0
            {
                return float4(input.color.rgb * _MultiplyOutlineColor.rgb, _MultiplyColor.a);
            }
            ENDHLSL
        }
        // 仅诊断命令缓冲调用。几何 ID 忽略透明裁切，实际覆盖由主 Pass 分项和相机深度另存。
        Pass
        {
            Name "R3Geometry"
            Tags { "LightMode"="Task004R3DiagnosticOnly" }
            Cull Off ZWrite On ZTest LEqual Blend One Zero
            HLSLPROGRAM
            #pragma vertex geometryVert
            #pragma fragment geometryFrag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            float _Task004R3GeometryId;
            struct GeometryOutput { float4 pos : SV_POSITION; float eyeDepth : TEXCOORD0; };
            GeometryOutput geometryVert(float3 p : POSITION)
            {
                GeometryOutput o;
                float3 ws = TransformObjectToWorld(p);
                o.pos = TransformWorldToHClip(ws);
                o.eyeDepth = -TransformWorldToView(ws).z;
                return o;
            }
            float4 geometryFrag(GeometryOutput i) : SV_Target { return float4(_Task004R3GeometryId,i.eyeDepth,0,1); }
            ENDHLSL
        }
        Pass
        {
            Name "R3Calibration"
            Tags { "LightMode"="Task004R3DiagnosticOnly" }
            Cull Off ZWrite Off ZTest Always Blend One Zero
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex calibrationVert
            #pragma fragment calibrationFrag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            TEXTURE2D(_GenericActorCookie0);
            TEXTURE2D(_GenericActorCookie1);
            TEXTURE2D(_GenericActorCookie2);
            TEXTURE2D(_GenericActorCookie3);
            TEXTURE2D(_GenericActorCookie4);
            TEXTURE2D(_GenericActorCookie5);
            TEXTURE2D(_GenericActorCookie6);
            TEXTURE2D(_GenericActorCookie7);
            SAMPLER(sampler_ActorCookie_Linear_Clamp);
            float4x4 _GenericActorCookieUV[8];
            float4 _GenericActorCookieSize[8];
            float3 SampleActorCookie(uint slot,float3 positionWS)
            {
                float4 p=mul(_GenericActorCookieUV[slot],float4(positionWS,1));
                if(p.w<=0)return 0;
                float2 texel=_GenericActorCookieSize[slot].xy;
                float2 uv=saturate(.5+.5*p.xy/p.w)*(1-texel)+.5*texel;
                if(slot==0u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie0,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==1u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie1,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==2u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie2,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==3u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie3,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==4u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie4,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==5u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie5,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==6u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie6,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                if(slot==7u)return SAMPLE_TEXTURE2D_LOD(_GenericActorCookie7,sampler_ActorCookie_Linear_Clamp,uv,0).rgb;
                return 0;
            }
            CBUFFER_START(ShaderVariablesActorLighting)
                uint4 _LightData;
                float4 _LightPositions[8], _LightColors[8], _LightAttenuations[8], _LightDirections[8];
            CBUFFER_END
            int _Task004R3Calibration;
            float4 calibrationVert(uint id : SV_VertexID) : SV_POSITION { return GetFullScreenTriangleVertexPosition(id); }
            float4 calibrationFrag(float4 pos : SV_POSITION) : SV_Target
            {
                if (_Task004R3Calibration == 0)
                {
                    float z = LoadSceneDepth(uint2(pos.xy));
                    return float4(LinearEyeDepth(z,_ZBufferParams),z,0,1);
                }
                if (_Task004R3Calibration == 2)
                {
                    uint r = (uint)pos.x;
                    if (r == 0) return (float4)_LightData;
                    if (r <= 8) return _LightPositions[r-1];
                    if (r <= 16) return _LightColors[r-9];
                    if (r <= 24) return _LightAttenuations[r-17];
                    return _LightDirections[min(7u,r-25)];
                }
                const float levels[8] = {0,0.003,0.018,0.18,0.5,1,2,4};
                float gray = levels[min(7u,(uint)(pos.x * 8 / _ScreenParams.x))];
                return float4(gray,gray,gray,1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "GenericPlanarActor"
            Tags { "LightMode"="GenericPlanarActor" }
            Cull [_Cull] ZTest LEqual ZWrite On Blend Off
            Stencil { Ref 4 ReadMask 12 WriteMask 2 Comp Equal Pass Zero }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma shader_feature _RAMPADD_ON
            #pragma vertex PlanarVertex
            #pragma fragment PlanarFragment
            #include "GenericPlanarActor.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "ActorMotion"
            Tags { "LightMode"="GenericVelocityOnly" }
            Cull [_Cull] ZWrite Off ZTest Equal Blend Off
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex ActorVelocityVertex
            #pragma fragment ActorVelocityFragment
            #pragma shader_feature _ALPHATEST_ON
            #define GENERIC_ACTOR_VELOCITY 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "GenericActorCoverage.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ActorOutlineMotion"
            Tags { "LightMode"="GenericVelocityOnly" }
            Cull Front ZWrite Off ZTest Equal Blend Off
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex ActorVelocityVertex
            #pragma fragment ActorVelocityFragment
            #define GENERIC_OUTLINE_VELOCITY 1
            #define GENERIC_ACTOR_VELOCITY 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "GenericActorCoverage.hlsl"
            ENDHLSL
        }

    }
    Fallback Off
}

