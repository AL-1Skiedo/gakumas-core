using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // 四帧烘焙分级。单独启用 Bloom 时先加色，再按本帧合同分级。
    public sealed class GakumasBakedGradingRendererFeature : ScriptableRendererFeature
    {
        [Serializable] sealed class Manifest { public string programSHA256; public Entry[] entries; }
        [Serializable] sealed class Entry
        {
            public int frame;
            public string cbSHA256, gradingCBPath, lutSHA256, lutPath, uberSHA256, uberPath;
            public float evGain;
        }
        sealed class FrameData : IDisposable
        {
            public Texture3D lut; public GraphicsBuffer cb, bloomCB; public GakumasVLBloomPass.Frame bloom; public Entry entry;
            public void Dispose() { cb?.Dispose(); bloomCB?.Dispose(); CoreUtils.Destroy(lut); }
        }
        const string OriginalCS = "e216cc2221555452b589dc0ed51249eba5d240f7c1f8970f9866f7f3b4f8b612";
        static readonly Dictionary<int, FrameData> cache = new Dictionary<int, FrameData>();
        static Camera selectedCamera; static FrameData selected;
        static Manifest manifest; static string manifestPath;
        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_R7B_NATIVE") == "1";
        // Wave2 Task3：全曲 4,660 帧原生分级开关（默认关闭，保留原 4 帧锁定逻辑不变）。
        static bool FullSong => Environment.GetEnvironmentVariable("GAKUMAS_FULL_SONG_NATIVE") == "1";
        [SerializeField] bool enableNativeBloom;
        bool UseBloom => enableNativeBloom || Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_BLOOM") == "1";
#if UNITY_EDITOR
        public static Action<CommandBuffer, RenderTexture, RenderTexture, int> ObserveBloom;
#endif
        static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        static byte[] Verified(string relative, string expected)
        {
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifestPath), relative));
            var bytes = File.ReadAllBytes(path);
            if (Hash(bytes) != expected) throw new InvalidDataException("Native grading hash: " + path);
            return bytes;
        }
        public static bool SetFrame(Camera camera, int frame, float evGain)
        {
            selected = null; selectedCamera = camera;
            if (!Enabled) return false;
            // 全曲模式：消费 4,660 帧封板清单；否则保持原 4 帧锁定逻辑 100% 不变。
            if (!FullSong && frame != 15 && frame != 555 && frame != 2100 && frame != 2375) return false;
            string path = Environment.GetEnvironmentVariable("GAKUMAS_R7B_MANIFEST");
            if (string.IsNullOrEmpty(path)) throw new InvalidDataException("GAKUMAS_R7B_MANIFEST missing");
            path = Path.GetFullPath(path);
            if (manifest == null || path != manifestPath)
            {
                foreach (var old in cache.Values) old.Dispose(); cache.Clear();
                manifestPath = path; manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(path));
                if (manifest == null || manifest.programSHA256 != OriginalCS || manifest.entries == null)
                    throw new InvalidDataException("Native grading manifest contract");
                if (manifest.entries.Select(e => e.frame).Distinct().Count() != manifest.entries.Length)
                    throw new InvalidDataException("Duplicate native grading frame");
            }
            var e = manifest.entries.SingleOrDefault(v => v.frame == frame);
            // 非全曲：仅四关键帧；初始化/其他帧明确回R5。全曲：0..4659 任意帧。
            if (e == null) return false;
            if (Mathf.Abs(evGain-e.evGain) > 1e-6f) throw new InvalidDataException("Native grading EV drift");
            if (!cache.TryGetValue(frame, out var data))
            {
                if (!BitConverter.IsLittleEndian) throw new NotSupportedException("Little endian CB required");
                var grade = Verified(e.gradingCBPath, e.cbSHA256);
                var raw = Verified(e.lutPath, e.lutSHA256);
                var uber = Verified(e.uberPath, e.uberSHA256);
                if (grade.Length!=448 || raw.Length!=32*32*32*4 || uber.Length!=148*16)
                    throw new InvalidDataException("Native grading dimensions");
                var values = new Vector4[148];
                for (int i=0;i<148;i++) values[i]=new Vector4(BitConverter.ToSingle(uber,i*16),BitConverter.ToSingle(uber,i*16+4),BitConverter.ToSingle(uber,i*16+8),BitConverter.ToSingle(uber,i*16+12));
                if (Mathf.Abs(values[137].w-evGain)>1e-6f) throw new InvalidDataException("Uber EV mismatch");
                var format = GraphicsFormat.B10G11R11_UFloatPack32;
                bool packed = SystemInfo.IsFormatSupported(format, FormatUsage.Sample);
                if (!packed) format = GraphicsFormat.R16G16B16A16_SFloat;
                if (!SystemInfo.IsFormatSupported(format, FormatUsage.Sample))
                    throw new NotSupportedException("Native 3D LUT format");
                data = new FrameData { entry = e, lut = new Texture3D(32, 32, 32, format, TextureCreationFlags.None) };
                data.lut.name = "NativeLUT_" + e.cbSHA256;
                data.lut.wrapMode = TextureWrapMode.Clamp;
                data.lut.filterMode = FilterMode.Bilinear;
                if (packed) data.lut.SetPixelData(raw, 0);
                else
                {
                    // R11/G11/B10 and half share the same exponent bias. Keep the
                    // exponent and mantissa bits, inserting trailing zero bits.
                    var rgba = new ushort[raw.Length];
                    for (int i = 0; i < raw.Length; i += 4)
                    {
                        uint rgb = BitConverter.ToUInt32(raw, i);
                        rgba[i] = (ushort)((rgb & 0x7FFu) << 4);
                        rgba[i + 1] = (ushort)(((rgb >> 11) & 0x7FFu) << 4);
                        rgba[i + 2] = (ushort)((rgb >> 22) << 5);
                        rgba[i + 3] = 0x3C00;
                    }
                    data.lut.SetPixelData(rgba, 0);
                }
                data.lut.Apply(false, true);
                data.cb=new GraphicsBuffer(GraphicsBuffer.Target.Constant,148,16); data.cb.SetData(values);
                cache.Add(frame,data);
            }
            selected=data; return true;
        }
        sealed class NativePass : ScriptableRenderPass
        {
            readonly Material material; RTHandle scratch;
            readonly GakumasBakedGradingRendererFeature feature;
            public NativePass(Material material, GakumasBakedGradingRendererFeature feature)
            {
                this.material=material;this.feature=feature;
                renderPassEvent=(RenderPassEvent)((int)RenderPassEvent.BeforeRenderingPostProcessing+1);
                ConfigureInput(ScriptableRenderPassInput.Color);
            }
            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                var desc=data.cameraData.cameraTargetDescriptor;
                if (desc.width!=1280 || desc.height!=544) throw new InvalidDataException("R7b keyframe dimensions required");
                desc.depthBufferBits=0;desc.msaaSamples=1;
                RenderingUtils.ReAllocateIfNeeded(ref scratch,desc,FilterMode.Bilinear,TextureWrapMode.Clamp,name:"NativeGradingScratch");
            }
            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                if(selected==null || selectedCamera!=data.cameraData.camera)return;
                if(data.cameraData.postProcessEnabled)throw new InvalidOperationException("Double URP/native post-processing");
                var source=data.cameraData.renderer.cameraColorTargetHandle;
                if(source.rt==null || source.rt.antiAliasing!=1)
                    throw new InvalidOperationException("R7b requires a resolved intermediate HDR texture");
                material.SetTexture("_SourceTex",source.rt);
                material.SetTexture("_NativeLut",selected.lut);
                bool bloom = feature.UseBloom;
                CoreUtils.SetKeyword(material, "GAKUMAS_SOURCE_UV", bloom);
                material.SetTexture("_BloomInput", bloom ? feature.bloomPass.Output : Texture2D.blackTexture);
                material.SetConstantBuffer("NativeUber", bloom ? selected.bloomCB : selected.cb, 0, 148*16);
                var cmd=CommandBufferPool.Get("Native baked grading R7b");
                try
                {
                    CoreUtils.SetRenderTarget(cmd,scratch);
                    cmd.DrawProcedural(Matrix4x4.identity,material,0,MeshTopology.Triangles,3,1);
                    Blitter.BlitCameraTexture(cmd,scratch,source);
                    context.ExecuteCommandBuffer(cmd);
                }
                finally {CommandBufferPool.Release(cmd);}
            }
            public void Release(){scratch?.Release();scratch=null;}
        }
        Material material; NativePass pass; GakumasVLBloomPass bloomPass;
        public override void Create()
        {
            var shader=Shader.Find("Hidden/Gakumas/NativeGradingR7b");
            if(!shader)throw new InvalidOperationException("Native grading shader missing");
            material=CoreUtils.CreateEngineMaterial(shader);pass=new NativePass(material,this);
        }
        public override void AddRenderPasses(ScriptableRenderer renderer,ref RenderingData data)
        {
            if (!Enabled || selected == null || selectedCamera != data.cameraData.camera) return;
            if (UseBloom)
            {
                if (bloomPass == null) bloomPass = new GakumasVLBloomPass();
                if (selected.bloom == null)
                {
                    selected.bloom = GakumasVLBloomPass.GetFrame(selected.entry.frame);
                    var contract = selected.bloom;
                    if (Mathf.Abs(contract.uber137.w - selected.entry.evGain) > 1e-6f)
                        throw new InvalidDataException("Bloom/Uber exposure mismatch");
                    // 531/723 使用 identity UV，均只读这些分级/暗角字段；531 关闭色散。
                    var values = new Vector4[148];
                    values[137] = contract.uber137;
                    values[145] = contract.program == 531 ? Vector4.zero : contract.uber145;
                    values[146] = contract.uber146;
                    values[147] = contract.uber147;
                    selected.bloomCB = new GraphicsBuffer(GraphicsBuffer.Target.Constant, 148, 16);
                    selected.bloomCB.SetData(values);
                }
                bloomPass.Select(selected.bloom);
                renderer.EnqueuePass(bloomPass);
            }
            renderer.EnqueuePass(pass);
        }
        protected override void Dispose(bool disposing)
        {
            bloomPass?.Dispose();pass?.Release();CoreUtils.Destroy(material);
            foreach(var value in cache.Values)value.Dispose();cache.Clear();selected=null;selectedCamera=null;
        }
    }
}
