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
    // Generic stage actors use Unity-space source positions and row-major bindposes.
    // Each slot owns its DAG, animation cursor, facial weights, and secondary motion.
    public sealed partial class GenericLiveCast : IDisposable
    {
        readonly List<Actor> actors = new List<Actor>();
        readonly List<GenericActorDynamics> activeSolvers = new List<GenericActorDynamics>();
        readonly int maxWorkers = Math.Max(0,Environment.ProcessorCount-1);
        readonly List<Object> resources = new List<Object>();
        readonly Dictionary<string,Texture2D> textures = new Dictionary<string,Texture2D>();
        readonly string directory;
        readonly Shader shader;
        readonly HashSet<string> reflections = new HashSet<string>();
        GenericActorLighting lighting;
        public Camera Camera { get; set; }
        public int Count => actors.Count;
        public string Status => string.Join(" | ",actors.Select(a=>a.Status));
        // Packed actor probe field. Keep separate arrays per renderer,
        // because the performers need not occupy the same tetrahedron.
        sealed class ActorProbe {
            readonly float[] data;
            readonly int offset,count;
            readonly Vector4[] sh=new Vector4[7];
            readonly MaterialPropertyBlock mp=new MaterialPropertyBlock();
            readonly Renderer[] renderers;
            public int Cell {get;private set;}=-1;
            public ActorProbe(GenericLiveCast owner,JObject field,Transform root){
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
                    if(Cell<0 && (GenericStage.Hull?.Sample(head,sh)??false)) Cell=-2;
                    if(Cell==-1)Array.Clear(sh,0,sh.Length);
                }
                foreach(var r in renderers){
                    r.GetPropertyBlock(mp);
                    mp.SetFloat("_Task004UseVenueSH",Cell==-1?0:1);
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

        GenericLiveCast(string folder)
        {
            directory = Path.GetFullPath(folder);
            shader = Shader.Find("GenericLive/Actor/DefaultSpec");
            if (!shader) throw new InvalidDataException("Missing actor shader");
        }

        public static GenericLiveCast Open(string programDir, string stagePath, Transform parent)
        {
            var cast = new GenericLiveCast(programDir);
            try
            {
                var materials=LiveSongConfig.Current.materialPath;
                if(string.IsNullOrEmpty(materials))throw new InvalidDataException("Native cast material library required");
                cast.textureRoot=Path.GetDirectoryName(materials);
                cast.library=JObject.Parse(File.ReadAllText(materials));
                var stage = JObject.Parse(File.ReadAllText(Path.Combine(programDir,stagePath)));
                cast.lighting = new GenericActorLighting();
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
                cast.BindMotionMaps();
                cast.LoadProps(LiveSongConfig.Current.propsPath,parent);
                return cast;
            }
            catch { cast.Dispose(); throw; }
        }

        // Actor-owned materials and meshes. Keep the base samples for seeks and for
        // leaving a clip. Atlas selection follows the performance UV0 convention.
        sealed class MapCue
        {
            public double start,end,localStart,speed,fps;
            public int columns,rows;
            public Texture[] maps;
        }
        sealed class MapSurface
        {
            public static readonly string[] Props={"_BaseMap","_ShadeMap","_DefMap"};
            public readonly List<MapCue> cues=new List<MapCue>();
            public readonly List<(Mesh mesh,int[] vertices,Vector2[] original)> parts=
                new List<(Mesh,int[],Vector2[])>();
            public Material material;
            public Texture[] original;
            MapCue current;
            int tile=-1;
            public void Sample(double time)
            {
                MapCue cue=null;
                foreach(var c in cues)
                    if(c.start<=time && time<c.end && (cue==null || c.start>=cue.start))cue=c;
                int index=-1;
                if(cue!=null)
                {
                    double elapsed=cue.localStart+(time-cue.start)*cue.speed;
                    int count=checked(cue.columns*cue.rows);
                    index=((int)Math.Floor(elapsed*cue.fps)%count+count)%count;
                }
                if(cue==current && tile==index)return;
                for(int i=0;i<Props.Length;i++)
                    if((cue!=null && cue.maps[i]) || (current!=null && current.maps[i]))
                        material.SetTexture(Props[i],cue!=null && cue.maps[i]?cue.maps[i]:original[i]);
                foreach(var part in parts)
                {
                    Vector2[] uv=part.mesh.uv;
                    int n=0;
                    foreach(int vertex in part.vertices)
                    {
                        var p=part.original[n++];
                        if(cue!=null)
                        {
                            p.x=(p.x+index%cue.columns)/cue.columns;
                            p.y=(p.y+(cue.rows-1-index/cue.columns))/cue.rows;
                        }
                        uv[vertex]=p;
                    }
                    part.mesh.uv=uv;
                }
                current=cue;tile=index;
                if(Application.isEditor && Environment.GetEnvironmentVariable("GAKUMAS_LIGHT_EVIDENCE")=="1")
                {
                    string maps=string.Join(",",Props.Select(s=>material.GetTexture(s)?.name ?? "-"));
                    Debug.Log($"[MotionAtlas] t={time:R} material={material.name} tile={tile} maps={maps} parts={parts.Count}");
                }
            }
        }
        readonly List<MapSurface> mapSurfaces=new List<MapSurface>();
        void BindMotionMaps()
        {
            if(!(library["motionEffects"] is JArray rows) || rows.Count==0)return;
            var props=new[]{"col","sdw","def"};
            var surfaces=new Dictionary<Material,MapSurface>();
            foreach(var row in rows)
            {
                int slot=(int)row["slot"];
                string name=(string)row["material"];
                if(slot<0 || slot>=actors.Count)throw new InvalidDataException("Invalid motion material actor slot "+slot);
                var cue=new MapCue{start=(double)row["start"],end=(double)row["end"],
                    speed=(double?)row["speed"]??1,localStart=(double?)row["localStart"]??0,
                    columns=(int)row["tileX"],rows=(int)row["tileY"],fps=(double)row["tileFPS"],
                    maps=new Texture[props.Length]};
                if(cue.columns<=0 || cue.rows<=0 || !(cue.end>cue.start) || !(cue.fps>=0))
                    throw new InvalidDataException("Invalid motion material timing "+name);
                for(int j=0;j<props.Length;j++)
                {
                    string key=(string)row[props[j]];
                    if(!string.IsNullOrEmpty(key))cue.maps[j]=RawTexture(key);
                }
                bool found=false;
                foreach(var r in actors[slot].Root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    var materials=r.sharedMaterials;
                    for(int j=0;j<materials.Length;j++)
                    {
                        var mat=materials[j];
                        if(!mat || mat.name!=name)continue;
                        found=true;
                        if(!surfaces.TryGetValue(mat,out var surface))
                        {
                            surface=new MapSurface{material=mat,original=MapSurface.Props.Select(p=>mat.HasProperty(p)?mat.GetTexture(p):null).ToArray()};
                            surfaces.Add(mat,surface);mapSurfaces.Add(surface);
                        }
                        if(!surface.cues.Contains(cue))surface.cues.Add(cue);
                        if(surface.cues[0]!=cue)continue;
                        var mesh=r.sharedMesh;
                        int[] ids=mesh.GetIndices(j).Distinct().ToArray();
                        var uv=mesh.uv;
                        surface.parts.Add((mesh,ids,ids.Select(v=>uv[v]).ToArray()));
                    }
                }
                if(!found)throw new InvalidDataException($"Missing motion material {name} on actor {slot}");
            }
        }

        public void Evaluate(double seconds, bool physicsEnabled=true)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            if (!Camera) Camera = UnityEngine.Camera.main;

            using(SampleCost.Track(SamplePart.Actor))
            {
                activeSolvers.Clear();
                if(physicsEnabled && actors.Count>1 && maxWorkers>0)
                    foreach(var actor in actors)
                        if(actor.dynamics!=null && actor.Root.gameObject.activeSelf) activeSolvers.Add(actor.dynamics);
                bool grouped=activeSolvers.Count>1;
                if(grouped)
                {
                    using(SampleCost.Track(SamplePart.Dynamics))
                    using(SampleCost.Track(SamplePart.Advance))
                    try
                    {
                        foreach(var solver in activeSolvers)solver.Begin(seconds);
                        // Preserve every actor's own preroll and recovery ticks. No
                        // Transform is accessed off-thread or published before the barrier.
                        for(;;)
                        {
                            int last=activeSolvers.Count-1;
                            while(last>=0 && !activeSolvers[last].Pending)last--;
                            if(last<0)break;
                            for(int i=0;i<=last;i++)
                                if(activeSolvers[i].Pending)activeSolvers[i].RunStep(i<last && i<maxWorkers);
                            for(int i=0;i<last;i++)activeSolvers[i].Join();
                        }
                    }
                    catch
                    {
                        foreach(var solver in activeSolvers)solver.Abort();
                        throw;
                    }
                }
                foreach (var actor in actors) if (actor.Root.gameObject.activeSelf) actor.Sample(seconds,physicsEnabled,grouped);
            }
            using(SampleCost.Track(SamplePart.Surface))
                foreach(var surface in mapSurfaces)surface.Sample(seconds);
            using(SampleCost.Track(SamplePart.Props))
                foreach(var prop in props)prop.Sample(seconds,physicsEnabled);
        }
        public void Dispose()
        {
            for(int i=0;i<actors.Count;i++)actors[i].dynamics?.Close(i);
            activeSolvers.Clear();
            mapSurfaces.Clear();
            foreach(var prop in props)prop.Dispose();
            props.Clear();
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
            if(deferredBundle)
            {
                GenericDeferredFeature.BindVirtual(null,null);
                GenericStage.ReleaseBundle(deferredDigest);
            }
            deferredBundle=null;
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
        float[] ReadMotion(string key,int count)
        {
            var result=new float[count];
            using var file=File.OpenRead(Resolve(key));
            using var gz=key.EndsWith(".gz",StringComparison.OrdinalIgnoreCase)?new GZipStream(file,CompressionMode.Decompress):null;
            Stream input=gz==null?(Stream)file:gz;
            var block=new byte[65536];
            int bytes=checked(count*sizeof(float));
            for(int i=0;i<bytes;){
                int n=input.Read(block,0,Math.Min(block.Length,bytes-i));
                if(n<=0)throw new InvalidDataException("Motion stride and buffer size differ");
                Buffer.BlockCopy(block,0,result,i,n);i+=n;
            }
            if(input.ReadByte()!=-1)throw new InvalidDataException("Motion trailing data");
            return result;
        }
        JObject library;
        string textureRoot;
        Texture2D RawTexture(string id)
        {
            if(textures.TryGetValue(id,out var existing))return existing;
            var z=library["textures"][id]??throw new InvalidDataException("Unbound actor texture "+id);
            var map=Own(new Texture2D((int)z["width"],(int)z["height"],(TextureFormat)(int)z["format"],
                (int)z["mips"],(bool)z["linear"]));
            map.name=(string)z["name"];
            map.wrapModeU=(TextureWrapMode)(int)z["u"];map.wrapModeV=(TextureWrapMode)(int)z["v"];
            map.filterMode=(FilterMode)(int)z["filter"];
            map.LoadRawTextureData(File.ReadAllBytes(Path.Combine(textureRoot,(string)z["file"])));
            map.Apply(false,true);textures.Add(id,map);
            return map;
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
        AssetBundle deferredBundle;
        string deferredDigest;
        Material virtualComposite;
        Shader DeferredSurface(JToken data,JToken spec)
        {
            if(spec==null || (string)data["name"]!="Campus/Actor/VirtualEffect" ||
                (string)data["requiredComposite"]!="Hidden/VL/PostEffect/Virtual Effect" ||
                !new[]{"name","source","pathID","cab"}.All(k=>(string)data[k]==(string)spec[k]))
                throw new InvalidDataException("Mismatched deferred actor shader");
            string digest=(string)data["decodedSHA"], file=(string)data["bundle"];
            if(string.IsNullOrEmpty(digest) || digest.Length!=64 || file!=digest+".unity3d" || file!=Path.GetFileName(file))
                throw new InvalidDataException("Invalid deferred shader path");
            if(!deferredBundle)
            {
                byte[] raw=File.ReadAllBytes(Path.Combine(textureRoot,file));
                using(var sha=System.Security.Cryptography.SHA256.Create())
                    deferredDigest=BitConverter.ToString(sha.ComputeHash(raw)).Replace("-","").ToLowerInvariant();
                if(deferredDigest!=digest)throw new InvalidDataException("Deferred shader SHA mismatch");
                deferredBundle=GenericStage.AcquireBundle(raw,deferredDigest);
            }
            if(!deferredBundle || deferredDigest!=digest)throw new InvalidDataException("Missing or conflicting deferred shader bundle");
            var native=deferredBundle.LoadAsset<Shader>("CampusActorVirtualEffect");
            if(!native || native.name!=(string)data["name"] || !data["passes"].Any())
                throw new InvalidDataException("Missing native virtual surface");
            foreach(var p in data["passes"])
                if((bool)p["enabled"] && (!p["progVertex"].Any() || !p["progFragment"].Any()))
                    throw new InvalidDataException("Missing enabled virtual program");
            if(!virtualComposite)
            {
                var post=deferredBundle.LoadAsset<Shader>("CampusActorDefault");
                if(!post || post.name!=(string)data["requiredComposite"] || data["composite"]==null)
                    throw new InvalidDataException("Missing native Virtual Effect compositor");
                virtualComposite=Own(new Material(post));
                Debug.Log($"[VirtualShader] load pipeline={RenderPipelineManager.currentPipeline} passes={native.passCount}/{post.passCount}");
                GenericDeferredFeature.BindVirtual(native,virtualComposite,ValidateVirtual);
            }
            return native;
        }
        readonly List<(Material mat,JToken spec)> virtualChecks=new List<(Material,JToken)>();
        void ValidateVirtual()
        {
            foreach(var item in virtualChecks)
            {
                var native=item.mat.shader;
                var data=item.spec;
                if(!native || native.name!=(string)data["name"] || !native.isSupported || native.passCount!=data["passes"].Count())
                    throw new InvalidDataException($"Unsupported actor GBuffer shader {native?.name} pipeline={RenderPipelineManager.currentPipeline} passes={native?.passCount}/{data["passes"].Count()}");
                foreach(var p in data["passes"])
                {
                    int i=(int)p["index"];
                    string mode=(string)p["mode"];
                    if(i<0 || i>=native.passCount || !string.Equals(native.FindPassTagValue(i,new ShaderTagId("LightMode")).name,mode,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid virtual shader pass "+i+" "+mode);
                    item.mat.SetShaderPassEnabled(mode,(bool)p["enabled"]);
                }
                var names=data["composite"]["passes"].Values<string>().ToArray();
                if(!virtualComposite.shader.isSupported || virtualComposite.passCount!=names.Length)
                    throw new InvalidDataException("Virtual Effect pass count "+virtualComposite.passCount);
                for(int i=0;i<names.Length;i++)
                    if(!string.Equals(virtualComposite.GetPassName(i),names[i],StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Virtual Effect pass index "+i+" "+virtualComposite.GetPassName(i));
            }
            if(virtualChecks.Count==0)throw new InvalidDataException("No virtual materials");
            Debug.Log($"[VirtualShader] draw pipeline={RenderPipelineManager.currentPipeline} passes={virtualChecks[0].mat.passCount}/{virtualComposite.passCount} materials={virtualChecks.Count}");
            virtualChecks.Clear();
        }
        Material Surface(string key,JToken spec)
        {
            var source=library["materials"][key]??throw new InvalidDataException("Unbound actor material "+key);
            if((string)source["name"]!=(string)spec["name"])throw new InvalidDataException("Actor material identity "+key);
            var floats=(JObject)source["floats"];
            if((string)library["schema"]=="generic-live-prop/1" && floats["_ShaderType"]==null)
            {
                // The source material belongs to the venue pipeline even
                // when its renderer is skinned to a prop on a performer.
                var mode=(string)spec["shader"];
                string[] keys=source["flags"].Values<string>().ToArray();
                Material env;
                if(mode=="Environment/Default" && !keys.Contains("_SURFACE_TYPE_TRANSPARENT"))
                {
                    env=Own(GenericDeferredFeature.CreateMaterial((string)source["name"],keys,false,keys.Contains("_LOCAL_REFLECTION")));
                    var cfg=LiveSongConfig.Current;
                    if(cfg.sourceRasterWidth>0 && cfg.sourceRasterHeight>0)
                    {
                        env.SetVector("_GenericSourceRaster",new Vector4(cfg.sourceRasterWidth,cfg.sourceRasterHeight,0,0));
                        env.EnableKeyword("GENERIC_SOURCE_RASTER");
                    }
                }
                else if(mode=="Environment/CanvasEmission" && !keys.Contains("_SURFACE_TYPE_TRANSPARENT"))
                {
                    env=Own(new Material(Shader.Find("Hidden/GenericLive/Canvas")){name=(string)source["name"]});
                    if(keys.Contains("_ALPHATEST_ON"))env.EnableKeyword("_ALPHATEST_ON");
                }
                else throw new InvalidDataException("Unsupported prop material "+mode);
                if((int)source["rawQueue"]>=0)env.renderQueue=(int)source["rawQueue"];
                foreach(var f in floats.Properties())
                    if(env.HasProperty(f.Name) && f.Name!="_StencilRef")env.SetFloat(f.Name,(float)f.Value);
                foreach(var color in ((JObject)source["colors"]).Properties())
                    if(env.HasProperty(color.Name))
                    {
                        if(color.Name!="_EmissionColor" && color.Name.EndsWith("Color",StringComparison.Ordinal))
                            env.SetColor(color.Name,V4(color.Value));
                        else env.SetVector(color.Name,V4(color.Value));
                    }
                foreach(var map in ((JObject)source["maps"]).Properties())
                    if(env.HasProperty(map.Name))env.SetTexture(map.Name,RawTexture((string)map.Value));
                if(!env.GetTexture("_BaseMap"))throw new InvalidDataException("Missing prop base map "+key);
                Debug.Log($"[PropSurface] id={key} source={mode} shader={env.shader.name} queue={env.renderQueue}");
                return env;
            }
            int type=(int)floats["_ShaderType"];
            var deferred=source["deferredShader"];
            if(deferred==null && spec["deferredShader"]!=null)throw new InvalidDataException("Dropped deferred shader "+key);
            var target=deferred!=null ? DeferredSurface(deferred,spec["deferredShader"]) :
                type==4 ? Shader.Find("GenericLive/Actor/EyeIris") : shader;
            if(!target)throw new InvalidDataException("Missing actor shader type "+type);
            int queue=(int)source["queue"];
            var m=Own(new Material(target){name=(string)source["name"],renderQueue=queue<0?(int)spec["queue"]:queue});
            if(deferred!=null)
                virtualChecks.Add((m,deferred));
            foreach(var f in floats.Properties())
                if(m.HasProperty(f.Name) && f.Name!="_ActorIndex") m.SetFloat(f.Name,(float)f.Value);
            foreach(var c in ((JObject)source["colors"]).Properties())
                if(m.HasProperty(c.Name) && c.Name!="_LayerWeight")m.SetVector(c.Name,V4(c.Value));
            foreach(string flag in source["flags"].Values<string>())m.EnableKeyword(flag);
            foreach(var binding in ((JObject)source["maps"]).Properties())
                m.SetTexture(binding.Name,RawTexture((string)binding.Value));
            if(!m.GetTexture("_BaseMap") || (!m.IsKeywordEnabled("_SHADEMAP_OFF") && !m.GetTexture("_ShadeMap")))
                throw new InvalidDataException("Incomplete actor surface "+key);
            if(Application.isEditor)Debug.Log($"[CastMaterial] id={key} name={m.name} type={type} queue={m.renderQueue} flags={string.Join(",",m.shaderKeywords)} maps={((JObject)source["maps"]).Count}");
            return m;
        }

        sealed partial class Actor
        {
            public readonly Transform Root, Head;
            readonly Transform[] nodes;
            readonly int frames, stride;
            readonly double fps;
            readonly float[] motion;
            readonly HashSet<int> clipStarts;
            readonly Channel[] channels;
            readonly GenericHeadFrame headFrame;
            internal readonly GenericActorDynamics dynamics;
            SkinnedMeshRenderer face;
            int targets;
            struct Channel { public Transform bone; public int type; }

            readonly ActorProbe probe;
            public string Status => $"{Root.name} head={Head.position.ToString("F5")} blendShapes={targets} sum={Enumerable.Range(0,targets).Sum(i=>face.GetBlendShapeWeight(i)):R} dynamics={dynamics!=null} probe={probe?.Cell}";
            public Actor(GenericLiveCast cast, JObject data, Transform parent,JObject field)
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
                if(LiveSongConfig.Enabled && LiveSongConfig.Current.fixedStepRate>0 && data["segmentedTimeline"] is JObject route)
                {
                    var cuts=LiveSongConfig.Current.actorCuts?.SingleOrDefault(c=>c.motion==(string)data["motion"] && c.routeSHA==(string)route["routeSHA"]);
                    if(cuts?.first==null || cuts.first.Any(i=>i<1 || i>=frames))throw new InvalidDataException("Motion cut binding");
                    clipStarts=new HashSet<int>(cuts.first);
                }
                if(fps<=0 || frames<=0 || stride<=0)throw new InvalidDataException("Invalid motion shape");
                motion=cast.ReadMotion((string)data["motion"],checked(frames*stride));
                int width=3;
                channels=data["channels"].Select(row=>{
                    int k=(int)row[1], n=(int)row[2];
                    if ((k!=0 && k!=3 && k!=7) || n!=(k==3 ? 4 : 3)) throw new InvalidDataException("Invalid motion channel");
                    width+=n;
                    return new Channel { bone=nodes[(int)row[0]],type=k };
                }).ToArray();
                var surfaces = ((JObject)data["materials"]).Properties().ToDictionary(p=>p.Name,p=>cast.Surface(p.Name,p.Value));
                headFrame=new GenericHeadFrame(Head,surfaces.Values);
                var geometry=cast.Read((string)data["geometry"]);
                foreach (var part in data["parts"]) Attach(cast, part, geometry, surfaces, data);
                if (!face || width+targets!=stride) throw new InvalidDataException("Unmatched face channels");
                if(field!=null)probe=new ActorProbe(cast,field,Root);
                if (data["livePhysics"] != null)
                {
                    var pack=JObject.Parse(File.ReadAllText(cast.Resolve((string)data["livePhysics"])));
                    if ((string)pack["motion"] != ((string)data["motion"]).Split('.')[0]) throw new InvalidDataException("Physics motion mismatch");
                    dynamics=new GenericActorDynamics(pack,nodes,Root,SampleMotion);
                }
                Debug.Log($"[GenericCast] {Root.name} bones={nodes.Length} channels={channels.Length} face={targets} frames={frames} fps={fps} physics={dynamics!=null}");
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
            void Attach(GenericLiveCast cast,JToken part,byte[] geometry,Dictionary<string,Material> materials,JObject data)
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
                bool hasColors=(bool?)part["hasVertexColors"]??true;
                if(hasColors!=(part["packedColor"]!=null) || (hasColors && (int)part["packedColor"][1]!=count*4))
                    throw new InvalidDataException("Vertex color stream mismatch");
                int colors=hasColors?(int)part["packedColor"][0]:0;
                for (int i=0; i<count; i++)
                {
                    v[i]=Vector(p,i*3);n[i]=Vector(normals,i*3);
                    uv[i]=new Vector2(coords[2*i],coords[2*i+1]);
                    int k=4*i, o=colors+k;
                    if (tangent!=null) tangents[i]=new Vector4(tangent[k],tangent[k+1],tangent[k+2],tangent[k+3]);
                    if(hasColors)c[i]=new Color32(geometry[o],geometry[o+1],geometry[o+2],geometry[o+3]);
                    weights[i]=new BoneWeight { boneIndex0=(int)indices[k],boneIndex1=(int)indices[k+1],
                        boneIndex2=(int)indices[k+2],boneIndex3=(int)indices[k+3],
                        weight0=values[k],weight1=values[k+1],weight2=values[k+2],weight3=values[k+3] };
                }
                mesh.vertices=v;mesh.normals=n;mesh.uv=uv;if(hasColors)mesh.colors32=c;mesh.boneWeights=weights;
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

            double PoseFrame(double time)
            {
                double frame=Math.Min(frames-1,Math.Max(0,time*fps));
                if(clipStarts==null)return frame;
                double nearest=Math.Round(frame);
                if(time==nearest/fps)return nearest;
                // This source has no next pose in the outgoing clip. Hold its last
                // pose until the exact entry tick of the next clip, including face.
                int first=(int)frame;
                return clipStarts.Contains(first+1) ? first : frame;
            }
            double SampleMotion(double time)
            {
                double frame=PoseFrame(time);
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
                return clipStarts==null ? time : frame/fps;
            }
            public void Sample(double t,bool physics,bool grouped)
            {
                using(SampleCost.Track(SamplePart.Dynamics)){
                    if(grouped && dynamics!=null) dynamics.Publish(t);
                    else if(dynamics!=null) dynamics.Evaluate(t,physics);
                    else SampleMotion(t);
                }
                using(SampleCost.Track(SamplePart.Probe))probe?.Upload(Head.position);
                using var faceTime=SampleCost.Track(SamplePart.Face);
                double frame=PoseFrame(t);
                int first=(int)frame, a=(first+1)*stride-targets, b=(Math.Min(first+1,frames-1)+1)*stride-targets;
                if(clipStarts!=null && (clipStarts.Contains(first) || clipStarts.Contains(first+1)))
                    Debug.Log(FormattableString.Invariant($"[ActorCut] actor={Root.name} time={t:R} pose={frame:R} root={Root.localPosition.ToString("F5")}"));
                float fraction=(float)(frame-first);
                for(int i=0;i<targets;i++)
                {
                    float percent=Mathf.LerpUnclamped(motion[a+i],motion[b+i],fraction);
                    face.SetBlendShapeWeight(i,percent*.01f>=.001f ? percent : 0f);
                }
                headFrame.Apply();
            }
        }
    }
}
#endif
