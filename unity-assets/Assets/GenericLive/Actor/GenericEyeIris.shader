Shader "GenericLive/Actor/EyeIris"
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
        Tags { "RenderType"="Transparent" "Queue"="Geometry+2" "RenderPipeline"="UniversalPipeline" }
        // 同一原 Forward 程序族。眼部使用独立反射、原混合状态与最终 RGB 预乘。
        UsePass "GenericLive/Actor/DefaultSpec/MAINRENDER"
        UsePass "GenericLive/Actor/DefaultSpec/ACTORMOTION"
    }
    Fallback Off
}

