using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEditor;
using Newtonsoft.Json.Linq;
using UnityEditor.SceneManagement;
using UnityEditor.Build.Reporting;

public static class LiveStudioBuild
{
    // Shader features are stripped in a release player unless the material
    // combinations themselves are referenced by the build scene.
    static IEnumerable<string[]> Keywords(string path)
    {
        var doc=JObject.Parse(File.ReadAllText(path));
        if(doc["items"] is JArray items)
        {
            foreach(var row in items)yield return row["keywords"].Values<string>().ToArray();
            yield break;
        }
        if(!(doc["materials"] is JObject surfaces))throw new InvalidDataException(path);
        foreach(var row in surfaces.Properties())
            yield return row.Value["flags"].Values<string>().ToArray();
    }
    static IEnumerable<string[]> Variants()
    {
        string manifest=Environment.GetEnvironmentVariable("GAKUMAS_LIVE_CONFIG");
        if(string.IsNullOrEmpty(manifest))
        {
            foreach(var row in Keywords(Environment.GetEnvironmentVariable("GAKUMAS_STUDIO_MATERIALS")))yield return row;
            yield break;
        }
        var cfg=JObject.Parse(File.ReadAllText(manifest));
        string Resolve(string file)=>Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest),file));
        foreach(var row in Keywords(Resolve((string)cfg["materialPath"])))
        {
            yield return row;
            if(!string.IsNullOrEmpty((string)cfg["faceBindings"]) && !row.Contains("_LAYERMAP_ON"))
                yield return row.Append("_LAYERMAP_ON").ToArray();
        }
        var props=(string)cfg["propsPath"];
        if(string.IsNullOrEmpty(props))yield break;
        var path=Resolve(props);
        foreach(var prop in JObject.Parse(File.ReadAllText(path))["props"])
            foreach(var row in Keywords(Path.Combine(Path.GetDirectoryName(path),(string)prop["asset"])))
                yield return row;
    }
    public static void Build()
    {
        var target=BuildTarget.StandaloneWindows64;
        var log=Environment.GetEnvironmentVariable("M9_OUT_DIR");
        var outFile=Environment.GetEnvironmentVariable("GAKUMAS_STUDIO_EXE");
        if(!Path.GetFullPath(outFile).StartsWith(@"D:\uma\render-out\unity_studio_player\",StringComparison.OrdinalIgnoreCase))throw new IOException(outFile);
        var old=GraphicsSettings.defaultRenderPipeline;var quality=QualitySettings.renderPipeline;
        var oldFull=PlayerSettings.fullScreenMode;int w=PlayerSettings.defaultScreenWidth,h=PlayerSettings.defaultScreenHeight;
        var api=PlayerSettings.GetGraphicsAPIs(target);var automatic=PlayerSettings.GetUseDefaultGraphicsAPIs(target);
        var deformation=PlayerSettings.meshDeformation;
        var group=UnityEditor.Build.NamedBuildTarget.Standalone;
        var backend=PlayerSettings.GetScriptingBackend(group);
        var cppMode=PlayerSettings.GetIl2CppCompilerConfiguration(group);
        var stripping=PlayerSettings.GetManagedStrippingLevel(group);
        bool useAot=Environment.GetEnvironmentVariable("GAKUMAS_STUDIO_IL2CPP")=="1";
        bool timing=PlayerSettings.enableFrameTimingStats;
        bool useLog=PlayerSettings.usePlayerLog;bool resize=PlayerSettings.resizableWindow;
        bool bg=PlayerSettings.runInBackground; string product=PlayerSettings.productName;
        var dir="Assets/StudioBuild";
        try
        {
            if(!AssetDatabase.IsValidFolder(dir))AssetDatabase.CreateFolder("Assets","StudioBuild");
            string path=dir+"/LiveStudio.unity";
            var scene=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            var bindings=new GameObject("Live Studio").AddComponent<StudioBindings>();
            string rd=dir+"/Renderer.asset",rp=dir+"/Pipeline.asset";
            var renderer=AssetDatabase.LoadAssetAtPath<UniversalRendererData>(rd);
            if(!renderer)
            {
                renderer=UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Packages/com.unity.render-pipelines.universal/Runtime/Data/UniversalRendererData.asset"));
                AssetDatabase.CreateAsset(renderer,rd);
            }
            renderer.renderingMode=RenderingMode.ForwardPlus;EditorUtility.SetDirty(renderer);
            var pipeline=AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(rp);
            if(!pipeline){pipeline=UniversalRenderPipelineAsset.Create(renderer);AssetDatabase.CreateAsset(pipeline,rp);}
            var so=new SerializedObject(pipeline);
            so.FindProperty("m_MainLightShadowsSupported").boolValue=true;
            so.FindProperty("m_MainLightShadowmapResolution").intValue=2048;
            so.FindProperty("m_ShadowDistance").floatValue=25f;
            so.FindProperty("m_SupportsHDR").boolValue=true;
            so.ApplyModifiedPropertiesWithoutUndo();
            pipeline.msaaSampleCount=1;EditorUtility.SetDirty(pipeline);
            bindings.rendererData=renderer;bindings.pipeline=pipeline;
            bindings.grading=AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/R7NativeGrading/GakumasNativeGrading.compute");
            bindings.flare=AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/GenericLive/GenericFlare.compute");
            var paths=AssetDatabase.FindAssets("t:Mesh",new[]{"Assets"}).Select(AssetDatabase.GUIDToAssetPath)
                .Where(x=>x.EndsWith("FaceMesh.asset",StringComparison.OrdinalIgnoreCase)).ToArray();
            bindings.faceKeys=paths;bindings.faces=paths.Select(x=>AssetDatabase.LoadAssetAtPath<Mesh>(x)).ToArray();
            if(!bindings.grading || !bindings.flare || paths.Length==0)throw new InvalidDataException("Missing studio bindings");
            var shaders=AssetDatabase.FindAssets("t:Shader",new[]{"Assets/GenericLive"}).Select(AssetDatabase.GUIDToAssetPath)
                .Select(x=>AssetDatabase.LoadAssetAtPath<Shader>(x)).Where(x=>x).ToList();
            // VenueDecals is compiled into GBuffer. NativePost4, native DOF,
            // lasers and environment programs come from verified show bundles.
            foreach(var name in new[]{
                "GenericLive/Actor/DefaultSpec","GenericLive/Actor/EyeIris","Gakumas/GenericGpuCrowd",
                "Hidden/GenericLive/GBuffer","Hidden/GenericLive/Deferred","Hidden/GenericLive/SceneVisibility",
                "Hidden/GenericLive/DepthOfField","Hidden/GenericLive/DistortedUber","Hidden/GenericLive/MotionBlur",
                "Hidden/GenericLive/Transparent","Hidden/GenericLive/TemporalAA","Hidden/GenericLive/Punctual",
                "Gakumas/Actor/DefaultSpec","Gakumas/EyeIris","Gakumas/StageDecalGlow","Hidden/Gakumas/DeferredFog",
                "Hidden/Gakumas/NativeGradingR7b","Hidden/Gakumas/VLBloom",
                "Universal Render Pipeline/Unlit","Universal Render Pipeline/Lit"})
            {
                var shader=Shader.Find(name);if(!shader)throw new InvalidDataException(name);
                shaders.Add(shader);
            }
            bindings.shaders=shaders.Distinct().ToArray();
            var variants=new List<Material>();
            var keys=Variants().Select(x=>string.Join(" ",x.Distinct().OrderBy(k=>k,StringComparer.Ordinal))).Distinct().ToArray();
            if(keys.Length==0)throw new InvalidDataException("Empty material table");
            foreach(var kind in new[]{"GenericLive/Actor/DefaultSpec","GenericLive/Actor/EyeIris"})
            foreach(var keywords in keys)
            {
                var shader=Shader.Find(kind);
                var mat=new Material(shader){name=kind+" "+keywords};
                var flags=keywords.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
                foreach(var keyword in flags)mat.EnableKeyword(keyword);
                // Unity re-applies [Toggle] properties while serializing materials.
                // Match the library flags so the release shader is not stripped.
                void Toggle(string property,string keyword){
                    if(!mat.HasProperty(property))return;
                    bool on=flags.Contains(keyword);
                    mat.SetFloat(property,on?1:0);
                    if(on)mat.EnableKeyword(keyword);else mat.DisableKeyword(keyword);
                }
                Toggle("_ShadowOn","_SHADOW_ON");
                Toggle("_ActorShadowsOff","_ACTOR_SHADOWS_OFF");
                variants.Add(mat);
            }
            File.WriteAllLines(Path.Combine(log,"shaders.txt"),bindings.shaders.Select(x=>x.name).OrderBy(x=>x));
            File.WriteAllLines(Path.Combine(log,"variant-keywords.txt"),variants.Select(x=>x.name));
            bindings.variants=variants.ToArray();EditorUtility.SetDirty(bindings);
            if(!EditorSceneManager.SaveScene(scene,path))throw new IOException(path);
            AssetDatabase.SaveAssets();
            GraphicsSettings.defaultRenderPipeline=pipeline;QualitySettings.renderPipeline=pipeline;
            // Standalone DX11 only. Manual multi-pass cameras still need current skin matrices.
            PlayerSettings.meshDeformation=MeshDeformation.GPU;
            if(PlayerSettings.meshDeformation!=MeshDeformation.GPU)
                throw new InvalidOperationException("Studio player requires GPU skinning");
            File.WriteAllText(Path.Combine(log,"deformation.txt"),$"original={deformation} build={PlayerSettings.meshDeformation}");
            PlayerSettings.enableFrameTimingStats=true;
            PlayerSettings.fullScreenMode=FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth=1920;PlayerSettings.defaultScreenHeight=816;PlayerSettings.resizableWindow=true;
            PlayerSettings.productName="GakumasLiveStudio";PlayerSettings.usePlayerLog=false;PlayerSettings.runInBackground=true;
            PlayerSettings.SetUseDefaultGraphicsAPIs(target,false);
            PlayerSettings.SetGraphicsAPIs(target,new[]{GraphicsDeviceType.Direct3D11});
            if(useAot)
            {
                PlayerSettings.SetScriptingBackend(group,ScriptingImplementation.IL2CPP);
                PlayerSettings.SetIl2CppCompilerConfiguration(group,Il2CppCompilerConfiguration.Release);
                PlayerSettings.SetManagedStrippingLevel(group,ManagedStrippingLevel.Minimal);
                if(PlayerSettings.GetScriptingBackend(group)!=ScriptingImplementation.IL2CPP ||
                   PlayerSettings.GetIl2CppCompilerConfiguration(group)!=Il2CppCompilerConfiguration.Release ||
                   PlayerSettings.GetManagedStrippingLevel(group)!=ManagedStrippingLevel.Minimal)
                    throw new InvalidOperationException("Standalone IL2CPP configuration rejected");
                File.WriteAllText(Path.Combine(log,"backend.txt"),$"before={backend}/{cppMode}/{stripping} build=IL2CPP/Release/Minimal");
            }
            var report=BuildPipeline.BuildPlayer(new BuildPlayerOptions{scenes=new[]{path},locationPathName=outFile,target=target,options=BuildOptions.None});
            var s=report.summary;
            File.WriteAllText(Path.Combine(log,"summary.txt"),$"{s.result} bytes={s.totalSize} errors={s.totalErrors} warnings={s.totalWarnings} seconds={s.totalTime.TotalSeconds} shaders={bindings.shaders.Length} variants={variants.Count}");
            if(s.result!=BuildResult.Succeeded || s.totalErrors!=0 || !File.Exists(outFile))throw new InvalidOperationException($"Build {s.result}, errors={s.totalErrors}, output={outFile}");
            File.WriteAllText(Path.Combine(log,"done.txt"),outFile);
        }
        finally
        {
            if(useAot)
            {
                PlayerSettings.SetManagedStrippingLevel(group,stripping);
                PlayerSettings.SetIl2CppCompilerConfiguration(group,cppMode);
                PlayerSettings.SetScriptingBackend(group,backend);
            }
            GraphicsSettings.defaultRenderPipeline=old;QualitySettings.renderPipeline=quality;
            if(PlayerSettings.meshDeformation!=deformation)PlayerSettings.meshDeformation=deformation;
            PlayerSettings.enableFrameTimingStats=timing;
            PlayerSettings.fullScreenMode=oldFull;PlayerSettings.defaultScreenWidth=w;PlayerSettings.defaultScreenHeight=h;
            PlayerSettings.resizableWindow=resize;PlayerSettings.productName=product;PlayerSettings.usePlayerLog=useLog;PlayerSettings.runInBackground=bg;
            PlayerSettings.SetGraphicsAPIs(target,api);PlayerSettings.SetUseDefaultGraphicsAPIs(target,automatic);
            AssetDatabase.SaveAssets();
        }
    }
}
