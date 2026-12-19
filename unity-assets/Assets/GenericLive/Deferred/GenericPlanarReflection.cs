using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// PlanarReflection and SSR share a half-resolution trace. Forward performers
// write positive alpha directly and do not enter the lit-stage history.
public sealed class GenericPlanarReflection : IDisposable
{
    struct Plane
    {
        public bool enabled;
        public Vector3 origin,normal;
        public Matrix4x4 box;
        public int layerMask,low,high;
        public uint rendererMask;
    }
    // UniversalRenderPipelineGlobalSettings.PlanarEmissionLayerMask.
    // RenderPlanarReflection sets bit 17 on the color filter independently
    // of the serialized actor mask and the bit-16 depth-only selection.
    const uint PlanarEmissionLayerMask=1u<<17;
    struct Emission
    {
        public Renderer renderer;
        public Material material;
        public int slot,queue,pass;
        public uint layer;
    }
    static readonly List<Emission> emissions=new List<Emission>();
    static Vector4 fog,fogColor,sphere,sphereColor;
    readonly UnityEngine.Plane[] frustum=new UnityEngine.Plane[6];
    public static void ClearStage()
    {
        emissions.Clear();
        fog=fogColor=sphere=sphereColor=Vector4.zero;
    }
    public static void SetFog(Vector4 density,Vector4 color,Vector4 center,Vector4 tint)
    {
        fog=density;fogColor=color;sphere=center;sphereColor=tint;
    }
    public static void RegisterCanvas(Renderer renderer,Material material,int slot,uint sourceLayerBit,int queue)
    {
        int pass=material.FindPass("GenericPlanarCanvas");
        if(pass<0) throw new InvalidOperationException("Missing CanvasEmission performance pass");
        if(sourceLayerBit==0)
        {
            Debug.LogWarning("Stage stream lacks original GameObject layers. Re-export with generic_stage.py for planar emission.");
            return;
        }
        emissions.Add(new Emission{renderer=renderer,material=material,slot=slot,layer=sourceLayerBit,
            queue=queue<0 ? material.renderQueue : queue,pass=pass});
    }
    int DrawCanvas(CommandBuffer cmd,in Plane p,Matrix4x4 culling)
    {
        if(emissions.Count==0)return 0;
        GeometryUtility.CalculateFrustumPlanes(culling,frustum);
        cmd.SetGlobalVector("_GenericPlanarFog",fog);
        cmd.SetGlobalVector("_GenericPlanarFogColor",fogColor);
        cmd.SetGlobalVector("_GenericPlanarSphere",sphere);
        cmd.SetGlobalVector("_GenericPlanarSphereColor",sphereColor);
        int count=0;
        foreach(var e in emissions)
        {
            var r=e.renderer;
            if(!r || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy ||
               (e.layer & (uint)p.layerMask)==0 || (p.rendererMask & r.renderingLayerMask)==0 ||
               e.queue<p.low || e.queue>p.high || !GeometryUtility.TestPlanesAABB(frustum,r.bounds))continue;
            cmd.DrawRenderer(r,e.material,e.slot,e.pass);
            count++;
        }
        return count;
    }
    static Plane[] surfaces=Array.Empty<Plane>();
    public static void Bind(int count) { surfaces=count==0 ? Array.Empty<Plane>() : new Plane[count]; }
    public static void Place(int index,bool active,Vector3 center,Quaternion orientation,float[] size,
                             int layers,uint mask,int low,int high)
    {
        if(!active){surfaces[index]=default;return;}
        if(size==null || size.Length!=2)throw new ArgumentException("Missing plane dimensions");
        surfaces[index]=new Plane { enabled=true,origin=center,normal=orientation*Vector3.up,
            // The source volume is a unit cube with a 5 cm deep center slab.
            box=Matrix4x4.TRS(center,orientation,new Vector3(size[0],.05f,size[1])),
            layerMask=layers,rendererMask=mask|PlanarEmissionLayerMask,low=low,high=high };
    }
    RTHandle buffer;
    Mesh cube;
    readonly List<Material> slots=new List<Material>();
    readonly bool qa=Environment.GetEnvironmentVariable("GAKUMAS_PLANAR_QA")=="1";
    public void Setup(RenderTextureDescriptor desc)
    {
        if(surfaces.Length==0)return;
        desc.graphicsFormat=GraphicsFormat.None;
        desc.depthStencilFormat=GraphicsFormat.D24_UNorm_S8_UInt;
        desc.msaaSamples=1;
        desc.useMipMap=false;desc.autoGenerateMips=false;desc.mipCount=1;
        RenderingUtils.ReAllocateIfNeeded(ref buffer,desc,FilterMode.Point,TextureWrapMode.Clamp,name:"_PlanarDepth");
        if(!cube)cube=Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        if(!cube)throw new InvalidOperationException("Planar stencil volume mesh missing");
    }
    static Matrix4x4 Mirror(in Plane p)
    {
        var n=p.normal;
        var m=Matrix4x4.identity;
        for(int i=0;i<3;i++)for(int j=0;j<3;j++)m[i,j]-=2*n[i]*n[j];
        m.SetColumn(3,new Vector4(0,0,0,1)+(Vector4)(2*Vector3.Dot(p.origin,n)*n));
        return m;
    }
    int Perform(CommandBuffer cmd,Renderer r,in Plane p)
    {
        if(!r || !r.enabled || !r.gameObject.activeInHierarchy ||
           ((1<<r.gameObject.layer)&p.layerMask)==0 || (r.renderingLayerMask&p.rendererMask)==0)return 0;
        r.GetSharedMaterials(slots);
        int count=0;
        for(int i=0;i<slots.Count;i++)
        {
            var m=slots[i];
            if(!m || m.renderQueue<p.low || m.renderQueue>p.high)continue;
            int pass=m.FindPass("GenericPlanarActor");
            // Iris and eye glint are absent from the source performance pass.
            if(pass<0 || m.GetFloat("_ShaderType")==5f)continue;
            cmd.DrawRenderer(r,m,i,pass);
            count++;
        }
        slots.Clear();
        return count;
    }
    public bool Draw(CommandBuffer cmd,Camera camera,RTHandle trace,Material mat,Renderer[] actors,Renderer mic,int frame)
    {
        if(buffer==null || surfaces.Length==0 || actors==null)return false;
        bool bound=false;
        foreach(var p in surfaces)
        {
            if(!p.enabled || Vector3.Dot(camera.transform.position-p.origin,p.normal)<=0)continue;
            if(!bound)
            {
                CoreUtils.SetRenderTarget(cmd,trace,buffer,ClearFlag.All,Color.clear);
                cmd.SetViewport(new Rect(0,0,trace.rt.width,trace.rt.height));
                cmd.DrawProcedural(Matrix4x4.identity,mat,18,MeshTopology.Triangles,3);
                bound=true;
            }
            cmd.DrawMesh(cube,p.box,mat,0,19);
            cmd.SetGlobalVector("_GenericPlaneNormal",p.normal);
            cmd.DrawMesh(cube,p.box,mat,0,20);
            var mirror=Mirror(p);
            var view=camera.worldToCameraMatrix*mirror;
            var eye=mirror.MultiplyPoint3x4(camera.transform.position);
            // Native oblique near plane is 1 cm above the reflecting surface.
            var cp=view.MultiplyPoint3x4(p.origin+p.normal*.01f);
            var cn=view.MultiplyVector(p.normal).normalized;
            var clip=new Vector4(cn.x,cn.y,cn.z,-Vector3.Dot(cp,cn));
            var oblique=camera.CalculateObliqueMatrix(clip);
            var projection=GL.GetGPUProjectionMatrix(oblique,true);
            cmd.SetGlobalMatrix("_GenericPlanarVP",projection*view);
            cmd.SetGlobalMatrix("_GenericPlanarView",view);
            cmd.SetGlobalVector("_GenericPlanarEye",eye);
            cmd.SetGlobalFloat("_GenericPlanarMipBias",Mathf.Log((float)trace.rt.width/camera.pixelWidth,2));
            int count=0;bool hasMic=false;
            cmd.SetInvertCulling(true);
            foreach(var actor in actors)
            {
                hasMic|=actor==mic;
                count+=Perform(cmd,actor,p);
            }
            if(!hasMic)count+=Perform(cmd,mic,p);
            int canvas=DrawCanvas(cmd,p,oblique*view);
            cmd.SetInvertCulling(false);
            cmd.DrawProcedural(Matrix4x4.identity,mat,21,MeshTopology.Triangles,3);
            if(qa)Debug.Log($"[GenericPlanar] f={frame} view={camera.name} normal={p.normal} eye={eye} draws={count} canvas={canvas} near={clip}");
        }
        if(bound)cmd.DrawProcedural(Matrix4x4.identity,mat,22,MeshTopology.Triangles,3);
        return bound;
    }
    public void Dispose(){ buffer?.Release();buffer=null;slots.Clear(); }
}

