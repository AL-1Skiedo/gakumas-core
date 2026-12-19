// R8a专属测试入口：只配置现有诊断，不改变冻结的R5诊断/着色公式。
using System;
using System.IO;
using System.Collections;
using System.Reflection;
using UnityEngine;
public static class Task004R8a2ControlledEntry
{
    public static void Run()
    {
        string output=Path.GetFullPath(Environment.GetEnvironmentVariable("M9_OUT_DIR")??"");
        string root=@"D:\uma\render-out\task004_actor_r8a2\";
        if(!output.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("R8a output root");
        if(File.Exists(Path.Combine(output,"render-manifest.json")))throw new IOException("New R8a arm required");
        var flags=BindingFlags.Static|BindingFlags.NonPublic;
        var diagnostic=typeof(Task004R3Diagnostics);
        diagnostic.GetField("r4",flags).SetValue(null,true);
        diagnostic.GetField("r5",flags).SetValue(null,true);
        // 原R4观察器依赖内建2D LUT，native态无此资源；本测试独立验RT，不触发该观察器。
        diagnostic.GetField("capturePostProcess",flags).SetValue(null,false);
        diagnostic.GetField("arm",flags).SetValue(null,"fixed");
        Environment.SetEnvironmentVariable("GAKUMAS_TASK004_R3_ARM","fixed");
        var type=typeof(LiveAll001Orchestrator);
        var window=type.GetNestedType("WindowDef",BindingFlags.Public|BindingFlags.NonPublic);
        var list=(IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(window));
        int[] frames=Environment.GetEnvironmentVariable("TASK004_R8A_EXTRA")=="1"
            ?new[]{300,1200}:new[]{2375,15,555,2100};
        foreach(int frame in frames)
        {
            var row=Activator.CreateInstance(window);
            window.GetField("startFrame").SetValue(row,frame);
            window.GetField("endFrameExclusive").SetValue(row,frame+1);
            window.GetField("tag").SetValue(row,"r8a2_"+frame);
            list.Add(row);
        }
        Debug.Log("[R8a2] controlled frames="+frames.Length+"; native="+Environment.GetEnvironmentVariable("GAKUMAS_R7B_NATIVE"));
        try {type.GetMethod("RunInternal",flags).Invoke(null,new object[]{list,output});}
        catch(TargetInvocationException e){throw e.InnerException??e;}
    }
}
