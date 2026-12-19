#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TrueLive.All001;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Video;
using Obj=UnityEngine.Object;

// A catalog is one self-contained performance. All paths below are resolved relative
// to its directory. Its matrices and winding are already expressed in Unity space.
public sealed partial class CatalogVenue : IDisposable
{
    readonly string folder;
    readonly List<Obj> owned=new List<Obj>();
    readonly Dictionary<string,Texture> images=new Dictionary<string,Texture>();
    readonly Dictionary<string,Mesh> meshes=new Dictionary<string,Mesh>();
    readonly Dictionary<string,Material> surfaces=new Dictionary<string,Material>();
    readonly Dictionary<int,Transform> equipment=new Dictionary<int,Transform>();
    readonly Dictionary<int,Transform> scenery=new Dictionary<int,Transform>();
    readonly Dictionary<string,Transform> fxNodes=new Dictionary<string,Transform>();
    readonly List<ScenicTrack> tracks=new List<ScenicTrack>();
    readonly List<TintKey> tintKeys=new List<TintKey>();
    readonly List<Material> screens=new List<Material>();
    readonly GameObject root;
    readonly Shader surfaceShader;
    float[] irradiance;
    Texture2D baked;
    VideoPlayer monitor;
    internal Transform head,hips;
    bool disposed;
    public int Renderers {get;private set;}
    public int ActiveLamps {get;private set;}
    public int ActiveBeams {get;private set;}
    public void SetActor(Transform head,Transform hips){this.head=head;this.hips=hips;}
    string FileFor(string file)
    {
        if(string.IsNullOrEmpty(file))throw new InvalidDataException("Missing catalog asset name");
        string full=Path.GetFullPath(Path.Combine(folder,file));
        if(!full.StartsWith(folder,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Asset outside song directory");
        return full;
    }
    T Own<T>(T x)where T:Obj {owned.Add(x);return x;}
    static int I(JToken v,int fallback=0)=>v==null||v.Type==JTokenType.Null?fallback:(int)v;
    static float F(JToken v,float fallback=0)=>v==null||v.Type==JTokenType.Null?fallback:(float)v;
    static bool Has(JToken v)=>v!=null&&v.Type!=JTokenType.Null;
    static Vector3 V(JToken p)=>new Vector3((float)p[0],(float)p[1],(float)p[2]);
    static Quaternion Q(JToken q)=>new Quaternion((float)q[0],(float)q[1],(float)q[2],(float)q[3]).normalized;
    static Vector4 Four(JToken p,float w=1)=>new Vector4((float)p[0],(float)p[1],(float)p[2],p.Count()>3?(float)p[3]:w);
    static Vector3 V(System.Numerics.Vector3 x)=>new Vector3(x.X,x.Y,x.Z);
    static Quaternion Q(System.Numerics.Quaternion x)=>new Quaternion(x.X,x.Y,x.Z,x.W);
    static System.Numerics.Vector3 World(Transform t)
    {
        Vector3 p=t?t.position:Vector3.zero;
        return new System.Numerics.Vector3(p.x,p.y,p.z);
    }
    Transform Child(string name,Transform parent=null)
    {
        var t=new GameObject(name).transform;
        t.SetParent(parent?parent:root.transform,false);
        return t;
    }
    static Matrix4x4 Matrix(JToken arr)
    {
        var m=new Matrix4x4();
        for(int i=0;i<16;i++)m[i]=(float)arr[i];
        return m;
    }
    static void Place(Transform t,Matrix4x4 m)
    {
        Vector3 forward=m.GetColumn(2),up=m.GetColumn(1),right=m.GetColumn(0);
        float handedness=m.determinant<0?-1:1;
        t.localPosition=m.GetColumn(3);
        t.localScale=new Vector3(handedness*right.magnitude,up.magnitude,forward.magnitude);
        if(forward.sqrMagnitude>0&&up.sqrMagnitude>0)t.localRotation=Quaternion.LookRotation(forward,up);
    }
    Texture2D Image(string filename,bool linear=false)
    {
        if(string.IsNullOrEmpty(filename))return null;
        if(filename.EndsWith(".webp",StringComparison.OrdinalIgnoreCase))filename=Path.ChangeExtension(filename,".png");
        string key=filename+"#"+linear;
        if(images.TryGetValue(key,out var cached))return (Texture2D)cached;
        var img=Own(new Texture2D(2,2,TextureFormat.RGBA32,true,linear));
        if(!img.LoadImage(File.ReadAllBytes(FileFor(filename)),true))throw new InvalidDataException(filename);
        img.wrapMode=TextureWrapMode.Repeat;images.Add(key,img);
        return img;
    }
    Texture Raw(JToken info,bool cube=false)
    {
        if(!Has(info))return null;
        string file=(string)(info["file"]??info["bc6h"]??info["data"]);
        if(string.IsNullOrEmpty(file))return null;
        if(images.TryGetValue(file,out var cached))return cached;
        byte[] bytes=File.ReadAllBytes(FileFor(file));
        int w=(int)info["size"][0],h=(int)info["size"][1],levels=I(info["levels"],1);
        var fmt=(TextureFormat)I(info["format"],Has(info["bc6h"])?(int)TextureFormat.BC6H:(int)TextureFormat.RGBA32);
        Texture result;
        if(cube)
        {
            var map=Own(new Cubemap(w,fmt,levels));
            int offset=0;
            for(int f=0;f<6;f++)for(int mip=0;mip<levels;mip++)
            {
                int side=Math.Max(1,w>>mip);
                map.SetPixelData(bytes,mip,(CubemapFace)f,offset);
                offset+=fmt==TextureFormat.BC6H||fmt==TextureFormat.BC7?((side+3)/4)*((side+3)/4)*16:side*side*4;
            }
            if(offset!=bytes.Length)throw new InvalidDataException("Invalid cubemap "+file);
            map.Apply(false,true);result=map;
        }
        else
        {
            var map=Own(new Texture2D(w,h,fmt,levels,!((bool?)info["srgb"]??false)));
            map.LoadRawTextureData(bytes);map.Apply(false,true);result=map;
        }
        result.name=file;result.filterMode=FilterMode.Trilinear;
        images.Add(file,result);return result;
    }
    static float[] Floats(byte[] bytes,int start,int count)
    {
        var a=new float[count];Buffer.BlockCopy(bytes,start,a,0,checked(count*4));return a;
    }
    static int[] Indices(byte[] bytes,int start,int count)
    {
        var a=new int[count];Buffer.BlockCopy(bytes,start,a,0,checked(count*4));return a;
    }
    static Vector3[] Vec3(byte[] bytes,JToken obj)
    {
        var a=Floats(bytes,(int)obj[0],(int)obj[1]);
        var v=new Vector3[a.Length/3];
        for(int i=0;i<v.Length;i++)v[i]=new Vector3(a[3*i],a[3*i+1],a[3*i+2]);
        return v;
    }
    static Vector2[] Vec2(byte[] bytes,JToken obj)
    {
        var a=Floats(bytes,(int)obj[0],(int)obj[1]);
        var v=new Vector2[a.Length/2];
        for(int i=0;i<v.Length;i++)v[i]=new Vector2(a[2*i],a[2*i+1]);
        return v;
    }
    Mesh Geometry(byte[] data,JToken v)
    {
        var mesh=Own(new Mesh{name=(string)v["name"],indexFormat=IndexFormat.UInt32});
        mesh.vertices=Vec3(data,v["position"]);mesh.uv=Vec2(data,v["uv"]);
        if(Has(v["normal"]))mesh.normals=Vec3(data,v["normal"]);
        if(Has(v["uv1"]))mesh.uv2=Vec2(data,v["uv1"]);
        int slot=0;
        mesh.subMeshCount=v["groups"].Count();
        foreach(var group in v["groups"])mesh.SetTriangles(Indices(data,(int)group[0],(int)group[1]),slot++,false);
        mesh.RecalculateBounds();
        if(!Has(v["normal"]))mesh.RecalculateNormals();
        mesh.RecalculateTangents();
        return mesh;
    }
    Material Surface(JToken desc,JToken native,JToken probe)
    {
        var m=Own(new Material(surfaceShader){name=(string)desc["name"]??"Catalog surface"});
        var map=Has(desc["baseBC7"])?Raw(desc["baseBC7"]):Image((string)desc["map"]);
        if(map)m.SetTexture("_BaseMap",map);
        if(Has(desc["color"]))m.SetVector("_BaseColor",Four(desc["color"]));
        var scale=desc["scale"]??desc["uvScale"];var offset=desc["offset"]??desc["uvOffset"];
        if(Has(scale))m.SetVector("_Mapping",new Vector4(F(scale[0]),F(scale[1]),F(offset[0]),F(offset[1])));
        m.SetFloat("_Cull",F(desc["cull"],2));m.SetFloat("_Cutoff",F(desc["cutoff"]));
        if(Has(desc["blend"]))
        {
            m.SetInt("_Dst",(int)BlendMode.OneMinusSrcAlpha);
            m.SetInt("_Write",(bool?)desc["blend"]["depthWrite"]==true?1:0);
            m.renderQueue=(int)RenderQueue.Transparent;
        }
        if(Has(native))
        {
            if(Has(native["scale"]))m.SetVector("_Definition",Four(native["scale"]));
            if(Has(native["emission"]))m.SetVector("_Emission",Four(native["emission"],F(native["albedo"])));
            if(Has(native["definition"]))m.SetTexture("_DefMap",Raw(native["definition"]));
            if(Has(native["bump"]))
            {
                m.SetTexture("_Bump",Raw(native["bump"]));
                m.SetFloat("_NormalScale",F(native["bumpScale"],1));
            }
        }
        var cube=Has(native)&&Has(native["cube"])?native["cube"]:probe;
        if(Has(cube))
        {
            m.SetTexture("_Reflection",Raw(cube,true));
            m.SetFloat("_ProbePower",F(cube["intensity"],1));
        }
        if((string)desc["shader"]=="Environment/CanvasMonitor")screens.Add(m);
        if((string)desc["shader"]=="Environment/MobPenlight")m.SetFloat("_Unlit",1);
        return m;
    }
    void BindIrradiance(Renderer r,JToken item)
    {
        var props=new MaterialPropertyBlock();
        uint mask=r.renderingLayerMask;
        props.SetVector("_LayerPair",new Vector4(mask&65535,mask>>16,0,0));
        if(baked&&Has(item["lightmapST"]))
        {
            props.SetTexture("_Bake",baked);props.SetVector("_BakeST",Four(item["lightmapST"]));props.SetFloat("_IndirectMode",1);
        }
        else if(irradiance!=null&&Has(item["probeRow"]))
        {
            int offset=28*(int)item["probeRow"];
            for(int i=0;i<7;i++,offset+=4)props.SetVector("_Packed"+i,new Vector4(irradiance[offset],irradiance[offset+1],irradiance[offset+2],irradiance[offset+3]));
            props.SetFloat("_IndirectMode",2);
        }
        r.SetPropertyBlock(props);
    }
    void Nodes(JToken data,Dictionary<int,Transform> dest)
    {
        if(!(data is JObject nodes))return;
        foreach(var pair in nodes.Properties())
        {
            var n=pair.Value;
            var t=Child((string)n["name"]??pair.Name);
            t.localPosition=V(n["p"]);t.localRotation=Q(n["q"]);t.localScale=V(n["s"]);
            dest.Add(int.Parse(pair.Name),t);
        }
        foreach(var pair in nodes.Properties())
            if(dest.TryGetValue(I(pair.Value["parent"]),out var parent))
                dest[int.Parse(pair.Name)].SetParent(parent,false);
    }
    sealed class ScenicTrack
    {
        public Transform node;
        public float[] data;
        public int attr,offset,count,stride;
        public float fps;
        public string order;
        Vector3 At(int i)=>new Vector3(data[i],data[i+1],data[i+2]);
        public void Sample(double t)
        {
            double f=Math.Max(0,Math.Min(count-1,t*fps));int i=(int)f;
            int a=offset+i*stride,b=i+1<count?a+stride:a;
            Vector3 v=Vector3.LerpUnclamped(At(a),At(b),(float)(f-i));
            if(attr==1)node.localPosition=v;
            else if(attr==3)node.localScale=v;
            else if(attr==4)
            {
                Quaternion q=Quaternion.identity;
                foreach(char axis in order)
                    q*=axis=='X'?Quaternion.AngleAxis(v.x,Vector3.right):axis=='Y'?Quaternion.AngleAxis(v.y,Vector3.up):Quaternion.AngleAxis(v.z,Vector3.forward);
                node.localRotation=q;
            }
        }
    }
    void Motion(JToken spec)
    {
        if(!Has(spec))return;
        Nodes(spec["nodes"],scenery);
        if(!Has(spec["data"]))return;
        var buf=File.ReadAllBytes(FileFor((string)spec["data"]));
        var values=Floats(buf,0,buf.Length/4);
        foreach(var clip in spec["clips"])foreach(var ch in clip["channels"])
            tracks.Add(new ScenicTrack{node=scenery[(int)ch[0]],data=values,attr=(int)ch[1],offset=(int)clip["offset"]+(int)ch[2],
                stride=(int)clip["stride"],count=(int)clip["count"],fps=(float)clip["fps"],order=(string)ch[3]??"YXZ"});
    }
    sealed class TintKey
    {
        public double start,end;
        public float priority,mixIn,mixOut;
        public Vector3 color;
    }
    void PrepareTint(JToken bakedLight)
    {
        if(!Has(bakedLight?["tracks"]))return;
        foreach(var track in bakedLight["tracks"])foreach(var c in track["clips"])
        {
            var v=c["values"];
            if(!Has(v?["colorR"]))continue;
            tintKeys.Add(new TintKey{start=(double)c["start"],end=(double)c["end"],priority=F(c["priority"]),
                mixIn=F(c["mixIn"]),mixOut=F(c["mixOut"]),color=F(v["intensity"],1)*new Vector3(F(v["colorR"]),F(v["colorG"]),F(v["colorB"]))});
        }
        tintKeys.Sort((a,b)=>a.priority.CompareTo(b.priority));
    }
    void Monitor(JToken spec)
    {
        if(!Has(spec?["media"])||screens.Count==0)return;
        var video=Child("Stage monitor").gameObject.AddComponent<VideoPlayer>();
        monitor=video;video.playOnAwake=false;video.source=VideoSource.Url;video.url=FileFor((string)spec["media"]);
        video.audioOutputMode=VideoAudioOutputMode.None;video.renderMode=VideoRenderMode.APIOnly;
        video.isLooping=(bool?)spec["loop"]??false;video.skipOnDrop=true;video.timeReference=VideoTimeReference.ExternalTime;
        var atlas=spec["atlas"];var rect=spec["rect"];var led=spec["led"];
        foreach(var m in screens)
        {
            m.SetFloat("_Monitor",1);m.SetTexture("_BaseMap",Texture2D.blackTexture);
            if(Has(rect)&&Has(atlas))m.SetVector("_VideoST",new Vector4(F(atlas[0])/F(rect[2]),F(atlas[1])/F(rect[3]),-F(rect[0])/F(rect[2]),-F(rect[1])/F(rect[3])));
            if(Has(led))
            {
                m.SetTexture("_Led",Raw(led));m.SetVector("_LedGain",Four(led["gain"]));
                m.SetVector("_LedST",new Vector4(F(atlas[0])*F(led["scale"]),F(atlas[1])*F(led["scale"]),0,0));
            }
        }
        video.Prepare();
    }
    public CatalogVenue(string programDir,string stagePath)
    {
        folder=Path.GetFullPath(programDir).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
        root=new GameObject("Catalog venue");root.SetActive(false);
        try
        {
            var doc=JObject.Parse(File.ReadAllText(FileFor(stagePath)));
            var campus=doc["campus"];var eq=doc["equipment"];
            surfaceShader=Resources.Load<Shader>("CatalogSurface");
            if(!surfaceShader)throw new InvalidDataException("Missing CatalogSurface");
            if(Has(campus?["probes"]))
            {
                var data=File.ReadAllBytes(FileFor((string)campus["probes"]));
                irradiance=Floats(data,0,data.Length/4);
            }
            if(Has(doc["lightmap"]?["bc6h"]))baked=(Texture2D)Raw(doc["lightmap"]);
            if(Has(eq))Nodes(eq["nodes"],equipment);
            Motion(doc["sceneryMotion"]);
            PrepareTint(doc["bakedLight"]);
            var bytes=File.ReadAllBytes(FileFor((string)doc["geometry"]));
            foreach(var pair in ((JObject)doc["meshes"]).Properties())meshes.Add(pair.Name,Geometry(bytes,pair.Value));
            foreach(var pair in ((JObject)doc["materials"]).Properties())
                surfaces.Add(pair.Name,Surface(pair.Value,campus?["surfaces"]?[pair.Name],campus?["probe"]));
            foreach(var item in doc["instances"])
            {
                var mesh=meshes[(string)item["mesh"]];
                Transform t;
                if(!equipment.TryGetValue(I(item["equipmentNode"],-1),out t)&&!scenery.TryGetValue(I(item["motionNode"],-1),out t))
                {
                    t=Child(mesh.name);Place(t,Matrix(item["matrix"]));
                }
                if(t.GetComponent<Renderer>())t=Child(mesh.name,t);
                t.gameObject.AddComponent<MeshFilter>().sharedMesh=mesh;
                var r=t.gameObject.AddComponent<MeshRenderer>();
                r.sharedMaterials=item["materials"].Select(x=>surfaces[(string)x]).ToArray();
                r.shadowCastingMode=ShadowCastingMode.Off;r.lightProbeUsage=LightProbeUsage.Off;
                r.renderingLayerMask=(uint?)item["lightMask"]??1u;
                BindIrradiance(r,item);
                MatchActivation(doc["vfx"],item,t);
                Renderers++;
            }
            root.SetActive(true);
            Monitor(doc["monitor"]);
            BuildLights(eq,campus);
            InitFlares(doc);
            BuildPerformance(doc);
            Debug.Log($"[CatalogVenue] renderers={Renderers} meshes={meshes.Count} materials={surfaces.Count} equipment={equipment.Count} motion={tracks.Count}");
        }
        catch{Dispose();throw;}
    }
    public void Sample(double seconds,Camera camera,LiveConsoleEffects effects)
    {
        if(disposed)return;
        foreach(var track in tracks)track.Sample(seconds);
        Vector3 rgb=Vector3.one;
        foreach(var key in tintKeys)
        {
            if(seconds<key.start||seconds>=key.end)continue;
            float weight=1;
            if(key.mixIn>0)weight=Math.Min(weight,(float)(seconds-key.start)/key.mixIn);
            if(key.mixOut>0)weight=Math.Min(weight,(float)(key.end-seconds)/key.mixOut);
            rgb=Vector3.Lerp(rgb,key.color,Mathf.SmoothStep(0,1,weight));
        }
        Shader.SetGlobalVector("_CatalogIndirect",rgb);
        if(monitor)
        {
            monitor.externalReferenceTime=Math.Max(0,seconds);
            if(monitor.isPrepared)
            {
                if(!monitor.isPlaying)monitor.Play();
                if(monitor.texture)foreach(var m in screens)if(m.GetTexture("_BaseMap")!=monitor.texture)m.SetTexture("_BaseMap",monitor.texture);
            }
        }
        SampleLights(seconds,camera,effects);
        UpdateFlares(seconds,camera,effects);
        SamplePerformance(seconds,camera,effects);
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        DisposeFlares();
        if(monitor)monitor.Stop();
        if(root){root.SetActive(false);Obj.Destroy(root);}
        performance?.Dispose();
        foreach(var item in owned)if(item)Obj.Destroy(item);
        owned.Clear();
    }
}

#endif
