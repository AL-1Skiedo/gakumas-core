using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

// Alternative to FinalStageLighting. Only the two physical floor renderers.
// Share one corrected normal since both reference original texture 8192689722426699337.
public static class FinalStageLightingFloor
{
    static readonly Dictionary<Material,Texture> saved=new Dictionary<Material,Texture>();
    static Texture2D normal;
    static bool initialized;
    public static void Apply()
    {
        if (initialized || Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_STAGE_VFX")!="1")return;
        initialized=true;
        foreach(var r in Object.FindObjectsOfType<MeshRenderer>(true))
        {
            if (r.name!="Geo_dome_02_floor" && r.name!="Geo_dome_02_floorfront")continue;
            foreach(var mat in r.sharedMaterials)
            {
                if(!mat || mat.name!="M8_m_livestg_all001_00_std02" || saved.ContainsKey(mat))continue;
                var tex=mat.GetTexture("_BumpMap") as Texture2D;
                if(!tex || !tex.isReadable || !tex.name.Contains("8192689722426699337"))continue;
                if(!normal)
                {
                    Color32[] p=tex.GetPixels32();
                    for(int j=0;j<p.Length;++j)p[j].r=(byte)((p[j].r*p[j].a+127)/255);
                    normal=new Texture2D(tex.width,tex.height,TextureFormat.RGBA32,true,true)
                        {name="FinalStageLightingFloor AG to linear RG",wrapMode=tex.wrapMode};
                    normal.SetPixels32(p); normal.Apply(true,true);
                }
                saved.Add(mat,tex);
                mat.SetTexture("_BumpMap",normal);
            }
        }
        Debug.Log("[FinalStageLightingFloor] AG corrected slots="+saved.Count);
    }
    public static void Cleanup()
    {
        foreach(var item in saved) if(item.Key)item.Key.SetTexture("_BumpMap",item.Value);
        saved.Clear();
        if(normal)Object.DestroyImmediate(normal);
        normal=null;
        initialized=false;
    }
}
