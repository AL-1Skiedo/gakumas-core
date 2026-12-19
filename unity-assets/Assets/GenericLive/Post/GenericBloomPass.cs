using System;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // The frozen seven-level path is unchanged when no streak is active.
    // Here "iterations" counts the prefilter as down[0].
    internal sealed class GenericBloomPass : ScriptableRenderPass, IDisposable
    {
        internal const int LegacyIterations = 7;
        readonly RTHandle[] down = new RTHandle[LegacyIterations];
        readonly RTHandle[] up = new RTHandle[LegacyIterations-1];
        readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
        readonly Material material;
        readonly int[] submitted = new int[5];
        readonly bool evidence = Environment.GetEnvironmentVariable("GAKUMAS_POST_EVIDENCE")=="1";
        GakumasVLBloomPass.Frame frame;
        int iterations;
        NativePost4 streak;
#if UNITY_EDITOR
        // Keep both sides of the additive blend independent of the presented texture.
        internal readonly string splitPath = Environment.GetEnvironmentVariable("GAKUMAS_BLOOM_SPLIT_QA");
        readonly string[] splitFrames = (Environment.GetEnvironmentVariable("GAKUMAS_UBER_QA") ?? "").Split(',');
        internal bool Split => !string.IsNullOrEmpty(splitPath) && Array.IndexOf(splitFrames,frame.frame.ToString())>=0;
        internal RTHandle beforeFlare, flareOnly;
#endif

        static readonly int Source = Shader.PropertyToID("_BloomSource");
        static readonly int Skip = Shader.PropertyToID("_BloomSkip");
        static readonly int Texel = Shader.PropertyToID("_BloomTexel");
        static readonly int Settings = Shader.PropertyToID("_BloomSettings");
        static readonly int Tint = Shader.PropertyToID("_BloomTint");
        static readonly int EllipseTransform = Shader.PropertyToID("_EllipseTransform");
        static readonly int EllipseInner = Shader.PropertyToID("_EllipseInner");
        static readonly int EllipseOuter = Shader.PropertyToID("_EllipseOuter");

        internal GenericBloomPass()
        {
            var shader = Resources.Load<Shader>("GakumasVLBloom");
            if (!shader) throw new InvalidDataException("Missing GakumasVLBloom shader");
            material = CoreUtils.CreateEngineMaterial(shader);
#if !UNITY_EDITOR
            StudioResources.Mat("Post.Bloom",material);
#endif
            renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing+1);
            ConfigureInput(ScriptableRenderPassInput.Color);
        }

        internal Texture Output => up[0].rt;

        internal void Select(GakumasVLBloomPass.Frame frame, int iterations, NativePost4 streak=null)
        {
            if (iterations<2 || iterations>LegacyIterations)
                throw new ArgumentOutOfRangeException(nameof(iterations));
            this.frame = frame ?? throw new ArgumentNullException(nameof(frame));
            this.iterations = iterations;
            this.streak = streak;
        }

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
            if (frame==null) throw new InvalidOperationException("Select the Bloom frame before enqueueing");
            var desc = data.cameraData.cameraTargetDescriptor;
            desc.graphicsFormat = GraphicsFormat.B10G11R11_UFloatPack32;
            if (!SystemInfo.IsFormatSupported(desc.graphicsFormat,FormatUsage.Render))
                throw new NotSupportedException("R11G11B10 Bloom");
            desc.depthBufferBits = 0;
            desc.msaaSamples = 1;
            desc.useMipMap = desc.autoGenerateMips = desc.useDynamicScale = false;
            for (int level=0; level<iterations; ++level)
            {
                desc.width = Mathf.Max(1,desc.width/2);
                desc.height = Mathf.Max(1,desc.height/2);
                Allocate(ref down[level],desc,"VLBloomDown"+level);
#if UNITY_EDITOR
                if (level==0 && Split)
                {
                    Allocate(ref beforeFlare,desc,"BloomBeforeFlare");
                    Allocate(ref flareOnly,desc,"IsolatedFlare");
                }
#endif
                if (level<iterations-1 || (streak!=null && level==1))
                    Allocate(ref up[level],desc,"VLBloomUp"+level);
            }
        }

        static void Allocate(ref RTHandle handle, RenderTextureDescriptor desc, string name)
        {
#if !UNITY_EDITOR
            if(RenderingUtils.ReAllocateIfNeeded(ref handle,desc,FilterMode.Bilinear,TextureWrapMode.Clamp,
                false,1,0f,name))StudioResources.Rt(name,handle.rt);
#else
            RenderingUtils.ReAllocateIfNeeded(ref handle,desc,FilterMode.Bilinear,TextureWrapMode.Clamp,
                false,1,0f,name);
#endif
            if (handle.rt.graphicsFormat!=desc.graphicsFormat)
                throw new InvalidDataException("Bloom render texture format substitution");
        }

        void Draw(CommandBuffer cmd, RTHandle target, int pass, RenderBufferLoadAction load)
        {
            cmd.SetRenderTarget(target.nameID,load,RenderBufferStoreAction.Store);
            cmd.SetViewport(new Rect(0,0,target.rt.width,target.rt.height));
            cmd.DrawProcedural(Matrix4x4.identity,material,pass,MeshTopology.Triangles,3,1,block);
            if (evidence) submitted[pass]++;
        }

        void Filter(CommandBuffer cmd, Texture source, RTHandle target, Texture skip, int pass)
        {
            block.Clear();
            block.SetTexture(Source,source);
            if (skip!=null) block.SetTexture(Skip,skip);
            block.SetVector(Texel,new Vector4(1f/source.width,1f/source.height,source.width,source.height));
            block.SetVector(Settings,frame.settings);
            block.SetVector(Tint,frame.tint);
            Draw(cmd,target,pass,RenderBufferLoadAction.DontCare);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var source = data.cameraData.renderer.cameraColorTargetHandle.rt;
            if (!source || source.antiAliasing!=1)
                throw new InvalidDataException("Bloom requires resolved camera HDR");
            var cmd = CommandBufferPool.Get("Native VLBloom");
            try
            {
#if !UNITY_EDITOR
                GpuCost.Begin(cmd,"VLBloom");
#endif
                if (evidence) Array.Clear(submitted,0,submitted.Length);
                Texture last = source;
                for (int level=0; level<iterations; ++level)
                {
                    Filter(cmd,last,down[level],null,level==0 ? 0 : 1);
                    last = down[level].rt;
                }
                for (int level=iterations-2; level>=0; --level)
                {
                    Filter(cmd,last,up[level],down[level].rt,level==0 ? 3 : 2);
                    last = up[level].rt;
                }
                streak?.AddStreak(cmd,frame.frame,source,down,up);
#if UNITY_EDITOR
                if (Split)
                {
                    cmd.CopyTexture(up[0].rt,beforeFlare.rt);
                    CoreUtils.SetRenderTarget(cmd,flareOnly,ClearFlag.Color,Color.clear);
                    Debug.Log($"[BloomSplit] f={frame.frame} levels={iterations} streak={streak!=null} ellipses={frame.ellipses.Length} settings={frame.settings.ToString("R")}");
                }
#endif
                foreach (var e in frame.ellipses)
                {
                    block.Clear();
                    block.SetVector(EllipseTransform,e.transform);
                    block.SetVector(EllipseInner,e.inner);
                    block.SetVector(EllipseOuter,e.outer);
#if UNITY_EDITOR
                    if (Split)
                    {
                        CoreUtils.SetRenderTarget(cmd,flareOnly);
                        cmd.DrawProcedural(Matrix4x4.identity,material,4,MeshTopology.Triangles,3,1,block);
                    }
#endif
                    Draw(cmd,up[0],4,RenderBufferLoadAction.Load);
                }
#if !UNITY_EDITOR
GpuCost.End(cmd,"VLBloom");
#endif
#if UNITY_EDITOR
                GakumasBakedGradingRendererFeature.ObserveBloom?.Invoke(cmd,source,up[0].rt,frame.frame);
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("BloomCommands",1);
#endif
                context.ExecuteCommandBuffer(cmd);
#if !UNITY_EDITOR
                CpuPassCost.Mark("BloomCommands",-1);
#endif
                if (evidence)
                {
                    int draws=0;
                    foreach (int count in submitted) draws+=count;
                    var smallest=down[iterations-1].rt;
                    Debug.Log($"[GenericBloom] f={frame.frame} iterations={iterations} src={source.width}x{source.height} min={smallest.width}x{smallest.height} pre={submitted[0]} down={submitted[1]} up={submitted[2]} final={submitted[3]} ellipses={submitted[4]} draws={draws}");
                }
            }
            finally { CommandBufferPool.Release(cmd); }
        }

        public void Dispose()
        {
#if UNITY_EDITOR
            beforeFlare?.Release();
            flareOnly?.Release();
#endif
            foreach (var item in down) item?.Release();
            foreach (var item in up) item?.Release();
            CoreUtils.Destroy(material);
        }
    }
}
