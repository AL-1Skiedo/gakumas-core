using System;
using System.Linq;
using TrueLive.All001;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering.Universal;

// Scene references retain render features, shader variants and compute kernels in a release build.
public sealed class StudioBindings : MonoBehaviour
{
    public static StudioBindings Current;
    public UniversalRenderPipelineAsset pipeline;
    public UniversalRendererData rendererData;
    public ComputeShader grading,flare;
    public Shader[] shaders;
    public Material[] variants;
    public Mesh[] faces;
    public string[] faceKeys;
    public Mesh MeshFor(string id)
    {
        int j=Array.IndexOf(faceKeys,id);
        if(j<0)throw new FileNotFoundException("Face mesh not registered: "+id);
        return faces[j];
    }
    [Serializable] sealed class Particle {public string go;public bool drawable;}
    [Serializable] sealed class Venue {public Particle[] particles;}
#if !UNITY_EDITOR
    [Serializable] sealed class PlayerEmitter { public string go; public bool drawable; public int mode; public string[] materials; }
    [Serializable] sealed class PlayerVenue { public PlayerEmitter[] particles; }
#endif
    public string Audit()
    {
        if(!pipeline || !rendererData || !grading || !flare || shaders==null || variants==null || variants.Length==0)
            throw new InvalidDataException("Studio scene has incomplete bindings");
        foreach(var shader in shaders)
            if(!shader || !shader.isSupported || shader.name=="Hidden/InternalErrorShader")
                throw new InvalidDataException("Missing or unsupported bound shader "+shader);
        foreach(var variant in variants)
            if(!variant || !variant.shader || !variant.shader.isSupported)
                throw new InvalidDataException("Missing bound material variant "+variant);
        var features=rendererData.rendererFeatures;
        if(!features.Any(x=>x is GenericDeferredFeature) || !features.Any(x=>x is GenericActorShadowFeature)
            || !features.Any(x=>x is GenericPostFeature))
            throw new InvalidDataException("Missing studio renderer feature");
        int slots=0,omitted=0;
        var nonDrawing=new System.Collections.Generic.HashSet<int>();
#if !UNITY_EDITOR
        var trailOnly=new System.Collections.Generic.HashSet<int>();
        int emptyPrimary=0;
        // VenuePerformance creates a disabled renderer for every simulation-only
        // particle. It binds no material when the source specifies drawable=false.
        string path=LiveSongConfig.Current.venueFxPath;
        if(!string.IsNullOrEmpty(path)){
            var venue=JsonUtility.FromJson<PlayerVenue>(File.ReadAllText(path));
            foreach(var p in venue.particles??Array.Empty<PlayerEmitter>()){
                var node=GenericStage.Find(p.go);
                if(!node)continue;
                if(!p.drawable)nonDrawing.Add(node.gameObject.GetInstanceID());
                else if(p.mode==(int)ParticleSystemRenderMode.None && p.materials?.Length==2 &&
                        string.IsNullOrEmpty(p.materials[0]) && !string.IsNullOrEmpty(p.materials[1]))
                    trailOnly.Add(node.gameObject.GetInstanceID());
            }
        }
#endif
        var renderers=UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include,FindObjectsSortMode.None);
        foreach(var renderer in renderers)
        {
            if(renderer is ParticleSystemRenderer && !renderer.enabled && nonDrawing.Contains(renderer.gameObject.GetInstanceID())){
                omitted++;
                continue;
            }
            var materials=renderer.sharedMaterials;
            if(materials.Length==0 && renderer.enabled)throw new InvalidDataException("Renderer has no material slots "+renderer.name);
#if !UNITY_EDITOR
            // A trail-only emitter has a deliberately empty billboard slot. Verify the
            // descriptor, renderer and active trail material before auditing slot one.
            if(renderer is ParticleSystemRenderer ps && trailOnly.Contains(ps.gameObject.GetInstanceID()))
            {
                if(ps.renderMode!=ParticleSystemRenderMode.None || materials.Length!=2 || materials[0] ||
                   !ps.TryGetComponent<ParticleSystem>(out var system) || !system.trails.enabled ||
                   !materials[1] || ps.trailMaterial!=materials[1])
                    throw new InvalidDataException("Invalid trail-only renderer "+renderer.name);
                emptyPrimary++;
                materials=new[]{materials[1]};
            }
#endif
            foreach(var mat in materials)
            {
                if(!mat || !mat.shader || !mat.shader.isSupported || mat.shader.name=="Hidden/InternalErrorShader")
                    throw new InvalidDataException("Unbound renderer material "+renderer.name+" "+mat);
                slots++;
            }
        }
#if !UNITY_EDITOR
        if(emptyPrimary!=trailOnly.Count)throw new InvalidDataException("Missing trail-only emitter");
        Debug.Log($"[StudioAudit] trailOnly={emptyPrimary} verifiedTrailSlot={trailOnly.Count}");
#endif
        var spec=Shader.GetGlobalTexture("_VLSpecCube");
        string reflection=spec?$"{spec.name} {spec.width}x{spec.height} {spec.dimension}":"<unbound>";
        return $"BINDINGS specCube=[{reflection}] shaders={shaders.Length} variants={variants.Length} renderers={renderers.Length} slots={slots} disabledSimulationOnly={omitted} missing=0 features={string.Join(",",features.Select(x=>x.GetType().Name))}";
    }
    void Awake()
    {
        Current=this;
#if !UNITY_EDITOR
        gameObject.AddComponent<StudioPlayer>();
#endif
    }
}
