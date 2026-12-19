#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using Newtonsoft.Json.Linq;

namespace TrueLive.Replay
{
    // Reads prop-internal channels only. Field constraints remain serviced by the authored grip/field mixer.
    internal sealed class PropLocalTracks
    {
        struct Channel { public Transform node; public int index,attribute; }
        readonly Channel[] channels;
        readonly float[] values;
        readonly int stride,frames;
        readonly double rate;
        readonly int[] cuts;
        internal PropLocalTracks(string path,JObject asset,Transform[] bones,int actorSlot)
        {
            var manifest=JObject.Parse(File.ReadAllText(path));
            cuts=manifest["cuts"]?.ToObject<int[]>();
            var prop=manifest["prop"];
            if((string)manifest["timeline"]!=LiveSongConfig.Current.timeline ||
               (string)manifest["timeline"]!=(string)asset["timeline"] ||
               (int)manifest["slot"]!=actorSlot || actorSlot!=(int)asset["slot"] ||
               (string)prop["prefab"]!=(string)asset["prefab"] || (string)prop["bundle"]!=(string)asset["bundle"] ||
               (int)prop["ordinal"]!=(int)asset["ordinal"])
                throw new InvalidDataException("Prop transform asset mismatch");
            frames=(int)manifest["shape"][0];stride=(int)manifest["shape"][1];rate=(double)manifest["fps"];
            if(frames<1 || stride<1 || !(rate>0))throw new InvalidDataException("Prop transform clock");
            string file=(string)manifest["data"];
            if(Path.GetFileName(file)!=file)throw new InvalidDataException("Prop data filename");
            var raw=File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path),file));
            using(var sha=SHA256.Create())
                if(BitConverter.ToString(sha.ComputeHash(raw)).Replace("-","").ToLowerInvariant()!=(string)manifest["sampleSha256"])
                    throw new InvalidDataException("Prop transform samples SHA mismatch");
            if(raw.Length!=checked(frames*stride*4))throw new InvalidDataException("Prop transform count");
            values=new float[frames*stride];Buffer.BlockCopy(raw,0,values,0,raw.Length);
            if(values.Any(x=>float.IsInfinity(x)||float.IsNaN(x)))throw new InvalidDataException("Prop transform value");
            channels=manifest["local"].Select(v=>{
                int i=(int)v["node"],a=(int)v["attribute"],offset=(int)v["offset"],width=(int)v["width"];
                if((string)v["kind"]!="prop-local" || a<1 || a>4 || width!=(a==2?4:3) || offset<0 || offset>stride-width ||
                    i<0 || i>=bones.Length || (string)asset["nodes"][i]["transformKey"]!=(string)v["transform"] ||
                    (string)asset["nodes"][i]["name"]!=bones[i].name)
                    throw new InvalidDataException("Prop Transform identity");
                return new Channel{node=bones[i],index=offset,attribute=a};
            }).ToArray();
            if(channels.GroupBy(v=>(v.node,v.attribute==4?2:v.attribute)).Any(g=>g.Count()!=1))
                throw new InvalidDataException("Conflicting prop transform properties");
        }
        Vector3 Vec(int index)=>new Vector3(values[index],values[index+1],values[index+2]);
        Quaternion Rot(int i)=>new Quaternion(values[i],values[i+1],values[i+2],values[i+3]).normalized;
        internal void Sample(double actorSeconds)
        {
            double frame=Math.Min(frames-1,Math.Max(0,actorSeconds*rate));
            int lo=(int)frame*stride,hi=Math.Min((int)frame+1,frames-1)*stride;
            if(cuts!=null && Array.BinarySearch(cuts,hi/stride)>=0)hi=lo;
            float u=(float)(frame-(int)frame);
            foreach(var c in channels)
            {
                int a=lo+c.index,b=hi+c.index;
                if(c.attribute==2)c.node.localRotation=Quaternion.SlerpUnclamped(Rot(a),Rot(b),u);
                else
                {
                    var v=Vector3.LerpUnclamped(Vec(a),Vec(b),u);
                    if(c.attribute==1)c.node.localPosition=v;
                    else if(c.attribute==3)c.node.localScale=v;
                    else c.node.localRotation=Quaternion.Euler(v);
                }
            }
        }
    }
}
#endif
