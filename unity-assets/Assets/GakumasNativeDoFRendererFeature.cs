using System;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    public sealed class GakumasNativeDoFRendererFeature : ScriptableRendererFeature
    {
        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_DOF") == "1";
        const int Stride = 11;
        static Camera main;
        static int row;
        static float[] values;
        static float[] gpu;
        static float CB(int i) => gpu[(row/Stride)*8+i];
        public static void SetFrame(Camera camera, int frame, VolumeProfile profile)
        {
            if (values == null)
            {
                var path = Environment.GetEnvironmentVariable("GAKUMAS_DOF_TABLE") ??
                    @"D:\uma\render-out\codex_rebuild\run-001\FINAL-work\dof-data\vldof-4660.bin";
                var raw = File.ReadAllBytes(path);
                if (raw.Length != 4660*Stride*4 || !BitConverter.IsLittleEndian) throw new InvalidDataException(path);
                values = new float[4660*Stride];
                Buffer.BlockCopy(raw, 0, values, 0, raw.Length);
                var rawCB = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path),"vldof-cb-4660.bin"));
                if (rawCB.Length != 4660*8*4) throw new InvalidDataException("VLDOF CB size");
                gpu = new float[4660*8];
                Buffer.BlockCopy(rawCB, 0, gpu, 0, rawCB.Length);
                foreach (float x in gpu)
                    if (float.IsInfinity(x) || float.IsNaN(x)) throw new InvalidDataException("Nonfinite VLDOF CB");
                foreach (float x in values)
                    if (float.IsInfinity(x) || float.IsNaN(x)) throw new InvalidDataException("Nonfinite VLDOF");
            }
            if (frame < 0 || frame >= 4660) throw new ArgumentOutOfRangeException(nameof(frame));
            main = camera;
            row = frame*Stride;
            if (profile && profile.TryGet<DepthOfField>(out var builtin))
                builtin.mode.Override(DepthOfFieldMode.Off);
            Debug.Log($"[VLDOF] f={frame} q={At(0)} focus={At(1):F5} spread={At(6)} blades={At(8)} curvature={At(9)} rotation={At(10)}");
        }
        static float At(int index) => values[row+index];
        public static void ResetFrames() { main = null; values = null; gpu = null; }

        LensPass pass;
        public override void Create()
        {
            if (Enabled && pass == null) pass = new LensPass();
        }
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
        {
            if (pass != null && main == data.cameraData.camera && values != null && At(1)>0 && CB(5)>0)
                renderer.EnqueuePass(pass);
        }
        protected override void Dispose(bool disposing) { pass?.Dispose(); pass = null; }

        sealed class LensPass : ScriptableRenderPass, IDisposable
        {
            readonly Material mat;
            readonly Vector4[] aperture = new Vector4[21];
            RTHandle scene, a, b, near, mask4, mask8;
            public LensPass()
            {
                renderPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing - 1);
                ConfigureInput(ScriptableRenderPassInput.Depth);
                var s = Shader.Find("Hidden/Gakumas/NativeDoF");
                if (!s || !s.isSupported) throw new InvalidOperationException("NativeDoF unavailable");
                mat = CoreUtils.CreateEngineMaterial(s);
            }
            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                var desc = data.cameraData.cameraTargetDescriptor;
                desc.depthBufferBits = 0;
                desc.depthStencilFormat = GraphicsFormat.None;
                desc.msaaSamples = 1;
                desc.bindMS = false;
                desc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                Alloc(ref scene, desc, "VLSharp");
                desc.width /= 2; desc.height /= 2;
                Alloc(ref a, desc, "VLHalfA");
                Alloc(ref b, desc, "VLHalfB");
                Alloc(ref near, desc, "VLNear");
                desc.graphicsFormat = GraphicsFormat.R16_SFloat;
                desc.width /= 2; desc.height /= 2;
                Alloc(ref mask4, desc, "VLMask4");
                desc.width /= 2; desc.height /= 2;
                Alloc(ref mask8, desc, "VLMask8");
            }
            static void Alloc(ref RTHandle t, RenderTextureDescriptor desc, string name)
            {
                RenderingUtils.ReAllocateIfNeeded(ref t, desc, FilterMode.Bilinear, TextureWrapMode.Clamp, name:name);
            }
            void SetLens(int width, int height)
            {
                float focus = At(1), spread = CB(5), blades = Mathf.Max(3, At(8));
                float angle = At(10)*Mathf.Deg2Rad, sector = 2*Mathf.PI/blades;
                int k = 0;
                // The captured quality-3 PS reads cb1[4..24], leaving the third ring unused.
                for (int ring=1;ring<=2;ring++)
                for (int i=0;i<7*ring;i++)
                {
                    float t = 2*Mathf.PI*i/(7*ring);
                    float polygon = Mathf.Cos(sector*.5f)/Mathf.Cos(t-sector*Mathf.Floor(t/sector+.5f));
                    float radius = (7*ring+1)/22f * Mathf.Pow(polygon,1-At(9));
                    aperture[k++] = new Vector4(radius*Mathf.Cos(t-angle)*height/width,radius*Mathf.Sin(t-angle),radius,0);
                }
                float coeff = CB(7)==5 ? CB(0) : 0;
                mat.SetVector("_VLBias", new Vector4(CB(2),CB(1),CB(3),CB(4)));
                mat.SetVectorArray("_VLKernel", aperture);
                mat.SetVector("_VLSize", new Vector4(1f/width,1f/height,width,height));
                mat.SetVector("_VLLens", new Vector4(focus,CB(0),0,spread));
                mat.SetVector("_VLExtra", new Vector4(coeff,At(7),GakumasNativeFogRendererFeature.Enabled?1:0,CB(6)));
            }
            void Draw(CommandBuffer cmd, RTHandle src, RTHandle dst, int index)
            {
                cmd.SetGlobalTexture("_VLInput",src.nameID);
                CoreUtils.SetRenderTarget(cmd,dst,ClearFlag.None,Color.clear);
                cmd.DrawProcedural(Matrix4x4.identity,mat,index,MeshTopology.Triangles,3);
            }
            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var renderer = data.cameraData.renderer;
                var color = renderer.cameraColorTargetHandle;
                SetLens(scene.rt.width, scene.rt.height);
                var cmd = CommandBufferPool.Get("VLDOF");
                try
                {
                    Draw(cmd,color,scene,0);
                    cmd.SetGlobalTexture("_VLSharp",scene.nameID);
                    Draw(cmd,scene,a,1);
                    Draw(cmd,a,b,2);
                    Draw(cmd,b,a,3);
                    Draw(cmd,a,b,4);
                    if (CB(6)>0)
                    {
                        Draw(cmd,scene,a,5);
                        Draw(cmd,a,mask4,6);
                        Draw(cmd,mask4,mask8,7);
                        cmd.SetGlobalTexture("_VLMask",mask8.nameID);
                        Draw(cmd,a,near,8);
                        Draw(cmd,near,a,9);
                        cmd.SetGlobalTexture("_VLNear",a.nameID);
                    }
                    else cmd.SetGlobalTexture("_VLNear",Texture2D.blackTexture);
                    Draw(cmd,b,color,10);
                    CoreUtils.SetRenderTarget(cmd,color,renderer.cameraDepthTargetHandle);
                    context.ExecuteCommandBuffer(cmd);
                }
                finally { CommandBufferPool.Release(cmd); }
            }
            public void Dispose()
            {
                scene?.Release(); a?.Release(); b?.Release(); near?.Release();
                mask4?.Release(); mask8?.Release(); CoreUtils.Destroy(mat);
            }
        }
    }
}
