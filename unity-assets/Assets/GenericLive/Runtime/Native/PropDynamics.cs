#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using Unity.Mathematics;
using UnityEngine;

namespace TrueLive.Replay
{
    // A prop is a separate prefab, so preserve translation and rotation of the grip
    // in world space. Child dynamicType selects parent rotation or child translation.
    public sealed class PropDynamics
    {
        readonly LiveSongConfig.IntegrationClock clock=new LiveSongConfig.IntegrationClock(0.01667);
        readonly Transform[] nodes;
        readonly Action<double> sampleGrip;
        readonly ActorSwingSolver solver;
        readonly Func<double,Vector3> sampleHips;
        readonly Quaternion[] neutral;
        readonly List<Quaternion[]> history;
        readonly string tracePath;
        Quaternion[] lower, upper;
        int last = -1;
        readonly Vector3[] neutralPos;
        readonly List<Vector3[]> positionHistory;
        Vector3[] lowerPos,upperPos;
        int Rotations => solver.SwingCount;
        int Slides => solver.SlideCount;
        public int Segments => Rotations+Slides;
        public int Steps { get; private set; }
        public int Resets { get; private set; }

        // exactSeek retains each computed endpoint in memory, so rewinding does
        // not require a second integration. Call Reset after editing the inputs.
        public PropDynamics(JObject pack, Transform[] nodes, Action<double> sampleGrip, bool exactSeek = false, Func<double,Vector3> sampleHips=null)
        {
            this.nodes = nodes ?? throw new ArgumentNullException(nameof(nodes));
            this.sampleGrip = sampleGrip ?? throw new ArgumentNullException(nameof(sampleGrip));
            var bindings = (JArray)pack["nodes"];
            if ((string)pack["schema"] != "prop-swing/1" || bindings.Count != nodes.Length)
                throw new InvalidDataException("Prop swing schema or node count mismatch");
            for (int i = 0; i < nodes.Length; ++i)
            {
                var b = bindings[i];
                int p = (int)b["parent"];
                if (nodes[i] == null || nodes[i].name != (string)b["name"] ||
                    (i == 0 ? p != -1 : p < 0 || p >= i || nodes[i].parent != nodes[p]))
                    throw new InvalidDataException("Prop path mismatch at Transform " + (string)b["id"]);
            }
            var rig = pack["rig"].ToObject<SwingRig>();
            if (rig.rigNodes != nodes.Length || rig.bones.Length != (int)pack["components"])
                throw new InvalidDataException("Prop rig size mismatch");
            bool follows=false;
            foreach (var b in rig.bones)
            {
                follows|=b.rootWeight!=1f;
                if (!(b.rootWeight>=0 && b.rootWeight<=1) || (b.dynamicType != 0 && b.dynamicType != 1) || b.name != nodes[b.node].name ||
                    b.parent < 0 || b.parent != (int)bindings[b.node]["parent"])
                    throw new InvalidDataException("Unsupported prop swing binding " + b.name);
            }
            if(follows!=((bool?)pack["actorHips"]??false) || follows!=(sampleHips!=null))
                throw new InvalidDataException("Missing actor Hips binding for prop root compensation");
            // A separate source pose keeps the prop's own root intact.
            this.sampleHips=sampleHips;
            if(follows){rig.hips=rig.rigNodes;rig.rigNodes++;}
            solver = new ActorSwingSolver(rig,(float)clock.step);
            var expectedSlides=pack["slides"]?.ToObject<int[]>()??Array.Empty<int>();
            if (Segments != (int)pack["segments"] || Slides!=expectedSlides.Length ||
                rig.chains.Length!=0 || rig.quartz.Length!=0 ||
                !new HashSet<int>(solver.TranslationNodes).SetEquals(expectedSlides))
                throw new InvalidDataException("Prop segment count mismatch");
            neutral = new Quaternion[Rotations];
            lower = new Quaternion[Rotations];
            upper = new Quaternion[Rotations];
            for (int j = 0; j < Rotations; ++j)
                neutral[j] = nodes[solver.RotationNodes[j]].localRotation;
            if (exactSeek) history = new List<Quaternion[]>();
            if(Slides>0)
            {
                neutralPos=new Vector3[Slides];
                lowerPos=new Vector3[Slides];
                upperPos=new Vector3[Slides];
                for(int j=0;j<Slides;++j)neutralPos[j]=nodes[solver.TranslationNodes[j]].localPosition;
                if(exactSeek)positionHistory=new List<Vector3[]>();
            }
            if (Environment.GetEnvironmentVariable("GENERIC_PROP_TRACE") == "1")
            {
                var folder = Environment.GetEnvironmentVariable("M9_OUT_DIR");
                if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("Prop trace requires an output directory");
                tracePath = Path.Combine(folder, "prop-world-" + Guid.NewGuid().ToString("N") + ".tsv");
                using var file = new StreamWriter(File.Open(tracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                file.WriteLine("phase\ttime\ttick\tmix\tsteps\tresets\thistory\tnode\tname\tx\ty\tz\tqx\tqy\tqz\tqw\tsx\tsy\tsz\tlx\tly\tlz\tlw");
            }
        }

        // Diagnostic only. Observe the unmodified skeleton before each solve
        // and the interpolated pose supplied to skinning, including end nodes.
        void TracePose(string phase, double time, int tick, float mix)
        {
            if (tracePath == null) return;
            using var file = new StreamWriter(tracePath, true);
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                var p = n.position;
                var q = n.rotation;
                var s = n.lossyScale;
                var l = n.localRotation;
                file.WriteLine(FormattableString.Invariant($"{phase}\t{time:R}\t{tick}\t{mix:R}\t{Steps}\t{Resets}\t{history?.Count ?? -1}\t{i}\t{n.name}\t{p.x:R}\t{p.y:R}\t{p.z:R}\t{q.x:R}\t{q.y:R}\t{q.z:R}\t{q.w:R}\t{s.x:R}\t{s.y:R}\t{s.z:R}\t{l.x:R}\t{l.y:R}\t{l.z:R}\t{l.w:R}"));
            }
        }

        public void Reset()
        {
            last = -1;
            solver.Reset();
            history?.Clear();
            positionHistory?.Clear();
            Restore();
            Resets++;
        }

        void Restore()
        {
            for (int j = 0; j < Rotations; ++j)
                nodes[solver.RotationNodes[j]].localRotation = neutral[j];
            for(int j=0;j<Slides;++j)
                nodes[solver.TranslationNodes[j]].localPosition=neutralPos[j];
        }

        static quaternion Q(Quaternion q) => new quaternion(q.x, q.y, q.z, q.w);

        void Step(int tick)
        {
            Restore();
            double seconds=clock.TimeAt(tick);
            sampleGrip(seconds);
            TracePose("input", seconds, tick, 0);
            for (int i = 0; i < nodes.Length; ++i)
            {
                var n = nodes[i];
                solver.Input[i] = new ActorSwingSolver.Pose {
                    position = n.position, rotation = Q(n.rotation), scale = n.lossyScale,
                    local = n.localPosition, localRotation = Q(n.localRotation)
                };
            }
            if(sampleHips!=null)
                solver.Input[nodes.Length]=new ActorSwingSolver.Pose{local=sampleHips(seconds),
                    rotation=quaternion.identity,localRotation=quaternion.identity,scale=new float3(1)};
            solver.Step();
            var reuse = lower;
            lower = upper;
            upper = history == null ? reuse : new Quaternion[Rotations];
            for (int j = 0; j < Rotations; ++j)
            {
                float4 q = solver.Rotation[solver.RotationNodes[j]].value;
                upper[j] = new Quaternion(q.x, q.y, q.z, q.w);
            }
            history?.Add(upper);
            if(Slides>0)
            {
                var reusable=lowerPos;
                lowerPos=upperPos;
                upperPos=positionHistory==null?reusable:new Vector3[Slides];
                for(int j=0;j<Slides;++j)
                {
                    float3 p=solver.Translation[solver.TranslationNodes[j]];
                    if(!math.all(math.isfinite(p)))throw new InvalidDataException("Nonfinite prop slide");
                    upperPos[j]=p;
                }
                positionHistory?.Add(upperPos);
            }
            last = tick;
            Steps++;
        }

        public void Evaluate(double t, bool enabled = true)
        {
            if (!enabled)
            {
                if (last >= 0) Reset();
                sampleGrip(t);
                TracePose("disabled", t, -1, 0);
                return;
            }
            double frame = clock.TickAt(Math.Max(0,t));
            int target = checked((int)Math.Ceiling(frame));
            if (history == null && (last < 0 || target < last || target - last > ActorSwingSolver.LeadFrames))
            {
                Reset();
                last = Math.Max(0, target - ActorSwingSolver.LeadFrames) - 1;
            }
            try
            {
                while (last < target) Step(last + 1);
                // Re-evaluate the exact constraint even for repeated/fractional frames.
                Restore();
                sampleGrip(t);
                var a = history == null ? lower : history[Math.Max(0, target - 1)];
                var b = history == null ? upper : history[target];
                float mix = (float)(frame - target + 1);
                for (int j = 0; j < Rotations; ++j)
                    nodes[solver.RotationNodes[j]].localRotation =
                        mix >= 1f ? b[j] : Quaternion.Slerp(a[j], b[j], mix);
                if(Slides>0)
                {
                    var x=positionHistory==null?lowerPos:positionHistory[Math.Max(0,target-1)];
                    var y=positionHistory==null?upperPos:positionHistory[target];
                    for(int j=0;j<Slides;++j)
                        nodes[solver.TranslationNodes[j]].localPosition=mix>=1f?y[j]:Vector3.LerpUnclamped(x[j],y[j],mix);
                }
                TracePose("output", t, target, mix);
            }
            catch
            {
                Reset();
                throw;
            }
        }
    }
}
#endif
