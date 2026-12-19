using System;
using UnityEngine;
using UnityEngine.Rendering;

#pragma warning disable 0649
[Serializable]
internal sealed class GenericEmitter
{
    [Serializable] internal sealed class Clip
    {
        public double start,end,clipIn,scale;
        public uint seed;
        public bool activate;
    }
    public string go,root,material,settings;
    public int order,alignment,sort;
    public float minSize,maxSize,normal;
    public bool linear,roll;
    public Clip[] clips;
    [Serializable] sealed class NativeSizeSettings { public SizeModule SizeModule; }
    [Serializable] sealed class SizeModule { public SizeCurve curve; }
    [Serializable] sealed class SizeCurve { public int minMaxState; public AnimationCurve maxCurve,minCurve; }
    ParticleSystem system;
    ParticleSystemRenderer draw;
    GameObject target;
    Clip previous;
    int lastStep;

    public void Create(Material m)
    {
        Create(m,GenericStage.Find(root).gameObject,GenericStage.Find(go).gameObject,null,0,0);
    }
    public void Create(Material m,GameObject anchor,GameObject obj,Mesh shapeMesh,int placement,float offset)
    {
        target=anchor;
        if(shapeMesh && (!obj.transform.IsChildOf(anchor.transform) || obj.GetComponent<ParticleSystem>()))
            throw new InvalidOperationException("Invalid prop particle instance "+go);
        // The shared geometry diagnostic queries a MeshFilter on every non-skinned renderer.
        // A billboard has no static geometry; leave sharedMesh null so that probe skips it.
        if(!obj.TryGetComponent<MeshFilter>(out _))obj.AddComponent<MeshFilter>();
        system=obj.AddComponent<ParticleSystem>();
        system.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
        // Reuse the stateless Unity MinMaxCurve/Gradient module decoder only.
        FinalPropsEnvSettings.Apply(system,settings);
        if(shapeMesh)
        {
            var shape=system.shape;
            if(!shape.enabled || shape.shapeType!=ParticleSystemShapeType.Mesh ||
                !system.emission.enabled || !system.main.loop ||
                system.main.simulationSpace!=ParticleSystemSimulationSpace.Local ||
                placement<0 || placement>2)
                throw new InvalidOperationException("Unsupported mesh emission "+go);
            shape.mesh=shapeMesh;
            shape.meshShapeType=(ParticleSystemMeshShapeType)placement;
            shape.useMeshColors=false;
            shape.useMeshMaterialIndex=false;
            shape.normalOffset=offset;
            shape.meshSpawnMode=ParticleSystemShapeMultiModeValue.Random;
            shape.alignToDirection=false;
            if(shape.mesh!=shapeMesh || (int)shape.meshShapeType!=placement)
                throw new InvalidOperationException("Particle shape readback "+go);
        }
        // Unity's native curve serializer also restores m_PreInfinity and m_PostInfinity.
        // Rebuilding only its keys would clamp a repeated size curve at its final value.
        var size=system.sizeOverLifetime;
        if(size.enabled && !size.separateAxes)
        {
            var source=JsonUtility.FromJson<NativeSizeSettings>(settings).SizeModule.curve;
            var scalar=size.size;
            if(source.minMaxState==1 || source.minMaxState==2)
            {
                if(source.maxCurve!=null && source.maxCurve.length==scalar.curveMax.length)
                {
                    scalar.curveMax=source.maxCurve;
                    if(source.minMaxState==2 && source.minCurve!=null)scalar.curveMin=source.minCurve;
                    size.size=scalar;
                    var restored=size.size.curveMax;
                    Debug.Log($"[GenericEmitter] {go} sizeWrap={restored.postWrapMode} keys={restored.length} sample={restored.Evaluate(0.5f):R}");
                }
                else Debug.LogWarning($"[GenericEmitter] {go} size curve serialization differs");
            }
        }
        settings=null;
        var main=system.main;
        main.playOnAwake=false;
        main.stopAction=ParticleSystemStopAction.None;
        system.useAutoRandomSeed=false;
        draw=system.GetComponent<ParticleSystemRenderer>();
        draw.enabled=false;
        draw.sharedMaterial=m;
        draw.shadowCastingMode=ShadowCastingMode.Off;
        draw.sortingOrder=order;
        draw.alignment=(ParticleSystemRenderSpace)alignment;
        draw.sortMode=(ParticleSystemSortMode)sort;
        draw.minParticleSize=minSize; draw.maxParticleSize=maxSize;
        draw.allowRoll=roll; draw.normalDirection=normal;
        using(var rendererData=new UnityEditor.SerializedObject(draw))
        {
            var colorSpace=rendererData.FindProperty("m_ApplyActiveColorSpace");
            if(colorSpace!=null){colorSpace.boolValue=linear;rendererData.ApplyModifiedPropertiesWithoutUndo();}
        }
        GenericTransparentDraw.Register(draw,m,0);
    }
    public void TraceProp(double time,int slot,int ordinal)
    {
        var tr=draw.transform;
        Debug.Log(FormattableString.Invariant($"[PropEmitter] t={time:R} slot={slot} ordinal={ordinal} go={go} node={tr.name} parent={tr.parent.name} origin={tr.position.ToString("F6")} active={draw.gameObject.activeInHierarchy} enabled={draw.enabled} count={system.particleCount} tick={lastStep} seed={system.randomSeed} duration={system.main.duration:R} mesh={system.shape.mesh.vertexCount} queue={draw.sharedMaterial.renderQueue} layer={draw.gameObject.layer}"));
    }
    public void SampleProp(double seconds)
    {
        // Activation belongs to actor + prefab visibility, never to an emitter.
        // A return to visibility restarts at the same absolute timeline tick.
        if(!draw.gameObject.activeInHierarchy)
        {
            draw.enabled=false;
            previous=null;
            return;
        }
        Sample(seconds);
    }
    public int Sample(double seconds)
    {
        Clip current=null;
        foreach(var c in clips)if(seconds>=c.start && seconds<c.end){current=c;break;}
        if(current==null)
        {
            if(previous!=null)system.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            draw.enabled=false; previous=null;return 0;
        }
        if(current.activate && !target.activeSelf)target.SetActive(true);
        if(!draw.gameObject.activeInHierarchy)return 0;
        float step=Time.fixedDeltaTime;
        int tick=(int)Math.Round(((seconds-current.start)*current.scale+current.clipIn)/step);
        bool reset=previous!=current || tick<lastStep;
        if(reset)
        {
            system.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            system.randomSeed=current.seed;
        }
        if(reset||tick!=lastStep)
        {
            system.Simulate((reset?tick:tick-lastStep)*step,false,reset,true);
            system.Pause(false);
        }
        draw.enabled=true;
        previous=current;lastStep=tick;
        return system.particleCount;
    }
}
#pragma warning restore 0649
