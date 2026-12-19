Shader "Hidden/GenericLive/TitanShape"
{
 Properties {
     _MainTex("Texture",2D)="white"{}
     _Dst("Destination",Float)=10
     _Kind("Shape",Float)=0
     _Thickness("Thickness",Float)=0
 }
 SubShader {
  Tags { "Queue"="Overlay" "RenderType"="Transparent" }
  Pass {
   Cull Off ZTest Always ZWrite Off
   Blend One [_Dst]
   HLSLPROGRAM
   #pragma vertex vert
   #pragma fragment frag
   #pragma target 4.0
   #include "UnityCG.cginc"
   struct app {float4 pos:POSITION;float4 color:COLOR;float2 uv:TEXCOORD0;float4 size:TEXCOORD1;};
   struct v2f {float4 pos:SV_POSITION;float4 color:COLOR;float2 uv:TEXCOORD0;float4 size:TEXCOORD1;};
   sampler2D _MainTex;
   float _Kind,_Thickness;
   v2f vert(app v) {
    v2f o;
    o.pos=UnityObjectToClipPos(v.pos);o.color=v.color;o.uv=v.uv;o.size=v.size;return o;
   }
   float4 frag(v2f v):SV_Target {
    // Original no-clip variants from resources.assets. UV1 contains centered
    // local coordinates and the rect dimensions, independent of canvas scaling.
    float4 c=v.color;
    if(_Kind<.5){
     c*=tex2D(_MainTex,v.uv);
    } else if(_Kind<1.5){
     // Qua/VectorUI/Circle, border width = 0. UV1.zw are half extents.
     if(length(v.size.xy)>min(v.size.z,v.size.w)*.5)c=0;
     c.a=round(c.a*255)*(1.0/255);
     return c*c.a;
    } else {
     // Qua/VectorUI/CircleRoundLine, full ratio, one partition and zero
     // blur. The terminal arc covers the full circle (angle PI).
     float2 p=v.size.xy;
     float f=fwidth(p.x);
     float a=_Thickness/f;
     float width=a<=1?f:_Thickness;
     float radius=.5*min(v.size.z,v.size.w)-width;
     float dist=sqrt(max(0,radius*radius+dot(p,p)-2*length(p)*radius));
     c.a*=min(a,1)*saturate((width-dist)/f);
    }
    return float4(c.rgb*c.a,c.a);
   }
   ENDHLSL
  }
 }
}
