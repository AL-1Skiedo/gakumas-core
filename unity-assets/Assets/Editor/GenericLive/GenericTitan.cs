using UnityEngine;
using UnityEngine.Sprites;
using System;
using System.IO;
using System.Text;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Collections.Generic;

// Screen camera canvas, evaluated in absolute director time. The Canvas is not
// present in the scene camera or its feedback/monitor renders.
internal sealed class GenericTitan : IDisposable
{
    [Serializable] sealed class Document {
        public int version; public string timeline,sourceSha256; public double seconds;
        public float plane,projectionSensor; public bool projected; public Vector2 reference; public float match; public string pageFile; public Picture[] pages; public Source[] bundles; public Picture[] sprites;
        public Player[] players; public Player[] pending;
    }
    [Serializable] sealed class Source {public string path,prefix,sha256,decodedSha256;}
    [Serializable] sealed class Picture {public string name,id,asset,atlas,atlasName,atlasTexture; public int width,height,format,mips,space,bundle,filter,wrapU,wrapV,length; public string raw,sha; public Trim trim,textureRect,spriteRect; public Vector2 trimOffset; public int offset,page,packedFlags; public string texId;}
    [Serializable] sealed class Trim {public float x,y,width,height;}
    [Serializable] sealed class Key {public string channel; public float time,a,b,c,d;}
    [Serializable] sealed class Window {public string id; public double start,stop;}
    [Serializable] sealed class Player {
        public string id,path,reason; public Window[] control,gate; public Node[] nodes; public Curve[] curves; public Key[] stream;
    }
    [Serializable] sealed class Node {
        public Particle fx; public string name; public int parent,sprite; public bool draw,active;
        public int blend,shape; public float thickness; [NonSerialized] public float width; public float alpha; public Color color; public Vector2 AnchorMin,AnchorMax,AnchoredPosition,SizeDelta,Pivot;
        public Vector3 LocalPosition,LocalScale; public Quaternion LocalRotation;
        [NonSerialized] public RectTransform rt;
        [NonSerialized] public float opacity;
        [NonSerialized] public Color tint;
        [NonSerialized] public int picture;
    }
    [Serializable] sealed class Curve {
        public string kind,id,target; public int node; public float[] initial; public Part[] parts;
    }
    [Serializable] sealed class Part {
        public string ease,id; public bool legacy; public int loops; public int[] sprites;
        public double start,duration; public float step,parameter; public float[] end;
    }

