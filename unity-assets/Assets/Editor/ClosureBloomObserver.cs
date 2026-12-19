// Observe only completed legacy Bloom work, without duplicating ordinary diagnostics or changing any draw.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using TrueLive.All001;
using System.Runtime.InteropServices;
using UnityEngine.Profiling;

// Opt-in batch diagnostics. The driver can reserve memory outside both the
// managed heap and Unity's tracked allocations, so record commit separately.
internal static class LiveFrameMemory
{
    [StructLayout(LayoutKind.Sequential)]
    struct Counters
    {
        public uint size,faults;
        public UIntPtr peakWorking,working,peakPaged,paged,peakNonpaged,nonpaged,page,peakPage,commit;
    }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr handle,out Counters data,uint length);
    static StreamWriter file;
    static int number;
    internal static void Start(string dir)
    {
        if(Environment.GetEnvironmentVariable("GAKUMAS_MEMORY_TRACE")!="1")return;
        file=new StreamWriter(Path.Combine(dir,"frame-memory.tsv"));
        file.WriteLine("frame\tphase\tprivate\tworkingSet\tunityAllocated\tunityReserved\tmonoUsed\tmonoHeap\tgcCount");
    }
    internal static void Begin(int frame){number=frame;Mark("begin");}
    internal static void Mark(string phase)
    {
        if(file==null)return;
        if(!GetProcessMemoryInfo(GetCurrentProcess(),out var data,(uint)Marshal.SizeOf<Counters>()))
            throw new IOException("GetProcessMemoryInfo failed");
        file.WriteLine($"{number}\t{phase}\t{data.commit.ToUInt64()}\t{data.working.ToUInt64()}\t{Profiler.GetTotalAllocatedMemoryLong()}\t{Profiler.GetTotalReservedMemoryLong()}\t{Profiler.GetMonoUsedSizeLong()}\t{Profiler.GetMonoHeapSizeLong()}\t{GC.CollectionCount(0)}");
    }
    internal static void End(){Mark("end");file?.Flush();}
    internal static void Close(){file?.Dispose();file=null;}
}

[InitializeOnLoad]
public static class ClosureBloomObserver
{
    static int completed,scheduled;
    const GraphicsFormat Packed=GraphicsFormat.B10G11R11_UFloatPack32;
    static RenderTexture snapshot;
    static ComputeShader reader;
    static int kernel,groupWidth,groupHeight;
    static ComputeBuffer pixels;
    static uint[] words;
    static byte[] bytes;
    static int sample,sw,sh;
    static string pendingBranch;

