#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using Unity.Mathematics;
using Newtonsoft.Json.Linq;

namespace TrueLive.Replay
{
    public sealed partial class GenericLiveCast
    {
        // ActorAnimationConstraintTransformBone.Calc at 0x998340.
        // The three weight components have independent sums. Its rotation path
        // composes weighted rotations in source order, with identity as each start.
        sealed class AnimatedSocket
        {
            readonly Transform socket;
            readonly Pose? fieldPose;
            readonly Vector3 fieldScale;
            readonly Transform[] sources;
            readonly Func<double,Pose>[] grips;
            readonly Func<double,Vector3>[] scales;
            readonly PropLocalTracks local;
            readonly float[] weights;
            readonly int frames, stride;
            readonly double fps;
            readonly float factor,fieldFactor;
            readonly int[] cuts;
            readonly float[] fieldSamples;
            readonly int fieldStride;
            public Transform Node => socket;
            public string LastWeights {get;private set;}
            readonly bool trace=Environment.GetEnvironmentVariable("GENERIC_SOCKET_TRACE")=="1";
            Pose SampleField(int frame,out Vector3 scale)
            {
                if(fieldSamples==null){scale=fieldScale;return fieldPose.Value;}
                int off=frame*fieldStride;
                Vector3 Vec(int i)=>new Vector3(fieldSamples[i],fieldSamples[i+1],fieldSamples[i+2]);
                var position=Vec(off);
                if(fieldStride==13)position+=Vec(off+3)*fieldFactor;
                int k=off+fieldStride-7;
                var q=new Quaternion(fieldSamples[k],fieldSamples[k+1],fieldSamples[k+2],fieldSamples[k+3]);
                scale=Vec(k+4)*(fieldStride==13?fieldFactor:1f);
                return new Pose(position,q.normalized);
            }
            // Absent scene handles leave the corresponding ActorAnimationJob
            // weight at zero. Evaluate the remaining source at its authored
            // float knots, since a tiny nonzero sum still normalizes to one.
            sealed class AxisCurve
            {
                readonly float[] times,coefficients;
                public AxisCurve(JToken axis)
                {
                    times=axis["times"].ToObject<float[]>();
                    coefficients=axis["coefficients"].ToObject<float[]>();
                    if(times.Length<1 || times[0]!=0 || coefficients.Length!=4*times.Length
                       || times.Concat(coefficients).Any(v=>float.IsNaN(v)||float.IsInfinity(v))
                       || Enumerable.Range(1,times.Length-1).Any(i=>times[i]<=times[i-1]))
                        throw new InvalidDataException("Invalid prop weight knots");
                }
                public float Evaluate(float t)
                {
                    int i=Array.BinarySearch(times,t);
                    if(i<0)i=Math.Max(0,~i-1);
                    float d=t-times[i];
                    int k=4*i;
                    return ((coefficients[k]*d+coefficients[k+1])*d+coefficients[k+2])*d+coefficients[k+3];
                }
            }
            readonly AxisCurve[] singleActorAxes;
            readonly float clipStop;
            static string Hash(byte[] bytes)
            {
                using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
            }
            internal AnimatedSocket(string folder,JObject b,JObject asset,Transform[] nodes,Actor actor,float factor,float fieldFactor=1f)
            {
                this.factor=factor;this.fieldFactor=fieldFactor;
                cuts=b["cuts"]?.ToObject<int[]>();
                if(cuts!=null && (cuts.Length<1 || cuts[0]!=0 || !cuts.SequenceEqual(cuts.Distinct().OrderBy(x=>x)) ||
                    cuts.Last()>=(int)b["frames"]))throw new InvalidDataException("Invalid prop cut clock");
                socket=nodes[(int)b["constraintNode"]];
                var ids=b["targetIndices"].ToObject<int[]>();
                var names=b["targets"].ToObject<string[]>();
                if(ids.Length<1 || ids.Length>2 || ids.Length!=names.Length || ids.Distinct().Count()!=ids.Length ||
                    names[0]!=(string)b["hand"] || (float)b["nativeError"]>=1e-5f)
                    throw new InvalidDataException("Animated socket source count or weight verification");
                sources=ids.Select(i=>actor.Bones[i]).ToArray();
                if(!sources.Select(n=>n.name).SequenceEqual(names))throw new InvalidDataException("Animated prop target name");
                grips=names.Select(actor.Grip).ToArray();
                scales=sources.Select(actor.GripScale).ToArray();
                if(b["fieldSamples"]!=null)
                {
                    var key=(string)b["fieldSamples"];
                    fieldStride=(int)b["fieldStride"];
                    if(string.IsNullOrEmpty((string)b["fieldGo"]) || (string)b["fieldGo"]!=(string)asset["fieldConstraintTarget"] ||
                        !(fieldStride==10 && (string)b["fieldKind"]=="world-TRS" ||
                          fieldStride==13 && (string)b["fieldKind"]=="affine-in-actor-scale" &&
                          (int)b["scaleDriver"]["actor"]==(int)b["slot"] && (string)b["scaleDriver"]["binding"]["name"]=="Scale") ||
                        Path.GetFileName(key)!=key || b["nullField"]!=null || b["fieldRoute"]!=null)
                        throw new InvalidDataException("Invalid animated field route");
                    var raw=File.ReadAllBytes(Path.Combine(folder,key));
                    if(raw.Length!=checked((int)b["frames"]*fieldStride*4) || Hash(raw)+".f32"!=key)
                        throw new InvalidDataException("Prop field sample count or digest");
                    fieldSamples=new float[raw.Length/4];
                    Buffer.BlockCopy(raw,0,fieldSamples,0,raw.Length);
                    if(fieldSamples.Any(x=>float.IsNaN(x)||float.IsInfinity(x)))throw new InvalidDataException("Nonfinite field");
                }
                else if(!string.IsNullOrEmpty((string)b["fieldGo"]))
                {
                    var route=b["fieldRoute"];
                    if(b["nullField"]!=null || route==null ||
                       (string)route["go"]!=(string)b["fieldGo"] ||
                       (string)route["go"]!=(string)asset["fieldConstraintTarget"] ||
                       ((string)route["mode"]=="static-root"
                           ? (string)route["go"]!=(string)route["anchor"] || route["links"].Any() || string.IsNullOrEmpty((string)route["transform"])
                           : (string)route["go"]==(string)route["anchor"] || !route["links"].Where(x=>(string)x["owner"]==(string)route["go"] && (string)x["target"]==(string)route["anchor"])
                               .Select(x=>(string)x["type"]).OrderBy(x=>x).SequenceEqual(new[]{"Rotation","Translation"})))
                        throw new InvalidDataException("Invalid prop field source");
                    var p=V4(route["position"]);var q=V4(route["rotation"]);
                    fieldPose=new Pose(new Vector3(p.x,p.y,p.z),new Quaternion(q.x,q.y,q.z,q.w));
                    fieldScale=V4(route["scale"]);
                    Debug.Log($"[PropField] go={route["go"]} source={route["anchor"]} world={p}");
                }
                frames=(int)b["frames"];stride=3*(ids.Length+(fieldPose.HasValue || fieldSamples!=null?1:0));fps=(double)b["fps"];
                var file=(string)b["weights"];
                if(Path.GetFileName(file)!=file || !(fps>0) || double.IsInfinity(fps) || frames<1)
                    throw new InvalidDataException("Animated prop clock or path");
                var bytes=File.ReadAllBytes(Path.Combine(folder,file));
                if(bytes.Length!=checked(frames*stride*4) || Hash(bytes)+".f32"!=file)
                    throw new InvalidDataException("Animated prop samples");
                weights=new float[frames*stride];
                Buffer.BlockCopy(bytes,0,weights,0,bytes.Length);
                if(weights.Any(x=>float.IsNaN(x)||float.IsInfinity(x)))throw new InvalidDataException("Animated prop weight not finite");
                if(b["nullField"] is JObject absent)
                {
                    var bone=asset["components"].Single(x=>(bool)x["enabled"] && (int)x["node"]==(int)b["constraintNode"]
                        && (string)x["script"]=="ActorAnimation.ActorAnimationConstraintTransformBone");
                    if(sources.Length!=1 || (int)bone["executeType"]!=0 ||
                       absent["fieldTarget"]?.Type!=JTokenType.Null || absent["fieldHandle"]?.Type!=JTokenType.Null ||
                       float.IsNaN((float)absent["fieldError"]) || float.IsInfinity((float)absent["fieldError"]) ||
                       bone["fieldHandle"]?.Type!=JTokenType.Null || bone["sourceHandles"].Any(x=>x.Type!=JTokenType.Null)
                       || asset["fieldConstraintTarget"]?.Type!=JTokenType.Null || (float)absent["fieldError"]>=1e-5f)
                        throw new InvalidDataException("Expected one valid source and no field handle");
                    singleActorAxes=absent["actorCurves"].Select(x=>new AxisCurve(x)).ToArray();
                    clipStop=(float)b["clipStop"];
                    if(singleActorAxes.Length!=3 || !(clipStop>0) || float.IsInfinity(clipStop))throw new InvalidDataException("Missing prop weight axis");
                }
                var localFile=(string)b["localManifest"];
                if(!string.IsNullOrEmpty(localFile))
                {
                    if(localFile!="local.json")throw new InvalidDataException("Unexpected prop path");
                    var path=Path.Combine(folder,localFile);
                    if(Hash(File.ReadAllBytes(path))!=(string)b["localSHA256"])throw new InvalidDataException("Animated prop channel map");
                    local=new PropLocalTracks(path,asset,nodes,(int)b["slot"]);
                }
                Debug.Log($"[AnimatedSocket] prop={socket.name} targets={string.Join(",",names)} frames={frames} fps={fps:R} factor={factor:R} local={local!=null}");
            }
            internal void SampleHistorical(double time)=>Sample(time,true);
            internal void SampleCurrent(double time)=>Sample(time,false);
            void Sample(double time,bool historical)
            {
                if(singleActorAxes!=null)
                {
                    // ActorAnimationConstraintTransformBone.Calc copies offsets
                    // for zero totals (0x99841B, 0x998684, 0x998F67).
                    float t=Mathf.Clamp((float)time,0,clipStop);
                    var source=sources[0];
                    var pose=historical?grips[0](time):new Pose(source.position,source.rotation);
                    var scale=historical?scales[0](time):source.localScale;
                    socket.SetPositionAndRotation(singleActorAxes[0].Evaluate(t)==0?Vector3.zero:pose.position,
                        singleActorAxes[1].Evaluate(t)==0?Quaternion.identity:pose.rotation);
                    socket.localScale=(singleActorAxes[2].Evaluate(t)==0?Vector3.one:scale)*factor;
                    local?.Sample(time);
                    return;
                }
                var f=Math.Max(0,Math.Min(frames-1,time*fps));
                int lo=(int)f,hi=Math.Min(frames-1,lo+1);
                if(cuts!=null && Array.BinarySearch(cuts,hi)>=0)hi=lo;
                float W(int offset)=>Mathf.LerpUnclamped(weights[lo*stride+offset],weights[hi*stride+offset],(float)(f-lo));
                if(trace) LastWeights=string.Join(",",Enumerable.Range(0,stride).Select(i=>W(i).ToString("R",System.Globalization.CultureInfo.InvariantCulture)));
                var totals=new Vector3(W(0),W(1),W(2));
                for(int i=3;i<stride;i+=3)totals+=new Vector3(W(i),W(i+1),W(i+2));
                if(!(totals.x>0 && totals.y>0 && totals.z>0))throw new InvalidDataException("Zero prop weight sum");
                var p=Vector3.zero;var s=Vector3.zero;var q=quaternion.identity;
                for(int i=0;i<sources.Length;++i)
                {
                    var a=sources[i];
                    var pose=historical?grips[i](time):new Pose(a.position,a.rotation);
                    var scale=historical?scales[i](time):a.localScale;
                    p+=pose.position*(W(3*i)/totals.x);
                    q=math.mul(q,math.slerp(quaternion.identity,(quaternion)pose.rotation,W(3*i+1)/totals.y));
                    s+=scale*(W(3*i+2)/totals.z);
                }
                if(fieldPose.HasValue || fieldSamples!=null)
                {
                    var a=SampleField(lo,out var sa);
                    var b=SampleField(hi,out var sb);
                    var u=(float)(f-lo);
                    var anchor=new Pose(Vector3.LerpUnclamped(a.position,b.position,u),Quaternion.SlerpUnclamped(a.rotation,b.rotation,u));
                    int offset=3*sources.Length;
                    p+=anchor.position*(W(offset)/totals.x);
                    q=math.mul(q,math.slerp(quaternion.identity,(quaternion)anchor.rotation,W(offset+1)/totals.y));
                    s+=Vector3.LerpUnclamped(sa,sb,u)*(W(offset+2)/totals.z);
                }
                socket.SetPositionAndRotation(p,(Quaternion)q);
                socket.localScale=s*factor;
                local?.Sample(time);
            }
        }
    }
}
#endif