    [Serializable] sealed class Param {public string name;public float value;}
    [Serializable] sealed class Particle {
        public string id,settings,ui,mat;
        public Vector3 scale;
        public uint seed;
        public float minSize,maxSize,normal;
        public bool roll,linear;
        public int image,queue;
        public Vector2 uvScale,uvOffset;
        public Color tint;
        public Param[] floats;
        [NonSerialized] public float time;
        [NonSerialized] public GameObject holder;
        [NonSerialized] public ParticleSystem ps;
        [NonSerialized] public ParticleSystemRenderer draw;
        [NonSerialized] public Mesh mesh;
        [NonSerialized] public Material material;
        public void Create(Texture texture){
            holder=new GameObject("UIParticle anchor"){hideFlags=HideFlags.HideAndDontSave};
            var obj=new GameObject(id){hideFlags=HideFlags.HideAndDontSave};
            obj.transform.SetParent(holder.transform,false);
            ps=obj.AddComponent<ParticleSystem>();ps.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            VenueEmitterSettings.Apply(ps,settings);
            ps.useAutoRandomSeed=false;ps.randomSeed=seed;
            draw=ps.GetComponent<ParticleSystemRenderer>();draw.enabled=false;
            draw.renderMode=ParticleSystemRenderMode.Billboard;draw.alignment=ParticleSystemRenderSpace.View;
            draw.sortMode=ParticleSystemSortMode.None;draw.minParticleSize=minSize;draw.maxParticleSize=maxSize;
            draw.normalDirection=normal;draw.allowRoll=roll;
            using(var serialized=new UnityEditor.SerializedObject(draw)){
                var flag=serialized.FindProperty("m_ApplyActiveColorSpace");
                if(flag==null)throw new InvalidDataException("m_ApplyActiveColorSpace");
                if(flag.boolValue!=linear){flag.boolValue=linear;serialized.ApplyModifiedPropertiesWithoutUndo();}
            }
            var shader=Shader.Find("Hidden/GenericLive/Particle");
            if(!shader||!shader.isSupported)throw new InvalidDataException("UIParticle shader "+id);
            material=new Material(shader){name=mat,renderQueue=queue,hideFlags=HideFlags.HideAndDontSave};
            foreach(var f in floats){
                if(!material.HasProperty(f.name))throw new InvalidDataException(f.name);
                material.SetFloat(f.name,f.value);
            }
            material.SetVector("_Color",tint);material.SetTexture("_BaseMap",texture);
            material.SetTextureScale("_BaseMap",uvScale);material.SetTextureOffset("_BaseMap",uvOffset);
            draw.sharedMaterial=material;
            mesh=new Mesh{name="UIParticle "+id,hideFlags=HideFlags.HideAndDontSave};
        }
        public void Dispose(){
            if(holder)UnityEngine.Object.DestroyImmediate(holder);
            if(mesh)UnityEngine.Object.DestroyImmediate(mesh);
            if(material)UnityEngine.Object.DestroyImmediate(material);
        }
    }
    bool Emit(Node n,int frame,float pixelScale,Camera camera,RenderTexture rt){
        var e=n.fx;
        if(e.time<=0){Debug.Log($"[TitanParticle] frame={frame} id={e.id} active=0");return false;}
        if(!e.holder)e.Create(Image(e.image).texture);
        if(!camera || !(doc.plane>0))throw new InvalidDataException("UIParticle world camera "+e.id);
        // Local simulation, relative position, one renderer on the particle GO.
        // Canvas sizing follows the physical projection, including sensor and GateFit.
        Vector3 point=n.rt.position;
        float z=doc.plane;
        var center=camera.ViewportToWorldPoint(new Vector3(point.x*pixelScale/rt.width,point.y*pixelScale/rt.height,z));
        var bottom=camera.ViewportToWorldPoint(new Vector3(.5f,0,z));
        var top=camera.ViewportToWorldPoint(new Vector3(.5f,1,z));
        float parentScale=Vector3.Distance(bottom,top)*pixelScale/rt.height;
        if(!(parentScale>0))throw new InvalidDataException("UIParticle canvas scale");
        e.holder.transform.SetPositionAndRotation(center,camera.transform.rotation);
        e.holder.transform.localScale=Vector3.one*parentScale;
        e.ps.transform.localScale=Vector3.one/parentScale;
        // Titan.ParticleTrack Tween restarts at zero and advances the exact local
        // clip time. The later UIParticle renderer advances the active engine tick.
        e.ps.Simulate(0,true,true,false);
        float rem=e.time,maximum=Time.maximumDeltaTime;
        if(!(maximum>0))throw new InvalidDataException("maximumDeltaTime");
        while(rem>maximum){e.ps.Simulate(maximum,true,false,false);rem-=maximum;}
        if(rem>0)e.ps.Simulate(rem,true,false,false);
        float engine=(float)LiveSongConfig.EngineDelta;
        if(!float.IsFinite(engine)||engine<0)throw new InvalidDataException("UIParticle needs engine tick");
        if(engine>0)e.ps.Simulate(engine,false,false,false);
        e.mesh.Clear();
        if(e.ps.particleCount>0)e.draw.BakeMesh(e.mesh,camera,true);
        int count=e.mesh.vertexCount;
        if(e.ps.particleCount>0&&count==0)throw new InvalidDataException("UIParticle empty bake "+e.id);
        Vector3 worldScale=parentScale*e.scale;
        // GetWorldMatrix(local) = Translate(psPos)*Scale(parent.lossyScale*scale3D).
        // The particle and UI owner occupy the same GO, so relative offset is zero.
        Matrix4x4 matrix=Matrix4x4.TRS(center,Quaternion.identity,worldScale);
        var extent=e.mesh.bounds.size;
        Debug.Log($"[TitanParticle] frame={frame} id={e.id} active=1 time={e.time:R} sim={e.ps.time:R} engine={engine:R} live={e.ps.particleCount} seed={e.ps.randomSeed} vertices={count} canvas={parentScale:R} scale={e.scale.x:R} extent={extent.ToString("R")} center={point.ToString("R")} map={e.material.GetTexture("_BaseMap").name}");
        if(count==0)return false;
        GL.PushMatrix();
        try{
            GL.modelview=camera.worldToCameraMatrix;
            GL.LoadProjectionMatrix(camera.projectionMatrix);
            if(!e.material.SetPass(0))throw new InvalidDataException("UIParticle pass "+e.id);
            Graphics.DrawMeshNow(e.mesh,matrix);
        }finally{GL.PopMatrix();}
        return true;
    }