    static void Release()
    {
        pixels?.Dispose();
        pixels=null;
        if(snapshot){snapshot.Release();UnityEngine.Object.DestroyImmediate(snapshot);}
        snapshot=null;words=null;bytes=null;
    }
    static void Prepare(RenderTexture target)
    {
        Verify(scheduled==completed,"overlapping primary camera submissions");
        int w=target.width,h=target.height;
        if(snapshot && pixels!=null && pixels.IsValid() && snapshot.IsCreated() && snapshot.width==w && snapshot.height==h)return;
        Release();
        Verify(SystemInfo.supportsComputeShaders && target.dimension==TextureDimension.Tex2D
            && target.antiAliasing==1 && BitConverter.IsLittleEndian,"packed readback support");
        reader=AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Editor/ClosureBloomReadback.compute");
        Verify(reader && reader.HasKernel("ReadPacked"),"missing readback kernel");
        kernel=reader.FindKernel("ReadPacked");
        reader.GetKernelThreadGroupSizes(kernel,out uint gx,out uint gy,out uint gz);
        Verify(gx>0 && gy>0 && gz==1,"readback thread group");
        groupWidth=(int)gx;groupHeight=(int)gy;
        snapshot=new RenderTexture(target.descriptor){name="LiveBloomReadback",hideFlags=HideFlags.HideAndDontSave};
        Verify(snapshot.Create() && snapshot.graphicsFormat==Packed,"packed snapshot allocation");
        // Keep the original R11G11B10 bit pattern, including subnormals.
        pixels=new ComputeBuffer(checked(w*h),sizeof(uint),ComputeBufferType.Structured);
        words=new uint[checked(w*h)];
        bytes=new byte[checked(w*h*4)];
    }
    static ClosureBloomObserver()
    {
        if(!Application.isBatchMode || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("M9_OUT_DIR"))
           || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GAKUMAS_LIVE_CONFIG")))return;
        Verify(GakumasBakedGradingRendererFeature.ObserveBloom==null,"observer collision");
        GakumasBakedGradingRendererFeature.ObserveBloom+=Observe;
        RenderPipelineManager.endContextRendering+=Flush;
        EditorApplication.quitting+=Finish;
        Debug.Log("[ClosureBloomFilm] listening");
    }
    static void Verify(bool condition,string message)
    {
        if(!condition)throw new InvalidDataException("Bloom readback "+message);
    }
    static void Observe(CommandBuffer cmd,RenderTexture source,RenderTexture target,int frame)
    {
        if(GenericDeferredFeature.MonitorCapture)return;
        var trace=new System.Diagnostics.StackTrace(false);
        var caller=trace.GetFrames().Select(f=>f.GetMethod()).Single(m=>m!=null && m.Name=="Execute" &&
            (m.DeclaringType?.FullName=="TrueLive.All001.GakumasVLBloomPass" || m.DeclaringType?.FullName=="TrueLive.All001.GenericBloomPass"));
        var branch=caller.DeclaringType.FullName;
        if(branch=="TrueLive.All001.GenericBloomPass")return;
        Verify(source && target && source.IsCreated() && target.IsCreated() && target.graphicsFormat==GraphicsFormat.B10G11R11_UFloatPack32,
            "unexpected render target");
        // Manual camera.Render() runs many samples without a player-loop tick.
        // Freeze the original packed pixels here, before another pass can reuse
        // the source, then read this private copy once after context submission.
        Prepare(target);
        sample=frame;sw=source.width;sh=source.height;pendingBranch=branch;
        LiveFrameMemory.Mark("bloom-issue");
        cmd.CopyTexture(target,snapshot);
        scheduled++;
    }
    static void Flush(ScriptableRenderContext context,List<Camera> cameras)
    {
        if(scheduled>completed)
        {
            int w=snapshot.width,h=snapshot.height;
            // GetData synchronizes this dispatch even without a player-loop tick.
            Verify(pixels.count==checked(w*h) && pixels.stride==sizeof(uint),"packed pixel count");
            reader.SetTexture(kernel,"_BloomSnapshot",snapshot);
            reader.SetBuffer(kernel,"_BloomWords",pixels);
            reader.Dispatch(kernel,(w+groupWidth-1)/groupWidth,(h+groupHeight-1)/groupHeight,1);
            pixels.GetData(words);
            LiveFrameMemory.Mark("bloom-ready");
            int nonzero=0,nonfinite=0;
            foreach(var px in words){
                if(px!=0)++nonzero;
                if(((px>>6)&31)==31 || ((px>>17)&31)==31 || ((px>>27)&31)==31)++nonfinite;
            }
            Verify(nonfinite==0,"nonfinite HDR");
            Buffer.BlockCopy(words,0,bytes,0,bytes.Length);
            string digest;
            using(var sha=SHA256.Create())digest=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
            Debug.Log(FormattableString.Invariant($"[LegacyBloom] f={sample} seq={completed} branch={pendingBranch} src={sw}x{sh} target={w}x{h} format={Packed} bytes={bytes.Length} nonzero={nonzero} nonfinite={nonfinite} sha256={digest}"));
            completed++;
            LiveFrameMemory.Mark("bloom-hash");
        }
        LiveFrameMemory.Mark("context-end");
    }
    static void Finish()
    {
        RenderPipelineManager.endContextRendering-=Flush;
        GakumasBakedGradingRendererFeature.ObserveBloom-=Observe;
        Release();
        if(scheduled!=completed)Debug.LogError($"[ClosureBloomFilm] incomplete issued={scheduled} completed={completed}");
        else Debug.Log($"[ClosureBloomFilm] finished issued={scheduled} completed={completed}");
    }
}
