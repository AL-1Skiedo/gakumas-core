using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace TrueLive.Replay.Inspection {
public static class LiveMotionBake {
    static string Digest(string path){
        using(var stream=File.OpenRead(path))using(var hash=SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
    }
    public static void Run() {
        var args=Environment.GetCommandLineArgs();
        try {
            int list=Array.IndexOf(args,"-liveInputList");
            var inputs=list>=0?File.ReadAllLines(args[list+1]):new[]{args[Array.IndexOf(args,"-liveInput")+1]};
            if(inputs.Length==0)throw new Exception("Empty motion input list");
            foreach(var path in inputs)Bake(path);
            EditorApplication.Exit(0);
        } catch(Exception e){Debug.LogException(e);EditorApplication.Exit(1);}
    }
    [Serializable] sealed class OutputOptions { public float outputSampleRate; }
    static void Bake(string input){
        var text=File.ReadAllText(input);
        var cfg=JsonUtility.FromJson<AvatarReference.Input>(text);
        float requested=JsonUtility.FromJson<OutputOptions>(text).outputSampleRate;
        if(requested!=0 && requested!=30 && requested!=60)
            throw new InvalidDataException("Supported motion output rates: 30 or 60 Hz");
        if((File.Exists(cfg.outputPath) || File.Exists(cfg.outputPath+".tmp") || File.Exists(cfg.outputPath+".sha256")))
            throw new IOException("Explicit-rate bake requires a new output path");
        var root=new GameObject("StudioActor");
        var graph=PlayableGraph.Create("LiveMotionBake");
        AssetBundle ab=null; Avatar avatar=null;
        try {
            if(Digest(cfg.bundlePath)!=cfg.bundleSha256)throw new Exception("Motion source hash mismatch");
            var transforms=cfg.nodes.ToDictionary(n=>n.id,n=>new GameObject(n.name).transform);
            foreach(var n in cfg.nodes){
                var t=transforms[n.id]; t.SetParent(n.parent=="0"?root.transform:transforms[n.parent],false);
                t.localPosition=n.position;t.localRotation=n.rotation;t.localScale=n.scale;
            }
            avatar=AvatarReference.BuildAvatar(root,cfg.mapping);
            if(!avatar || !avatar.isHuman || !avatar.isValid)throw new Exception("Invalid humanoid Avatar");
            var animator=root.AddComponent<Animator>();animator.avatar=avatar;Debug.Log(FormattableString.Invariant($"[PropAvatarScale] source={cfg.clipName} humanScale={animator.humanScale:R}"));
            animator.applyRootMotion=false;animator.cullingMode=AnimatorCullingMode.AlwaysAnimate;
            var existing=new HashSet<int>(Resources.FindObjectsOfTypeAll<AnimationClip>().Select(c=>c.GetInstanceID()));
            ab=AssetBundle.LoadFromFile(cfg.bundlePath);ab.LoadAllAssets();
            var clip=Resources.FindObjectsOfTypeAll<AnimationClip>().Single(c=>!existing.Contains(c.GetInstanceID()) && c.name==cfg.clipName);
            if(!clip.isHumanMotion || Math.Abs(clip.frameRate-30)>0.001f)throw new Exception("Unexpected motion type or sample rate");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var motion=AnimationClipPlayable.Create(graph,clip);
            motion.SetApplyFootIK(false);motion.SetApplyPlayableIK(false);motion.SetSpeed(0);
            AnimationPlayableOutput.Create(graph,"Actor",animator).SetSourcePlayable(motion);
            graph.Play();
            var bones=cfg.nodes.Select(n=>transforms[n.id]).ToArray();
            float sampleRate=requested>0?requested:clip.frameRate;
            var frames=Mathf.RoundToInt(clip.length*sampleRate)+1;
            int tailTicks=Math.Max(1,Mathf.RoundToInt(sampleRate/clip.frameRate));
            Debug.Log($"LiveMotionBake source={clip.frameRate:R} output={sampleRate:R} duration={clip.length:R} tailTicks={tailTicks}");
            var controls=new HashSet<int>{0,frames/2,frames-1};
            if(sampleRate>clip.frameRate && frames>2){controls.Add(1);controls.Add(frames-2);}
            using(var writer=new BinaryWriter(File.Open(cfg.outputPath+".tmp",FileMode.CreateNew,FileAccess.Write))){
                for(int i=0;i<frames;i++){
                    motion.SetTime(Math.Min(clip.length,i/(double)sampleRate));graph.Evaluate(0);
                    if(controls.Contains(i)){
                        var reference=AvatarReference.SampleAt(cfg,clip,Mathf.Min(clip.length,i/sampleRate),new AvatarReference.Result());
                        for(int j=0;j<bones.Length;j++){
                            var pose=reference.bones[j];var t=bones[j];
                            if(Vector3.Distance(t.localPosition,pose.position)>.001f ||
                               1f-Math.Abs(Quaternion.Dot(t.localRotation,pose.rotation))>.00001f)
                                throw new Exception("Independent pose mismatch at "+i+" / "+t.name);
                        }
                    }
                    if(i==frames-1 && !clip.isLooping)for(int k=1;k<=tailTicks;k++){
                        var held=AvatarReference.SampleAt(cfg,clip,clip.length+k/sampleRate,new AvatarReference.Result());
                        for(int j=0;j<bones.Length;j++){
                            var pose=held.bones[j];var t=bones[j];
                            if(Vector3.Distance(t.localPosition,pose.position)>.001f ||
                               1f-Math.Abs(Quaternion.Dot(t.localRotation,pose.rotation))>.00001f ||
                               Vector3.Distance(t.localScale,pose.scale)>.001f)
                                throw new Exception("Final display interval differs from last key at "+t.name);
                        }
                        Debug.Log($"LiveMotionBake verified non-looping final display interval {k}/{tailTicks}");
                    }
                    foreach(var t in bones){
                        var p=t.localPosition;var q=t.localRotation;var s=t.localScale;
                        writer.Write(p.x);writer.Write(p.y);writer.Write(p.z);
                        writer.Write(q.x);writer.Write(q.y);writer.Write(q.z);writer.Write(q.w);
                        writer.Write(s.x);writer.Write(s.y);writer.Write(s.z);
                    }
                }
            }
            File.Move(cfg.outputPath+".tmp",cfg.outputPath);
            
            File.WriteAllLines(cfg.outputPath+".sha256",new[]{Digest(input),Digest(cfg.outputPath)});
            Debug.Log("LiveMotionBake complete "+frames+" frames x "+bones.Length+" nodes");
        }
        finally{
            graph.Destroy();UnityEngine.Object.DestroyImmediate(root);
            if(avatar)UnityEngine.Object.DestroyImmediate(avatar);if(ab)ab.Unload(true);
        }
    }
}

}
