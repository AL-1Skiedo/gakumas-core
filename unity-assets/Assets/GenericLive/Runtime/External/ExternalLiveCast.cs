#if !UNITY_EDITOR
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TrueLive.Replay
{
    // External stage actors use Unity-space source positions and row-major bindposes.
    // Each slot owns its DAG, animation cursor, facial weights, and secondary motion.
    public sealed class ExternalLiveCast : IDisposable
    {
        readonly List<Actor> actors = new List<Actor>();
        readonly List<Object> resources = new List<Object>();
        readonly Dictionary<string,Texture2D> textures = new Dictionary<string,Texture2D>();
        readonly string directory;
        readonly Shader shader;
        readonly HashSet<string> reflections = new HashSet<string>();
        ExternalActorLighting lighting;
        public Camera Camera { get; set; }
        public int Count => actors.Count;
        public string Status => string.Join(" | ",actors.Select(a=>a.Status));
        // Packed field from live_actor_probe.py. Keep separate arrays per renderer,
        // because the performers need not occupy the same tetrahedron.
        sealed class ActorProbe {
            readonly float[] data;
            readonly int offset,count;
            readonly Vector4[] sh=new Vector4[7];
            readonly MaterialPropertyBlock mp=new MaterialPropertyBlock();
            readonly Renderer[] renderers;
            public int Cell {get;private set;}=-1;
            public ActorProbe(ExternalLiveCast owner,JObject field,Transform root){
                int probes=(int)field["probes"];
                count=(int)field["interiorCells"];offset=checked(31*probes);
                data=new float[checked(offset+14*count)];
                var src=owner.Read((string)field["data"]);
                if(src.Length!=4*data.Length||(string)field["anchor"]!="Head")throw new InvalidDataException("Invalid venue SH");
                Buffer.BlockCopy(src,0,data,0,src.Length);
                renderers=root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            }
            bool Test(int cell,Vector3 head){
                int k=offset+14*cell;
                int last=(int)data[k+4]*31;
                var d=head-new Vector3(data[last],data[last+1],data[last+2]);
                float Row(int j)=>data[j]*d.x+data[j+1]*d.y+data[j+2]*d.z;
                var w=new Vector4(Row(k+5),Row(k+8),Row(k+11),0);
                w.w=1-w.x-w.y-w.z;
                if(Mathf.Min(Mathf.Min(w.x,w.y),Mathf.Min(w.z,w.w)) < -1e-6f)return false;
                Array.Clear(sh,0,sh.Length);
                for(int i=0;i<4;i++){
                    int m=(int)data[k+1+i]*31+3;
                    for(int j=0;j<7;j++,m+=4)sh[j]+=new Vector4(data[m],data[m+1],data[m+2],data[m+3])*w[i];
                }
                Cell=cell;return true;
            }
            public void Upload(Vector3 head){
                if(Cell<0||!Test(Cell,head)){
                    Cell=-1;
                    for(int i=0;i<count;i++)if(Test(i,head))break;
                    if(Cell<0)Array.Clear(sh,0,sh.Length);
                }
                foreach(var r in renderers){
                    r.GetPropertyBlock(mp);
                    mp.SetFloat("_Task004UseVenueSH",1);
                    mp.SetVectorArray("_Task004VenueSH",sh);
                    r.SetPropertyBlock(mp);
                }
            }
        }
        public Transform GetRoot(int index) => actors[index].Root;
        public Transform GetHead(int index) => actors[index].Head;
        public void SetVisible(int index, bool visible) => actors[index].Root.gameObject.SetActive(visible);
        public string GetName(int index) => actors[index].Root.name;
        public bool IsVisible(int index) => actors[index].Root.gameObject.activeSelf;

        ExternalLiveCast(string folder)
        {
            directory = Path.GetFullPath(folder);
            shader = Shader.Find("Gakumas/Actor/DefaultSpec");
            if (!shader) throw new InvalidDataException("Missing actor shader");
        }

        public static ExternalLiveCast Open(string programDir, string stagePath, Transform parent)
        {
            var cast = new ExternalLiveCast(programDir);
            try
            {
                var stage = JObject.Parse(File.ReadAllText(Path.Combine(programDir,stagePath)));
                cast.lighting = new ExternalActorLighting(stage["actorLight"]);
                if (stage["actorReflection"] is JObject cubes)
                    foreach(var entry in cubes.Properties()) cast.LoadReflection(entry.Name,entry.Value);
                var entries = stage["actors"] as JArray ?? new JArray(stage["actor"]);
                foreach (var row in entries)
                {
                    string file = row.Type == JTokenType.String ? (string)row : (string)row["asset"];
                    var data = JObject.Parse(File.ReadAllText(cast.Resolve(file)));
                    cast.actors.Add(new Actor(cast, data, parent, row.Type==JTokenType.Object ? row["probe"] as JObject : null));
                }
                if (cast.Count == 0) throw new InvalidDataException("Empty cast");
                return cast;
            }
            catch { cast.Dispose(); throw; }
        }

        public void Evaluate(double seconds, bool physicsEnabled=true)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            if (!Camera) Camera = UnityEngine.Camera.main;
            lighting.Evaluate(seconds, Camera);
            foreach (var actor in actors) if (actor.Root.gameObject.activeSelf) actor.Sample(seconds, physicsEnabled);
        }
        public void Dispose()
        {
            lighting?.Dispose();
            lighting = null;
            foreach (var actor in actors) if (actor.Root) actor.Root.gameObject.SetActive(false);
            for (int i=resources.Count-1; i>=0; --i)
            {
                var o = resources[i];
                if (!o) continue;
                if (Application.isPlaying) Object.Destroy(o);
                else Object.DestroyImmediate(o);
            }
            resources.Clear();
            textures.Clear();
            actors.Clear();
        }

        T Own<T>(T o) where T:Object { resources.Add(o); return o; }
        string Resolve(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key != Path.GetFileName(key)) throw new InvalidDataException("Bad actor file");
            return Path.Combine(directory, key);
        }
        byte[] Read(string key)
        {
            var path = Resolve(key);
            if (!key.EndsWith(".gz",StringComparison.OrdinalIgnoreCase)) return File.ReadAllBytes(path);
            using (var input=File.OpenRead(path))
            using (var gz=new GZipStream(input,CompressionMode.Decompress))
            using (var output=new MemoryStream()) { gz.CopyTo(output); return output.ToArray(); }
        }
        Texture2D Texture(string key, bool linear, bool clamp)
        {
            string id = key + (linear ? "L" : "S") + (clamp ? "C" : "R");
            if (textures.TryGetValue(id,out var existing)) return existing;
            var path = Resolve(key);
            if (key.EndsWith(".webp",StringComparison.OrdinalIgnoreCase)) path = Path.ChangeExtension(path,".png");
            var tex = Own(new Texture2D(2,2,TextureFormat.RGBA32,true,linear));
            if (!ImageConversion.LoadImage(tex,File.ReadAllBytes(path),true)) throw new InvalidDataException("Invalid texture " + path);
            tex.name = key;
            tex.wrapMode = clamp ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            textures.Add(id,tex);
            return tex;
        }

        void LoadReflection(string role,JToken entry)
        {
            if (role!="reflectionTexture" && role!="eyeReflectionTexture") return;
            string format=(string)entry["format"];
            int size=(int)entry["width"], levels=(int)entry["mips"];
            if (format!="RGB9_E5" && format!="RGBA16F") throw new InvalidDataException("Unknown actor cube format "+format);
            bool half = format=="RGBA16F";
            var cube=Own(new Cubemap(size,half ? TextureFormat.RGBAHalf : TextureFormat.RGB9e5Float,true)
                {filterMode=FilterMode.Trilinear,wrapMode=TextureWrapMode.Clamp,anisoLevel=1});
            byte[] bytes=Read((string)entry["data"]);
            int offset=0;
            for(int f=0;f<6;f++)
            for(int mip=0;mip<levels;mip++)
            {
                int n=size>>mip;
                cube.SetPixelData(bytes,mip,(CubemapFace)f,offset);
                offset+=n*n*(half ? 8 : 4);
            }
            if(offset!=bytes.Length) throw new InvalidDataException("Actor cube byte count");
            cube.Apply(false,true);
            lighting.Cube(role=="reflectionTexture" ? "_VLSpecCube" : "_VLEyeSpecCube",cube);
            reflections.Add(role);
        }
        static Vector4 V4(JToken t, float w=1)
        {
            return new Vector4((float)t[0],(float)t[1],(float)t[2],t is JArray a && a.Count>3 ? (float)t[3] : w);
        }
        Material Surface(JToken spec)
        {
            var m = Own(new Material(shader) { name=(string)spec["name"], renderQueue=(int)spec["queue"] });
            var light = spec["actorLight"];
            bool glint = spec["eyeHighlight"] != null;
            int type = glint ? 5 : (int?)light?["shaderType"] ?? 0;
            m.SetFloat("_ShaderType",type);
            m.SetFloat("_Cull",(float)spec["cull"]);
            m.SetFloat("_LayerWeight",0);
            // The shader default for _DefValue has blue=1 (fully metallic).
            // An unlit source with no definition map would lose all diffuse
            // light and has no specular mask to compensate.
            m.SetVector("_DefValue",new Vector4(.5f,0,0,0));
            m.EnableKeyword("_VERTEXCOLOR_ON");
            if ((int)spec["cull"] == 0) m.EnableKeyword("_CULL_OFF");
            if ((bool?)spec["faceShadow"] == true) m.EnableKeyword("_ACTOR_SHADOWS_OFF");
            var sampler = spec["eyeMapSampler"];
            var map = Texture((string)spec["map"], false, sampler != null);
            if (sampler != null)
            {
                map.wrapModeU = (TextureWrapMode)(int)sampler[0];
                map.wrapModeV = (TextureWrapMode)(int)sampler[1];
                map.filterMode = (FilterMode)(int)sampler[2];
            }
            m.SetTexture("_BaseMap",map);
            if (spec["shadeMap"] != null) m.SetTexture("_ShadeMap",Texture((string)spec["shadeMap"],false,true));
            else m.EnableKeyword("_SHADEMAP_OFF");
            if (light?["maps"] is JObject maps)
            {
                string role=(string)light["reflectionRole"];
                if(reflections.Contains(role)) m.EnableKeyword(role=="reflectionTexture" ? "_USE_REFLECTION_TEXTURE" : "_USE_EYE_REFLECTION_TEXTURE");
                foreach (var field in maps.Properties())
                    m.SetTexture(field.Name, Texture((string)field.Value,field.Name=="_DefMap" || field.Name=="_LayerMap",true));
                if (maps["_RampAddMap"] != null) m.EnableKeyword("_RAMPADD_ON");
                if (maps["_DefMap"] == null) m.EnableKeyword("_DEFMAP_OFF");
                if (light["specularThreshold"] != null)
                    m.SetVector("_SpecularThreshold", new Vector4((float)light["specularThreshold"][0],(float)light["specularThreshold"][1],0,0));
                if (light["rampAddColor"] != null) m.SetVector("_RampAddColor",V4(light["rampAddColor"]));
                if (light["fadeParam"] != null) m.SetVector("_FadeParam",V4(light["fadeParam"]));
            }
            else m.EnableKeyword("_DEFMAP_OFF");
            if (spec["alphaTest"] != null)
            {
                m.SetFloat("_Cutoff",(float)spec["alphaTest"]);
                m.EnableKeyword("_ALPHATEST_ON");
            }
            if (glint)
            {
                m.SetVector("_BaseColor",V4(spec["eyeHighlight"]["color"]));
                m.SetFloat("_ZWrite",0);
                m.SetFloat("_DstBlend",(int)BlendMode.One);
                m.SetFloat("_SrcAlphaBlend",(int)BlendMode.Zero);
                m.SetFloat("_DstAlphaBlend",(int)BlendMode.One);
            }
            else if (type==4 || type==6 || type==8 || m.renderQueue>(int)RenderQueue.GeometryLast)
            {
                if (m.renderQueue>(int)RenderQueue.GeometryLast) m.SetFloat("_ZWrite",0);
                m.EnableKeyword("_ALPHAPREMULTIPLY_ON");
                m.SetFloat("_DstBlend",(int)BlendMode.OneMinusSrcAlpha);
                m.SetFloat("_DstAlphaBlend",(int)BlendMode.OneMinusSrcAlpha);
            }
            return m;
        }

        sealed class Actor
        {
            public readonly Transform Root, Head;
            readonly Transform[] nodes;
            readonly int frames, stride;
            readonly double fps;
            readonly float[] motion;
            readonly Channel[] channels;
            readonly Material[] hair;
            readonly ExternalActorDynamics dynamics;
            SkinnedMeshRenderer face;
            int targets;
            struct Channel { public Transform bone; public int type; }

            readonly ActorProbe probe;
            public string Status => $"{Root.name} head={Head.position.ToString("F5")} blendShapes={targets} sum={Enumerable.Range(0,targets).Sum(i=>face.GetBlendShapeWeight(i)):R} dynamics={dynamics!=null} probe={probe?.Cell}";
            public Actor(ExternalLiveCast cast, JObject data, Transform parent,JObject field)
            {
                Root = cast.Own(new GameObject((string)data["outfit"])).transform;
                Root.SetParent(parent,false);
                if (data["placementRotation"] != null)
                {
                    var q=V4(data["placementRotation"]);
                    Root.localRotation=new Quaternion(q.x,q.y,q.z,q.w).normalized;
                }
                var desc = (JArray)data["nodes"];
                nodes = desc.Select(n=>new GameObject((string)n["name"]).transform).ToArray();
                // Parent first so a malformed descriptor cannot strand unowned GameObjects.
                foreach (var bone in nodes) bone.SetParent(Root,false);
                for (int i=0; i<nodes.Length; i++)
                {
                    int p=(int)desc[i]["parent"];
                    if (p>=0) nodes[i].SetParent(nodes[p],false);
                    var values=desc[i]["trs"].ToObject<float[]>();
                    nodes[i].SetLocalPositionAndRotation(Vector(values,0),Quat(values,3));
                    nodes[i].localScale=Vector(values,7);
                }
                Head=nodes.Single(b=>b.name=="Head");
                fps=(double)data["fps"];
                frames=(int)data["frames"];
                stride=(int)data["stride"];
                var binary=cast.Read((string)data["motion"]);
                if (fps<=0 || frames<=0 || binary.Length!=checked(frames*stride*sizeof(float)))
                    throw new InvalidDataException("Motion stride and buffer size differ");
                motion=new float[frames*stride];
                Buffer.BlockCopy(binary,0,motion,0,binary.Length);
                int width=3;
                channels=data["channels"].Select(row=>{
                    int k=(int)row[1], n=(int)row[2];
                    if ((k!=0 && k!=3 && k!=7) || n!=(k==3 ? 4 : 3)) throw new InvalidDataException("Invalid motion channel");
                    width+=n;
                    return new Channel { bone=nodes[(int)row[0]],type=k };
                }).ToArray();
                var surfaces = ((JObject)data["materials"]).Properties().ToDictionary(p=>p.Name,p=>cast.Surface(p.Value));
                hair=surfaces.Values.Where(m=>m.GetFloat("_ShaderType")==8).ToArray();
                var geometry=cast.Read((string)data["geometry"]);
                foreach (var part in data["parts"]) Attach(cast, part, geometry, surfaces, data);
                if (!face || width+targets!=stride) throw new InvalidDataException("Unmatched face channels");
                if(field!=null)probe=new ActorProbe(cast,field,Root);
                if (data["livePhysics"] != null)
                {
                    var pack=JObject.Parse(File.ReadAllText(cast.Resolve((string)data["livePhysics"])));
                    if ((string)pack["motion"] != ((string)data["motion"]).Split('.')[0]) throw new InvalidDataException("Physics motion mismatch");
                    dynamics=new ExternalActorDynamics(pack,nodes,Root,SampleMotion);
                }
                Debug.Log($"[ExternalCast] {Root.name} bones={nodes.Length} channels={channels.Length} face={targets} frames={frames} fps={fps} physics={dynamics!=null}");
            }

            static Vector3 Vector(float[] a,int i) => new Vector3(a[i],a[i+1],a[i+2]);
            static Quaternion Quat(float[] a,int i) => new Quaternion(a[i],a[i+1],a[i+2],a[i+3]).normalized;
            static T[] ArrayData<T>(byte[] bytes,JToken span) where T:struct
            {
                int n=(int)span[1], offset=(int)span[0];
                if (offset<0 || n<0 || n>(bytes.Length-offset)/4) throw new InvalidDataException("Invalid mesh range");
                var result=new T[n];
                Buffer.BlockCopy(bytes, offset, result, 0, 4*n);
                return result;
            }
            void Attach(ExternalLiveCast cast,JToken part,byte[] geometry,Dictionary<string,Material> materials,JObject data)
            {
                var obj=new GameObject((string)part["name"]);
                obj.transform.SetParent(Root,false);
                obj.layer=(int)part["unityLayer"];
                var renderer=obj.AddComponent<SkinnedMeshRenderer>();
                var mesh=cast.Own(new Mesh {name=obj.name});
                float[] F(string key) => ArrayData<float>(geometry,part[key]);
                var p=F("pos"); int count=p.Length/3;
                if (count>ushort.MaxValue) mesh.indexFormat=IndexFormat.UInt32;
                var v=new Vector3[count];var n=new Vector3[count];var uv=new Vector2[count];
                var weights=new BoneWeight[count];var c=new Color32[count];
                var normals=F("normal");var coords=F("uv");var indices=F("skinIndex");var values=F("skinWeight");
                var tangent=part["tangent"]!=null ? F("tangent") : null;
                var tangents=new Vector4[count];
                int colors=(int)part["packedColor"][0];
                for (int i=0; i<count; i++)
                {
                    v[i]=Vector(p,i*3);n[i]=Vector(normals,i*3);
                    uv[i]=new Vector2(coords[2*i],coords[2*i+1]);
                    int k=4*i, o=colors+k;
                    if (tangent!=null) tangents[i]=new Vector4(tangent[k],tangent[k+1],tangent[k+2],tangent[k+3]);
                    c[i]=new Color32(geometry[o],geometry[o+1],geometry[o+2],geometry[o+3]);
                    weights[i]=new BoneWeight { boneIndex0=(int)indices[k],boneIndex1=(int)indices[k+1],
                        boneIndex2=(int)indices[k+2],boneIndex3=(int)indices[k+3],
                        weight0=values[k],weight1=values[k+1],weight2=values[k+2],weight3=values[k+3] };
                }
                mesh.vertices=v;mesh.normals=n;mesh.uv=uv;mesh.colors32=c;mesh.boneWeights=weights;
                var submeshes=(JArray)part["indices"];
                mesh.subMeshCount=submeshes.Count;
                var slots=new Material[submeshes.Count];
                for(int i=0;i<slots.Length;++i)
                {
                    string key=(string)part["materials"][i];
                    slots[i]=materials[key];
                    var triangles=(bool?)data["materials"][key]["visible"]==false ? Array.Empty<int>() : ArrayData<int>(geometry,submeshes[i]);
                    mesh.SetTriangles(triangles,i,false);
                }
                mesh.RecalculateBounds();
                if(tangent!=null) mesh.tangents=tangents;
                else mesh.RecalculateTangents();
                var palette=part["bones"].Select(key=>nodes[(int)key]).ToArray();
                var bind=F("bind");var poses=new Matrix4x4[palette.Length];
                for(int i=0;i<poses.Length;i++)
                    for(int j=0;j<16;j++) poses[i][j/4,j%4]=bind[i*16+j];
                mesh.bindposes=poses;
                if (part["deltas"]!=null)
                {
                    face=renderer;
                    var ids=ArrayData<int>(geometry,part["shapeIndices"]);
                    var source=F("deltas");var delta=new Vector3[count];
                    foreach (var shape in data["targets"])
                    {
                        Array.Clear(delta,0,delta.Length);
                        int start=(int)shape["start"],end=start+(int)shape["count"];
                        for(int j=start;j<end;++j) delta[ids[j]]+=Vector(source,3*j);
                        mesh.AddBlendShapeFrame((string)shape["name"],100f,delta,null,null);
                        ++targets;
                    }
                }
                renderer.sharedMesh=mesh;
                renderer.sharedMaterials=slots;
                renderer.bones=palette;
                renderer.rootBone=Root;
                renderer.quality=SkinQuality.Bone4;
                renderer.updateWhenOffscreen=true;
                renderer.renderingLayerMask=(uint)part["lightMask"];
                renderer.shadowCastingMode=(ShadowCastingMode)(int)part["castShadows"];
                renderer.receiveShadows=(bool)part["receiveShadows"];
            }

            void SampleMotion(double time)
            {
                double frame=Math.Min(frames-1,Math.Max(0,time*fps));
                int first=(int)frame, a=first*stride, b=Math.Min(first+1,frames-1)*stride;
                float fraction=(float)(frame-first);
                int i=0;
                foreach(var ch in channels)
                {
                    if (ch.type==3)
                    {
                        ch.bone.localRotation=Quaternion.SlerpUnclamped(Quat(motion,a+i),Quat(motion,b+i),fraction);
                        i+=4;
                    }
                    else
                    {
                        var value=Vector3.LerpUnclamped(Vector(motion,a+i),Vector(motion,b+i),fraction);
                        if (ch.type==0) ch.bone.localPosition=value;
                        else ch.bone.localScale=value;
                        i+=3;
                    }
                }
                Root.localPosition=Vector3.LerpUnclamped(Vector(motion,a+i),Vector(motion,b+i),fraction);
            }
            public void Sample(double t,bool physics)
            {
                if(dynamics!=null) dynamics.Evaluate(t,physics);
                else SampleMotion(t);
                probe?.Upload(Head.position);
                double frame=Math.Min(frames-1,Math.Max(0,t*fps));
                int first=(int)frame, a=(first+1)*stride-targets, b=(Math.Min(first+1,frames-1)+1)*stride-targets;
                float fraction=(float)(frame-first);
                for(int i=0;i<targets;i++)
                {
                    float percent=Mathf.LerpUnclamped(motion[a+i],motion[b+i],fraction);
                    face.SetBlendShapeWeight(i,percent*.01f>=.001f ? percent : 0f);
                }
                foreach(var m in hair)
                {
                    m.SetVector("_HeadDirection",Head.forward);
                    m.SetVector("_HeadUpDirection",Head.up);
                }
            }
        }
    }
}
#endif
