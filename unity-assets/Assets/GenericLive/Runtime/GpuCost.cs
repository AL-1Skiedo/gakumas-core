#if !UNITY_EDITOR
// Optional standalone DX11 profiling, keyed by benchmark draw and source tick.
// IDs are copied by value into Unity's render queue. No managed data crosses threads.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

public static class GpuCost
{
#if UNITY_STANDALONE_WIN
    [DllImport("StudioGpuCost", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern IntPtr StudioOpen([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr nativeTexture);
    static IntPtr callback;
    static bool drawing, recording;
    static StreamWriter index;
    static readonly Dictionary<string,int> tags = new Dictionary<string,int>();
    static void Mark(CommandBuffer cmd,string label,int edge)
    {
        if (!drawing) return;
#if !UNITY_EDITOR
        CpuPassCost.Mark(label,edge==0?1:-1);
#endif
        if (callback==IntPtr.Zero) return;
        if (!tags.TryGetValue(label,out int tag))
        {
            tag=2*(tags.Count+1);
            tags.Add(label,tag);
            index.WriteLine($"tag,{tag},{label}");
        }
        if (cmd==null) GL.IssuePluginEvent(callback,tag+edge);
        else cmd.IssuePluginEvent(callback,tag+edge);
    }
#endif
    public static bool Active
    {
        get {
#if UNITY_STANDALONE_WIN
            return drawing;
#else
            return false;
#endif
        }
    }
    public static void Start(string logDir,bool enabled)
    {
#if UNITY_STANDALONE_WIN
        if (recording || callback!=IntPtr.Zero) throw new InvalidOperationException("Duplicate benchmark session.");
        if (!enabled && Array.IndexOf(Environment.GetCommandLineArgs(),"--profile") < 0) return;
        CpuPassCost.Open(logDir);
        recording=true;
        if (!enabled) return;
        if (SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11)
            throw new NotSupportedException("GPU timestamps require Direct3D11.");
        var path=Path.GetFullPath(Path.Combine(logDir,"gpu-events.csv"));
        callback=StudioOpen(path,Texture2D.whiteTexture.GetNativeTexturePtr());
        if (callback==IntPtr.Zero) throw new InvalidOperationException("Could not open GPU timestamp log.");
        tags.Clear();
        index=new StreamWriter(new FileStream(Path.Combine(logDir,"gpu-index.csv"),FileMode.CreateNew,FileAccess.Write,FileShare.Read));
        index.WriteLine("type,id,value");
#endif
    }
    public static void BeginFrame(int draw,int frame)
    {
#if UNITY_STANDALONE_WIN
        if (!recording) return;
        if (callback!=IntPtr.Zero)
        {
            index.WriteLine($"draw,{draw},{frame}");
            if ((draw&63)==0) index.Flush();
            GL.IssuePluginEvent(callback,0x10000000|draw);
        }
        drawing=true;
#if !UNITY_EDITOR
        CpuPassCost.StartFrame(draw,frame);
#endif
#endif
    }
    public static void EndFrame()
    {
#if UNITY_STANDALONE_WIN
        if (!drawing) return;
#if !UNITY_EDITOR
        CpuPassCost.EndFrame();
#endif
        drawing=false;
        if (callback!=IntPtr.Zero) GL.IssuePluginEvent(callback,0x20000000);
#endif
    }
    public static void Stop()
    {
#if UNITY_STANDALONE_WIN
        if (!recording) return;
        EndFrame();
        recording=false;
        if (callback!=IntPtr.Zero)
        {
            GL.IssuePluginEvent(callback,0x30000000);
            callback=IntPtr.Zero;
            index.Dispose();
            index=null;
        }
#if !UNITY_EDITOR
        CpuPassCost.Close();
#endif
#endif
    }
    public static void Begin(CommandBuffer cmd,string label)
    {
#if UNITY_STANDALONE_WIN
        Mark(cmd,label,0);
#endif
    }
    public static void End(CommandBuffer cmd,string label)
    {
#if UNITY_STANDALONE_WIN
        Mark(cmd,label,1);
#endif
    }
    public static void Begin(string label) { Begin(null,label); }
    public static void End(string label) { End(null,label); }
}
#endif
