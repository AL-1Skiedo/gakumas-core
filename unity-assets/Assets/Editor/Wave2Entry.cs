// Wave2 全合流受控入口：只配置现有诊断，不改冻结的 R5 诊断/着色公式。
// 帧集由环境变量控制：WAVE2_FULL=1 -> {15,555,2100,2375,1200,3200,4200}；
// WAVE2_CORE=1 -> {2375,15,555,2100}；否则 {2375,15,555,2100}。
using System;
using System.IO;
using System.Collections;
using System.Reflection;
using UnityEngine;
public static class Wave2Entry
{
    // Native grading can turn HDR stage highlights pink. Keep the normal retry and
    // require the corresponding pre-grading pixels to contain a coloured HDR highlight.
    internal static bool ConfirmGradedHighlights(string output, int frame, Texture2D display)
    {
        if (Environment.GetEnvironmentVariable("GAKUMAS_VERIFY_HDR_HIGHLIGHTS") != "1"
            || Environment.GetEnvironmentVariable("WAVE2_FULL") != "1")
            return false;
        UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
        string hdrPath = Path.Combine(output, "diagnostics", "f" + frame.ToString("D4"),
            "attempt-2-scene-before-post.rgba32f.gz");
        if (!File.Exists(hdrPath)) return false;
        var pixels = display.GetPixels32();
        int count = 0;
        using (var source = File.OpenRead(hdrPath))
        using (var zip = new System.IO.Compression.GZipStream(source, System.IO.Compression.CompressionMode.Decompress))
        using (var reader = new BinaryReader(zip))
        {
            foreach (var pixel in pixels)
            {
                float r = reader.ReadSingle(), g = reader.ReadSingle(), b = reader.ReadSingle();
                reader.ReadSingle();
                if (pixel.r <= 200 || pixel.b <= 200 || pixel.g >= 40) continue;
                if (!(r > 0 && g > 0.02f && b > 1f)) return false;
                ++count;
            }
        }
        Debug.Log("[Wave2] verified pre-grading HDR highlights frame=" + frame + " pixels=" + count);
        return count > 0;
    }

    public static void Run()
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("M9_OUT_DIR") ?? "");
        string root = @"D:\uma\render-out\dsh_wave2\run-001\";
        string genericRoot = Path.GetFullPath(Path.Combine(Application.dataPath,
            "../../../render-out/codex_rebuild/run-001/fix_generic_all")) + Path.DirectorySeparatorChar;
        string generic02Root = Path.GetFullPath(Path.Combine(Application.dataPath,
            "../../../render-out/codex_rebuild/run-001/fix_generic_02")) + Path.DirectorySeparatorChar;
        string generic03Root = Path.GetFullPath(Path.Combine(Application.dataPath,
            "../../../render-out/codex_rebuild/run-001/fix_generic_03")) + Path.DirectorySeparatorChar;
        string plusRoot = Path.GetFullPath(Path.Combine(Application.dataPath,
            "../../../render-out/codex_rebuild/run-001/fix_generic_03_plus")) + Path.DirectorySeparatorChar;
        var playerAudit=Path.GetFullPath(Path.Combine(Application.dataPath,"../../../render-out/unity_gpa_1to1"))+Path.DirectorySeparatorChar;
        var liveCore=Path.GetFullPath(Path.Combine(Application.dataPath,"../../../render-out/unity_live_core"))+Path.DirectorySeparatorChar;
        if (!output.StartsWith(liveCore,StringComparison.OrdinalIgnoreCase) && !output.StartsWith(playerAudit,StringComparison.OrdinalIgnoreCase) &&
            !output.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            !output.StartsWith(plusRoot, StringComparison.OrdinalIgnoreCase) &&
            !output.StartsWith(generic03Root, StringComparison.OrdinalIgnoreCase) &&
            !output.StartsWith(generic02Root, StringComparison.OrdinalIgnoreCase) &&
            !output.StartsWith(genericRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wave2 output root");
        if (File.Exists(Path.Combine(output, "render-manifest.json")))
            throw new IOException("New Wave2 arm required");

        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var diagnostic = typeof(Task004R3Diagnostics);
        diagnostic.GetField("r4", flags).SetValue(null, true);
        diagnostic.GetField("r5", flags).SetValue(null, true);
        diagnostic.GetField("capturePostProcess", flags).SetValue(null, false);
        diagnostic.GetField("arm", flags).SetValue(null, "fixed");
        Environment.SetEnvironmentVariable("GAKUMAS_TASK004_R3_ARM", "fixed");

        var type = typeof(LiveAll001Orchestrator);
        var window = type.GetNestedType("WindowDef", BindingFlags.Public | BindingFlags.NonPublic);
        var list = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(window));

        int[] frames;
        if (Environment.GetEnvironmentVariable("WAVE2_FULL") == "1")
            frames = new[] { 15, 555, 2100, 2375, 1200, 3200, 4200 };
        else
            frames = new[] { 2375, 15, 555, 2100 };

        foreach (int frame in frames)
        {
            var row = Activator.CreateInstance(window);
            window.GetField("startFrame").SetValue(row, frame);
            window.GetField("endFrameExclusive").SetValue(row, frame + 1);
            window.GetField("tag").SetValue(row, "wave2_" + frame);
            list.Add(row);
        }

        Debug.Log("[Wave2] frames=" + frames.Length
            + "; native=" + Environment.GetEnvironmentVariable("GAKUMAS_R7B_NATIVE")
            + "; fullsong=" + Environment.GetEnvironmentVariable("GAKUMAS_FULL_SONG_NATIVE")
            + "; stage4a=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_ENABLED")
            + "; stage4b=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE4B_ENABLED")
            + "; stage5b=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE5B_ENABLED")
            + "; stage6=" + Environment.GetEnvironmentVariable("GAKUMAS_STAGE6_MODE"));

        try { type.GetMethod("RunInternal", flags).Invoke(null, new object[] { list, output }); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        finally
        {
            TrueLive.All001.Stage4aLightConsumer.AllowMissingWarmup = null;
            TrueLive.All001.GakumasBakedGradingRendererFeature.ObserveBloom = null;
        }
    }
}
