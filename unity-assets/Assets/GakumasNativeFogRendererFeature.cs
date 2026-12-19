using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    public sealed class GakumasNativeFogRendererFeature : ScriptableRendererFeature
    {
        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_FOG") == "1";

        static Camera frameCamera;
        static Renderer[] actorRenderers;
        static Renderer microphoneRenderer;

        public static void SetCameraActors(Camera camera, Renderer[] actors, Renderer microphone)
        {
            frameCamera = camera;
            actorRenderers = actors;
            microphoneRenderer = microphone;
        }

        Material material;
        FogPass pass;

        public override void Create()
        {
            if (!Enabled) return;
            if (!material)
            {
                var shader = Shader.Find("Hidden/Gakumas/DeferredFog");
                if (!shader || !shader.isSupported)
                    throw new InvalidOperationException("Native deferred fog shader missing or unsupported.");
                material = CoreUtils.CreateEngineMaterial(shader);
            }
            if (pass == null) pass = new FogPass(material);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
        {
            if (Enabled && pass != null && data.cameraData.camera == frameCamera)
                renderer.EnqueuePass(pass);
        }

        protected override void Dispose(bool disposing)
        {
            pass?.Dispose();
            pass = null;
            CoreUtils.Destroy(material);
            material = null;
        }

        sealed class FogPass : ScriptableRenderPass
        {
            static readonly int ActorMaskId = Shader.PropertyToID("_GakumasNativeFogActorMask");
            readonly Material material;
            RTHandle actorMask;

            internal FogPass(Material material)
            {
                this.material = material;
                renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing - 2);
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                var desc = data.cameraData.cameraTargetDescriptor;
                desc.depthBufferBits = 0;
                desc.depthStencilFormat = GraphicsFormat.None;
                desc.graphicsFormat = GraphicsFormat.R8_UNorm;
                desc.bindMS = false;
                RenderingUtils.ReAllocateIfNeeded(ref actorMask, desc, FilterMode.Point,
                    TextureWrapMode.Clamp, name: "_GakumasNativeFogActorMask");
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var renderer = data.cameraData.renderer;
                var cmd = CommandBufferPool.Get();
                try
                {
                    cmd.BeginSample("Native Deferred Fog / Actor Coverage");
                    CoreUtils.SetRenderTarget(cmd, actorMask, renderer.cameraDepthTargetHandle,
                        ClearFlag.Color, Color.clear);
                    if (actorRenderers != null)
                        foreach (var actor in actorRenderers) DrawVisibleActor(cmd, actor);
                    DrawVisibleActor(cmd, microphoneRenderer);
                    cmd.EndSample("Native Deferred Fog / Actor Coverage");

                    cmd.BeginSample("Native Deferred Fog / Composite");
                    CoreUtils.SetRenderTarget(cmd, renderer.cameraColorTargetHandle, renderer.cameraDepthTargetHandle);
                    cmd.SetGlobalTexture(ActorMaskId, actorMask.nameID);
                    cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
                    cmd.EndSample("Native Deferred Fog / Composite");
                    context.ExecuteCommandBuffer(cmd);
                }
                finally { CommandBufferPool.Release(cmd); }
            }

            void DrawVisibleActor(CommandBuffer cmd, Renderer renderer)
            {
                if (!renderer || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy)
                    return;
                var slots = renderer.sharedMaterials;
                for (int i = 0; i < slots.Length; ++i)
                {
                    if (!slots[i]) continue;
                    cmd.DrawRenderer(renderer, material, i, 1);
                    if (slots[i].FindPass("Outline") >= 0 && slots[i].GetShaderPassEnabled("Outline"))
                        cmd.DrawRenderer(renderer, material, i, 2);
                }
            }

            internal void Dispose() { actorMask?.Release(); }
        }
    }
}
