// Wave1-S5B-S4B 消融受控入口：只配置现有诊断，不改冻结的 R5 诊断/着色公式。
// 帧集由环境变量控制：GAKUMAS_CAPTURE_LEVELS=1 -> {555,2100}；WAVE1_ABLATION=1 -> {2100,2375}；
// 否则 {2375,15,555,2100}（四帧正式/回归）。
using System;
using System.IO;
using System.Collections;
using System.Reflection;
using UnityEngine;
public static class Wave1Entry
{
    public static void Run()
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("M9_OUT_DIR") ?? "");
        string root = @"D:\uma\render-out\dsh_wave1\run-001\";
        if (!output.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wave1 output root");
        if (File.Exists(Path.Combine(output, "render-manifest.json")))
            throw new IOException("New Wave1 arm required");

        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var diagnostic = typeof(Task004R3Diagnostics);
        diagnostic.GetField("r4", flags).SetValue(null, true);
        diagnostic.GetField("r5", flags).SetValue(null, true);
        // 原 R4 观察器依赖内建 2D LUT，native 态无此资源；本测试独立验 RT，不触发该观察器。
        diagnostic.GetField("capturePostProcess", flags).SetValue(null, false);
        diagnostic.GetField("arm", flags).SetValue(null, "fixed");
        Environment.SetEnvironmentVariable("GAKUMAS_TASK004_R3_ARM", "fixed");

        var type = typeof(LiveAll001Orchestrator);
        var window = type.GetNestedType("WindowDef", BindingFlags.Public | BindingFlags.NonPublic);
        var list = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(window));

        int[] frames;
        if (Environment.GetEnvironmentVariable("WAVE1_ABLATION") == "1")
            frames = new[] { 2100, 2375 };
        else if (Environment.GetEnvironmentVariable("GAKUMAS_CAPTURE_LEVELS") == "1")
            frames = new[] { 555, 2100 };
        else
            frames = new[] { 2375, 15, 555, 2100 };

        foreach (int frame in frames)
        {
            var row = Activator.CreateInstance(window);
            window.GetField("startFrame").SetValue(row, frame);
            window.GetField("endFrameExclusive").SetValue(row, frame + 1);
            window.GetField("tag").SetValue(row, "wave1_" + frame);
            list.Add(row);
        }

        Debug.Log("[Wave1] controlled frames=" + frames.Length
            + "; native=" + Environment.GetEnvironmentVariable("GAKUMAS_R7B_NATIVE")
            + "; stage4a=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_ENABLED")
            + "; stage4b=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_ENABLED")
            + "; stage5b=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENABLED"));

        try { type.GetMethod("RunInternal", flags).Invoke(null, new object[] { list, output }); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        finally
        {
            TrueLive.All001.Stage4aLightConsumer.AllowMissingWarmup = null;
            TrueLive.All001.GakumasBakedGradingRendererFeature.ObserveBloom = null;
        }
    }
}
