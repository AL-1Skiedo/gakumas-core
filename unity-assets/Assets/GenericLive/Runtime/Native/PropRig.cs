#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using Newtonsoft.Json.Linq;

namespace TrueLive.Replay
{
    public sealed partial class GenericLiveCast
    {
        readonly List<PropRig> props=new List<PropRig>();
        sealed partial class Actor
        {
            public Transform[] Bones=>nodes;
            // Props have a separate palette and no head, expression or performer motion tracks.
            public Actor(GenericLiveCast asset,JObject doc,Transform parent)
            {
                Root=asset.Own(new GameObject((string)doc["name"]??"Live prop")).transform;
                Root.SetParent(parent,false);
                var desc=(JArray)doc["nodes"];
                nodes=desc.Select(n=>new GameObject((string)n["name"]).transform).ToArray();
                foreach(var bone in nodes)bone.SetParent(Root,false);
                for(int i=0;i<nodes.Length;i++)
                {
                    int p=(int)desc[i]["parent"];
                    if(p>=i || p< -1)throw new InvalidDataException("Prop hierarchy is not parent-first");
                    if(p>=0)nodes[i].SetParent(nodes[p],false);
                    var values=desc[i]["trs"].ToObject<float[]>();
                    nodes[i].SetLocalPositionAndRotation(Vector(values,0),Quat(values,3));
                    nodes[i].localScale=Vector(values,7);
                }
                var materials=((JObject)doc["materials"]).Properties().ToDictionary(p=>p.Name,p=>asset.Surface(p.Name,p.Value));
                var geometry=asset.Read((string)doc["geometry"]);
                foreach(var part in doc["parts"])Attach(asset,part,geometry,materials,doc);
                if(!Root.GetComponentInChildren<SkinnedMeshRenderer>())throw new InvalidDataException("No skinned prop");
            }

