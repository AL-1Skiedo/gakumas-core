// Manual Editor test only. Fresh GameObjects, no loaded game scene is renamed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

public static class ClosureAliasProbe
{
    [Serializable] public sealed class Node { public int go,parent;public string actual,candidate;public bool active; }
    [Serializable] public sealed class Target {
        public int go,component; public bool renderer; public string crc,actual,candidate;
        public float first,last; public float[] initial,valueA,valueB;
    }
    [Serializable] public sealed class Case {
        public string timeline,clip,bundle,bundleSHA,animation,clipName,sha; public Node[] hierarchy; public Target[] receivers;
    }
    [Serializable] public sealed class Plan { public Case[] jobs; }
    [Serializable] public sealed class Sample {
        public string timeline,clip,variant,sourcePath,relativePath,pathCRC,sourceCRC;
        public int go,component,pass;
        public float time,length;
        public bool hasBlock,usesColor;
        public float[] start,observed,expected,shared;
    }
    static float[] C(Color v) => new[]{v.r,v.g,v.b,v.a};
    static float[] TransformSample(Transform t) => new[]{t.localPosition.x,t.localPosition.y,t.localPosition.z,t.localScale.x,t.localScale.y,t.localScale.z};
    static string Sha(byte[] data)
    {
        using var h=System.Security.Cryptography.SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(data)).Replace("-","").ToLowerInvariant();
    }
    static void Play(Case c, AnimationClip clip, bool candidate, int phase, StreamWriter log)
    {
        var nodes=new Dictionary<int,GameObject>();
        var mats=new List<Material>();
        var graph=PlayableGraph.Create("Alias validation");
        GameObject root=null;
        try {
            foreach(var n in c.hierarchy) {
                var go=new GameObject(candidate?n.candidate:n.actual);
                go.hideFlags=HideFlags.HideAndDontSave;
                if(n.parent<0) root=go;
                else go.transform.SetParent(nodes[n.parent].transform,false);
                nodes.Add(n.go,go);
            }
            var anim=root.AddComponent<Animator>();
            anim.cullingMode=AnimatorCullingMode.AlwaysAnimate;
            anim.applyRootMotion=false;
            var shader=Shader.Find("Unlit/Color");
            if(!shader || !shader.isSupported) throw new InvalidDataException("missing color control shader");
            var starts=new Dictionary<int,float[]>();
            foreach(var r in c.receivers){
                var go=nodes[r.go];
                if(go.transform!=root.transform.Find(candidate?r.candidate:r.actual))throw new InvalidDataException("probe path mismatch");
                var x=r.initial;
                if(r.renderer) {
                    var ps=go.AddComponent<ParticleSystem>();
                    ps.Stop(true,ParticleSystemStopBehavior.StopEmittingAndClear);
                    var rend=go.GetComponent<ParticleSystemRenderer>();
                    var mat=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
                    mats.Add(mat);
                    mat.SetColor("_Color",new Color(x[0],x[1],x[2],x[3]));
                    rend.sharedMaterial=mat;
                    starts[r.go]=C(mat.GetColor("_Color"));
                } else {
                    go.transform.localPosition=new Vector3(x[0],x[1],x[2]);
                    go.transform.localScale=new Vector3(x[3],x[4],x[5]);
                    starts[r.go]=TransformSample(go.transform);
                }
            }
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output=AnimationPlayableOutput.Create(graph,"Alias",anim);
            var play=AnimationClipPlayable.Create(graph,clip);
            play.SetApplyFootIK(false);
            play.SetApplyPlayableIK(false);
            play.SetSpeed(0);
            output.SetSourcePlayable(play);
            graph.Play();
            var times=c.receivers.Select(r=>phase==0?r.first:r.last).Distinct().OrderBy(t=>t);
            foreach(var t in times){
                play.SetTime(t);
                graph.Evaluate(0);
                foreach(var r in c.receivers.Where(x=>(phase==0?x.first:x.last)==t)) {
                    var go=nodes[r.go];
                    string path=candidate?r.candidate:r.actual;
                    var row=new Sample{timeline=c.timeline,clip=c.clip,go=r.go,component=r.component,variant=candidate?"inferred":"scene",
                        sourcePath=r.actual,relativePath=path,pathCRC=unchecked((uint)Animator.StringToHash(path)).ToString(),sourceCRC=r.crc,
                        pass=phase,time=t,length=clip.length,start=starts[r.go],expected=phase==0?r.valueA:r.valueB};
                    if(r.renderer) {
                        var rend=go.GetComponent<ParticleSystemRenderer>();
                        var block=new MaterialPropertyBlock();
                        rend.GetPropertyBlock(block);
                        row.hasBlock=!block.isEmpty;
                        row.usesColor=block.HasColor("_Color") || block.HasVector("_Color");
                        row.shared=C(rend.sharedMaterial.GetColor("_Color"));
                        row.observed=row.usesColor?C(block.GetColor("_Color")):row.shared;
                    } else row.observed=TransformSample(go.transform);
                    log.WriteLine(JsonUtility.ToJson(row));
                }
            }
        } finally {
            if(graph.IsValid())graph.Destroy();
            if(root)UnityEngine.Object.DestroyImmediate(root);
            foreach(var m in mats)UnityEngine.Object.DestroyImmediate(m);
        }
    }
    public static void Run()
    {
        string output=Environment.GetEnvironmentVariable("M9_OUT_DIR");
        var p=JsonUtility.FromJson<Plan>(File.ReadAllText(Environment.GetEnvironmentVariable("GENERIC_ALIAS_PLAN")));
        if(p.jobs.Length!=4)throw new InvalidDataException("clip count");
        using var log=new StreamWriter(new FileStream(Path.Combine(output,"samples.jsonl"),FileMode.CreateNew,FileAccess.Write));
        log.AutoFlush=true;
        foreach(var c in p.jobs) {
            var data=File.ReadAllBytes(c.bundle);
            if(Sha(data)!=c.bundleSHA)throw new InvalidDataException("bundle changed");
            var ab=AssetBundle.LoadFromMemory(data);
            if(!ab)throw new InvalidDataException("bundle rejected "+c.bundle);
            try {
                var clip=ab.LoadAsset<AnimationClip>(c.animation);
                if(!clip || clip.name!=c.clipName || clip.legacy || Math.Abs(clip.frameRate-60)>0.0001)
                    throw new InvalidDataException("original clip load "+c.clip);
                Debug.Log($"[AliasClip] {c.clip} {clip.name} length={clip.length:R} fps={clip.frameRate} channels={c.receivers.Length}");
                foreach(bool candidate in new[]{false,true})
                    for(int phase=0;phase!=2;++phase)Play(c,clip,candidate,phase,log);
            } finally {ab.Unload(true);}
        }
        Debug.Log("[AliasComplete] cases=4");
    }
}
