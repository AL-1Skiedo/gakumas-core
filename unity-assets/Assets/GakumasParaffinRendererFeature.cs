using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    public sealed class GakumasParaffinRendererFeature : ScriptableRendererFeature
    {
        [Serializable] public sealed class Layer
        {
            public int type;
            public bool fixToBaseAspect;
            public float[] center, size, color0, color1;
        }

        [Serializable] public sealed class Settings
        {
            public float baseAspect;
            public Layer flare0, flare1;
        }

        static Camera frameCamera;
        static Settings settings;
        static int currentFrame;

        public static void SetFrame(Camera camera, Settings value, int frame = -1)
        {
            frameCamera = camera;
            currentFrame = frame;
            settings = value;
        }

        sealed class FlarePass : ScriptableRenderPass
        {
            readonly Material material;
            readonly MaterialPropertyBlock properties = new MaterialPropertyBlock();

            internal FlarePass(Material material)
            {
                this.material = material;
                // APPROX_TEMP：当前接入 HDR 相机色缓冲，原游戏相对 Bloom/LUT 顺序待实测。
                renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var value = settings;
                if (value == null || data.cameraData.camera != frameCamera) return;
                var desc = data.cameraData.cameraTargetDescriptor;
                float aspect = (float)desc.width / desc.height;
                var cmd = CommandBufferPool.Get("VLParaffin");
                try
                {
                    Draw(cmd, value.flare0, value.baseAspect, aspect);
                    Draw(cmd, value.flare1, value.baseAspect, aspect);
                    context.ExecuteCommandBuffer(cmd);
                }
                finally { CommandBufferPool.Release(cmd); }
            }

            void Draw(CommandBuffer cmd, Layer layer, float baseAspect, float aspect)
            {
                if (layer == null || layer.type == 0) return;
                if (layer.type < 1 || layer.type > 4)
                    throw new ArgumentOutOfRangeException(nameof(layer.type));
                var uniforms = Vector4.zero;
                if (layer.type != 3)
                {
                    if (layer.fixToBaseAspect && baseAspect <= 0f)
                        throw new InvalidOperationException("VLParaffin missing baseAspect");
                    float a = layer.fixToBaseAspect ? aspect / baseAspect : 1f;
                    float x = layer.size[0], y = layer.size[1];
                    if (layer.type == 4)
                        uniforms = new Vector4(Mathf.Max(0f, layer.center[0]), a, Mathf.Max(0.1f, x), Mathf.Max(0.1f, y));
                    else
                    {
                        if (x < 0.001f || y < 0.001f) return;
                        uniforms = new Vector4(-layer.center[0] / a, -layer.center[1], a / x, 1f / y);
                    }
                }
                properties.Clear();
                properties.SetVector("_Flare_Settings", uniforms);
                var color0 = Linear(layer.color0);
                properties.SetVector("_Flare_Color0", color0);
                if (layer.type == 1 || layer.type == 2)
                    properties.SetVector("_Flare_Color1", Linear(layer.color1));
                if (currentFrame == 15 || currentFrame == 555 || currentFrame == 2100 || currentFrame == 2375)
                    Debug.Log("[VLParaffin] frame=" + currentFrame + " layer=" + (layer == settings.flare0 ? 0 : 1)
                        + " pass=" + (layer.type - 1) + " settings=" + uniforms.ToString("R")
                        + " C0=" + color0.ToString("R") + " C1=" + properties.GetVector("_Flare_Color1").ToString("R"));
                cmd.DrawProcedural(Matrix4x4.identity, material, layer.type - 1, MeshTopology.Triangles, 3, 1, properties);
            }

            static Vector4 Linear(float[] rgba)
            {
                return new Vector4(Mathf.GammaToLinearSpace(rgba[0]), Mathf.GammaToLinearSpace(rgba[1]),
                    Mathf.GammaToLinearSpace(rgba[2]), rgba[3]);
            }
        }

        Material material;
        FlarePass pass;

        public override void Create()
        {
            if (material == null)
            {
                var shader = Shader.Find("Hidden/Gakumas/VLParaffin");
                if (!shader) throw new InvalidOperationException("VLParaffin shader missing");
                material = CoreUtils.CreateEngineMaterial(shader);
            }
            pass = new FlarePass(material);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
        {
            if (settings != null && data.cameraData.camera == frameCamera)
                renderer.EnqueuePass(pass);
        }

        protected override void Dispose(bool disposing) { CoreUtils.Destroy(material); }
    }
}
