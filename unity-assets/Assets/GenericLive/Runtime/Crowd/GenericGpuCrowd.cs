using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

// Stage 6 data is already in Unity world coordinates. No handedness flip.
// The track-based rig uses the identical draw path and a normalized JSON sidecar.
public sealed partial class GenericGpuCrowd : IDisposable
{
#pragma warning disable 0649
    [Serializable] sealed class Catalog { public Entry[] programs; }
    [Serializable] sealed class Entry { public string id, stage; }
    [Serializable] sealed class Stage { public Spec crowd; }
    [Serializable] sealed class Rig { public int bones,lanes; public int[] palette; public string normals; }
    [Serializable] sealed class Part
    {
        public int[] position,normal,uv,indices,bone,weights,red,glow,penKind,penWidth,penSlot;
        public string map,cutoutMap;
        public float[] baseColor;
        public float emission,cutoff;
    }
    [Serializable] sealed class Spec
    {
        public string format,data,penAssignments;
        public int count,frames,headerStride;
        public float fps,bpm;
        public int[] seats,meta,slots,header,maskStarts,masks;
        public Part[] body,pen;
        public Rig rig;
        public float[] boundingMin,shaFlat;
        public TrackData timeline;
    }
    [Serializable] sealed class Slot
    {
        public string name,sha256;
        public float[] vertexPositions,vertexNormals;
        public int width,height,format,mips,space,length;
    }
    [Serializable] sealed class RawMaps { public Slot[] crowdMeshData,penlightMeshData; }
#pragma warning restore 0649
    struct Instance
    {
        public Vector4 pos,data,grip;
        public int Index => (int)grip.w;
    }
    sealed class Batch
    {
        public Mesh mesh;
        public Material material;
        public GraphicsBuffer buffer;
        public Instance[] source,visible;
        public int count;
        public bool prop;
        public void Filter(bool[] gate)
        {
            count=0;
            foreach(var a in source) if(gate[a.Index]) visible[count++]=a;
            if(count>0) buffer.SetData(visible,0,0,count);
        }
    }
    void DrawGeometry(CommandBuffer cmd,Camera view,bool depthId)
    {
        if(disposed || !Visible || !GenericDeferredFeature.IsView(view,cam) ||
           (CanDraw!=null && !CanDraw())) return;
#if !UNITY_EDITOR
        GpuCost.Begin(cmd,"Crowd");
#endif
        cmd.SetGlobalVector("_UgcAim",aim);
        cmd.SetGlobalVectorArray("_UgcSH",sh);
        cmd.SetGlobalVectorArray("_UgcColor",colors);
        foreach(var b in batches)
            if(b.count>0) cmd.DrawMeshInstancedProcedural(b.mesh,0,b.material,depthId?1:0,b.count);
#if !UNITY_EDITOR
        GpuCost.End(cmd,"Crowd");
#endif
        if(!depthId)
        {
            Draws++;
            OnDraw?.Invoke();
        }
    }
    readonly List<Batch> batches=new List<Batch>();
    readonly Dictionary<string,Texture2D> maps=new Dictionary<string,Texture2D>();
    readonly Vector4[] colors=new Vector4[8], sh=new Vector4[3], hands=new Vector4[64], slots=new Vector4[18];
    readonly Dictionary<string,Motion> motions=new Dictionary<string,Motion>();
    GraphicsBuffer boneBuffer,slotBuffer,handBuffer;
    Vector4[] rows;
    bool[] bodyGate,penGate;
    Vector4 aim;
    Camera cam;
    Spec spec;
    string root,rawRoot;
    byte[] data;
    Shader shader;
    bool disposed;
    double lastTime=double.NaN;
    bool lastAnimated;
    int lastRun=-1;
    bool lastHoles;
    public bool Visible { get; set; } = true;
    public bool Animated { get; set; } = true;
    public Color Bake { get; set; } = Color.white;
    public Func<bool> CanDraw;
    public Action OnDraw;
    public int SeatCount => spec.count;
    public int Bones => spec.rig.bones;
    public int Frame { get; private set; } = -1;
    public int Bodies { get; private set; }
    public int Props { get; private set; }
    public int Draws { get; private set; }
    public string Status => $"GPU rig={Bones} lanes={spec.rig.lanes} bpm={spec.bpm} seats={SeatCount} frame={Frame} bodies={Bodies} props={Props} passes={Draws}";

