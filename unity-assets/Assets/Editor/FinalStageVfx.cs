using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Original P16 DrawFlare element replay and stage-only monitor fixes.
// The joined binary is rebuilt by FINAL-work/stage-vfx/join.py on D:.
// No global lighting, timeline offsets or actor material changes.
public static class FinalStageVfx
{
    public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_STAGE_VFX") == "1";
    public static Texture2D Video;
    const string Work = "D:/uma/render-out/codex_rebuild/run-001/FINAL-work/stage-vfx/";
    const string Source = "D:/uma/live-re/data-recovery/source-shader-programs/graphics-unity/";
    const string Data = "D:/uma/unity-live/data/mod4/";
    const int Capacity = 737;
    const int FrameCount = 4660;

    [Serializable] sealed class Schema { public float[] sprite1RectNorm,sprite2RectNorm,canvasRectPx; }
    [Serializable] sealed class State { public float[] col,uvScale,scroll; }
    [Serializable] sealed class Row { public int frame; public State[] strips; }
    [Serializable] sealed class Doc { public Schema[] strips; public Row[] frames; public float[] videoTint; }
    [StructLayout(LayoutKind.Sequential,Pack=4)]
    struct Element { public uint a,b,c,d,e,f,g,h,i,j,k,l,m,n; }
    static Doc doc;
    static RenderTexture borrowedCanvas;
    static readonly Vector4[] pan=new Vector4[6], tint=new Vector4[6];
    static readonly int[] offsets=new int[FrameCount];
    static readonly Element[] staging=new Element[Capacity];
    static readonly List<Renderer> beams=new List<Renderer>();
    static readonly List<Material> strips=new List<Material>();
    static readonly List<Material> monitors=new List<Material>();
    static MaterialPropertyBlock block;
    static Material flare,compose,arch;
    static Texture2D atlas,normals;
    static Texture oldNormal;
    static ComputeBuffer elements;
    static GameObject owner;
    static Mesh quads;
    static MeshRenderer draw;
    static byte[] data;

