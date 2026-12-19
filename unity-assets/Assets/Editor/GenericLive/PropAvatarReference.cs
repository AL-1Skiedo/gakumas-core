using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Unity.Collections;

namespace TrueLive.Replay.Inspection {
public static class AvatarReference
{
    [Serializable] public class Node { public string id, parent, name, sourceName; public Vector3 position, scale; public Quaternion rotation; }
    [Serializable] public class Map { public string humanEnum, bone; }
    [Serializable] public class Input { public Node[] nodes; public Map[] mapping; public string bundlePath,bundleSha256,clipName,outputPath; public float[] times; }
    [Serializable] public class Pose { public string id,name; public Vector3 position,worldPosition,scale; public Quaternion rotation,worldRotation; }
    [Serializable] public class Sample { public float time; public Vector3 bodyPosition; public Quaternion bodyRotation; public float[] muscles; public Pose[] bones; public Pose actorRoot; public StreamPose stream; }
    [Serializable] public class Goal { public string name; public Vector3 localPosition; public Quaternion localRotation; }
    [Serializable] public class StreamPose {
        public int observedCalls;
        public float humanScale,leftFootHeight,rightFootHeight;
        public float[] muscles;
        public Vector3 bodyLocalPosition,bodyPosition;
        public Quaternion bodyLocalRotation,bodyRotation;
        public Goal[] goals;
    }
    public struct ObserveHuman : IAnimationJob {
        [ReadOnly] public NativeArray<MuscleHandle> handles;
        public NativeArray<float> values;
        public NativeArray<Vector3> positions;
        public NativeArray<Quaternion> rotations;
        public NativeArray<int> calls;
        public void ProcessRootMotion(AnimationStream stream) { }
        public void ProcessAnimation(AnimationStream stream) {
            var h=stream.AsHuman();
            for(int i=0;i<handles.Length;i++) values[i]=h.GetMuscle(handles[i]);
            values[handles.Length]=h.humanScale;
            values[handles.Length+1]=h.leftFootHeight; values[handles.Length+2]=h.rightFootHeight;
            positions[0]=h.bodyLocalPosition; positions[1]=h.bodyPosition;
            rotations[0]=h.bodyLocalRotation; rotations[1]=h.bodyRotation;
            for(int i=0;i<4;i++) {
                positions[2+i]=h.GetGoalLocalPosition((AvatarIKGoal)i);
                rotations[2+i]=h.GetGoalLocalRotation((AvatarIKGoal)i);
            }
            calls[0]++;
        }
    }
    [Serializable] public class HumanBinding { public string humanEnum,humanName,boneName; public bool transformVerified; }
    [Serializable] public class Limit { public string humanName,boneName; public bool useDefaultValues; public Vector3 min,max,center; public float axisLength; }
    [Serializable] public class Description {
        public float upperArmTwist,lowerArmTwist,upperLegTwist,lowerLegTwist,armStretch,legStretch,feetSpacing;
        public bool hasTranslationDoF;
        public Limit[] limits;
    }
    [Serializable] public class Curve { public string path,property,type; }
    [Serializable] public class Result {
        public string state, unityVersion, inputSha256, error, scope="Unity candidate Avatar experiment; not game runtime truth";
        public bool avatarValid, avatarHuman, clipHuman;
        public float humanScale, clipLength;
        public Description humanDescription;
        public HumanBinding[] humanBindings;
        public string[] muscleNames, streamMuscleNames, bundleAssets, loadedAssets, clipCandidates;
        public string clipDiscovery;
        public Curve[] curves;
        public Sample[] samples, reverseSamples;
    }
    static string Hash(byte[] bytes) { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    static Pose ReadPose(string id,Transform t) { return new Pose {id=id,name=t.name,position=t.localPosition,rotation=t.localRotation,scale=t.localScale,worldPosition=t.position,worldRotation=t.rotation}; }
    static Description ReadDescription(HumanDescription d) {
        // Unity's HumanDescription/HumanBone APIs expose properties, which
        // JsonUtility does not serialize. Copy them to explicit public fields.
        return new Description {upperArmTwist=d.upperArmTwist,lowerArmTwist=d.lowerArmTwist,upperLegTwist=d.upperLegTwist,lowerLegTwist=d.lowerLegTwist,
            armStretch=d.armStretch,legStretch=d.legStretch,feetSpacing=d.feetSpacing,hasTranslationDoF=d.hasTranslationDoF,
            limits=d.human.Select(h=>new Limit {humanName=h.humanName,boneName=h.boneName,useDefaultValues=h.limit.useDefaultValues,
                min=h.limit.min,max=h.limit.max,center=h.limit.center,axisLength=h.limit.axisLength}).ToArray()};
    }
    static string InputPath() {
        var args=Environment.GetCommandLineArgs(); int i=Array.IndexOf(args,"-avatarInput");
        if(i<0 || i+1==args.Length) throw new Exception("Missing -avatarInput"); return args[i+1];
    }
    public static Avatar BuildAvatar(GameObject root, Map[] mapping) {
        var human=mapping.Select(m=>new HumanBone {
            humanName=HumanTrait.BoneName[(int)(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones),m.humanEnum)],
            boneName=m.bone,limit=new HumanLimit { useDefaultValues=true }
        }).ToArray();
        return AvatarBuilder.BuildHumanAvatar(root,new HumanDescription {
            human=human,skeleton=root.GetComponentsInChildren<Transform>().Select(t=>new SkeletonBone {
                name=t.name, position=t.localPosition, rotation=t.localRotation, scale=t.localScale
            }).ToArray(),upperArmTwist=.5f,lowerArmTwist=.5f,upperLegTwist=.5f,lowerLegTwist=.5f,
            armStretch=.05f,legStretch=.05f,feetSpacing=0,hasTranslationDoF=false
        });
    }
    public static Sample SampleAt(Input cfg, AnimationClip clip, float time, Result result, Action<Dictionary<string,Transform>> afterSample=null) {
        var root=new GameObject("StudioActor");
        var transforms=cfg.nodes.ToDictionary(n=>n.id,n=>new GameObject(n.name).transform);
        Avatar avatar=null; PlayableGraph graph=default(PlayableGraph);
        HumanPoseHandler handler=null;
        var handles=default(NativeArray<MuscleHandle>); var values=default(NativeArray<float>);
        var positions=default(NativeArray<Vector3>); var rotations=default(NativeArray<Quaternion>); var calls=default(NativeArray<int>);
        try {
            foreach(var n in cfg.nodes) {
                var t=transforms[n.id]; t.SetParent(n.parent=="0"?root.transform:transforms[n.parent],false);
                t.localPosition=n.position; t.localRotation=n.rotation; t.localScale=n.scale;
            }
            avatar=BuildAvatar(root,cfg.mapping);
            result.avatarValid=avatar!=null && avatar.isValid; result.avatarHuman=avatar!=null && avatar.isHuman;
            if(!result.avatarValid || !result.avatarHuman) throw new Exception("Invalid candidate Avatar");
            result.humanDescription=ReadDescription(avatar.humanDescription);
            var animator=root.AddComponent<Animator>(); animator.avatar=avatar; animator.applyRootMotion=false; animator.cullingMode=AnimatorCullingMode.AlwaysAnimate;
            result.humanBindings=cfg.mapping.Select(m=> {
                var e=(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones),m.humanEnum);
                var actual=animator.GetBoneTransform(e);
                var expected=transforms[cfg.nodes.Single(n=>n.name==m.bone).id];
                if(actual!=expected) throw new Exception("Human bone binding mismatch: "+m.humanEnum);
                return new HumanBinding {humanEnum=m.humanEnum,humanName=HumanTrait.BoneName[(int)e],boneName=actual.name,transformVerified=true};
            }).ToArray();
            result.humanScale=animator.humanScale;
            graph=PlayableGraph.Create("ControlledOriginalClip"); graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var playable=AnimationClipPlayable.Create(graph,clip); playable.SetApplyFootIK(false); playable.SetApplyPlayableIK(false);
            var managedHandles=new MuscleHandle[MuscleHandle.muscleHandleCount]; MuscleHandle.GetMuscleHandles(managedHandles);
            result.streamMuscleNames=managedHandles.Select(h=>h.name).ToArray();
            handles=new NativeArray<MuscleHandle>(managedHandles,Allocator.Persistent);
            values=new NativeArray<float>(managedHandles.Length+3,Allocator.Persistent);
            positions=new NativeArray<Vector3>(6,Allocator.Persistent); rotations=new NativeArray<Quaternion>(6,Allocator.Persistent);
            calls=new NativeArray<int>(1,Allocator.Persistent);
            var observer=AnimationScriptPlayable.Create(graph,new ObserveHuman {handles=handles,values=values,positions=positions,rotations=rotations,calls=calls},1);
            graph.Connect(playable,0,observer,0); observer.SetInputWeight(0,1);
            var output=AnimationPlayableOutput.Create(graph,"Body",animator); output.SetSourcePlayable(observer);
            graph.Play(); playable.SetTime(time); playable.SetSpeed(0); graph.Evaluate(0);
            if(calls[0]!=1) throw new Exception("Expected exactly one observer invocation, got "+calls[0]);
            handler=new HumanPoseHandler(avatar,root.transform); var pose=new HumanPose(); handler.GetHumanPose(ref pose);
            if(afterSample!=null) afterSample(transforms);
            return new Sample {time=time,bodyPosition=pose.bodyPosition,bodyRotation=pose.bodyRotation,muscles=pose.muscles,
                stream=new StreamPose {observedCalls=calls[0],muscles=values.ToArray().Take(managedHandles.Length).ToArray(),
                    humanScale=values[managedHandles.Length],leftFootHeight=values[managedHandles.Length+1],rightFootHeight=values[managedHandles.Length+2],
                    bodyLocalPosition=positions[0],bodyPosition=positions[1],
                    bodyLocalRotation=rotations[0],bodyRotation=rotations[1],
                    goals=Enumerable.Range(0,4).Select(i=>new Goal {name=((AvatarIKGoal)i).ToString(),localPosition=positions[2+i],localRotation=rotations[2+i]}).ToArray()},
                actorRoot=ReadPose("actor",root.transform),bones=cfg.nodes.Select(n=>ReadPose(n.id,transforms[n.id])).ToArray()};
        } finally {
            if(handler!=null) handler.Dispose(); if(graph.IsValid()) graph.Destroy();
            if(handles.IsCreated) handles.Dispose(); if(values.IsCreated) values.Dispose();
            if(positions.IsCreated) positions.Dispose(); if(rotations.IsCreated) rotations.Dispose(); if(calls.IsCreated) calls.Dispose();
            UnityEngine.Object.DestroyImmediate(root); if(avatar!=null) UnityEngine.Object.DestroyImmediate(avatar);
        }
    }
}

}
