#if !UNITY_EDITOR
// Standalone subset of Stage4bLightConsumer. GenericBeamRenderer owns optics and decals.
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
namespace TrueLive.All001 {
    sealed partial class Stage4bLightConsumer : IDisposable {
        sealed class BeamDepth : ScriptableRenderPass
        {
            public BeamDepth()
            {
                renderPassEvent=RenderPassEvent.BeforeRenderingTransparents;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }
            public override void Execute(ScriptableRenderContext context,ref RenderingData data) {}
        }
        BeamDepth needDepth;
        Texture2D flareAtlas;
        void BeforeCamera(ScriptableRenderContext context, Camera camera)
        {
            if (GenericDeferredFeature.IsView(camera,ctx.MainCamera))
                camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(needDepth);
        }

        readonly LiveContext ctx;
        readonly GameObject root;
        readonly MaterialPropertyBlock beamMPB=new MaterialPropertyBlock();
        Material beamMaterial;
        Mesh beamConeMesh,decalQuadMesh;
        public Stage4bLightConsumer(LiveContext context){
            ctx=context; program=GenericLightRig.For(ctx).data;root=new GameObject("Generic_Optics");
            try {InitOptics();}catch{Dispose();throw;}
        }
        public void Apply(int frame)=>DrawOptics(frame);
        public void Dispose(){
            RenderPipelineManager.beginCameraRendering-=BeforeCamera;
            foreach(var obj in new UnityEngine.Object[]{root,flareAtlas,beamMaterial,beamConeMesh,decalQuadMesh})
                if(obj)UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
#endif
