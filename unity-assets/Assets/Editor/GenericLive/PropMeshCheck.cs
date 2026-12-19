using System;
using System.IO;
using System.Linq;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace TrueLive.Replay
{
    public sealed partial class GenericLiveCast
    {
        // Editor diagnostic only. Two synthetic controller positions, no performer bake.
        sealed partial class Actor
        {
            internal Actor(Transform parent,JObject binding)
            {
                Root=new GameObject("Controller proxy").transform;
                Root.SetParent(parent,false);
                var indices=binding["targetIndices"].ToObject<int[]>();
                var names=binding["targets"].ToObject<string[]>();
                nodes=new Transform[indices.Max()+1];
                for(int i=0;i<nodes.Length;i++)
                {
                    int target=Array.IndexOf(indices,i);
                    nodes[i]=new GameObject(target<0?"Unused "+i:names[target]).transform;
                    nodes[i].SetParent(Root,false);
                    if(target>=0)nodes[i].localPosition=new Vector3(.18f+.18f*target,.12f,.06f);
                }
                frames=2; fps=1; stride=3; channels=Array.Empty<Channel>();
                motion=new float[]{0,0,0, .16f,.04f,0};
            }
        }
        public static void CheckPropMeshes()
        {
            CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
            var file=Environment.GetEnvironmentVariable("GENERIC_PROP_CHECK_FILE");
            var settings=JObject.Parse(File.ReadAllText(file));
            var output=(string)settings["output"];
            if((int)settings["width"]!=1920 || (int)settings["height"]!=816 || (int)settings["scale"]!=1)
                throw new InvalidDataException("Diagnostic raster");
            Debug.Log($"[CheckPropMeshes] gpu={SystemInfo.graphicsDeviceName} api={SystemInfo.graphicsDeviceType} source={file}");
            int failures=0;
            foreach(JObject item in settings["items"])
            {
                try{
                    Environment.SetEnvironmentVariable("GAKUMAS_LIVE_CONFIG",(string)item["config"]);
                    LiveSongConfig.Reset();
                    if(LiveSongConfig.Current.timeline!=(string)item["id"])throw new InvalidDataException("Source timeline");
                    CheckOnePropMesh(output,item);
                }
                catch(Exception ex){failures++;Debug.LogError("[CheckPropMeshes] "+(string)item["id"]+" "+ex);}
            }
            if(failures>0)throw new InvalidDataException($"Failed {failures} prop checks");
            File.WriteAllText(Path.Combine(output,"complete.txt"),"checked");
        }

        static void CheckOnePropMesh(string output,JObject item)
        {
            var sub=Path.Combine(output,(string)item["id"]);
            Directory.CreateDirectory(sub);
            var entry=JObject.Parse(File.ReadAllText((string)item["manifest"]))["props"].Single();
            var file=(string)entry["asset"];
            var dir=Path.GetDirectoryName(file);
            var doc=JObject.Parse(File.ReadAllText(file));
            var b=JObject.Parse(File.ReadAllText((string)entry["binding"]));
            var holder=new GameObject("Prop check");
            try
            {
                using var store=new GenericLiveCast(dir){library=doc,textureRoot=dir};
                var controller=new Actor(holder.transform,b);
                var prop=new Actor(store,doc,holder.transform);
                var attachment=new AnimatedSocket(Path.GetDirectoryName((string)entry["binding"]),b,doc,prop.Bones,controller,1f);
                PropDynamics swing=null;
                int[] dynamicNodes=Array.Empty<int>();
                if(entry["physics"]!=null)
                {
                    var pack=JObject.Parse(File.ReadAllText((string)entry["physics"]));
                    swing=new PropDynamics(pack,prop.Bones,attachment.SampleHistorical,true);
                    dynamicNodes=pack["rig"]["bones"].Select(v=>(int)v["node"]).ToArray();
                }
                var rt=store.Own(new RenderTexture(1920,816,24,RenderTextureFormat.ARGB32){antiAliasing=1,useDynamicScale=false});
                if(!rt.Create() || rt.antiAliasing!=1)throw new InvalidDataException("Invalid prop target");
                var tex=store.Own(new Texture2D(rt.width,rt.height,TextureFormat.RGB24,false));
                var material=store.Own(new Material(Shader.Find("Hidden/Internal-Colored")));
                material.SetColor("_Color",Color.white);
                material.SetInt("_Cull",(int)CullMode.Off);
                material.SetInt("_ZWrite",1);
                var renderers=prop.Root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                var meshes=renderers.Select(r=>store.Own(new Mesh())).ToArray();
                var socket=prop.Bones[(int)b["constraintNode"]];
                var baseline=prop.Bones.Select(t=>t.localRotation).ToArray();
                using var log=new StreamWriter(File.Open(Path.Combine(sub,"measurements.csv"),FileMode.CreateNew,FileAccess.Write));
                log.WriteLine("id,t,socketX,socketY,socketZ,scaleX,scaleY,scaleZ,vertices,steps,swingSegments,localMaxAngle,boundsX,boundsY,boundsZ,extentX,extentY,extentZ,swingMaxAngle");
                int i=0;
                foreach(double time in item["times"].Values<double>())
                {
                    if(swing!=null)swing.Evaluate(time);
                    else attachment.SampleHistorical(time);
                    var at=socket.position;var scale=socket.localScale;
                    Bounds bounds=default;
                    int count=0;
                    for(int j=0;j<renderers.Length;j++)
                    {
                        var r=renderers[j];
                        var mesh=meshes[j];
                        r.BakeMesh(mesh);
                        mesh.colors=Enumerable.Repeat(Color.white,mesh.vertexCount).ToArray();
                        foreach(var vertex in mesh.vertices)
                        {
                            var world=r.transform.TransformPoint(vertex);
                            if(float.IsNaN(world.sqrMagnitude)||float.IsInfinity(world.sqrMagnitude))throw new InvalidDataException("Nonfinite vertex");
                            if(count++==0)bounds=new Bounds(world,Vector3.zero);else bounds.Encapsulate(world);
                        }
                    }
                    var center=bounds.center;var extent=bounds.extents;
                    var maxAngle=prop.Bones.Select((x,j)=>Quaternion.Angle(baseline[j],x.localRotation)).Max();
                    var swingAngle=dynamicNodes.Select(j=>Quaternion.Angle(baseline[j],prop.Bones[j].localRotation)).DefaultIfEmpty(0f).Max();
                    log.WriteLine(FormattableString.Invariant($"{i},{time:R},{at.x:R},{at.y:R},{at.z:R},{scale.x:R},{scale.y:R},{scale.z:R},{count},{swing?.Steps??0},{swing?.Segments??0},{maxAngle:R},{center.x:R},{center.y:R},{center.z:R},{extent.x:R},{extent.y:R},{extent.z:R},{swingAngle:R}"));
                    float aspect=(float)rt.width/rt.height;
                    float half=Mathf.Max(extent.y,extent.x/aspect)*1.15f;
                    if(!(half>0))throw new InvalidDataException("Empty prop mesh");
                    var previous=RenderTexture.active;
                    try
                    {
                        using var commands=new CommandBuffer{name="Prop geometry check"};
                        commands.SetRenderTarget(rt);
                        commands.ClearRenderTarget(true,true,new Color(.03f,.04f,.06f,1));
                        var view=Matrix4x4.Scale(new Vector3(1,1,-1))*Matrix4x4.Translate(-center+Vector3.forward*(extent.z+2));
                        var proj=Matrix4x4.Ortho(-half*aspect,half*aspect,-half,half,.01f,extent.z*2+4);
                        commands.SetViewProjectionMatrices(view,proj);
                        for(int j=0;j<meshes.Length;j++)
                            for(int k=0;k<meshes[j].subMeshCount;k++)
                                commands.DrawMesh(meshes[j],renderers[j].transform.localToWorldMatrix,material,k,0);
                        Graphics.ExecuteCommandBuffer(commands);
                        RenderTexture.active=rt;
                        tex.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0,false);tex.Apply(false,false);
                        using var image=File.Open(Path.Combine(sub,$"frame-{i:D3}.png"),FileMode.CreateNew,FileAccess.Write);
                        var bytes=tex.EncodeToPNG();image.Write(bytes,0,bytes.Length);
                    }
                    finally{ RenderTexture.active=previous; }
                    i++;
                }
                rt.Release();
                Debug.Log($"[CheckPropMeshes] id={item["id"]} frames={i} resolution={rt.width}x{rt.height} MSAA={rt.antiAliasing} renderers={renderers.Length} steps={swing?.Steps??0}");
            }
            finally{UnityEngine.Object.DestroyImmediate(holder);}
        }
    }
}