            // Reconstruct only the animated ancestors of a grip at a historical tick.
            // This avoids disturbing the performer's face and physical simulation on seek.
            public Func<double,Vector3> HipsAt()
            {
                var bone=nodes.Single(n=>n.name=="Hips");
                int off=0,index=-1;
                foreach(var ch in channels)
                {
                    if(ch.bone==bone && ch.type==0)
                    {
                        if(index>=0)throw new InvalidDataException("Ambiguous hips translation");
                        index=off;
                    }
                    off+=ch.type==3?4:3;
                }
                var rest=bone.localPosition;
                return t=>{
                    if(index<0)return rest;
                    double frame=Math.Min(frames-1,Math.Max(0,t*fps));
                    int i=(int)frame,j=Math.Min(i+1,frames-1);
                    return Vector3.LerpUnclamped(Vector(motion,i*stride+index),Vector(motion,j*stride+index),(float)(frame-i));
                };
            }
            public Func<double,Vector3> GripScale(Transform hand)
            {
                var rest=hand.localScale;
                int off=0;
                foreach(var ch in channels)
                {
                    if(ch.bone==hand && ch.type!=0 && ch.type!=3)
                    {
                        int index=off;
                        return seconds=>{
                            double f=Math.Min(frames-1,Math.Max(0,seconds*fps));
                            int a=(int)f,b=Math.Min(a+1,frames-1);
                            return Vector3.LerpUnclamped(Vector(motion,a*stride+index),Vector(motion,b*stride+index),(float)(f-a));
                        };
                    }
                    off+=ch.type==3?4:3;
                }
                return _=>rest;
            }
            public Func<double,Pose> Grip(string name)
            {
                var hand=nodes.Single(n=>n.name==name);
                var path=new List<Transform>();
                for(var n=hand;n!=Root;n=n.parent)path.Add(n);
                path.Add(Root);path.Reverse();
                var indexes=channels.Select(c=>path.IndexOf(c.bone)).ToArray();
                var initial=path.Select(n=>new Pose(n.localPosition,n.localRotation)).ToArray();
                var scale=path.Select(n=>n.localScale).ToArray();
                var scratch=new Pose[path.Count];var sizes=new Vector3[path.Count];
                return seconds=>{
                    double f=Math.Min(frames-1,Math.Max(0,seconds*fps));
                    int a=(int)f*stride,b=Math.Min((int)f+1,frames-1)*stride;
                    float u=(float)(f-(int)f);
                    initial.CopyTo(scratch,0);scale.CopyTo(sizes,0);
                    int off=0;
                    for(int i=0;i<channels.Length;++i)
                    {
                        int k=indexes[i],type=channels[i].type;
                        if(k>=0)
                        {
                            if(type==3)scratch[k].rotation=Quaternion.SlerpUnclamped(Quat(motion,a+off),Quat(motion,b+off),u);
                            else
                            {
                                var x=Vector3.LerpUnclamped(Vector(motion,a+off),Vector(motion,b+off),u);
                                if(type==0)scratch[k].position=x;else sizes[k]=x;
                            }
                        }
                        off+=type==3?4:3;
                    }
                    scratch[0].position=Vector3.LerpUnclamped(Vector(motion,a+off),Vector(motion,b+off),u);
                    Matrix4x4 m=Root.parent.localToWorldMatrix;
                    var r=Root.parent.rotation;
                    for(int i=0;i<scratch.Length;++i)
                    {
                        m=m*Matrix4x4.TRS(scratch[i].position,scratch[i].rotation,sizes[i]);
                        r=r*scratch[i].rotation;
                    }
                    return new Pose(m.MultiplyPoint3x4(Vector3.zero),r.normalized);
                };
            }
        }
        sealed class PropRig:IDisposable
        {
            readonly GenericLiveCast store;
            readonly Actor model,actor;
            readonly string fieldId,handName;
            readonly Transform hand;
            readonly Transform socketNode;
            readonly bool hiddenByOverride;
            readonly float scaleFactor;
            readonly Func<double,Pose> readGrip;
            readonly float[] weights;
            readonly int frames,slot;
            readonly double rate;
            readonly PropDynamics swing;
            readonly AnimatedSocket animation;
            readonly AnimatedSocket[] sockets;
            readonly GenericEmitter[] emitters=Array.Empty<GenericEmitter>();
            readonly int ordinal;
            static string Digest(string path)
            {
                using(var sha=System.Security.Cryptography.SHA256.Create())
                using(var stream=File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
            }
            void SampleHistory(double time){foreach(var item in sockets)item.SampleHistorical(time);}
            AnimatedSocket[] BuildSockets(JObject b,JObject doc,string folder)
            {
                string source=(string)b["timelineSha256"];
                var cfg=LiveSongConfig.Current;
                if(string.IsNullOrEmpty(source) || (string)doc["timeline"]!=cfg.timeline ||
                    source!=(string)JObject.Parse(File.ReadAllText(cfg.directorPath))["sourceSha256"] ||
                    (string)b["source"]!=(string)doc["source"] || (string)b["prefab"]!=(string)doc["prefab"] ||
                    (int)doc["slot"]!=slot || (int)b["ordinal"]!=(int)doc["ordinal"] ||
                    (string)b["fieldGo"]!=(string)doc["fieldConstraintTarget"])
                    throw new InvalidDataException("Multi-socket binding identity");
                var enabled=doc["components"].Where(x=>(bool)x["enabled"] &&
                    (string)x["script"]=="ActorAnimation.ActorAnimationConstraintTransformBone")
                    .ToDictionary(x=>(string)x["key"],x=>(int)x["node"]);
                var result=new List<AnimatedSocket>();
                float height=0;
                foreach(JObject item in b["sockets"])
                {
                    var key=(string)item["component"];
                    var field=(string)item["fieldGo"];
                    var ignored=(string)item["ignoredField"];
                    int type=(int)item["executeType"];
                    if(!enabled.TryGetValue(key,out int i) || !enabled.Remove(key) || i!=(int)item["constraintNode"] ||
                        model.Bones[i].name!=(string)item["prop"] || (int)item["slot"]!=slot ||
                        item["cuts"]==null || item["nullField"]!=null || (field!=null && ignored!=null) ||
                        (field??ignored)!=(string)b["fieldGo"] || (field!=null)!=(item["fieldSamples"]!=null) ||
                        !(type==0 || type==2) || actor.Bones[(int)item["handIndex"]].name!=(string)item["hand"])
                        throw new InvalidDataException("Multi-source prop channel "+key);
                    bool adapt=(bool)item["isAdaptScale"];
                    if((adapt || (int?)item["fieldStride"]==13) && height==0)
                    {
                        height=new TrueLive.All001.RelativeCameraHeight{actorIndex=slot}.ResolveScale(cfg,source)/0.8981165289878845f;
                        if(!(height>0) || float.IsInfinity(height))throw new InvalidDataException("Prop actor scale");
                    }
                    result.Add(new AnimatedSocket(Path.Combine(folder,"socket-"+i),item,doc,model.Bones,actor,
                        adapt?height:1f,height>0?height:1f));
                }
                if(result.Count==0 || enabled.Count!=0)throw new InvalidDataException("Uncovered prop sockets");
                return result.ToArray();
            }
            // Shared material/mesh identity is local to this prefab instance.
            Material ParticleSurface(JToken src,JObject doc,string folder)
            {
                var floats=(JObject)src["floats"];
                var maps=(JObject)src["maps"];
                int queue=(int)src["rawQueue"];
                if((string)src["shader"]!="Campus/Effect/Particle" || src["flags"].HasValues ||
                    !src["disabledPasses"].Values<string>().SequenceEqual(new[]{"Distortion"}) ||
                    queue<3000 || queue>5000 || (int)src["queue"]!=queue ||
                    maps.Count!=1 || (float)floats["_SrcBlend"]!=5 || (float)floats["_DstBlend"]!=10 ||
                    (float)floats["_SrcAlphaBlend"]!=0 || (float)floats["_DstAlphaBlend"]!=10)
                    throw new InvalidDataException("Unsupported prop effect surface");
                var target=Shader.Find("Hidden/GenericLive/Particle");
                if(!target || !target.isSupported)throw new InvalidDataException("Missing billboard shader");
                var mat=store.Own(new Material(target){name=(string)src["name"],renderQueue=queue});
                foreach(var f in floats.Properties())
                    if(mat.HasProperty(f.Name) && f.Name!="_StencilRef")mat.SetFloat(f.Name,(float)f.Value);
                mat.SetVector("_Color",V4(src["colors"]["_Color"]));
                string key=(string)maps["_BaseMap"];
                var tex=doc["textures"][key];
                var file=(string)tex["file"];
                if(Path.GetFileName(file)!=file || Digest(Path.Combine(folder,file))!=(string)tex["sha256"])
                    throw new InvalidDataException("Prop effect map digest");
                mat.SetTexture("_BaseMap",store.RawTexture(key));
                var st=V4(src["uv"]["_BaseMap"]);
                mat.SetTextureScale("_BaseMap",new Vector2(st.x,st.y));
                mat.SetTextureOffset("_BaseMap",new Vector2(st.z,st.w));
                return mat;
            }
            Mesh EmissionMesh(JToken src,byte[] geometry)
            {
                var mesh=store.Own(new Mesh{name=(string)src["name"]});
                int count=(int)src["vertices"];
                if(count<1 || count>ushort.MaxValue)throw new InvalidDataException("Shape vertex count");
                int[] Slice(JToken span)
                {
                    int start=(int)span[0],length=(int)span[1];
                    if(start<0 || length<1 || start%4!=0 || checked(start+length*4)>geometry.Length)
                        throw new InvalidDataException("Shape range");
                    var data=new int[length];
                    Buffer.BlockCopy(geometry,start,data,0,length*4);
                    return data;
                }
                Vector3[] Points(JToken span)
                {
                    var raw=Slice(span);
                    if(raw.Length!=3*count)throw new InvalidDataException("Shape attribute count");
                    var f=new float[raw.Length];
                    Buffer.BlockCopy(raw,0,f,0,4*raw.Length);
                    if(f.Any(x=>float.IsInfinity(x)||float.IsNaN(x)))throw new InvalidDataException("Shape vector");
                    return Enumerable.Range(0,count).Select(i=>new Vector3(f[i*3],f[i*3+1],f[i*3+2])).ToArray();
                }
                mesh.vertices=Points(src["pos"]);
                mesh.normals=Points(src["normal"]);
                mesh.subMeshCount=((JArray)src["indices"]).Count;
                int triangles=0;
                for(int i=0;i<mesh.subMeshCount;++i)
                {
                    var ids=Slice(src["indices"][i]);
                    if(ids.Length%3!=0 || ids.Any(k=>k<0 || k>=count))throw new InvalidDataException("Shape triangles");
                    mesh.SetTriangles(ids,i,false);
                    triangles+=ids.Length/3;
                }
                if(triangles<1 || triangles!=(int)src["triangles"])throw new InvalidDataException("Shape topology");
                mesh.RecalculateBounds();
                return mesh;
            }
            GenericEmitter[] BuildEmitters(JObject binding,JObject doc,string folder)
            {
                var data=doc["propEmitters"];
                var file=(string)doc["geometry"];
                if((string)data["schema"]!="prop-mesh-billboard/1" || file!=Path.GetFileName(file) ||
                    Digest(Path.Combine(folder,file))!=(string)doc["geometrySHA256"])
                    throw new InvalidDataException("Prop emitter asset");
                var geometry=store.Read(file);
                var shapes=((JObject)data["shapes"]).Properties().ToDictionary(p=>p.Name,p=>EmissionMesh(p.Value,geometry));
                var surfaces=((JObject)data["materials"]).Properties().ToDictionary(p=>p.Name,p=>ParticleSurface(p.Value,doc,folder));
                var instances=new List<GenericEmitter>();
                var seen=new HashSet<int>();
                var sources=new HashSet<string>();
                int CheckNode(JToken item)
                {
                    int node=(int)item["node"];
                    var path=item["chain"].Values<int>().ToArray();
                    if(path.Length<2 || path[0]!=0 || path[path.Length-1]!=node || !seen.Add(node) ||
                        !sources.Add((string)item["component"]) || !sources.Add((string)item["renderer"]) ||
                        (string)item["name"]!=model.Bones[node].name ||
                        ((string)item["go"]).Split(':').Last()!=(string)doc["nodes"][node]["go"] ||
                        sockets.Count(s=>path.Any(i=>model.Bones[i]==s.Node))!=1)
                        throw new InvalidDataException("Effect node identity");
                    for(int j=0;j<path.Length;++j)
                    {
                        var tr=model.Bones[path[j]];
                        var n=doc["nodes"][path[j]];
                        if(!(bool)n["active"] || tr.parent!=(j==0?model.Root:model.Bones[path[j-1]]))
                            throw new InvalidDataException("Detached effect node");
                        tr.gameObject.layer=(int)n["unityLayer"];
                    }
                    return node;
                }
                foreach(var group in data["groups"])
                {
                    CheckNode(group);
                    if((bool)group["emission"] || (bool)group["rendererEnabled"] || (int)group["renderMode"]!=5)
                        throw new InvalidDataException("Emitter without a renderer");
                }
                foreach(var item in data["systems"])
                {
                    int node=CheckNode(item);
                    var emitter=item.ToObject<GenericEmitter>();
                    var clip=emitter.clips.Single();
                    if(clip.activate || clip.start!=0 || clip.scale!=1 || clip.clipIn!=0 || clip.seed==0 ||
                        emitter.root!=(string)binding["prefab"] || binding["sockets"].Any(x=>
                            Math.Abs((double)x["frames"]/(double)x["fps"]-clip.end)>1e-7))
                        throw new InvalidDataException("Invalid prop emitter window");
                    emitter.Create(surfaces[emitter.material],model.Bones[0].gameObject,model.Bones[node].gameObject,
                        shapes[(string)item["mesh"]],(int)item["placement"],(float)item["offset"]);
                    instances.Add(emitter);
                    Debug.Log($"[PropEmitterBind] slot={slot} ordinal={ordinal} node={node} source={item["component"]} mesh={item["mesh"]} seed={clip.seed}");
                }
                if(instances.Count==0)throw new InvalidDataException("Empty prop effects");
                return instances.ToArray();
            }
            public void Trace(double time)
            {
                if(sockets==null)return;
                foreach(var emitter in emitters)emitter.TraceProp(time,slot,ordinal);
                foreach(var item in sockets)
                {
                    var tr=item.Node;var p=tr.position;var q=tr.rotation;var s=tr.localScale;
                    Debug.Log(FormattableString.Invariant($"[SocketPose] t={time:R} slot={slot} socket={tr.name} visible={tr.gameObject.activeInHierarchy} p={p.x:R},{p.y:R},{p.z:R} q={q.x:R},{q.y:R},{q.z:R},{q.w:R} s={s.x:R},{s.y:R},{s.z:R} w={item.LastWeights} steps={swing?.Steps??0}"));
                }
            }
            public Transform Root => model.Root;
            Func<double,Pose> field;
            float wp,wr;
            Pose lastHand;
            public PropRig(GenericLiveCast cast,Transform parent,string folder,JToken entry)
            {
                var file=Path.GetFullPath(Path.Combine(folder,(string)entry["asset"]));
                var binding=Path.GetFullPath(Path.Combine(folder,(string)entry["binding"]));
                var b=JObject.Parse(File.ReadAllText(binding));
                slot=(int)b["slot"];actor=cast.actors[slot];
                if(b["hierarchyOverride"] is JObject hierarchy)
                {
                    // A zero scale on the entire instantiated hierarchy removes all
                    // geometry. Avoid a singular parent matrix in SetPositionAndRotation.
                    var scale=hierarchy["localScale"].ToObject<Vector3>();
                    if((int)hierarchy["actorIndex"]!=slot || (int)hierarchy["applyScale"]!=1 ||
                        (int)hierarchy["applyPosition"]!=0 || (int)hierarchy["applyRotation"]!=0 ||
                        !scale.Equals(Vector3.zero) || (string)hierarchy["hierarchyName"]!=(string)b["animationRoot"])
                        throw new InvalidDataException("Unsupported prop hierarchy override");
                    hiddenByOverride=true;
                    Debug.Log("[PropHierarchy] slot="+slot+" hidden="+(string)hierarchy["hierarchyName"]);
                }
                bool multi=(string)b["schema"]=="multi-socket/1";
                fieldId=multi?null:(string)b["fieldGo"];
                handName=multi?(string)b["sockets"][0]["hand"]:(string)b["hand"];
                hand=actor.Bones.Single(x=>x.name==handName);
                var dir=Path.GetDirectoryName(file);
                var doc=JObject.Parse(File.ReadAllText(file));
                bool rigid=(string)b["schema"]=="rigid-socket/1";
                bool animated=(string)b["schema"]=="animated-socket/1";
                if(multi)
                {
                    if(Digest(binding)!=(string)entry["bindingSHA256"] || Digest(file)!=(string)b["assetSHA256"] ||
                        b["hierarchyOverride"]!=null ||
                        (b["physicsSHA256"]!=null)!=(!string.IsNullOrEmpty((string)entry["physics"])))
                        throw new InvalidDataException("Multi-source prop digest");
                }
                else if(rigid || animated)
                {
                    var source=(string)b["timelineSha256"];
                    var song=LiveSongConfig.Current;
                    var proof=(JObject)b["weightProof"];
                    bool fullWeight=animated || proof.Count==6 &&
                        new[]{"x","y","z","position","rotation","scale"}.All(k=>(float?)proof[k]?["value"]==1f);
                    if(!animated && (string)proof["setup"]=="CampusActorController.SetupPropConstraintSource")
                    {
                        // The native setup initializes constraintWeight0 to (1,1,1).
                        // A Humanoid / Transform only clip has no overriding constraints.
                        var types=proof["clipTypes"].ToObject<int[]>();
                        fullWeight=types.Length>0 && types.All(i=>i==4 || i==95)
                            && proof["constraintWeight0"].ToObject<float[]>().SequenceEqual(new[]{1f,1f,1f});
                    }
                    if((!string.IsNullOrEmpty(fieldId) && (!animated || fieldId!=(string)doc["fieldConstraintTarget"])) || (!animated && !string.IsNullOrEmpty((string)entry["physics"]))
                        || (int)b["executeType"]!=0 || actor.Bones[(int)b["handIndex"]]!=hand
                        || (int)doc["slot"]!=slot || (int)doc["ordinal"]!=(int)b["ordinal"]
                        || (string)doc["source"]!=(string)b["source"] || (string)doc["timeline"]!=song.timeline
                        || string.IsNullOrWhiteSpace(source)
                        || source!=(string)JObject.Parse(File.ReadAllText(song.directorPath))["sourceSha256"]
                        || !fullWeight)
                        throw new InvalidDataException("Unexpected rigid prop contract");
                    // CampusActorController.SetupPropConstraintSource uses the avatar
                    // rest pose and the same HeightCoefficient as relative cameras.
                    const float heightCoefficient=0.8981165289878845f;
                    scaleFactor=(bool)b["isAdaptScale"]
                        ? new TrueLive.All001.RelativeCameraHeight{actorIndex=slot}.ResolveScale(song,source)/heightCoefficient
                        : 1f;
                    if(!(scaleFactor>0) || float.IsInfinity(scaleFactor))throw new InvalidDataException("Rigid prop scale");
                }
                else
                {
                    readGrip=actor.Grip(handName);
                    rate=(double)b["fps"];frames=(int)b["frames"];
                    if(!(rate>0) || frames<1)throw new InvalidDataException("Prop constraint timing");
                    var bytes=File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(binding),(string)b["weights"]));
                    if(bytes.Length!=checked(frames*8))throw new InvalidDataException("Prop weight count mismatch");
                    weights=new float[frames*2];Buffer.BlockCopy(bytes,0,weights,0,bytes.Length);
                    if(weights.Any(x=>float.IsNaN(x)||float.IsInfinity(x)))throw new InvalidDataException("Nonfinite prop weight");
                }
                store=new GenericLiveCast(dir){library=doc,textureRoot=dir};
                try
                {
                    model=new Actor(store,doc,parent);
                    if(multi)sockets=BuildSockets(b,doc,Path.GetDirectoryName(binding));
                    else if(rigid || animated)
                    {
                        socketNode=model.Bones[(int)b["constraintNode"]];
                        if(socketNode.name!=(string)b["prop"])throw new InvalidDataException("Prop socket mismatch");
                        if(animated)animation=new AnimatedSocket(Path.GetDirectoryName(binding),b,doc,model.Bones,actor,scaleFactor);
                    }
                    if(!string.IsNullOrEmpty((string)entry["physics"]))
                    {
                        var pack=JObject.Parse(File.ReadAllText(Path.Combine(folder,(string)entry["physics"])));
                        Action<double> sampler=SampleGrip;
                        if(animated)sampler=animation.SampleHistorical;
                        Func<double,Vector3> hips=null;
                        if(multi)
                        {
                            if((string)pack["sourceSHA256"]!=(string)doc["source"] ||
                               Digest(Path.Combine(folder,(string)entry["physics"]))!=(string)b["physicsSHA256"])
                                throw new InvalidDataException("Swing root identity");
                            sampler=SampleHistory;
                            if((bool?)pack["actorHips"]==true)hips=actor.HipsAt();
                        }
                        swing=new PropDynamics(pack,model.Bones,sampler,true,hips);
                    }
                    if(doc["propEmitters"]!=null)
                    {
                        if(!multi || hiddenByOverride)throw new InvalidDataException("Unbound prop emitter");
                        ordinal=(int)b["ordinal"];
                        emitters=BuildEmitters(b,doc,dir);
                    }
                    var mesh=model.Root.GetComponentInChildren<SkinnedMeshRenderer>();
                    Debug.Log($"[PropRig] slot={slot} attach={handName} field={fieldId} bones={model.Bones.Length} vertices={mesh.sharedMesh.vertexCount} shader={mesh.sharedMaterial.shader.name} material={mesh.sharedMaterial.name} dynamics={swing!=null}");
                }catch{store.Dispose();throw;}
            }
            void SampleGrip(double t)
            {
                lastHand=readGrip(t);
                double f=Math.Min(frames-1,Math.Max(0,t*rate));
                int a=(int)f,b=Math.Min(frames-1,a+1);
                float W(int k)=>Mathf.Clamp01(Mathf.Lerp(weights[2*a+k],weights[2*b+k],(float)(f-a)));
                wp=W(0);wr=W(1);
                Pose target=field==null?lastHand:field(t);
                if(field==null && (wp>0 || wr>0))throw new InvalidDataException("Missing prop field transform");
                model.Root.SetPositionAndRotation(Vector3.Lerp(lastHand.position,target.position,wp),Quaternion.Slerp(lastHand.rotation,target.rotation,wr));
            }
            public void Sample(double time,bool physics)
            {
                if(animation==null && field==null && !string.IsNullOrEmpty(fieldId))field=GenericStage.PropAnchor(fieldId);
                model.Root.gameObject.SetActive(!hiddenByOverride && actor.Root.gameObject.activeSelf);
                if(sockets!=null)
                {
                    if(swing!=null)swing.Evaluate(time,physics);
                    else foreach(var item in sockets)item.SampleCurrent(time);
                    foreach(var emitter in emitters)emitter.SampleProp(time);
                    return;
                }
                if(animation!=null)
                {
                    if(swing!=null)swing.Evaluate(time,physics);
                    else animation.SampleCurrent(time);
                    return;
                }
                if(socketNode!=null)
                {
                    // ActorAnimationConstraintTransformBone follows the selected
                    // source's world position/rotation and its local scale.
                    socketNode.SetPositionAndRotation(hand.position,hand.rotation);
                    socketNode.localScale=hand.localScale*scaleFactor;
                    if(Application.isEditor)
                        Debug.Log($"[PropPose] t={time:R} slot={slot} socket={socketNode.name} scaleFactor={scaleFactor:R} handError={Vector3.Distance(hand.position,socketNode.position):R} angleError={Quaternion.Angle(hand.rotation,socketNode.rotation):R}");
                    return;
                }
                if(swing!=null)swing.Evaluate(time,physics);else SampleGrip(time);
                if(Application.isEditor)
                {
                    float error=Vector3.Distance(lastHand.position,hand.position);
                    Debug.Log($"[PropPose] t={time:R} slot={slot} weight={wp:R},{wr:R} anchor={model.Root.position.ToString("F5")} handError={error:R} angleError={Quaternion.Angle(hand.rotation,lastHand.rotation):R}");
                }
            }
            public void Dispose()=>store.Dispose();
        }
        void LoadProps(string path,Transform parent)
        {
            if(string.IsNullOrWhiteSpace(path))return;
            var source=JObject.Parse(File.ReadAllText(path));
            if((string)source["timeline"]!=LiveSongConfig.Current.timeline)throw new InvalidDataException("Prop timeline mismatch");
            foreach(var entry in source["props"])props.Add(new PropRig(this,parent,Path.GetDirectoryName(path),entry));
        }
    }
}
#endif
