#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using TrueLive.Replay;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;
using Object=UnityEngine.Object;

namespace TrueLive.All001
{
    // CampusCinemachineRelativeScaleController.PostPipelineStageCallback operates on
    // RawPosition.y at Finalize. Its two channels live on the child director's clock.
    [Serializable]
    internal sealed class RelativeCameraHeight
    {
        public string[] controllerKey,actorKey;
        public int actorIndex;
        public double stop;
        public SourceScalarCurve[] curves;
        [NonSerialized] internal float humanScale;
        internal Vector2 At(double childTime)
        {
            double time=Math.Max(0,Math.Min(stop,childTime));
            return new Vector2(curves[0].Sample(time),curves[1].Sample(time));
        }
        internal static float PositionY(float y,Vector2 bounds,float scale)
        {
            // CampusActorController static constructor, in field order (+8,+16,+20,+24).
            const float heightCoefficient=0.8981165289878845f,baseHeight=155f,minHeight=140f,maxHeight=170f;
            if(!(scale>0) || float.IsInfinity(scale))throw new InvalidDataException("Invalid actor human scale");
            float t=Mathf.Clamp01((scale/heightCoefficient*baseHeight-minHeight)/(maxHeight-minHeight));
            return Mathf.Lerp(y+bounds.x,y+bounds.y,t);
        }
        [Serializable] sealed class Node
        {
            public string id,parent,name;
            public Vector3 position,scale;
            public Quaternion rotation;
        }
        [Serializable] sealed class Map { public string humanEnum,bone; }
        [Serializable] sealed class Input { public Node[] nodes; public Map[] mapping; }
        internal float ResolveScale(LiveSongConfig song,string sourceSha)
        {
            // Obtain Animator.humanScale with the exact rest pose and human mapping used
            // by LiveMotionBake. Creating an avatar on the already posed cast changes it.
            if(string.IsNullOrWhiteSpace(song.castProgram))throw new InvalidDataException("Missing relative-height cast");
            var folder=Path.GetDirectoryName(song.castProgram);
            var catalog=JObject.Parse(File.ReadAllText(song.castProgram));
            var entry=catalog["programs"].Single(e=>(string)e["id"]==song.programId);
            var stage=JObject.Parse(File.ReadAllText(Path.Combine(folder,(string)entry["stage"])));
            if((string)stage["timelineSha256"]!=sourceSha)throw new InvalidDataException("Relative-height stage mismatch");
            var actor=stage["actors"].Single(a=>(string)a["track"]=="Actor_"+actorIndex.ToString("D2"));
            var input=(string)actor["avatarInput"];
            if(string.IsNullOrWhiteSpace(input))throw new InvalidDataException("Missing rest pose for relative-height actor");
            var path=Path.Combine(folder,input);
            var bytes=File.ReadAllBytes(path);
            using(var hash=SHA256.Create())
                if(BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-","").ToLowerInvariant()!=(string)actor["avatarInputSHA"])
                    throw new InvalidDataException("Relative-height avatar input hash");
            var cfg=JsonUtility.FromJson<Input>(System.Text.Encoding.UTF8.GetString(bytes));
            var root=new GameObject("StudioActor");
            Avatar avatar=null;
            try
            {
                var nodes=new Dictionary<string,Transform>();
                foreach(var n in cfg.nodes)
                {
                    var t=new GameObject(n.name).transform;
                    t.SetParent(root.transform,false);
                    nodes.Add(n.id,t);
                }
                foreach(var n in cfg.nodes)
                {
                    var t=nodes[n.id];
                    t.SetParent(n.parent=="0"?root.transform:nodes[n.parent],false);
                    t.SetLocalPositionAndRotation(n.position,n.rotation);
                    t.localScale=n.scale;
                }
                var human=cfg.mapping.Select(m=>new HumanBone {
                    humanName=HumanTrait.BoneName[(int)(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones),m.humanEnum)],
                    boneName=m.bone,limit=new HumanLimit { useDefaultValues=true }
                }).ToArray();
                avatar=AvatarBuilder.BuildHumanAvatar(root,new HumanDescription {
                    human=human,skeleton=root.GetComponentsInChildren<Transform>().Select(t=>new SkeletonBone {
                        name=t.name,position=t.localPosition,rotation=t.localRotation,scale=t.localScale
                    }).ToArray(),upperArmTwist=.5f,lowerArmTwist=.5f,upperLegTwist=.5f,lowerLegTwist=.5f,
                    armStretch=.05f,legStretch=.05f,feetSpacing=0,hasTranslationDoF=false
                });
                if(!avatar || !avatar.isHuman || !avatar.isValid)throw new InvalidDataException("Invalid relative-height avatar");
                var animator=root.AddComponent<Animator>();
                animator.avatar=avatar;
                float scale=animator.humanScale;
                if(!(scale>0) || float.IsInfinity(scale))throw new InvalidDataException("Invalid relative-height scale");
                Debug.Log($"[RelativeCameraHeight] actor={actorIndex} humanScale={scale:R}");
                return scale;
            }
            finally
            {
                Object.DestroyImmediate(root);
                if(avatar)Object.DestroyImmediate(avatar);
            }
        }
    }
    // The Timeline runtime owns clip activation and local time. The sampled pose
    // index is intentionally absent: two presentations may share a body pose.
    [Serializable]
    internal sealed class LiveShot
    {
        public double start, end, animStart, speed, clipIn, stop;
        public string name;
        public string[] cameraKey;
        public float near, far, dutch, shiftX, shiftY;
        public SourceScalarCurve[] curves;
        public RelativeCameraHeight relativeHeight;
        public void Apply(Camera camera,double local)
        {
            if(relativeHeight!=null) throw new System.InvalidOperationException("Relative camera requires the director clock");
            Apply(camera,local,local);
        }
        public void Apply(Camera camera,double local,double childTime)
        {
            double t=Math.Max(0,Math.Min(stop,local));
            float Read(int k)=>curves[k].Sample(t);
            var q=new Quaternion(Read(3),Read(4),Read(5),Read(6)).normalized;
            float y=Read(1);
            if(relativeHeight!=null && relativeHeight.humanScale>0)
                y=RelativeCameraHeight.PositionY(y,relativeHeight.At(childTime),relativeHeight.humanScale);
            camera.transform.SetPositionAndRotation(new Vector3(Read(0),y,Read(2)),
                q * Quaternion.AngleAxis(dutch,Vector3.forward));
            camera.nearClipPlane=near;
            camera.farClipPlane=far;
            camera.lensShift=new Vector2(shiftX,shiftY);
            camera.focalLength=Read(7);
        }
    }
    internal sealed class LiveShotClip:PlayableAsset,ITimelineClipAsset
    {
        public ClipCaps clipCaps=>ClipCaps.ClipIn|ClipCaps.SpeedMultiplier;
        public override Playable CreatePlayable(PlayableGraph graph,GameObject owner)=>Playable.Create(graph);
    }
    [TrackClipType(typeof(LiveShotClip))]
    internal sealed class LiveCameraTrack:TrackAsset
    {
        [NonSerialized] internal Playable Mixer;
        public override Playable CreateTrackMixer(PlayableGraph graph,GameObject go,int inputs)
        {
            Mixer=Playable.Create(graph,inputs);
            return Mixer;
        }
    }
    internal sealed class LiveCameraTimeline:IDisposable
    {
        [Serializable] sealed class Source
        {
            public string timeline,programId,sourceSha256;
            public double holdAt;
            public LiveShot[] shots;
        }
        readonly double holdAt;
        readonly TimelineAsset asset;
        readonly LiveCameraTrack track;
        readonly LiveShot[] shots;
        readonly Camera camera;
        readonly TimelineClip[] clips;
        PlayableGraph graph;
        ScriptPlayable<TimelinePlayable> root;
        public LiveCameraTimeline(Camera target,LiveSongConfig song,bool beforeActorAdjustment=false)
        {
            if(string.IsNullOrEmpty(song.directorPath))throw new InvalidDataException("Missing source camera track (directorPath)");
            var data=JsonUtility.FromJson<Source>(File.ReadAllText(song.directorPath));
            if(data==null || data.timeline!=song.timeline || data.programId!=song.programId ||
                data.shots==null || data.shots.Length==0 || data.sourceSha256?.Length!=64)
                throw new InvalidDataException("Mismatched camera document "+song.directorPath);
            shots=data.shots;
            holdAt=data.holdAt;
            if(holdAt!=0 && !(holdAt>0 && holdAt>=shots[shots.Length-1].start && holdAt<shots[shots.Length-1].end))
                throw new InvalidDataException("Invalid child control hold");
            camera=target;
            var scales=new Dictionary<int,float>();
            for(int i=0;i<shots.Length;i++)
            {
                var s=shots[i];
                var h=s.relativeHeight;
                if(h!=null && h.controllerKey!=null && h.controllerKey.Length!=0)
                {
                    if(h.controllerKey.Length!=3 || h.actorKey?.Length!=3 || h.actorIndex<0 || !(h.stop>0)
                       || h.curves?.Length!=2 || h.curves.Any(c=>c?.times==null ||
                           (c.times.Length!=0 && c.coefficients?.Length!=4*c.times.Length)))
                        throw new InvalidDataException("Invalid relative camera height "+s.name);
                    if(!beforeActorAdjustment)
                    {
                        if(!scales.TryGetValue(h.actorIndex,out float scale))
                            scales[h.actorIndex]=scale=h.ResolveScale(song,data.sourceSha256);
                        h.humanScale=scale;
                    }
                }
                if(!(s.end>s.start) || !(s.speed>0) || s.clipIn<0 || !(s.near>0 && s.far>s.near) ||
                   s.curves==null || s.curves.Length!=8 || s.cameraKey==null || s.cameraKey.Length!=3 ||
                   s.curves.Any(c=>c?.times==null || (c.times.Length>0 && c.coefficients?.Length!=c.times.Length*4)))
                    throw new InvalidDataException("Invalid shot "+s.name);
                if(Math.Abs(s.animStart-s.start)>1e-12 || (i>0 && Math.Abs(shots[i-1].end-s.start)>1e-12))
                    throw new NotSupportedException("Camera track requires separate animation or blend evaluation: "+s.name);
            }
            asset=ScriptableObject.CreateInstance<TimelineAsset>();
            track=asset.CreateTrack<LiveCameraTrack>(null,"Live camera");
            clips=new TimelineClip[shots.Length];
            try
            {
                for(int i=0;i<shots.Length;i++)
                {
                    var shot=shots[i];
                    var clip=clips[i]=track.CreateClip<LiveShotClip>();
                    clip.displayName=shot.name;
                    clip.start=shot.start;
                    clip.duration=shot.end-shot.start;
                    clip.timeScale=shot.speed;
                    clip.clipIn=shot.clipIn;
                }
                graph=PlayableGraph.Create("Live camera");
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                root=TimelinePlayable.Create(graph,asset.GetOutputTracks(),camera.gameObject,false,true);
                root.SetDuration(shots[shots.Length-1].end);
                if(!track.Mixer.IsValid() || track.Mixer.GetInputCount()!=shots.Length)
                    throw new InvalidDataException("Camera graph failed to bind");
                graph.Play();
                Debug.Log($"[LiveCamera] timeline={data.timeline} sha256={data.sourceSha256} shots={shots.Length} clipInputs={track.Mixer.GetInputCount()} clock=TimelinePlayable");
            }
            catch { Dispose();throw; }
        }
        public LiveShot Evaluate(double t)
        {
            double childTime=holdAt>0 ? Math.Min(t,holdAt) : t;
            root.SetTime(childTime);
            graph.Evaluate(0);
            int current=-1;
            for(int i=0;i<shots.Length;i++)
            {
                if(!(track.Mixer.GetInputWeight(i)>0))continue;
                if(current>=0)throw new InvalidDataException("Overlapping camera shots at "+t);
                current=i;
            }
            if(current<0)throw new InvalidDataException("No active camera at "+t.ToString("R"));
            var s=shots[current];
            s.Apply(camera,track.Mixer.GetInput(current).GetTime(),childTime);
            return s;
        }
        public void Dispose()
        {
            if(graph.IsValid())graph.Destroy();
            foreach(var c in clips)if(c?.asset)Object.DestroyImmediate(c.asset);
            if(track)Object.DestroyImmediate(track);
            if(asset)Object.DestroyImmediate(asset);
        }
    }
}
#endif
