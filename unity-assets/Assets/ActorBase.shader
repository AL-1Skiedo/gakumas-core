Shader "Hidden/ActorBase" {Properties{_MainTex("Base",2D)="white"{}} SubShader{Pass{Cull Off ZWrite On CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
sampler2D _MainTex;struct O{float4 p:SV_POSITION;float2 uv:TEXCOORD0;};O vert(appdata_base v){O o;o.p=UnityObjectToClipPos(v.vertex);o.uv=v.texcoord;return o;}fixed4 frag(O i):SV_Target{fixed4 c=tex2D(_MainTex,i.uv);clip(c.a-.4);return float4(c.rgb,1);}ENDCG
}}}