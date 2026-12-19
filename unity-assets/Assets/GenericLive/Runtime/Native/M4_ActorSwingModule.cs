#if !UNITY_EDITOR
// 通用 M4。M1 先落基础动作，离散跳转仅回放 Rig.Set，不触发摄像机和渲染时间轴。
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Unity.Mathematics;
using TrueLive.Replay;

namespace TrueLive.All001
{
    public sealed class M4_ActorSwingModule : ILiveModule
    {
        public string Id => "M4";
        public int Order => 20;
        bool enabled=true;
        internal bool Playing {get;set;}
        internal int RecoveredFrames => playback?.Recovered ?? 0;
        public bool Enabled
        {
            get => enabled;
            set
            {
                if(enabled==value) return;
                enabled=value;
                playback?.Reset();
            }
        }
        readonly string path;
        public M4_ActorSwingModule(string assetPath=null) { path=assetPath; }

        [Serializable] sealed class Summary
        {
            public string status="APPROX_TEMP", asset, maxOverlapBone;
            public int segments, swing, slide, colliders, activeLayers, frames, repeated, resets, leadFrames;
            public int quartzDrivers, rotationDrivers, muscleDrivers, muscleTracks, recovered, interpolated;
            public int contacts, chainContacts, residualPairs, maxOverlapFrame;
            public float maxResidualMeters, maxAngleDegrees, maxSlideMeters;
        }

        readonly Summary report=new Summary();
        SwingPlayback playback;
        double fps;
        ActorSwingSolver solver;
        GenericActorDynamics.Body[] rotations;
        bool[] sampled;
        CandidateRig actor;

        public void Initialize(LiveContext ctx)
        {
            if(solver!=null) throw new InvalidOperationException("M4 重复初始化");
            if(ctx?.Rig?.Nodes==null || ctx.Rig.body==null || !(ctx.Fps>0)) throw new InvalidOperationException("M4 需要 M1 骨架");
            var file=path ?? Path.Combine(Path.GetDirectoryName(LiveSongConfig.FileName),"physics","actor-swing.json");
            var source=JsonUtility.FromJson<SwingRig>(File.ReadAllText(file));
            var config=LiveSongConfig.Current;
            actor=ctx.Rig;
            if(source==null || source.rigNodes!=actor.Nodes.Length ||
               source.body!=config.body || source.hair!=config.hair || source.face!=config.face)
                throw new InvalidDataException("Swing physics does not match the packaged actor rig");
            sampled=new bool[actor.Nodes.Length];
            sampled[source.hips]=true;
            void Bind(SwingRig.Binding b)
            {
                if(b.node<0 || b.node>=actor.Nodes.Length || actor.info.nodes[b.node].name!=b.name ||
                   actor.info.nodes[b.node].parent!=b.parent || b.parent<0)
                    throw new InvalidDataException("M4 骨架绑定错误 "+b.name);
                sampled[b.node]=sampled[b.parent]=true;
            }
            foreach(var b in source.bones) Bind(b);
            foreach(var s in source.statics) Bind(s);
            foreach(var d in source.quartz)
            {
                Bind(d);
                if(d.kind=="Hair") sampled[d.head]=sampled[d.neck]=true;
                else sampled[d.reference]=true;
            }
            solver=new ActorSwingSolver(source);
            rotations=BindRotations(file,source);
            report.rotationDrivers=rotations.Length;
            if(source.humanoid!=null && source.humanoid.Length>0)
            {
                var tracks=source.muscles.ToDictionary(x=>x.index);
                var extra=source.humanoid.Select(d=>{
                    if(d.node<0 || d.node>=actor.Nodes.Length || actor.info.nodes[d.node].name!=d.name)
                        throw new InvalidDataException("Invalid muscle driver target "+d.name);
                    var curve=tracks[d.muscle];
                    return GenericActorDynamics.Body.Muscle(d.node,d.kind,d.coefficient,curve.values,curve.rate,curve.begin,curve);
                }).ToArray();
                report.muscleTracks=tracks.Count;
                report.muscleDrivers=extra.Length;
                rotations=rotations.Concat(extra).ToArray();
            }
            var driven=rotations.Select(d=>d.node).ToArray();
            if(driven.Distinct().Count()!=driven.Length || rotations.Any(d=>driven.Contains(d.reference)) ||
                driven.Intersect(solver.RotationNodes).Any())
                throw new InvalidDataException("Quartz rotation driver dependency or output collision");
            report.asset=file;
            report.swing=solver.SwingCount;
            report.slide=solver.SlideCount;
            report.quartzDrivers=source.quartz.Length+rotations.Length;
            report.segments=report.swing+report.slide;
            report.colliders=source.statics.Length;
            report.activeLayers=source.chains.Length;
            playback=new SwingPlayback(solver);
            fps=ctx.Fps;
            ctx.ModuleMetrics["M4.secondaryBones"]=report.segments;
            ctx.ModuleMetrics["M4.actorSwingSource"]=file;
            ctx.ModuleMetrics["M4.colliders"]=report.colliders;
            Debug.Log("[M4.ActorSwing] "+JsonUtility.ToJson(report));
        }

        static quaternion Q(Quaternion q) => new quaternion(q.x,q.y,q.z,q.w);