    static string Safe(string dir,string file)
    {
        if(string.IsNullOrEmpty(file) || Path.GetFileName(file)!=file || file=="." || file=="..")
            throw new InvalidDataException("Invalid crowd asset path");
        return Path.Combine(dir,file);
    }
    static void Check(bool valid,string what)
    {
        if(!valid) throw new InvalidDataException("Crowd: "+what);
    }
    static byte[] ReadVerified(string path,string hash)
    {
        var bytes=File.ReadAllBytes(path);
        if(hash?.Length==64)
            using(var h=SHA256.Create())
                Check(string.Equals(BitConverter.ToString(h.ComputeHash(bytes)).Replace("-",""),hash,StringComparison.OrdinalIgnoreCase),path);
        return bytes;
    }
    byte[] Read(string file) => ReadVerified(Safe(root,file),Path.GetFileNameWithoutExtension(file));
    public static GenericGpuCrowd Open(Camera camera,string programDir,string programId,string crowdTextures=null)
    {
        var catalog=JsonUtility.FromJson<Catalog>(File.ReadAllText(Path.Combine(programDir,"catalog.json")));
        var entry=Array.Find(catalog.programs,e=>e.id==programId);
        Check(entry!=null,"missing program "+programId);
        if(string.IsNullOrEmpty(entry.stage))return null;
        var path=Safe(programDir,entry.stage);
        var sidecar=Path.ChangeExtension(path,".crowd.json");
        Spec s;
        if(File.Exists(sidecar))s=JsonUtility.FromJson<Spec>(File.ReadAllText(sidecar));
        else
        {
            var json=File.ReadAllText(path);
            s=JsonUtility.FromJson<Stage>(json).crowd;
            if(s==null || s.count==0)return null;
            Check(s.format=="stage6","track-based rigs require prepare_crowd.py during export");
            // JsonUtility cannot deserialize nested numeric arrays. Flatten just the three SH rows.
            int start=json.IndexOf("\"ambientProbe\"",json.IndexOf("\"crowd\"",StringComparison.Ordinal),StringComparison.Ordinal);
            if(start>=0)
            {
                var m=Regex.Match(json.Substring(start),@"""sha""\s*:\s*\[\s*\[([^\]]+)\]\s*,\s*\[([^\]]+)\]\s*,\s*\[([^\]]+)\]\s*\]");
                if(m.Success)
                    s.shaFlat=Array.ConvertAll((m.Groups[1].Value+","+m.Groups[2].Value+","+m.Groups[3].Value).Split(','),
                        x=>float.Parse(x,System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        // JsonUtility may materialize a missing serializable child as an empty object.
        // The ABI tag is authoritative even when the source JSON has no timeline field.
        if(s.format=="stage6")s.timeline=null;
        else Check(s.format=="tracks" && s.timeline?.flags?.Length==2,"unknown rig ABI");
        var result=new GenericGpuCrowd { cam=camera,root=programDir,spec=s,rawRoot=crowdTextures };
        try { result.Initialize();return result; }
        catch { result.Dispose();throw; }
    }
    static void View(byte[] payload,int[] span,int size,int count)
    {
        Check(span?.Length==2 && span[0]>=0 && span[1]==count && count>=0 && span[0]+(long)size*count<=payload.Length,"binary view");
    }
    static float[] Floats(byte[] bytes,int[] span,int count)
    {
        View(bytes,span,4,count);
        var a=new float[count];Buffer.BlockCopy(bytes,span[0],a,0,count*4);return a;
    }
    static Vector4 Row(byte[] bytes,int off) => new Vector4(BitConverter.ToSingle(bytes,off),BitConverter.ToSingle(bytes,off+4),BitConverter.ToSingle(bytes,off+8),BitConverter.ToSingle(bytes,off+12));
    static Vector4 Vec(float[] a,int off) => new Vector4(a[off],a[off+1],a[off+2],a[off+3]);
    void Initialize()
    {
        Check(cam && spec.rig?.lanes==8 && Bones>0 && spec.count>0 && spec.body?.Length>0,"seat or rig metadata");
        shader=Resources.Load<Shader>("GenericGpuCrowd");
        if(!shader || !shader.isSupported || !SystemInfo.supportsInstancing)throw new NotSupportedException("Crowd GPU shader / instancing");
        data=Read(spec.data);
        rows=new Vector4[Bones*spec.rig.lanes*3];
        bodyGate=new bool[SeatCount];penGate=new bool[SeatCount];
#if !UNITY_EDITOR
        boneBuffer=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Structured,rows.Length,16));
#else
        boneBuffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,rows.Length,16);
#endif
#if !UNITY_EDITOR
        slotBuffer=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Structured,slots.Length,16));
#else
        slotBuffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,slots.Length,16);
#endif
#if !UNITY_EDITOR
        handBuffer=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Structured,hands.Length,16));
#else
        handBuffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,hands.Length,16);
#endif
        if(spec.shaFlat?.Length==12)for(int i=0;i<3;++i)sh[i]=Vec(spec.shaFlat,4*i);
        var normals=string.IsNullOrEmpty(spec.rig.normals)?data:Read(spec.rig.normals);
        RawMaps raw=null;
        if(!string.IsNullOrEmpty(rawRoot) && spec.timeline==null)
        {
            raw=JsonUtility.FromJson<RawMaps>(File.ReadAllText(Path.Combine(rawRoot,"textures.json")));
            Check(raw.crowdMeshData.Length==spec.body.Length && raw.penlightMeshData.Length==spec.pen.Length,"BC texture slots");
        }
        var lists=new List<Instance>[spec.body.Length+(spec.pen?.Length??0)];
        for(int i=0;i<lists.Length;++i)lists[i]=new List<Instance>();
        if(spec.timeline==null)InitFrames(lists);
        else InitTracks(lists);
        slotBuffer.SetData(slots);
        handBuffer.SetData(hands);
        for(int i=0;i<lists.Length;++i)
        {
            if(lists[i].Count==0)continue;
            int k=i-spec.body.Length;
            int mode=k<0?(spec.timeline==null?0:3):k+1;
            BuildBatch(lists[i].ToArray(),k<0?spec.body[i]:spec.pen[k],mode,normals,
                raw==null?null:(k<0?raw.crowdMeshData[i]:raw.penlightMeshData[k]));
        }
        Apply(0);
        GenericDeferredFeature.DrawProceduralGeometry+=DrawGeometry;
        Debug.Log("[Crowd] GBuffer + DepthID "+Status+" authoredPenNormals="+(raw?.penlightMeshData?[0]?.vertexNormals?.Length>0));
    }
    void InitFrames(List<Instance>[] lists)
    {
        var s=spec;
        Check(s.fps>0 && s.frames>0 && s.headerStride==1176 && s.pen.Length==2 && s.maskStarts[0]==0,"frame layout");
        View(data,s.header,1,s.frames*s.headerStride);
        View(data,s.meta,1,s.count*16);
        View(data,s.seats,4,s.count*4);
        View(data,s.masks,1,s.count*s.maskStarts.Length);
        View(data,s.rig.palette,4,s.frames*rows.Length*4);
        var a=Read(s.penAssignments);
        Check(a.Length==s.count,"assignment count");
        var m=Floats(data,s.slots,96);
        for(int i=0;i<6;++i)for(int j=0;j<3;++j)
        {
            int x=i*16+j;
            slots[3*i+j]=new Vector4(m[x],m[x+4],m[x+8],m[x+12]);
        }
        for(int i=0;i<s.count;++i)
        {
            // UpdatePerson stores (flags >> 20) & 7 in person bits 0..2 and
            // (flags >> 16) & 7 in bits 15..17. The first selects both the
            // body palette and the pair of hand matrices. Colors are independent.
            int o=s.meta[0]+i*16,colorSlot=data[o+4],model=data[o+5],amount=a[i]>>4;
            Check(model<s.body.Length && model<s.rig.lanes && colorSlot<colors.Length && amount<=2 && (a[i]&3)!=0,"seat assignment");
            var pos=Row(data,s.seats[0]+i*16);
            pos.w=Mathf.Floor(pos.w*1000)*0.001f;
            var item=new Instance {pos=pos,data=new Vector4(model,BitConverter.ToSingle(data,o),a[i],colorSlot),grip=new Vector4(0,0,0,i)};
            lists[model].Add(item);
            for(int hand=0;hand<2;++hand)
            {
                int kind=(a[i]>>(2*hand))&3;
                if(kind==0)continue;
                Check(kind<=2 && (kind!=2 || amount==0),"star must use the single slot");
                for(int j=0;j<=amount;++j)
                {
                    int offset=hand==0?j:amount-j+(amount==2?1:0);
                    item.grip=new Vector4(model*2+hand,amount*(amount+1)/2+j,offset,i);
                    lists[s.body.Length+kind-1].Add(item);
                }
            }
        }
    }
    Texture2D Map(string file,Slot raw)
    {
        if(string.IsNullOrEmpty(file))return Texture2D.whiteTexture;
        if(maps.TryGetValue(file,out var tex))return tex;
        if(raw!=null)
        {
            var bytes=ReadVerified(Safe(rawRoot,raw.name+".bin"),raw.sha256);
            Check(bytes.Length==raw.length && raw.mips>0 && raw.format==(int)TextureFormat.BC7,"BC7 mip chain");
            tex=new Texture2D(raw.width,raw.height,(TextureFormat)raw.format,raw.mips,raw.space==0);
            maps.Add(file,tex);
            tex.LoadRawTextureData(bytes);
            tex.Apply(false,true);
        }
        else
        {
            var png=Safe(root,Path.ChangeExtension(file,".png"));
            tex=new Texture2D(2,2,TextureFormat.RGBA32,true,false);
            maps.Add(file,tex);
            Check(tex.LoadImage(File.ReadAllBytes(png),true),png);
        }
        tex.name=file;
        return tex;
    }
    void BuildBatch(Instance[] instances,Part p,int mode,byte[] normalData,Slot raw)
    {
        bool prop=mode==1 || mode==2;
        var b=new Batch{source=instances,visible=new Instance[instances.Length],prop=prop};
        batches.Add(b);
        b.mesh=new Mesh { name=prop?"Mesh_Penlight":"Mesh_Crowd" };
        b.material=new Material(shader) { enableInstancing=true };
#if !UNITY_EDITOR
        b.buffer=StudioBufferOwners.Record(new GraphicsBuffer(GraphicsBuffer.Target.Structured,instances.Length,48));
#else
        b.buffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,instances.Length,48);
#endif
        var mat=b.material;
        if(mode==3)BindProjection(mat);
        mat.SetBuffer("_Audience",b.buffer);
        mat.SetBuffer("_BoneRows",boneBuffer);
        mat.SetBuffer("_HandRows",handBuffer);
        mat.SetBuffer("_SlotRows",slotBuffer);
        mat.SetFloat("_Cull",prop?(float)CullMode.Off:(float)CullMode.Back);
        // Native body and penlight draws in the GBuffer use different stencil write masks.
        mat.SetInt("_CrowdRef",prop?42:35);
        mat.SetInt("_CrowdWriteMask",prop?106:99);
        mat.SetFloat("_Mode",mode);
        mat.SetFloat("_Bones",Bones);
        mat.SetFloat("_Emission",p.emission);
        mat.SetFloat("_Cutoff",p.cutoff);
        mat.SetFloat("_HasProbe",spec.shaFlat?.Length==12?1:0);
        if(spec.boundingMin?.Length==3)
            mat.SetVector("_MinSeat",new Vector4(spec.boundingMin[0],spec.boundingMin[1],spec.boundingMin[2],1));
        if(!prop)
        {
            var tint=new Color(p.baseColor[0],p.baseColor[1],p.baseColor[2]);
            mat.SetVector("_BaseTint",mode==3?tint.linear:tint);
            mat.SetTexture("_MainTex",Map(p.map,raw));
        }
        if(mode==2 || mode==3)mat.SetTexture("_StarTex",Map(mode==2?p.map:p.cutoutMap,mode==2?raw:null));

        int n=p.position[1]/3;
        var xyz=Floats(data,p.position,n*3);
        var uv=Floats(data,p.uv,n*2);
        var normal=p.normal?.Length==2?Floats(normalData,p.normal,n*3):null;
        if(prop && raw?.vertexNormals?.Length>0)
        {
            Check(raw.vertexNormals.Length==xyz.Length && raw.vertexPositions?.Length==xyz.Length,"penlight mesh size");
            for(int i=0;i<xyz.Length;i++)
                Check(xyz[i]==raw.vertexPositions[i],"penlight vertex order");
            normal=raw.vertexNormals;
        }
        if(prop && normal==null)Debug.LogWarning("Crowd: no authored penlight normals. Export the crowd mesh with generic_crowd_maps.py.");
        bool multi=p.weights?.Length==2;
        var bone=prop?null:Floats(data,p.bone,multi?n*4:n);
        var weights=multi?Floats(data,p.weights,4*n):null;
        var red=prop?Floats(data,p.red,n):mode==3?Floats(data,p.glow,n):null;
        var kind=mode==3 && p.penKind?.Length==2?Floats(data,p.penKind,n):null;
        if(mode==3 && kind==null)
        {
            // rigid_geometry emits identical handles, signed glow and slots with no separate penKind.
            Check(!multi && string.IsNullOrEmpty(p.cutoutMap),"missing weighted pen kind");
            kind=new float[n];
            for(int i=0;i<n;++i)kind[i]=red[i]!=0?3:0;
        }
        var slot=mode==3?Floats(data,p.penSlot,n):null;
        var width=mode==3?Floats(data,p.penWidth,n*3):null;
        var v=new Vector3[n];var norms=new Vector3[n];var uv0=new Vector2[n];
        var joints=new Vector4[n];var w=new Vector4[n];var light=new Vector4[n];var axes=new Vector3[n];
        for(int i=0;i<n;++i)
        {
            v[i]=new Vector3(xyz[3*i],xyz[3*i+1],xyz[3*i+2]);
            uv0[i]=new Vector2(uv[2*i],uv[2*i+1]);
            norms[i]=normal==null?Vector3.up:new Vector3(normal[3*i],normal[3*i+1],normal[3*i+2]);
            if(!prop)
            {
                joints[i]=multi?Vec(bone,4*i):new Vector4(bone[i],0,0,0);
                w[i]=multi?Vec(weights,4*i):new Vector4(1,0,0,0);
                for(int j=0;j<4;++j)Check(w[i][j]==0 || (joints[i][j]>=0 && joints[i][j]<Bones),"bone index");
            }
            if(red!=null)light[i]=new Vector4(red[i],kind==null?0:kind[i],slot==null?0:slot[i],0);
            if(width!=null)axes[i]=new Vector3(width[i*3],width[i*3+1],width[i*3+2]);
        }
        var mesh=b.mesh;
        mesh.vertices=v;mesh.normals=norms;mesh.uv=uv0;
        mesh.SetUVs(1,joints);mesh.SetUVs(2,w);mesh.SetUVs(3,light);mesh.SetUVs(4,axes);
        View(data,p.indices,4,p.indices[1]);
        var index=new int[p.indices[1]];
        Buffer.BlockCopy(data,p.indices[0],index,0,4*index.Length);
        if(mode==3)
        {
            var tri=new List<int>(index);
            for(int i=0;i<index.Length;i+=3)
            {
                int a=index[i],d=index[i+1],e=index[i+2];
                if(kind[a]>0 || kind[d]>0 || kind[e]>0){tri.Add(a);tri.Add(e);tri.Add(d);}
            }
            index=tri.ToArray();
        }
        mesh.triangles=index;
        mesh.UploadMeshData(true);
    }
    void Filter()
    {
        Bodies=Props=0;
        foreach(var b in batches)
        {
            b.Filter(b.prop?penGate:bodyGate);
            if(b.prop)Props+=b.count;else Bodies+=b.count;
        }
    }
    // The Stage 6 header ends in one normalized motion phase per lane.
    // A simultaneous restart is a clip boundary. Do not invent an in-between
    // pose there. A staggered loop wrap in just one lane is continuous.
    bool PhasesRestart(int header)
    {
        int phases=header+spec.headerStride-spec.rig.lanes*sizeof(float);
        for(int i=0;i<spec.rig.lanes;++i)
        {
            int p=phases+i*sizeof(float);
            if(BitConverter.ToSingle(data,p+spec.headerStride)>=BitConverter.ToSingle(data,p))return false;
        }
        return true;
    }
    void SampleRows(Vector4[] target,int start,int stride,float blend)
    {
        for(int i=0;i<target.Length;++i)
        {
            int p=start+i*16;
            Vector4 a=Row(data,p);
            target[i]=blend==0?a:Vector4.LerpUnclamped(a,Row(data,p+stride),blend);
        }
    }
    public void Apply(double seconds)
    {
        if(disposed)throw new ObjectDisposedException(nameof(GenericGpuCrowd));
        var s=spec;
        double time=Math.Min(Math.Max(0,seconds),(s.frames-1)/(double)s.fps);
        if(time==lastTime && Animated==lastAnimated)return;
        double sample=Math.Min(s.frames-1,time*s.fps);
        int f=(int)Math.Floor(sample+0.5);
        if(s.timeline!=null)ApplyTracks(time);
        else
        {
            // Colors and seat masks are discrete events. Only the look target,
            // skin palette and grips are sampled between cache rows.
            int h=s.header[0]+s.headerStride*f;
            Check(BitConverter.ToInt32(data,h)==f,"frame index");
            int lo=time==f/(double)s.fps?f:(int)sample;
            int baseHeader=s.header[0]+s.headerStride*lo;
            float blend=lo==s.frames-1?0:(float)Math.Max(0,sample-lo);
            Vector4 target=Row(data,baseHeader+8);
            if(blend>0)target=Vector4.LerpUnclamped(target,Row(data,baseHeader+s.headerStride+8),blend);
            aim=new Vector4(target.x,target.z,8,0);
            for(int i=0;i<8;++i)colors[i]=Row(data,h+24+12*i);
            if(Animated || Frame<0)
            {
                if(blend>0 && PhasesRestart(baseHeader))
                {
                    lo=f; baseHeader=h; blend=0;
                }
                // Identical affine weights preserve the fixed wrist-to-grip
                // transform (including the right-hand half turn) across samples.
                int stride=rows.Length*16;
                SampleRows(rows,s.rig.palette[0]+lo*stride,stride,blend);
                SampleRows(hands,baseHeader+120,s.headerStride,blend);
                boneBuffer.SetData(rows);
                handBuffer.SetData(hands);
            }
            int run=Array.BinarySearch(s.maskStarts,f);
            if(run<0)run=~run-1;
            bool holes=(BitConverter.ToUInt32(data,h+20)>>8)!=0;
            if(run!=lastRun || holes!=lastHoles)
            {
                int start=s.masks[0]+run*SeatCount;
                for(int i=0;i<SeatCount;++i)
                {
                    penGate[i]=(data[start+i]&8)!=0;
                    bodyGate[i]=!holes || penGate[i];
                }
                Filter();
                lastRun=run;lastHoles=holes;
            }
        }
        Frame=f;
        lastTime=time;
        lastAnimated=Animated;
    }
    static void Release(Object item)
    {
        if(!item)return;
        if(Application.isPlaying)Object.Destroy(item);else Object.DestroyImmediate(item);
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        GenericDeferredFeature.DrawProceduralGeometry-=DrawGeometry;
        foreach(var b in batches)
        {
            b.buffer?.Dispose();Release(b.material);Release(b.mesh);
        }
        foreach(var t in maps.Values)Release(t);
        boneBuffer?.Dispose();slotBuffer?.Dispose();handBuffer?.Dispose();
        batches.Clear();maps.Clear();motions.Clear();data=null;
    }
}
