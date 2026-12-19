#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Reuse the native projection, visibility compute and atlas batch in a forward renderer.
public sealed partial class CatalogVenue
{
    [Serializable] sealed class AtlasList { public GenericFlares.Source[] sources; }
    sealed class FlarePass : ScriptableRenderPass
    {
        public float opacity;
        public FlarePass()
        {
            renderPassEvent=RenderPassEvent.BeforeRenderingPostProcessing;
            ConfigureInput(ScriptableRenderPassInput.Depth);
        }
        public override void Execute(ScriptableRenderContext context,ref RenderingData data)
        {
            Camera camera=data.cameraData.camera;
            var depth=data.cameraData.renderer.cameraDepthTargetHandle.rt;
            if(!depth||depth.depth==0)depth=camera.targetTexture;
            if(!depth||depth.depth==0)return;
            var cmd=CommandBufferPool.Get("Catalog flares");
            try
            {
                GenericFlares.Draw(cmd,camera,depth,opacity);
                context.ExecuteCommandBuffer(cmd);
            }
            finally{CommandBufferPool.Release(cmd);}
        }
    }
    GenericFlares.Source[] flareSources;
    LightProgram.Beam[] flareOwners;
    LightProgram.Node[] flareNodes;
    FlarePass flarePass;
    double flareFrameRate;
    Camera activeCamera;
    public int FlareSources=>flareSources?.Length??0;
    public string ShotKey {get;set;}
    public int EmittingFlares {get;private set;}
    void InitFlares(JObject doc)
    {
        if(program==null||!Has(doc["nativeFlares"]))return;
        var bank=JsonUtility.FromJson<AtlasList>(File.ReadAllText(FileFor((string)doc["nativeFlares"])));
        if(bank?.sources==null||bank.sources.Length==0)return;
        var owners=program.beams.ToDictionary(b=>b.id);
        var nodes=program.nodes.ToDictionary(n=>n.id);
        flareSources=bank.sources;
        flareFrameRate=(double)doc["fps"];
        flareNodes=new LightProgram.Node[flareSources.Length];flareOwners=new LightProgram.Beam[flareSources.Length];
        for(int i=0;i<flareSources.Length;i++)
        {
            var source=flareSources[i];var node=nodes[source.go];
            source.anchor=Child(source.id);
            flareNodes[i]=node;
            if(!string.IsNullOrEmpty(source.device))flareOwners[i]=owners[source.device];
        }
        GenericFlares.Bind(flareSources,key=>Image(key),Resources.Load<ComputeShader>("CatalogFlare"));
        flarePass=new FlarePass();
        RenderPipelineManager.beginCameraRendering+=EnqueueFlarePass;
    }
    void EnqueueFlarePass(ScriptableRenderContext context,Camera camera)
    {
        if(camera!=activeCamera||!camera||flarePass==null)return;
        camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(flarePass);
    }
    void UpdateFlares(double seconds,Camera camera,LiveConsoleEffects fx)
    {
        if(flarePass==null)return;
        activeCamera=fx==null||fx.Flares?camera:null;
        if(fx!=null)fx.DrewFlares=false;
        EmittingFlares=0;
        if(!activeCamera)return;
        for(int i=0;i<flareSources.Length;i++)
        {
            var f=flareSources[i];var n=flareNodes[i];var b=flareOwners[i];
            if(b!=null)
            {
                f.Drive(b.flareIndex,b.flareScale,V(b.color),b.intensity);
                if(b.flareIndex!=f.index)continue;
            }
            else if(f.clips.Length>0)
            {
                bool inClip=false;
                foreach(var cue in f.clips)if(seconds>=cue.start&&seconds<cue.end){inClip=true;break;}
                if(!inClip)continue;
            }
            bool enabled=n.visible||(b==null&&f.clips.Length>0);
            if(f.anchor.gameObject.activeSelf!=enabled)f.anchor.gameObject.SetActive(enabled);
            if(!enabled)continue;
            f.anchor.SetPositionAndRotation(V(n.world.Translation),Q(n.rotation));
            f.anchor.localScale=V(n.scale);EmittingFlares++;
        }
        flarePass.opacity=fx?.FlareOpacity??1;
        GenericFlares.Frame((int)Math.Floor(seconds*flareFrameRate),ShotKey,flareFrameRate);
        if(fx!=null)fx.DrewFlares=EmittingFlares>0;
    }
    void DisposeFlares()
    {
        if(flareSources==null)return;
        RenderPipelineManager.beginCameraRendering-=EnqueueFlarePass;
        GenericFlares.Clear();flareSources=null;flarePass=null;activeCamera=null;
    }
}

#endif
