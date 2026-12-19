using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using Newtonsoft.Json.Linq;
using TrueLive.All001;

namespace TrueLive.Replay
{
    // Geometry inspection only. The rasterizer consumes actual BakeMesh output.
    // Two orthographic views follow the actor, and an extra overview preserves offstage geometry.
    public sealed partial class GenericLiveCast
    {
        private sealed class InspectionMesh
        {
            internal Vector3[] world;
            internal int[] triangles;
            internal int prop;
            internal string name;
        }
        static string ProofHash(string path)
        {
            using var sha=SHA256.Create();
            using var file=File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant();
        }
        List<InspectionMesh> Baked()
        {
            var all=new List<InspectionMesh>();
            var mesh=new Mesh();
            void Bind(Transform root,int prop)
            {
                foreach(var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    if(!skin.enabled)continue;
                    mesh.Clear();
                    skin.BakeMesh(mesh);
                    var vs=mesh.vertices;
                    int[] tris=mesh.triangles;
                    if(vs.Length!=skin.sharedMesh.vertexCount || tris.Length==0)throw new InvalidDataException("Incomplete baked mesh");
                    for(int i=0;i<vs.Length;i++)
                    {
                        vs[i]=skin.transform.TransformPoint(vs[i]);
                        if(float.IsNaN(vs[i].sqrMagnitude)||float.IsInfinity(vs[i].sqrMagnitude))
                            throw new InvalidDataException("Non-finite prop vertex");
                    }
                    all.Add(new InspectionMesh{world=vs,triangles=tris,prop=prop,name=skin.name});
                }
            }
            try
            {
                foreach(var actor in actors)Bind(actor.Root,-1);
                for(int p=0;p<props.Count;p++)Bind(props[p].Root,p);
                if(!all.Any(x=>x.prop<0) || Enumerable.Range(0,props.Count).Any(p=>!all.Any(x=>x.prop==p)))
                    throw new InvalidDataException("Missing actor or prop renderer");
            }
            finally{UnityEngine.Object.DestroyImmediate(mesh);}
            return all;
        }
        static JObject Snapshot(string file,List<InspectionMesh> mesh,Vector3 center,float extent)
        {
            const int size=960,height=816;
            var colors=new[]{new Color32(153,175,201,255),new Color32(255,167,52,255),
                new Color32(48,210,194,255),new Color32(244,89,121,255),new Color32(153,117,251,255)};
            var dst=Enumerable.Repeat(new Color32(22,28,40,255),size*height*2).ToArray();
            var depth=Enumerable.Repeat(float.NegativeInfinity,dst.Length).ToArray();
            var owner=Enumerable.Repeat(-2,dst.Length).ToArray();
            for(int view=0;view<2;view++)
            {
                var turn=Quaternion.Euler(0,view==0?0:70,0);
                var offset=new Vector3(size*(view+0.5f),height*0.5f,0);
                foreach(var obj in mesh)
                {
                    Color tint=colors[(obj.prop+1)%colors.Length];
                    var vs=obj.world.Select(v=>turn*(v-center)*(height/extent)+offset).ToArray();
                    var tri=obj.triangles;
                    for(int i=0;i<tri.Length;i+=3)
                    {
                        Vector3 a=vs[tri[i]],b=vs[tri[i+1]],c=vs[tri[i+2]];
                        Vector3 e=b-a,g=c-a,n=Vector3.Cross(e,g);
                        if(Mathf.Abs(n.z)<1e-6f)continue;
                        Color32 fill=tint*(.5f+.5f*Mathf.Abs(Vector3.Dot(n.normalized,new Vector3(-.35f,.55f,.76f))));
                        fill.a=255;
                        int x0=Math.Max(size*view,Mathf.FloorToInt(Math.Min(a.x,Math.Min(b.x,c.x))));
                        int x1=Math.Min(size*(view+1)-1,Mathf.CeilToInt(Math.Max(a.x,Math.Max(b.x,c.x))));
                        int y0=Math.Max(0,Mathf.FloorToInt(Math.Min(a.y,Math.Min(b.y,c.y))));
                        int y1=Math.Min(height-1,Mathf.CeilToInt(Math.Max(a.y,Math.Max(b.y,c.y))));
                        for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++)
                        {
                            float dx=x+.5f-a.x,dy=y+.5f-a.y;
                            float u=(dx*g.y-dy*g.x)/n.z,v=(dy*e.x-dx*e.y)/n.z;
                            if(u<0 || v<0 || u+v>1)continue;
                            int k=y*size*2+x;float z=a.z+u*e.z+v*g.z;
                            if(depth[k]>=z)continue;
                            depth[k]=z;dst[k]=fill;owner[k]=obj.prop;
                        }
                    }
                }
            }
            var image=new Texture2D(size*2,height,TextureFormat.RGB24,false);
            try
            {
                image.SetPixels32(dst);image.Apply();
                using var write=File.Open(file,FileMode.CreateNew,FileAccess.Write);
                var png=image.EncodeToPNG();write.Write(png,0,png.Length);
            }
            finally{UnityEngine.Object.DestroyImmediate(image);}
            var info=new JArray();
            foreach(var obj in mesh)
            {
                var bounds=new Bounds(obj.world[0],Vector3.zero);
                foreach(var v in obj.world)bounds.Encapsulate(v);
                var a=bounds.min;var b=bounds.max;
                info.Add(new JObject{["name"]=obj.name,["rig"]=obj.prop,["vertices"]=obj.world.Length,
                    ["triangles"]=obj.triangles.Length/3,["bounds"]=new JArray(a.x,a.y,a.z,b.x,b.y,b.z)});
            }
            return new JObject{["sha256"]=ProofHash(file),["mesh"]=info,
                ["pixels"]=JObject.FromObject(owner.GroupBy(x=>x).ToDictionary(g=>g.Key.ToString(),g=>g.Count()))};
        }
        static JArray InspectWind(string file,Camera camera,int frames,double fps)
        {
            // Exercise the actual director loader and JsonUtility without faking a publication.
            using var pass=new ActorWindPass(camera,file);
            var recipe=JsonUtility.FromJson<WindRecipe>(File.ReadAllText(file));
            var samples=new JArray();
            for(int i=0;i<frames;i++)
            {
                double t=i/fps;
                var c=recipe.Sample(t);
                if(c==null || !c.mixed)continue;
                pass.Prepare(t);
                var v=c.Snapshot(t);
                samples.Add(new JObject{["frame"]=i,["asset"]=c.asset,["dir"]=new JArray(v.direction),
                    ["constantPower"]=v.constantPower,["wavePower"]=v.wavePower,["randomPower"]=v.randomPower});
            }
            if(samples.Count==0)throw new InvalidDataException("Missing mixed wind samples");
            Debug.Log($"[InspectWind] mixed={samples.Count} clips={recipe.clips.Length}");
            return samples;
        }
        public static void ProveProps()
        {
            LiveSongConfig.Reset();
            var cfg=LiveSongConfig.Current;
            var source=JObject.Parse(File.ReadAllText(LiveSongConfig.FileName));
            var checks=JObject.Parse(File.ReadAllText((string)source["inspectionManifest"]));
            foreach(var pair in ((JObject)checks["files"]).Properties())
                if(ProofHash(pair.Name)!=(string)pair.Value)throw new InvalidDataException("Inspection source digest "+pair.Name);
            var plan=JObject.Parse(File.ReadAllText(cfg.castProgram))["programs"].Single(x=>(string)x["id"]==cfg.programId);
            string path=cfg.outputPath;
            var result=new JObject{["timeline"]=cfg.timeline,["configSha256"]=ProofHash(LiveSongConfig.FileName),
                ["sourceSha256"]=ProofHash((string)source["inspectionManifest"]),["propsSha256"]=ProofHash(cfg.propsPath)};
            var root=new GameObject("Prop inspection");
            var camera=new GameObject("Inspection camera").AddComponent<Camera>();
            camera.enabled=false;
            try
            {
                if((string)source["inspectWind"]!=null)result["mixed"]=InspectWind((string)source["inspectWind"],camera,cfg.totalFrames,cfg.fps);
                using var cast=Open(cfg.programDir,(string)plan["stage"],root.transform);
                cast.Camera=camera;
                var rows=new JArray();
                var window=new List<(int,List<InspectionMesh>)>();
                var extent=new Bounds();
                bool init=false;
                foreach(int frame in source["inspectionFrames"].ToObject<int[]>())
                {
                    if(frame<0 || frame>=cfg.totalFrames)throw new InvalidDataException("Inspection frame");
                    double t=frame/cfg.fps;
                    LiveSongConfig.SetSample(frame,t);
                    cast.Evaluate(t,true);
                    foreach(var prop in cast.props)prop.Trace(t);
                    var surfaces=cast.Baked();
                    window.Add((frame,surfaces));
                    foreach(var mesh in surfaces)foreach(var v in mesh.world)
                    {
                        if(!init){extent=new Bounds(v,Vector3.zero);init=true;}
                        else extent.Encapsulate(v);
                    }
                }
                float scale=1.08f*Math.Max(extent.size.y,Mathf.Sqrt(extent.size.x*extent.size.x+extent.size.z*extent.size.z));
                if(!(scale>0))throw new InvalidDataException("Empty geometry");
                foreach(var item in window)
                {
                    var frame=item.Item1;
                    string file="f"+frame+".png";
                    var actorVertices=item.Item2.Where(x=>x.prop<0).SelectMany(x=>x.world).ToArray();
                    var actorBounds=new Bounds(actorVertices[0],Vector3.zero);
                    foreach(var v in actorVertices)actorBounds.Encapsulate(v);
                    var center=actorBounds.center;
                    float follow=Math.Max(2.5f,actorBounds.size.magnitude*1.32f);
                    var row=Snapshot(Path.Combine(path,file),item.Item2,center,follow);
                    row["center"]=new JArray(center.x,center.y,center.z);row["extent"]=follow;
                    if(scale>follow)
                    {
                        string wide="wide-"+file;
                        var overview=Snapshot(Path.Combine(path,wide),item.Item2,extent.center,scale);
                        row["wide"]=wide;row["wideSha256"]=overview["sha256"];
                    }
                    row["file"]=file;row["frame"]=frame;rows.Add(row);
                }
                result["frames"]=rows;
                result["extent"]=scale;
                using(var writer=new StreamWriter(File.Open(Path.Combine(path,"proof.json"),FileMode.CreateNew,FileAccess.Write)))
                    writer.Write(result.ToString());
                Debug.Log($"[PropsComplete] timeline={cfg.timeline} actors={cast.Count} rigs={cast.props.Count} frames={rows.Count}");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camera.gameObject);
            }
        }
    }
}
