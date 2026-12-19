#if !UNITY_EDITOR
using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TrueLive.All001
{
    // The camera publishes the evaluated volume. Animation jobs only read a
    // completed render, including when more than one solve precedes a render.
    internal sealed class ActorWindPass : IDisposable
    {
        internal static ActorWindPass Current { get; private set; }
        // The virtual actor's Hips-PosXZ marker follows the world Y Euler angle
        // of the humanoid hips. Bind once to a unique bone of the authored slot.
        [Serializable] sealed class Marker
        {
            public string volume,asset,anchor,mode,constraint,source,controller,track;
            public int slot;
            public float[] basis;
            [NonSerialized] public Transform hips;
        }
        [Serializable] sealed class Metadata
        {
            public int version;
            public Marker[] directionBindings;
        }
        readonly Dictionary<string,Marker> byAsset=new Dictionary<string,Marker>();
        void Resolve(string payload,Func<int,Transform> getHips)
        {
            var doc=JsonUtility.FromJson<Metadata>(payload);
            int count=doc.directionBindings?.Length ?? 0;
            if(doc.version!=4)
            {
                if(count!=0)throw new InvalidDataException("Unexpected direction bindings");
                return;
            }
            if(count==0 || getHips==null)throw new InvalidDataException("Missing wind direction binding");
            foreach(var b in doc.directionBindings)
            {
                if(b==null || b.slot<0 || b.anchor!="Hips-PosXZ" || b.mode!="hips-yaw" ||
                   string.IsNullOrEmpty(b.volume) || string.IsNullOrEmpty(b.asset) ||
                   string.IsNullOrEmpty(b.source) || string.IsNullOrEmpty(b.constraint) ||
                   string.IsNullOrEmpty(b.controller) || string.IsNullOrEmpty(b.track) || b.basis?.Length!=4)
                    throw new InvalidDataException("Invalid wind marker");
                b.hips=getHips(b.slot);
                if(!b.hips || b.hips.name!="Hips")throw new InvalidDataException("Unresolved hips marker");
                byAsset.Add(b.asset,b);
            }
            var mapped=new HashSet<string>();
            foreach(var c in recipe.clips)
            {
                if(c.mixed)throw new InvalidDataException("Mixing wind markers is unsupported");
                if(!c.animated)continue;
                if(!byAsset.TryGetValue(c.asset,out var b) || b.volume!=c.id || c.rotation==null ||
                   (c.rotation.parent!=null && c.rotation.parent.Length!=0) || !mapped.Add(c.asset))
                    throw new InvalidDataException("Ambiguous wind marker "+c.asset);
                c.rotation.parent=b.basis;
            }
            if(mapped.Count!=count)throw new InvalidDataException("Unconsumed wind marker");
        }
        void ResolvePose()
        {
            // Prepare ran before the cast evaluation. Its animated Snapshot owns
            // a fresh direction vector. Publish it exactly once for the next solve.
            if(pending==null || byAsset.Count==0 || !byAsset.TryGetValue(pending.asset,out var b))return;
            if(!b.hips || !pending.animated || pending.id!=b.volume)
                throw new InvalidDataException("Wind marker disconnected");
            float yaw=b.hips.eulerAngles.y;
            var v=pending.direction;
            var d=Quaternion.AngleAxis(yaw,Vector3.up)*new Vector3(v[0],v[1],v[2]);
            if(!(Mathf.Abs(d.sqrMagnitude-1f)<1e-4f))
                throw new InvalidDataException("Non-unit wind marker direction");
            pending.direction=new[]{d.x,d.y,d.z};
            if(Trace)Debug.Log(FormattableString.Invariant($"[WindMarker] asset={b.asset} slot={b.slot} time={pendingTime:R} yaw={yaw:R} local={v[0]:R},{v[1]:R},{v[2]:R}"));
        }
        readonly Camera owner;
        readonly WindRecipe recipe;
        WindRecipe.Clip pending;
        bool armed;
        double pendingTime;
        readonly List<(string actor,SwingWindJob job)> jobs=new List<(string,SwingWindJob)>();
        internal static bool Trace => Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_WIND_QA")=="1";
        internal void Register(string actor,SwingWindJob job) => jobs.Add((actor,job));
        internal WindRecipe.Clip Published { get; private set; }
        internal int Serial { get; private set; }
        internal ActorWindPass(Camera camera,string file,Func<int,Transform> getHips=null)
        {
            if(Current!=null) throw new InvalidOperationException("A wind director is already registered");
            var payload=File.ReadAllText(file);
            recipe=JsonUtility.FromJson<WindRecipe>(payload);
            if(recipe?.clips==null || recipe.clips.Length==0) throw new InvalidDataException("Empty wind source");
            Resolve(payload,getHips);
            foreach(var c in recipe.clips)
            {
                if(!c.ValidDirection() || !(c.start<c.end) || c.weight!=1 ||
                   c.windRangeMin>c.windRangeMax || recipe.Sample(c.start)!=c)
                    throw new InvalidDataException("Invalid or overlapping wind clip "+c.asset);
            }
            owner=camera;
            Current=this;
            RenderPipelineManager.endCameraRendering+=Publish;
        }
        internal void Prepare(double directorSeconds)
        {
            pending=recipe.Sample(directorSeconds)?.Snapshot(directorSeconds);
            pendingTime=directorSeconds;
            armed=true;
        }
        void Publish(ScriptableRenderContext context,Camera camera)
        {
            if(camera!=owner || !armed) return;
            armed=false;
            ResolvePose();
            Published=pending;
            Serial++;
            if(Serial==1 || Trace)
            {
                string direction=Published==null ? "none" :
                    FormattableString.Invariant($"{Published.direction[0]:R},{Published.direction[1]:R},{Published.direction[2]:R}");
                Debug.Log(FormattableString.Invariant($"[WindPublish] camera={owner.name} serial={Serial} time={pendingTime:R} asset={Published?.asset ?? "none"} direction={direction}"));
            }
        }
        public void Dispose()
        {
            RenderPipelineManager.endCameraRendering-=Publish;
            if(Current==this) Current=null;
            foreach(var pair in jobs)
            {
                var w=pair.job;
                Debug.Log(FormattableString.Invariant($"[WindTotals] actor={pair.actor} solves={w.Steps} windSolves={w.WindSteps} forces={w.Forces} jobTime={w.JobTime:R} restarts={w.Discontinuities}"));
            }
            jobs.Clear();
            Debug.Log($"[ActorWindPass] published={Serial}");
        }
    }
}
#endif
