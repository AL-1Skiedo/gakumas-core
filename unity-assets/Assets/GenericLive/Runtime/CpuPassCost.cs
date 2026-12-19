#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using Unity.Profiling;
using UnityEngine.Rendering;

// Main thread only. Retain edges in a preallocated array until this draw is done.
// A zero edge is a point (URP callback), positive edges open intervals.
internal static class CpuPassCost
{
    struct Sample { public int id,edge; public long time,bytes; }
    static readonly Sample[] samples=new Sample[512];
    static readonly Dictionary<string,int> ids=new Dictionary<string,int>();
    static readonly string[] counters={"Draw Calls Count","SetPass Calls Count","Batches Count","Triangles Count","Vertices Count"};
    static readonly ProfilerRecorder[] recorders=new ProfilerRecorder[counters.Length];
    static int count,draw,frame;
    static bool active;
    static BinaryWriter binary;
    static StreamWriter names;
    // IL2CPP 6000.0 implements no thread-local GC byte counter. Keep timing enabled.
    internal static long ThreadAllocationBytes()
    {
#if ENABLE_IL2CPP
        return -1L;
#else
        return GC.GetAllocatedBytesForCurrentThread();
#endif
    }
    internal static void Open(string folder)
    {
        binary=new BinaryWriter(new FileStream(Path.Combine(folder,"camera-cpu.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536));
        names=new StreamWriter(Path.Combine(folder,"camera-cpu-tags.csv"));
        ids.Clear();
        names.WriteLine("id,label");
        names.WriteLine("-1,"+Stopwatch.Frequency);
        names.WriteLine("-2,"+(GraphicsSettings.useScriptableRenderPipelineBatching?1:0));
        for(int i=0;i<counters.Length;++i)
        {
            recorders[i]=ProfilerRecorder.StartNew(ProfilerCategory.Render,counters[i],1);
            names.WriteLine((-10-i)+","+counters[i]);
        }
        ThreadAllocationBytes();
    }
    internal static void StartFrame(int number,int source)
    {
        count=0;draw=number;frame=source;active=binary!=null;
        Mark("Frame",1);
    }
    internal static void Mark(string label,int edge=0)
    {
        if(!active || count>=samples.Length)return;
        long time=Stopwatch.GetTimestamp();
        long bytes=ThreadAllocationBytes();
        if(!ids.TryGetValue(label,out int id))
        {
            id=ids.Count+1;
            ids.Add(label,id);
            names.WriteLine(id+","+label);
        }
        samples[count++]=new Sample{id=id,edge=edge,time=time,bytes=bytes};
    }
    internal static void EndFrame()
    {
        if(!active)return;
        Mark("Frame",-1);
        active=false;
        binary.Write(draw);
        binary.Write(frame);
        binary.Write(count);
        for(int i=0;i<counters.Length;++i)
        {
            var recorder=recorders[i];
            binary.Write(recorder.Valid && recorder.Count>0?recorder.LastValue:-1L);
        }
        for(int i=0;i<count;++i)
        {
            var s=samples[i];
            binary.Write(s.id);
            binary.Write(s.edge);
            binary.Write(s.time);
            binary.Write(s.bytes);
        }
    }
    internal static void Close()
    {
        EndFrame();
        for(int i=0;i<counters.Length;++i)if(recorders[i].Valid)recorders[i].Dispose();
        binary?.Dispose();
        binary=null;
        names?.Dispose();
        names=null;
    }
}

// Attach only to allocation paths. Never enumerate loaded objects in a draw.
public static class StudioResources
{
    struct LightState { public int peak,capacity; }
    static readonly Dictionary<string,LightState> lights=new Dictionary<string,LightState>(32);
    static readonly StudioRow eventRow=new StudioRow();
    static readonly StudioRow drawRow=new StudioRow();
    static readonly string[] names={"Render Textures Count","Render Textures Bytes","Material Count","Graphics Buffer Count","Object Count"};
    static readonly ProfilerRecorder[] recorders=new ProfilerRecorder[names.Length];
    static StreamWriter events,draws;
    static int draw,frame,rtEvents,bufferEvents,materialEvents,frees,lightPeaks;
    static double t;
    public static void Open(string dir){
        events=new StreamWriter(Path.Combine(dir,"resource-events.csv"));
        draws=new StreamWriter(Path.Combine(dir,"resource-timeline.csv"));
        events.WriteLine("draw,frame,songSeconds,kind,label,objectId,widthOrCount,heightOrStride,formatOrCapacity,depthBits");
        draws.WriteLine("draw,frame,songSeconds,elapsed,lights,rtAllocations,bufferAllocations,materialsCreated,releaseCalls,lightPeaks,privateBytes,dxgiLocalBytes,utcTicks,rtCount,rtBytes,materialCount,graphicsBufferCount,objectCount");
        lights.Clear();
        draw=frame=-1;t=0;
        rtEvents=bufferEvents=materialEvents=frees=lightPeaks=0;
        for(int i=0;i<names.Length;i++)
            recorders[i]=ProfilerRecorder.StartNew(i<2?ProfilerCategory.Render:ProfilerCategory.Memory,names[i],1);
    }
    public static void MaterialInventory(string phase){
        if(events==null)return;
        int enabled=0,materialCount=0;
        foreach(var mat in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.Material>()){
            if(!mat)continue;
            materialCount++;
            if(mat.enableInstancing && mat.shader && mat.shader.name=="Hidden/GenericLive/StudioInstancedSurface")enabled++;
        }
        Event("MaterialInventory",phase,0,materialCount,enabled);
        UnityEngine.Debug.Log($"[StudioResources] phase={phase} materials={materialCount} instancedSurface={enabled}");
    }
    public static void Begin(int index,int tick,double seconds){draw=index;frame=tick;t=seconds;}
    static void Event(string kind,string label,int id=0,int a=0,int b=0,int c=0,int depth=0){
        if(events==null)return;
        eventRow.Int(draw).Int(frame).Number(t,"F7").Text(kind).Text(label??"").Int(id).Int(a).Int(b).Int(c).Int(depth).End(events);
    }
    public static void Rt(string label,UnityEngine.RenderTexture rt){
        if(events==null || !rt)return;
        rtEvents++;
        Event("RT",label,rt.GetInstanceID(),rt.width,rt.height,(int)rt.graphicsFormat,rt.depth);
    }
    public static void Mat(string label,UnityEngine.Material mat){
        if(events==null || !mat)return;
        materialEvents++;
        Event("Material",label,mat.GetInstanceID());
    }
    public static void Buffer(string label,int count,int stride){
        if(events==null)return;
        bufferEvents++;
        Event("Buffer",label,0,count,stride);
    }
    public static void Free(string label){
        if(events==null)return;
        frees++;
        Event("Release",label);
    }
    public static void Lights(string label,int used,int capacity){
        if(events==null)return;
        if(lights.TryGetValue(label,out var old) && used<=old.peak && capacity==old.capacity)return;
        lights[label]=new LightState{peak=Math.Max(used,old.peak),capacity=capacity};
        lightPeaks++;
        Event("LightPeak",label,0,used,0,capacity);
    }
    public static void End(double elapsed,int usedLights,ulong privateBytes,ulong local){
        if(draws==null)return;
        drawRow.Int(draw).Int(frame).Number(t,"F7").Number(elapsed,"F7").Int(usedLights).Int(rtEvents)
            .Int(bufferEvents).Int(materialEvents).Int(frees).Int(lightPeaks).UInt(privateBytes).UInt(local)
            .Int(DateTime.UtcNow.Ticks);
        for(int i=0;i<recorders.Length;i++){
            var p=recorders[i];
            drawRow.Int(p.Valid && p.Count>0?p.LastValue:-1L);
        }
        drawRow.End(draws);
    }
    public static void Close(){
        if(events==null)return;
        for(int i=0;i<recorders.Length;i++)if(recorders[i].Valid)recorders[i].Dispose();
        events.Dispose();events=null;draws.Dispose();draws=null;
    }
}
#endif
