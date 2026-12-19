using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using TrueLive.All001;

// The custom LightMode keeps these out of the ordinary URP transparent pass.
// P5261 draws forward glass after fog, then particle billboards before the beams.
public static class GenericTransparentDraw
{
    sealed class Entry
    {
        public Renderer renderer;
        public Material material;
        public int slot;
        public float distance;
    }
    static readonly List<Entry> surfaces = new List<Entry>();
    static readonly List<Entry> effects = new List<Entry>();
    static readonly List<Entry> offsets = new List<Entry>();
    public static bool HasOffsets=>offsets.Count!=0;
    static readonly Plane[] planes = new Plane[6];
    // Source CB1 uses 256 entries per field. Share the camera's visible lights with the volume pass.
    const int LightLimit=256;
    static readonly Vector4[] positions=new Vector4[LightLimit], axes=new Vector4[LightLimit],
        colors=new Vector4[LightLimit], falloffs=new Vector4[LightLimit], switches=new Vector4[LightLimit];
    static int count;
    public static void SetCount(int length)=>count=Mathf.Clamp(length,0,LightLimit);
    public static void SetLight(int index,Vector4 position,Vector4 axis,Vector4 color,Vector4 attenuation,Vector4 controls)
    {
        if((uint)index>=LightLimit)return;
        positions[index]=position; axes[index]=axis; colors[index]=color;
        falloffs[index]=attenuation; switches[index]=controls;
    }
    public static void Register(Renderer r,Material material,int slot)
    {
        // Alpha-tested foliage is submitted with its original deferred pass by GenericStage.
        if(r is ParticleSystemRenderer && material.shader.name=="Environment/Vegetation" &&
           material.renderQueue==(int)RenderQueue.AlphaTest && material.IsKeywordEnabled("_ALPHATEST_ON"))return;
        var group = r is ParticleSystemRenderer ? effects : surfaces;
        group.Add(new Entry {renderer=r,material=material,slot=slot});
        if(r is ParticleSystemRenderer && material.GetShaderPassEnabled("Distortion") &&
           material.FindPass("Distortion")>=0)
            offsets.Add(group[group.Count-1]);
    }
    public static void Clear()
    {
        surfaces.Clear();
        effects.Clear();
        offsets.Clear();
        count=0;
    }
    static int Order(Entry a,Entry b)
    {
        int c=a.renderer.sortingOrder.CompareTo(b.renderer.sortingOrder);
        if(c==0)c=a.material.renderQueue.CompareTo(b.material.renderQueue);
        if(c==0)c=b.distance.CompareTo(a.distance);
        if(c==0)c=a.renderer.GetInstanceID().CompareTo(b.renderer.GetInstanceID());
        return c;
    }
    static void Submit(List<Entry> group,CommandBuffer cmd,Camera camera)
    {
        if(group.Count==0)return;
        GeometryUtility.CalculateFrustumPlanes(camera,planes);
        var eye=camera.transform.position;
        foreach(var item in group)item.distance=(item.renderer.bounds.center-eye).sqrMagnitude;
        group.Sort(Order);
        foreach(var item in group)
        {
            var r=item.renderer;
            if(!r.enabled || !r.gameObject.activeInHierarchy || (camera.cullingMask & (1<<r.gameObject.layer))==0)continue;
            if(!(r is ParticleSystemRenderer) && !GeometryUtility.TestPlanesAABB(planes,r.bounds))continue;
            cmd.DrawRenderer(r,item.material,item.slot,0);
#if UNITY_EDITOR
            GenericSubmitTrace.Active?.Surface(camera,r,item.material,item.slot);
#endif
        }
    }
    public static void Arches(CommandBuffer cmd,Camera camera,GenericPostFrame frame)
    {
        if(surfaces.Count==0)return;
        cmd.SetGlobalInt("_GenericForwardCount",count);
        if(count>0)
        {
            cmd.SetGlobalVectorArray("_GenericForwardPosition",positions);
            cmd.SetGlobalVectorArray("_GenericForwardAxis",axes);
            cmd.SetGlobalVectorArray("_GenericForwardColor",colors);
            cmd.SetGlobalVectorArray("_GenericForwardAttenuation",falloffs);
            cmd.SetGlobalVectorArray("_GenericForwardControls",switches);
        }
        cmd.SetGlobalVector("_GenericForwardFog",frame.Fog);
        cmd.SetGlobalVector("_GenericForwardFogColor",frame.ColorFog);
        cmd.SetGlobalVector("_GenericForwardSphere",frame.Sphere);
        cmd.SetGlobalVector("_GenericForwardSphereColor",frame.ColorSphere);
        Submit(surfaces,cmd,camera);
    }
    public static void Distortion(CommandBuffer cmd,Camera camera,int frame)
    {
        int submitted=0;
        foreach(var item in offsets)
        {
            var r=item.renderer;
            if(!r.enabled || !r.gameObject.activeInHierarchy || (camera.cullingMask & (1<<r.gameObject.layer))==0)continue;
            cmd.DrawRenderer(r,item.material,item.slot,item.material.FindPass("Distortion"));
            ++submitted;
        }
#if UNITY_EDITOR
        if(submitted>0 && System.Environment.GetEnvironmentVariable("GAKUMAS_DIAGNOSTIC_SWEEP")=="1" &&
            string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("GAKUMAS_FRAME_STREAM")))
            Debug.Log($"[ParticleOffsets] frame={frame} submitted={submitted} camera={camera.name}");
#endif
    }
    public static void Particles(CommandBuffer cmd,Camera camera)=>Submit(effects,cmd,camera);
}