    static Vector4 V4(float[] a) => new Vector4(a[0],a[1],a[2],a[3]);
    static Material CreateMaterial(string suffix)
    {
        var shader=Shader.Find("Hidden/FinalStageVfx/"+suffix);
        if (!shader || !shader.isSupported) throw new InvalidOperationException("Missing FinalStageVfx shader "+suffix);
        return new Material(shader) { name="FinalStageVfx "+suffix, hideFlags=HideFlags.HideAndDontSave };
    }
    static void Initialize(Camera cam)
    {
        data=File.ReadAllBytes(Work+"screen-flare.bin");
        int pos=0;
        for(int f=0;f<FrameCount;f++)
        {
            offsets[f]=pos;
            int count=BitConverter.ToInt32(data,pos+4);
            if (count<0 || count>Capacity) throw new InvalidDataException("P16 flare count");
            pos+=8+count*56;
        }
        if (pos!=data.Length || Marshal.SizeOf<Element>()!=56) throw new InvalidDataException("P16 flare stride");
        atlas=new Texture2D(2048,2048,TextureFormat.DXT1,true,false)
            {name="FinalStageVfx BC1",filterMode=FilterMode.Bilinear,wrapMode=TextureWrapMode.Repeat,anisoLevel=2};
        atlas.LoadRawTextureData(File.ReadAllBytes(Source+"eff_flare_atlas_tex_01.bc1"));
        atlas.Apply(false,true);
        flare=CreateMaterial("Flare");
        flare.mainTexture=atlas;
        elements=new ComputeBuffer(Capacity,56);
        flare.SetBuffer("_Observed",elements);
        quads=new Mesh {name="FinalStageVfx P16 quads",indexFormat=IndexFormat.UInt32};
        quads.vertices=new Vector3[Capacity*4];
        var indices=new int[Capacity*6];
        for(int j=0;j<Capacity;j++)
        {
            int i=j*6,v=j*4;
            indices[i]=v; indices[i+1]=v+1; indices[i+2]=v+2;
            indices[i+3]=v+2; indices[i+4]=v+1; indices[i+5]=v+3;
        }
        quads.triangles=indices;
        quads.bounds=new Bounds(Vector3.zero,Vector3.one*4);
        owner=new GameObject("FinalStageVfx_P16"){ hideFlags=HideFlags.HideAndDontSave };
        owner.transform.SetParent(cam.transform,false);
        owner.transform.localPosition=Vector3.forward*(cam.nearClipPlane+1f);
        owner.AddComponent<MeshFilter>().sharedMesh=quads;
        draw=owner.AddComponent<MeshRenderer>();
        draw.sharedMaterial=flare;
        draw.shadowCastingMode=ShadowCastingMode.Off;
        draw.receiveShadows=false;
        draw.allowOcclusionWhenDynamic=false;
        draw.lightProbeUsage=LightProbeUsage.Off;
        draw.reflectionProbeUsage=ReflectionProbeUsage.Off;
        block=new MaterialPropertyBlock();
        foreach (Renderer rend in Object.FindObjectsOfType<MeshRenderer>(true))
        {
            if (rend.name.StartsWith("S4B_Beam_",StringComparison.Ordinal)) { beams.Add(rend); continue; }
            Material mat=rend.sharedMaterial;
            if (!mat) continue;
            if (mat.name.StartsWith("M8_Strip_",StringComparison.Ordinal)) strips.Add(mat);
            if (mat.name.StartsWith("M8_Monitor_",StringComparison.Ordinal)) monitors.Add(mat);
            if (mat.name=="M8_m_live_arch_00_std00") arch=mat;
        }
        if (arch) FixArchNormal();
        FinalStageLightingFloor.Apply();
        if (strips.Count!=0)
        {
            borrowedCanvas=strips[0].GetTexture("_CanvasTex") as RenderTexture;
            Material repeat=Array.Find(Resources.FindObjectsOfTypeAll<Material>(),m=>m.name=="M8_StripRepeat");
            if (!repeat || !borrowedCanvas || !repeat.GetTexture("_Atlas")) throw new InvalidDataException("M8 Canvas or sprite atlas missing");
            compose=CreateMaterial("Canvas");
            compose.SetTexture("_Atlas",repeat.GetTexture("_Atlas"));
            doc=JsonUtility.FromJson<Doc>(File.ReadAllText(Data+"mod4_monitor_strips_4660.json"));
            if (doc.frames.Length!=FrameCount || doc.strips.Length!=6) throw new InvalidDataException("M8 monitor timeline length");
            var a=new Vector4[6]; var b=new Vector4[6];
            for (int j=0;j<6;j++)
            {
                Schema s=doc.strips[j];
                if (V4(s.canvasRectPx)!=new Vector4(0,120-24*j,336,24)) throw new InvalidDataException("Canvas band layout");
                a[j]=V4(s.sprite1RectNorm); b[j]=V4(s.sprite2RectNorm);
            }
            compose.SetVectorArray("_A",a); compose.SetVectorArray("_B",b);
            compose.SetVector("_Movie",V4(doc.videoTint));
            foreach (var strip in strips)
            {
                strip.SetFloat("_StripBoost",1f);
                strip.SetColor("_EmissionColor",new Color(.749f,.749f,.749f,1f));
            }
            foreach (var mat in monitors) mat.SetColor("_Color",Color.black);
        }
        Debug.Log("[FinalStageVfx] P16=4660 beams="+beams.Count+" monitors="+monitors.Count+" strips="+strips.Count+" archAG="+(normals!=null));
    }

