Shader "Hidden/RealVenueNormals" {SubShader {Pass {Cull Off ZTest LEqual ZWrite On CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
struct vout {float4 p:SV_POSITION; float3 n:TEXCOORD0;float3 w:TEXCOORD1;};vout vert(appdata_base v){vout o;o.p=UnityObjectToClipPos(v.vertex);o.n=UnityObjectToWorldNormal(v.normal);o.w=mul(unity_ObjectToWorld,v.vertex).xyz;return o;}float4 _DebugID;float4 frag(vout i):SV_Target {if(_DebugID.w>0)return _DebugID;float3 n=normalize(i.n);float3 c=abs(n)*.55+.18;float d=length(i.w-_WorldSpaceCameraPos);return float4(c/(1+d*.009),1);}ENDCG
}}}