        // The physics package stores raw Quartz components next to the rig.
        // Resolve PPtrs within their original bundle, then prove the rig ancestry.
        GenericActorDynamics.Body[] BindRotations(string file,SwingRig source)
        {
            var sidecar=Path.Combine(Path.GetDirectoryName(file),"components.json");
            if(!File.Exists(sidecar)) return Array.Empty<GenericActorDynamics.Body>();
            var components=JArray.Parse(File.ReadAllText(sidecar));
            int BindPath(JToken row)
            {
                var path=row["path"].ToObject<string[]>();
                bool Matches(int i)
                {
                    // M1 renames the prefab root on assembly.
                    for(int k=path.Length-1;k>0;k--)
                    {
                        if(i<0 || actor.info.nodes[i].name!=path[k]) return false;
                        i=actor.info.nodes[i].parent;
                    }
                    return true;
                }
                return Enumerable.Range(0,actor.Nodes.Length).Single(Matches);
            }
            var drivers=components.Where(c=>(string)c["script"]=="ActorAnimationQuartzDriverRotationBone" &&
                (int)c["source"]["m_Enabled"]!=0 && ((string)c["bundle"]==source.body ||
                    (string)c["bundle"]==source.hair || (string)c["bundle"]==source.face)).Select(c=>{
                var setting=c["source"]["setting"];
                var ptr=setting["referenceBone"];
                if((int)ptr["m_FileID"]!=0 || (long)ptr["m_PathID"]==0)
                    throw new InvalidDataException("Missing local Quartz rotation reference");
                int reference=components.Where(row=>(string)row["bundle"]==(string)c["bundle"] &&
                    (long)row["source"]["m_GameObject"]["m_PathID"]==(long)ptr["m_PathID"])
                    .Select(BindPath).Distinct().Single();
                return GenericActorDynamics.Body.Rotation(BindPath(c),reference,setting);
            }).ToArray();
            return drivers;
        }

        void DriveRotations(double time)
        {
            foreach(var d in rotations)
                actor.Nodes[d.node].localRotation=d.Evaluate(actor.Nodes,time);
        }

        void ReadAnimation()
        {
            Transform root=actor.Root.transform;
            Quaternion inverse=Quaternion.Inverse(root.rotation);
            for(int i=0;i<sampled.Length;i++)
            {
                if(!sampled[i]) continue;
                var t=actor.Nodes[i];
                solver.Input[i]=new ActorSwingSolver.Pose
                {
                    position=root.InverseTransformPoint(t.position), rotation=Q(inverse*t.rotation),
                    local=t.localPosition, localRotation=Q(t.localRotation), scale=t.lossyScale
                };
            }
        }

        void Capture(int frame)
        {
            actor.Set(frame/fps);
            DriveRotations(frame/fps);
            ReadAnimation();
        }

        public void EvaluateFrame(LiveContext ctx,int frameIndex,double timeSec)
        {
            if(solver==null || actor!=ctx.Rig) throw new InvalidOperationException("M4 未绑定");
            if(!enabled) return;
            if(frameIndex<0 || frameIndex>=ctx.TotalFrames) throw new ArgumentOutOfRangeException(nameof(frameIndex));
            // Keep the motion package's sampling grid. Recover skipped poses in both
            // offline and realtime playback without advancing on identical timestamps.
            double tick=timeSec==frameIndex/fps ? frameIndex : Math.Min(ctx.TotalFrames-1,timeSec*fps);
            bool advanced;
            try { advanced=playback.Advance(tick,Capture); }
            finally
            {
                if(actor.Set(timeSec)!=ctx.CurrentActorFrame)
                    throw new InvalidOperationException("M4 与 M1 时间不一致");
            }
            // Restore M1 at its exact time first. Override only driven local channels,
            // without editing or re-reading the shared body cache for each write.
            DriveRotations(timeSec);
            foreach(int bone in solver.RotationNodes)
            {
                float4 q=playback.Rotation(bone).value;
                actor.Nodes[bone].localRotation=new Quaternion(q.x,q.y,q.z,q.w);
            }
            foreach(int bone in solver.TranslationNodes)
                actor.Nodes[bone].localPosition=playback.Translation(bone);

            report.resets=playback.Resets;
            report.leadFrames=playback.Warmup;
            report.recovered=playback.Recovered;
            report.interpolated=playback.Interpolated;
            if(!advanced) { report.repeated++; return; }
            report.frames++;
            report.contacts+=solver.Contacts;
            report.chainContacts+=solver.ChainContacts;
            report.residualPairs+=solver.ResidualCount;
            report.maxAngleDegrees=Math.Max(report.maxAngleDegrees,solver.MaxAngle);
            report.maxSlideMeters=Math.Max(report.maxSlideMeters,solver.MaxSlide);
            if(solver.MaxOverlap>report.maxResidualMeters)
            {
                report.maxResidualMeters=solver.MaxOverlap;
                report.maxOverlapFrame=frameIndex;
                report.maxOverlapBone=solver.MaxOverlapBone;
            }
            ctx.ModuleMetrics["M4.maxOverlapMeters"]=solver.MaxOverlap;
            ctx.ModuleMetrics["M4.residualPairs"]=solver.ResidualCount;
        }

        public void WriteReport(LiveContext ctx,string reportDir)
        {
            if(string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            File.WriteAllText(Path.Combine(reportDir,"M4-ActorSwing.json"),JsonUtility.ToJson(report,true));
        }

        public void Cleanup(LiveContext ctx)
        {
            if(solver!=null) Debug.Log("[M4.ActorSwing] "+JsonUtility.ToJson(report));
            actor=null; solver=null; playback=null; sampled=null; rotations=null;
        }
    }
}
#endif