    static void FixArchNormal()
    {
        // Source material 3406201833630036565 has zero emission. Its DXT5nm
        // normal is packed in AG. Feed the existing stage BRDF linear RG,
        // leaving the original animated Q/S spot and point sources in charge.
        oldNormal=arch.GetTexture("_BumpMap");
        var src=oldNormal as Texture2D;
        if (!src || !src.isReadable) return;
        Color32[] px=src.GetPixels32();
        for(int j=0;j<px.Length;j++) px[j].r=(byte)((px[j].r*px[j].a+127)/255);
        normals=new Texture2D(src.width,src.height,TextureFormat.RGBA32,true,true)
            { name="FinalStageVfx arch AG to RG",wrapMode=src.wrapMode };
        normals.SetPixels32(px); normals.Apply(true,true);
        arch.SetTexture("_BumpMap",normals);
        // The full-resolution source has temporal AA. Limit the unresolved
        // specular lobe on the narrow metal leading in the 544p still pass.
        arch.SetFloat("_Smoothness",0.55f);
    }

    public static void Apply(Camera camera,int frame)
    {
        if (!Enabled) return;
        if (data==null) Initialize(camera);
        int pos=offsets[frame], count=BitConverter.ToInt32(data,pos+4);
        draw.enabled=count!=0;
        if (count>0)
        {
            MemoryMarshal.Cast<byte,Element>(new ReadOnlySpan<byte>(data,pos+8,count*56)).CopyTo(staging);
            elements.SetData(staging,0,0,count);
            quads.SetSubMesh(0,new SubMeshDescriptor(0,count*6,MeshTopology.Triangles)
                {firstVertex=0,vertexCount=count*4,bounds=quads.bounds},MeshUpdateFlags.DontRecalculateBounds);
        }
        // Only suppress C9's approximate aperture sprite while P16 owns the
        // same screen effect. All volumetric, cookie and decal data stay intact.
        foreach (var beam in beams)
        {
            if (!beam || !beam.gameObject.activeInHierarchy) continue;
            beam.GetPropertyBlock(block);
            if (block.GetFloat("_C9FlareScale")==0) continue;
            block.SetFloat("_C9FlareScale",0);
            beam.SetPropertyBlock(block);
        }
        if (compose && borrowedCanvas && Video)
        {
            Row row=doc.frames[frame];
            if(row.frame!=frame || row.strips.Length!=6) throw new InvalidDataException("Monitor strip row");
            for(int j=0;j<6;j++)
            {
                State s=row.strips[j];
                pan[j]=new Vector4(s.uvScale[0],s.uvScale[1],s.scroll[0],s.scroll[1]);
                tint[j]=V4(s.col);
            }
            compose.SetVectorArray("_Pan",pan);
            compose.SetVectorArray("_Tint",tint);
            var prev=RenderTexture.active;
            try { Graphics.Blit(Video,borrowedCanvas,compose,0); }
            finally { RenderTexture.active=prev; }
        }
        if(frame==15||frame==555||frame==1200||frame==2100||frame==2375||frame==3200||frame==4200)
            Debug.Log("[FinalStageVfx] f="+frame+" P16="+BitConverter.ToInt32(data,pos)+" elements="+count+" movie="+(Video?Video.name:"none"));
    }

    public static void Cleanup()
    {
        if (arch && normals) arch.SetTexture("_BumpMap",oldNormal);
        FinalStageLightingFloor.Cleanup();
        if (owner) Object.DestroyImmediate(owner);
        if (quads) Object.DestroyImmediate(quads);
        if (compose) Object.DestroyImmediate(compose);
        if (flare) Object.DestroyImmediate(flare);
        if (atlas) Object.DestroyImmediate(atlas);
        if (normals) Object.DestroyImmediate(normals);
        elements?.Dispose(); elements=null;
        data=null; block=null; doc=null; draw=null; owner=null;
        borrowedCanvas=null; arch=null; oldNormal=null; normals=null; Video=null;
        quads=null; compose=null; flare=null; atlas=null;
        beams.Clear(); strips.Clear(); monitors.Clear();
    }
}
