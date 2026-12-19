using System;
using System.Collections.Generic;
using UnityEngine;

#pragma warning disable 0649
public sealed partial class VenuePerformance
{
    // Constant buffer capacity. Slots are deduplicated by the entire texture binding.
    const int ProjectionLimit=256, MaterialLimit=8;
    [Serializable] public sealed class Decal
    {
        public string id;
        public int scaleMode;
        public uint mask;
        public float[] world,size,offset,st,tint,emission,definition,blend;
        public float fade,drawDistance,fadeScale;
        public string[] maps;
        public Cue[] cues;
        [NonSerialized] public Vector3 center;
        [NonSerialized] public int slot;
    }
    readonly Vector4[] states=new Vector4[ProjectionLimit];
    static readonly string[] semantics={"_VenueColor","_VenueNormal","_VenueDef"};
    void BindDecals(Func<string,Texture2D> tex)
    {
        if(decals.Length>ProjectionLimit)throw new NotSupportedException("Too many projected volumes");
        var volumes=new Matrix4x4[ProjectionLimit];
        var coords=new Vector4[ProjectionLimit];var tint=new Vector4[ProjectionLimit];
        var emission=new Vector4[ProjectionLimit];var definition=new Vector4[ProjectionLimit];
        var blend=new Vector4[ProjectionLimit];
        var slots=new Dictionary<string,int>();
        for(int i=0;i<decals.Length;i++)
        {
            var d=decals[i];
            var m=Matrix(d.world);
            if(d.scaleMode==0)m=Matrix4x4.TRS(m.GetColumn(3),m.rotation,Vector3.one);
            var volume=m*Matrix4x4.TRS(V(d.offset),Quaternion.identity,V(d.size));
            d.center=volume.GetColumn(3);
            volumes[i]=volume.inverse;
            coords[i]=V4(d.st);tint[i]=V4(d.tint);emission[i]=V4(d.emission);
            definition[i]=V4(d.definition);blend[i]=V4(d.blend);
            string key=string.Join("|",d.maps);
            if(!slots.TryGetValue(key,out int slot))
            {
                slot=slots.Count;
                if(slot>=MaterialLimit)throw new NotSupportedException("Too many projected material sets");
                slots.Add(key,slot);
                for(int j=0;j<semantics.Length;j++)
                {
                    Texture2D map=string.IsNullOrEmpty(d.maps[j])?null:tex(d.maps[j]);
                    Shader.SetGlobalTexture(semantics[j]+slot,map?map:Texture2D.whiteTexture);
                }
            }
            d.slot=slot;
        }
        Shader.SetGlobalMatrixArray("_VenueInverse",volumes);
        Shader.SetGlobalVectorArray("_VenueUV",coords);
        Shader.SetGlobalVectorArray("_VenueTint",tint);
        Shader.SetGlobalVectorArray("_VenueEmission",emission);
        Shader.SetGlobalVectorArray("_VenueSurface",definition);
        Shader.SetGlobalVectorArray("_VenueBlend",blend);
    }
    int SampleDecals(double seconds,Camera camera)
    {
        int count=0;
        if(EffectsEnabled)for(int i=0;i<decals.Length;i++)
        {
            var d=decals[i];
            float distance=camera?Vector3.Distance(camera.transform.position,d.center):0;
            float value=distance>=d.drawDistance?0:d.fadeScale>=1?1:Mathf.Clamp01((d.drawDistance-distance)/(d.drawDistance*(1-d.fadeScale)));
            if(d.cues.Length>0&&At(d.cues,seconds)==null)value=0;
            states[i]=new Vector4(value*d.fade,d.slot,d.mask&65535,d.mask>>16);
            if(states[i].x>0)count++;
        }
        Shader.SetGlobalVectorArray("_VenueState",states);
        Shader.SetGlobalInt("_VenueVolumeCount",count==0?0:decals.Length);
        return count;
    }
    static void ClearDecals()
    {
        Shader.SetGlobalInt("_VenueVolumeCount",0);
        for(int i=0;i<MaterialLimit;i++)foreach(var k in semantics)Shader.SetGlobalTexture(k+i,null);
    }
}
#pragma warning restore 0649