    readonly Document doc;
    readonly AssetBundle[] packages;
    readonly Sprite[] images;
    readonly Material ui;
    Material shapeMaterial;
    readonly Mesh mesh;
    readonly RectTransform root;
    static long Tick(double seconds)=>(long)(seconds*1.0e12+.5);
    static Window Current(Window[] spans,double t){
        long now=Tick(t);
        foreach(var span in spans)if(now>=Tick(span.start)&&now<Tick(span.stop))return span;
        return null;
    }
    static string Hash(byte[] data){
        using(var h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(data)).Replace("-","").ToLowerInvariant();
    }
    static RectTransform MakeRoot(string name,RectTransform parent){
        var go=new GameObject(name,typeof(RectTransform)){hideFlags=HideFlags.HideAndDontSave};
        var rect=(RectTransform)go.transform;
        if(parent)rect.SetParent(parent,false); else go.SetActive(false);
        return rect;
    }
    public GenericTitan(string path,string timeline,string identity){
        doc=JsonUtility.FromJson<Document>(File.ReadAllText(path));
        if(doc.version!=1 || doc.timeline!=timeline || doc.sourceSha256!=identity || !(doc.seconds>0))
            throw new InvalidDataException("Titan director identity "+path);
        packages=new AssetBundle[doc.bundles.Length];
        images=new Sprite[doc.sprites.Length];
        var shader=Shader.Find("UI/Default");
        if(!shader||!shader.isSupported)throw new InvalidDataException("UI/Default");
        ui=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
        mesh=new Mesh{name="Titan Image",hideFlags=HideFlags.HideAndDontSave};
        root=MakeRoot("Titan Canvas",null);root.pivot=Vector2.zero;
        foreach(var player in doc.players){
            foreach(Node n in player.nodes){
                n.rt=MakeRoot(n.name,n.parent<0 ? root : player.nodes[n.parent].rt);
                n.rt.anchorMin=n.AnchorMin;n.rt.anchorMax=n.AnchorMax;n.rt.pivot=n.Pivot;
            }
        }
        Debug.Log($"[Titan] timeline={timeline} players={doc.players.Length} images={images.Length} pending={doc.pending.Length}");
    }
    readonly Dictionary<int,Texture2D> pages=new Dictionary<int,Texture2D>();
    Texture2D Page(Picture sprite){
        if(doc.pages==null||sprite.page<0||sprite.page>=doc.pages.Length)throw new InvalidDataException("Missing packed page "+sprite.id);
        var spec=doc.pages[sprite.page];
        if(spec.id!=sprite.texId || spec.name!=sprite.atlasTexture || spec.width!=sprite.width || spec.height!=sprite.height ||
           spec.mips!=sprite.mips || spec.format!=sprite.format || spec.space!=sprite.space ||
           (sprite.packedFlags&1)==0 || ((sprite.packedFlags>>2)&15)!=0)
            throw new InvalidDataException("Packed page identity "+sprite.id);
        if(!pages.TryGetValue(sprite.page,out var tx)){
            var src=doc.bundles[sprite.bundle];
            var source=File.ReadAllBytes(src.path);
            if(Hash(source)!=src.sha256)throw new InvalidDataException("UI Sprite package "+src.path);
            var prefix=Convert.FromBase64String(src.prefix);Buffer.BlockCopy(prefix,0,source,0,prefix.Length);
            if(Hash(source)!=src.decodedSha256)throw new InvalidDataException("UI Sprite package decoded "+src.path);
            using var stream=File.OpenRead(doc.pageFile);
            stream.Position=spec.offset;using var input=new BinaryReader(stream);
            var raw=input.ReadBytes(spec.length);
            if(raw.Length!=spec.length || Hash(raw)!=spec.sha)throw new InvalidDataException("Packed page SHA "+spec.id);
            tx=new Texture2D(spec.width,spec.height,(TextureFormat)spec.format,spec.mips,spec.space==0){
                name=spec.name,filterMode=(FilterMode)spec.filter,wrapModeU=(TextureWrapMode)spec.wrapU,
                wrapModeV=(TextureWrapMode)spec.wrapV,hideFlags=HideFlags.HideAndDontSave};
            tx.LoadRawTextureData(raw);tx.Apply(false,true);
            if((int)tx.format!=spec.format||tx.mipmapCount!=spec.mips)throw new InvalidDataException("Packed texture format "+spec.id);
            pages.Add(sprite.page,tx);
        }
        Debug.Log($"[TitanAtlas] id={sprite.id} sprite={sprite.name} page={tx.name} size={tx.width}x{tx.height} format={tx.format} sha={spec.sha}");
        return tx;
    }
    Sprite Image(int i){
        if(i<0)return null;
        if(images[i])return images[i];
        var spec=doc.sprites[i];
        int id=spec.bundle;
        if(id<0){
            using var ms=new MemoryStream(Convert.FromBase64String(spec.raw));
            using var decoder=new DeflateStream(ms,CompressionMode.Decompress);
            var pixels=new byte[spec.length];
            for(int at=0;at<pixels.Length;){
                int read=decoder.Read(pixels,at,pixels.Length-at);
                if(read==0)throw new EndOfStreamException(spec.id);
                at+=read;
            }
            if(decoder.ReadByte()!=-1||Hash(pixels)!=spec.sha)throw new InvalidDataException(spec.id);
            var tx=new Texture2D(spec.width,spec.height,(TextureFormat)spec.format,spec.mips,spec.space==0){
                name=spec.name,filterMode=(FilterMode)spec.filter,wrapModeU=(TextureWrapMode)spec.wrapU,
                wrapModeV=(TextureWrapMode)spec.wrapV,hideFlags=HideFlags.HideAndDontSave};
            tx.LoadRawTextureData(pixels);tx.Apply(false,true);
            var embedded=Sprite.Create(tx,new Rect(0,0,spec.width,spec.height),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect);
            embedded.name=spec.name;embedded.hideFlags=HideFlags.HideAndDontSave;
            return images[i]=embedded;
        }
        if(!packages[id]){
            var src=doc.bundles[id];var data=File.ReadAllBytes(src.path);
            if(Hash(data)!=src.sha256)throw new InvalidDataException("UI Sprite package "+src.path);
            var prefix=Convert.FromBase64String(src.prefix);Buffer.BlockCopy(prefix,0,data,0,prefix.Length);
            if(Hash(data)!=src.decodedSha256)throw new InvalidDataException("UI Sprite package decoded "+src.path);
            packages[id]=AssetBundle.LoadFromMemory(data);
            if(!packages[id])throw new InvalidDataException("Cannot load UI Sprite package "+src.path);
        }
        var s=packages[id].LoadAsset<Sprite>(spec.asset);
        if(!s || s.name!=spec.name || !s.texture || s.texture.width!=spec.width || s.texture.height!=spec.height ||
           s.texture.mipmapCount!=spec.mips || (int)s.texture.format!=spec.format)
            throw new InvalidDataException("Sprite identity "+spec.id+" "+spec.name);
        return images[i]=s;
    }
    static float Eased(Part part,float u){
        switch(part.ease){
        case "":case "Linear":return u;
        case "Start":return 1;
        case "InOutSine":return -.5f*(Mathf.Cos(Mathf.PI*u)-1);
        case "InOutCubic":return u<.5f ? 4*u*u*u : 1+4*(u-1)*(u-1)*(u-1);
        case "OutCubic":return 1+(u-1)*(u-1)*(u-1);
        default:throw new NotSupportedException("Titan ease "+part.ease);
        }
    }
    static void Apply(Node n,Curve curve,float time){
        if(curve.kind=="ParticleTrack"){
            if(curve.parts.Length!=1 || n.fx==null || n.fx.id!=curve.target)throw new InvalidDataException(curve.id);
            var p=curve.parts[0];n.fx.time=Mathf.Clamp(time-(float)p.start,0,(float)p.duration);
            return;
        }
        if(curve.kind=="SpriteAnimationTrack"){
            if(curve.initial.Length>0)n.picture=(int)curve.initial[0];
            foreach(var p in curve.parts){
                if(time<(float)p.start)continue;
                float span=p.legacy ? (float)p.duration/p.loops : p.step*p.sprites.Length;
                float clock=time-(float)p.start;
                if(clock>=span*p.loops)n.picture=p.sprites[p.sprites.Length-1];
                else{
                    // Sequence runs a linear float tween to length. The original setter
                    // floors and clamps the final endpoint to the last element.
                    float local=clock%span;
                    if(local==0&&clock>0)local=span;
                    int at=p.legacy ? Mathf.RoundToInt((p.sprites.Length-1)*(local/span)) : Mathf.FloorToInt(p.sprites.Length*(local/span));
                    n.picture=p.sprites[Mathf.Min(at,p.sprites.Length-1)];
                }
            }
            return;
        }
        Vector3 v;
        switch(curve.kind){
            case "CampusCanvasGroupAlphaTrack":v=new Vector3(n.opacity,0,0);break;
            case "GraphicAlphaTrack":v=new Vector3(n.tint.a,0,0);break;
            case "ScaleTrack":v=n.rt.localScale;break;
            case "SizeDeltaTrack":v=n.rt.sizeDelta;break;
            case "LocalPositionTrack":v=n.rt.localPosition;break;
            case "LocalRotateTrack":v=n.rt.localEulerAngles;break;
            case "CircleRoundLineThicknessTrack":v=new Vector3(n.width,0,0);break;
            default:throw new NotSupportedException("Titan "+curve.kind);
        }
        for(int i=0;i<curve.initial.Length;i++)v[i]=curve.initial[i];
        foreach(var p in curve.parts){
            if(time<(float)p.start)continue;
            if(p.loops!=1)throw new NotSupportedException("Titan tween loop "+p.id);
            float u=Eased(p,Mathf.Clamp01((time-(float)p.start)/(float)p.duration));
            for(int i=0;i<p.end.Length;i++)v[i]+=u*(p.end[i]-v[i]);
        }
        switch(curve.kind){
            case "CampusCanvasGroupAlphaTrack":n.opacity=v.x;break;
            case "GraphicAlphaTrack":n.tint.a=v.x;break;
            case "ScaleTrack":n.rt.localScale=v;break;
            case "SizeDeltaTrack":n.rt.sizeDelta=v;break;
            case "LocalPositionTrack":n.rt.localPosition=v;break;
            case "LocalRotateTrack":n.rt.localEulerAngles=v;break;
            case "CircleRoundLineThicknessTrack":n.width=v.x;break;
        }
    }
    static void OverlayKeys(Node n,Key[] keys,double time){
        float t=(float)time;bool enabled=false;
        foreach(var k in keys){
            if(t<k.time)continue;
            if(k.channel=="m_Enabled"){enabled=k.d!=0;continue;}
            if(k.channel!="m_Color.a")throw new InvalidDataException(k.channel);
            float dt=t-k.time;
            n.tint.a=((k.a*dt+k.b)*dt+k.c)*dt+k.d;
        }
        if(!enabled)n.opacity=0;
    }
    void Draw(Node n,float scale){
        var atlas=n.picture<0?null:doc.sprites[n.picture];
        bool packed=!string.IsNullOrEmpty(atlas?.atlas);
        var s=packed?null:Image(n.picture);
        var texture=packed?Page(atlas):(s?s.texture:Texture2D.whiteTexture);
        Vector4 uv=s?DataUtility.GetOuterUV(s):new Vector4(0,0,1,1);
        Vector4 pad=s?DataUtility.GetPadding(s):Vector4.zero;
        if(s&&doc.sprites[n.picture].bundle<0){
            var spec=doc.sprites[n.picture];var t=spec.trim;
            pad=new Vector4(t.x,t.y,spec.width-t.x-t.width,spec.height-t.y-t.height);
            uv=new Vector4(t.x/spec.width,t.y/spec.height,(t.x+t.width)/spec.width,(t.y+t.height)/spec.height);
        }
        Rect r=n.rt.rect;
        int w=s?Mathf.RoundToInt(s.rect.width):1,h=s?Mathf.RoundToInt(s.rect.height):1;
        if(packed){
            var t=atlas.textureRect;var d=atlas.trimOffset;
            w=Mathf.RoundToInt(atlas.spriteRect.width);h=Mathf.RoundToInt(atlas.spriteRect.height);
            if(w<=0||h<=0||t.width<=0||t.height<=0)throw new InvalidDataException("Atlas rectangle "+atlas.id);
            pad=new Vector4(d.x,d.y,w-d.x-t.width,h-d.y-t.height);
            uv=new Vector4(t.x/atlas.width,t.y/atlas.height,(t.x+t.width)/atlas.width,(t.y+t.height)/atlas.height);
        }
        float x0=r.xMin+r.width*(pad.x/w),x1=r.xMax-r.width*(pad.z/w);
        float y0=r.yMin+r.height*(pad.y/h),y1=r.yMax-r.height*(pad.w/h);
        Color c=n.tint;
        if(QualitySettings.activeColorSpace==ColorSpace.Linear)c=c.linear;
        c.a*=n.opacity;
        mesh.Clear();
        mesh.vertices=new[]{new Vector3(x0,y0),new Vector3(x0,y1),new Vector3(x1,y1),new Vector3(x1,y0)};
        mesh.uv=new[]{new Vector2(uv.x,uv.y),new Vector2(uv.x,uv.w),new Vector2(uv.z,uv.w),new Vector2(uv.z,uv.y)};
        mesh.colors=new[]{c,c,c,c};mesh.triangles=new[]{0,1,2,2,3,0};
        Material m=ui;
        if(n.shape!=0||n.blend!=0){
            if(!shapeMaterial){
                var shader=Shader.Find("Hidden/GenericLive/TitanShape");
                if(!shader || !shader.isSupported)throw new InvalidDataException("TitanShape");
                shapeMaterial=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
            }
            m=shapeMaterial;m.SetFloat("_Dst",n.blend==1?1:10);
            m.SetFloat("_Kind",n.shape);m.SetFloat("_Thickness",n.width);
            float x=r.width*.5f,y=r.height*.5f;
            mesh.SetUVs(1,new List<Vector4>{new Vector4(-x,-y,2*x,2*y),new Vector4(-x,y,2*x,2*y),
                new Vector4(x,y,2*x,2*y),new Vector4(x,-y,2*x,2*y)});
        }
        m.mainTexture=texture;
        if(!m.SetPass(0))throw new InvalidOperationException("Titan "+m.shader.name);
        Graphics.DrawMeshNow(mesh,Matrix4x4.Scale(new Vector3(scale,scale,1))*n.rt.localToWorldMatrix);
    }
    public void Composite(RenderTexture target,int frame,double director,Camera camera){
        foreach(var p in doc.pending)if(Current(p.control,director)!=null && Current(p.gate,director)!=null)
            throw new NotSupportedException("Unresolved Titan "+p.reason);
        var log=new StringBuilder();int draws=0,active=0;
        var previous=RenderTexture.active;
        bool wasSRGB=GL.sRGBWrite;
        try{
            foreach(var p in doc.players){
                var clip=Current(p.control,director);
                if(clip==null||Current(p.gate,director)==null)continue;
                if(active++==0){
                    RenderTexture.active=target;GL.sRGBWrite=target.sRGB;
                    GL.PushMatrix();GL.LoadPixelMatrix(0,target.width,0,target.height);
                }
                Vector2 reference=doc.reference;
                if(doc.projected){
                    if(!camera || !(camera.sensorSize.y>0) || !(doc.projectionSensor>0))throw new InvalidDataException("CampusLiveCanvasProjection");
                    reference/=doc.projectionSensor/camera.sensorSize.y;
                }
                float scale=Mathf.Pow(2,Mathf.Lerp(Mathf.Log(target.width/reference.x,2),Mathf.Log(target.height/reference.y,2),doc.match));
                root.sizeDelta=new Vector2(target.width/scale,target.height/scale);
                float time=(float)Math.Max(0,director-clip.start);
                log.Append($" control={p.id} local={time:R}");
                foreach(var n in p.nodes){
                    n.width=n.thickness;n.picture=n.sprite;n.opacity=n.active?n.alpha:0;n.tint=n.color;
                    n.rt.sizeDelta=n.SizeDelta;n.rt.anchoredPosition3D=new Vector3(n.AnchoredPosition.x,n.AnchoredPosition.y,n.LocalPosition.z);
                    n.rt.localRotation=n.LocalRotation;n.rt.localScale=n.LocalScale;
                }
                foreach(var c in p.curves)Apply(p.nodes[c.node],c,time);
                if(p.stream!=null&&p.stream.Length>0)OverlayKeys(p.nodes[0],p.stream,director);
                foreach(var n in p.nodes){
                    if(n.parent>=0)n.opacity*=p.nodes[n.parent].opacity;
                    if(!n.active)n.opacity=0;
                    if(!string.IsNullOrEmpty(n.fx?.id)&&n.opacity>0&&Emit(n,frame,scale,camera,target))draws++;
                    if(!n.draw)continue;
                    log.Append($" {n.name}={(n.picture<0?"white":doc.sprites[n.picture].name)}@{n.opacity*n.tint.a:R}");
                    if(n.shape>0)log.Append($" shape={n.shape} width={n.width:R}");
                    if(n.opacity*n.tint.a>0 && (n.shape!=2||n.width>0)){Draw(n,scale);draws++;}
                }
            }
        }finally{
            if(active>0){GL.PopMatrix();GL.sRGBWrite=wasSRGB;RenderTexture.active=previous;}
        }
        Debug.Log($"[TitanFrame] frame={frame} t={director:R} active={active} draws={draws}"+log);
    }
    public void Dispose(){
        foreach(var p in doc.players)foreach(var n in p.nodes)n.fx?.Dispose();
        if(root)UnityEngine.Object.DestroyImmediate(root.gameObject);
        if(mesh)UnityEngine.Object.DestroyImmediate(mesh);
        if(ui)UnityEngine.Object.DestroyImmediate(ui);
        if(shapeMaterial)UnityEngine.Object.DestroyImmediate(shapeMaterial);
        for(int i=0;i<images.Length;i++)
            if(images[i]&&doc.sprites[i].bundle<0){
                var tex=images[i].texture;
                UnityEngine.Object.DestroyImmediate(images[i]);UnityEngine.Object.DestroyImmediate(tex);
            }
        for(int i=0;i<images.Length;i++)
            if(images[i]&&!string.IsNullOrEmpty(doc.sprites[i].atlas))UnityEngine.Object.DestroyImmediate(images[i]);
        foreach(var tx in pages.Values)if(tx)UnityEngine.Object.DestroyImmediate(tx);
        foreach(var b in packages)if(b)b.Unload(true);
    }
}
