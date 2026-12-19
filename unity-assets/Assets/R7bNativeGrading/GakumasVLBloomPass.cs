using System;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // 只在已有帧合同与烘焙分级同时启用时执行。所有金字塔缓冲区共用原来的 HDR 编码。
    internal sealed class GakumasVLBloomPass : ScriptableRenderPass, IDisposable
    {
        [Serializable] internal sealed class Ellipse { public Vector4 transform, inner, outer; }
        [Serializable] internal sealed class Frame
        {
            public int frame, present, program;
            public Vector4 settings, tint, uber137, uber145, uber146, uber147;
            public Ellipse[] ellipses;
        }
        [Serializable] sealed class Frames { public Frame[] frames; }
        static Frames settings;
        static string settingsPath;
        internal static Frame GetFrame(int number)
        {
            // Wave2 Task3：全曲 4,660 帧 Bloom 清单（GAKUMAS_FULL_SONG_NATIVE=1）。
            bool fullSong = Environment.GetEnvironmentVariable("GAKUMAS_FULL_SONG_NATIVE") == "1";
            string path = fullSong ? Environment.GetEnvironmentVariable("GAKUMAS_R7B_BLOOM_FRAMES") : null;
            if (fullSong && string.IsNullOrEmpty(path))
                throw new InvalidDataException("GAKUMAS_R7B_BLOOM_FRAMES missing (full song)");

            if (settings == null || (fullSong && settingsPath != path))
            {
                if (fullSong)
                {
                    settingsPath = path;
                    settings = JsonUtility.FromJson<Frames>(File.ReadAllText(path));
                }
                else
                {
                    var asset = Resources.Load<TextAsset>("GakumasVLBloomFrames");
                    if (asset == null) throw new FileNotFoundException("GakumasVLBloomFrames");
                    settings = JsonUtility.FromJson<Frames>(asset.text);
                }
            }
            var frame = Array.Find(settings.frames, item => item.frame == number);
            if (frame == null || frame.ellipses == null) throw new InvalidDataException("Missing Bloom frame " + number);
            return frame;
        }

        static readonly int Source = Shader.PropertyToID("_BloomSource"), Skip = Shader.PropertyToID("_BloomSkip");
        static readonly int Texel = Shader.PropertyToID("_BloomTexel"), Settings = Shader.PropertyToID("_BloomSettings");
        static readonly int Tint = Shader.PropertyToID("_BloomTint"), Transform = Shader.PropertyToID("_EllipseTransform");
        static readonly int Inner = Shader.PropertyToID("_EllipseInner"), Outer = Shader.PropertyToID("_EllipseOuter");
        readonly RTHandle[] down = new RTHandle[7], up = new RTHandle[6];
        readonly MaterialPropertyBlock props = new MaterialPropertyBlock();
        readonly Material material;
        Frame frame;
        internal Texture Output => up[0].rt;
        internal void Select(Frame value) { frame = value; }

        internal GakumasVLBloomPass()
        {
            var shader = Resources.Load<Shader>("GakumasVLBloom");
            if (shader == null) throw new InvalidDataException("Missing GakumasVLBloom shader");
            material = CoreUtils.CreateEngineMaterial(shader);
            renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing + 1);
            ConfigureInput(ScriptableRenderPassInput.Color);
        }

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
            var desc = data.cameraData.cameraTargetDescriptor;
            desc.graphicsFormat = GraphicsFormat.B10G11R11_UFloatPack32;
            if (!SystemInfo.IsFormatSupported(desc.graphicsFormat, FormatUsage.Render))
                throw new NotSupportedException("R11G11B10 Bloom");
            desc.depthBufferBits = 0;
            desc.msaaSamples = 1;
            desc.useMipMap = desc.autoGenerateMips = desc.useDynamicScale = false;
            for (int i = 0; i < down.Length; i++)
            {
                desc.width = Mathf.Max(1, desc.width / 2);
                desc.height = Mathf.Max(1, desc.height / 2);
                RenderingUtils.ReAllocateIfNeeded(ref down[i], desc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "VLBloomDown" + i);
                if (i < up.Length)
                    RenderingUtils.ReAllocateIfNeeded(ref up[i], desc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "VLBloomUp" + i);
                if (down[i].rt.graphicsFormat != desc.graphicsFormat || (i < up.Length && up[i].rt.graphicsFormat != desc.graphicsFormat))
                    throw new InvalidDataException("Bloom render texture format substitution");
            }
        }

        void Draw(CommandBuffer cmd, RTHandle dst, int pass, RenderBufferLoadAction load)
        {
            cmd.SetRenderTarget(dst.nameID, load, RenderBufferStoreAction.Store);
            cmd.SetViewport(new Rect(0, 0, dst.rt.width, dst.rt.height));
            cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3, 1, props);
        }

        void Filter(CommandBuffer cmd, Texture src, RTHandle dst, Texture skip, int pass)
        {
            props.Clear();
            props.SetTexture(Source, src);
            if (skip != null) props.SetTexture(Skip, skip);
            props.SetVector(Texel, new Vector4(1f/src.width, 1f/src.height, src.width, src.height));
            props.SetVector(Settings, frame.settings);
            props.SetVector(Tint, frame.tint);
            Draw(cmd, dst, pass, RenderBufferLoadAction.DontCare);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var input = data.cameraData.renderer.cameraColorTargetHandle.rt;
            if (input == null || input.antiAliasing != 1) throw new InvalidDataException("Bloom requires resolved camera HDR");
            var cmd = CommandBufferPool.Get("Native VLBloom");
            try
            {
                Texture current = input;
                for (int i = 0; i < down.Length; i++)
                {
                    Filter(cmd, current, down[i], null, i == 0 ? 0 : 1);
                    current = down[i].rt;
                }
                for (int i = up.Length - 1; i >= 0; i--)
                {
                    Filter(cmd, current, up[i], down[i].rt, i == 0 ? 3 : 2);
                    current = up[i].rt;
                }
                foreach (var ellipse in frame.ellipses)
                {
                    props.Clear();
                    props.SetVector(Transform, ellipse.transform);
                    props.SetVector(Inner, ellipse.inner);
                    props.SetVector(Outer, ellipse.outer);
                    Draw(cmd, up[0], 4, RenderBufferLoadAction.Load);
                }
#if UNITY_EDITOR
                GakumasBakedGradingRendererFeature.ObserveBloom?.Invoke(cmd, input, up[0].rt, frame.frame);
#endif
                context.ExecuteCommandBuffer(cmd);
            }
            finally { CommandBufferPool.Release(cmd); }
        }

        public void Dispose()
        {
            foreach (var rt in down) rt?.Release();
            foreach (var rt in up) rt?.Release();
            CoreUtils.Destroy(material);
        }
    }
}
