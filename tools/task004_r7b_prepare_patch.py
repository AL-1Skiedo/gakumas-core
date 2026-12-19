"""只在R7b暂存目录构造C补丁；不应用到M6或生产入口。"""
from pathlib import Path
import json,hashlib,difflib,shutil,re
ROOT=Path('D:/uma/unity-live');OUT=Path('D:/uma/render-out/task004_actor_r7/run-20261211-r7b');SYNC=Path('D:/uma/render-out/_codex_sync')
FEATURE=r'''using System;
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
    // R7b四帧隔离合同：Bloom=0、无DoF；不代表完整VL栈或F02签收。
    // 本文件仅存在于未应用diff中。启用前应检查后期事件/UV/实际RT。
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
            public Texture3D lut; public GraphicsBuffer cb; public Entry entry;
            public void Dispose() { cb?.Dispose(); CoreUtils.Destroy(lut); }
        }
        const string OriginalCS = "e216cc2221555452b589dc0ed51249eba5d240f7c1f8970f9866f7f3b4f8b612";
        static readonly Dictionary<int, FrameData> cache = new Dictionary<int, FrameData>();
        static Camera selectedCamera; static FrameData selected;
        static Manifest manifest; static string manifestPath;
        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_R7B_NATIVE") == "1";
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
            if (frame!=15 && frame!=555 && frame!=2100 && frame!=2375) return false;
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
            // 仅四关键帧；初始化/其他帧明确回R5。全曲须先运行coverage闸门，禁止据此宣称全曲原生。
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
                if (!SystemInfo.IsFormatSupported(GraphicsFormat.B10G11R11_UFloatPack32, FormatUsage.Sample))
                    throw new NotSupportedException("Native 3D LUT format");
                data=new FrameData { entry=e, lut=new Texture3D(32,32,32,GraphicsFormat.B10G11R11_UFloatPack32,TextureCreationFlags.None) };
                data.lut.name="NativeLUT_"+e.cbSHA256; data.lut.wrapMode=TextureWrapMode.Clamp; data.lut.filterMode=FilterMode.Bilinear;
                data.lut.SetPixelData(raw,0); data.lut.Apply(false,true);
                data.cb=new GraphicsBuffer(GraphicsBuffer.Target.Constant,148,16); data.cb.SetData(values);
                cache.Add(frame,data);
            }
            selected=data; return true;
        }
        sealed class NativePass : ScriptableRenderPass
        {
            readonly Material material; RTHandle scratch;
            public NativePass(Material material)
            {
                this.material=material;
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
                material.SetTexture("_NativeLut",selected.lut);material.SetTexture("_BloomInput",Texture2D.blackTexture);
                material.SetConstantBuffer("NativeUber",selected.cb,0,148*16);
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
        Material material;NativePass pass;
        public override void Create()
        {
            var shader=Shader.Find("Hidden/Gakumas/NativeGradingR7b");
            if(!shader)throw new InvalidOperationException("Native grading shader missing");
            material=CoreUtils.CreateEngineMaterial(shader);pass=new NativePass(material);
        }
        public override void AddRenderPasses(ScriptableRenderer renderer,ref RenderingData data)
        {if(Enabled && selected!=null && selectedCamera==data.cameraData.camera)renderer.EnqueuePass(pass);}
        protected override void Dispose(bool disposing)
        {
            pass?.Release();CoreUtils.Destroy(material);
            foreach(var value in cache.Values)value.Dispose();cache.Clear();selected=null;selectedCamera=null;
        }
    }
}
'''
def main():
    staging=OUT/'patch-staging';staging.mkdir(exist_ok=True)
    new={'project/Assets/R7bNativeGrading/GakumasBakedGradingRendererFeature.cs':FEATURE,
         'project/Assets/R7bNativeGrading/GakumasNativeGrading.shader':(ROOT/'project/Assets/R7bNativeGrading/GakumasNativeGrading.shader').read_text(encoding='utf-8')}
    m6='project/Assets/Editor/Modules/M6_StageBackdropVolumeModule.cs';src=(ROOT/m6).read_text(encoding='utf-8-sig')
    anchor='            postFlare.TryGetValue(frameIndex, out var flare);'
    assert src.count(anchor)==1
    updated=src  # M6是smoke等入口共享模块；相机开关仅留在安装feature的实际orchestrator入口。
    orch='project/Assets/Editor/LiveAll001Orchestrator.cs';old=(ROOT/orch).read_text(encoding='utf-8-sig')
    token='        if (!rendererData.rendererFeatures.OfType<GakumasParaffinRendererFeature>().Any())'
    assert old.count(token)==1
    changed=old.replace(token,'''        nativeGradingInstalled = false;
        if (GakumasBakedGradingRendererFeature.Enabled)
        {
            if (!rendererData.rendererFeatures.OfType<GakumasBakedGradingRendererFeature>().Any())
                rendererData.rendererFeatures.Add(ScriptableObject.CreateInstance<GakumasBakedGradingRendererFeature>());
            nativeGradingInstalled = true;
        }
'''+token)
    updatePattern=r'(?m)^( +)VolumeManager.instance.Update\(c.transform, camData != null \? camData.volumeLayerMask : 0\);$'
    matches=list(re.finditer(updatePattern,changed));assert len(matches)==2
    for match in reversed(matches):
        frame='wf' if match.start()>changed.index('static void WarmupRender') else 'frameIndex'
        changed=changed[:match.end()]+'\n'+match.group(1)+f'ConfigureNativeGrading(c, {frame});'+changed[match.end():]
    helper='''    static bool nativeGradingInstalled;
    static void ConfigureNativeGrading(Camera camera, int frame)
    {
        if (!GakumasBakedGradingRendererFeature.Enabled) return;
        if (!nativeGradingInstalled) throw new InvalidOperationException("Native feature not installed for this entry");
        float gain = Mathf.Pow(2f, VolumeManager.instance.stack.GetComponent<ColorAdjustments>().postExposure.value);
        bool native = GakumasBakedGradingRendererFeature.SetFrame(camera, frame, gain);
        camera.GetUniversalAdditionalCameraData().renderPostProcessing = !native;
    }

'''
    changed=changed.replace('    static void SetupPipeline()\n',helper+'    static void SetupPipeline()\n')
    # Shader是本轮已新增的隔离文件；补丁明确携带它，供从R5应用，不含二进制。
    original={m6:src,orch:old};new.update({m6:updated,orch:changed})
    patch='';required={}
    for rel,text in new.items():
        p=staging/rel;p.parent.mkdir(parents=True,exist_ok=True);p.write_text(text,encoding='utf-8')
        if rel not in original and (ROOT/rel).is_file():
            assert (ROOT/rel).read_text(encoding='utf-8')==text
            required[rel]=hashlib.sha256((ROOT/rel).read_bytes()).hexdigest()
        else:
            patch+=''.join(difflib.unified_diff(original.get(rel,'').splitlines(keepends=True),text.splitlines(keepends=True),fromfile='a/'+rel if rel in original else '/dev/null',tofile='b/'+rel))
    (OUT/'patch-preconditions.json').write_text(json.dumps({'existingValidatedSourceSHA256':required,'target':'Current unity-live tree; shader already created in isolated R7b work. Do not re-add it. Production feature/M6/entry diff remains unapplied.'},indent=2)+'\n')
    (SYNC/'TASK004-R7b-PATCH.diff').write_text(patch,encoding='utf-8')
    baked=json.loads((OUT/'bake.json').read_text());entries=[]
    for key,row in baked['frames'].items():
        cp=OUT/f'f{int(key):04d}/uber.cb'
        entries.append({'frame':int(key),'cbSHA256':row['cbSHA256'],'gradingCBPath':str(Path(row['cb']).relative_to(OUT)),'lutPath':str(Path(row['lut']).relative_to(OUT)),'lutSHA256':row['lutSHA256'],'uberPath':str(cp.relative_to(OUT)),'uberSHA256':hashlib.sha256(cp.read_bytes()).hexdigest(),'evGain':row['ev']})
    (OUT/'native-grading-manifest.json').write_text(json.dumps({'programSHA256':'e216cc2221555452b589dc0ed51249eba5d240f7c1f8970f9866f7f3b4f8b612','entries':entries},indent=2)+'\n')
    (OUT/'DSH-BATCH-SPEC.md').write_text('''# 原程序LUT批量规格（待交DSH，未派发）
1. 输入每帧真实求值后的448B CB；复用kernels.json中cb0 params偏移，所有浮点按IEEE754 little-endian，未用字节填0。_Size=(32,1/31,0,0)。参数来自正式Volume求值及原native打包规则；不能把四帧插值当4660真值。
2. 本轮四帧只证明R5b保存Builder向量→该448B的构造。全帧先用相同ColorBalance、ColorFilter、ChannelMixer、HueSatCon、Lift/Gamma/Gain、SMH、SplitToning原打包规则生成CB，锁版本及源码SHA；未覆盖的VL模式不得强制None。完成规则签收后才批量。
3. SHA256(CB全部448B).cb作为key；去重仅在全字节哈希一致时。用原KBuild0 e216cc22…、8³调度、u0=32³/单mip/DXGI26。输出<key>.r11g11b10恰131072B。
4. 每个唯一CB两次WARP输出须bit-identical；缓存命中要查CB及LUT哈希，禁止改名复用。f2100对R7参考相同，历史初始化32766/32768仅是对调度前内容的回归，不是零误差闸门。
5. manifest每帧列CB/原程序/模式/LUT/148×16 Uber CB SHA和路径；EV只在Uber[137].w，LUT构造不加EV。覆盖4660帧及实际请求时间后才能开启全曲，不允许缺帧静默R5后称全原生。
6. 批量只在D盘新输出、禁止游戏/Editor/删/push及二进制提交上传。规则锁死后才由人类/Antigravity派发DSH；本轮未派发。
7. 当前生产diff仅四帧Bloom=0/无DoF诊断候选；URP内建后期整体跳过以避免LDR裁剪/二次EV。R8须补VL Bloom/雾并决定DoF接入位置；生产运行、UV/RT与ShaderLab导入尚未验证。
''',encoding='utf-8')
    print('Unapplied production patch and manifest staged',len(patch.splitlines()),'lines')
if __name__=='__main__':main()
