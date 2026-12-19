using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// 原生灯具按对象身份绑定，多个同位投影灯也保留各自的完整正交基。
public static class GenericPunctual
{
    [Serializable] public sealed class Properties
    {
        public string id;
        public int mask;
        public float back,shadow,spec;
        public bool emission;
        [NonSerialized] internal int registration;
        [NonSerialized] internal float? animatedBack,animatedShadow,animatedSpec;
    }
    static readonly Dictionary<Light, Properties> records = new Dictionary<Light, Properties>();
    // Only populated by the optional motion diagnostic.
    public static int EvidenceFrame { get; set; } = -1;
    static Mesh sphere, cone;
    static Material material;
#if UNITY_EDITOR
    public static Material ObserverMaterial => material;
#endif
    static MaterialPropertyBlock block;
    struct Decal
    {
        public Matrix4x4 transform;
        public Vector4 origin,color,area,uv;
    }
    static Mesh decalCube;
    static Texture decalTexture;
    static Decal[] decals;
    static int decalCount;
    public static void BindDecals(Mesh cube,int count)
    {
        decalCube=cube;decals=new Decal[count];decalCount=0;
    }
    public static void BeginDecals(Texture canvas)
    {
        decalCount=0;decalTexture=canvas?canvas:Texture2D.blackTexture;
    }
    public static void AddDecal(Matrix4x4 transform,Vector4 origin,Vector4 color,Vector4 area,Vector4 uv)
    {
        decals[decalCount++]=new Decal{transform=transform,origin=origin,color=color,area=area,uv=uv};
    }
    // The component and URP AdditionalLightData can disagree. Only the latter reaches the shader.
    public static bool IlluminatesActors(Light light)=>records.TryGetValue(light,out var props) && (props.mask&4)!=0;
    public static bool Owns(Light light) => material && light && records.ContainsKey(light);
    public static void Register(Light light, Properties record)
    {
        record.registration=records.Count;
        records.Add(light, record);
    }
    public static void Animate(Light light,float? back,float? shadow,float? spec)
    {
        if(!records.TryGetValue(light,out var o))return;
        o.animatedBack=back;o.animatedShadow=shadow;o.animatedSpec=spec;
    }
    struct Submission : IComparable<Submission>
    {
        public int index, registration;
        public bool spot;
        public float distance;
        public int CompareTo(Submission other)
        {
            int type=spot.CompareTo(other.spot);
            if(type!=0)return type;
            int depth=distance.CompareTo(other.distance);
            return depth!=0 ? depth : registration.CompareTo(other.registration);
        }
    }
    static readonly List<Submission> ordered=new List<Submission>();

    // 通用点光球、聚光球冠和 VLB 双面网格，三者均来自原始静态 VB/IB。
    public static Mesh ReadMesh(string dir, string name)
    {
        using(var r=new BinaryReader(File.OpenRead(Path.Combine(dir,name+".meshbytes"))))
        {
            int stride=r.ReadInt32(), count=r.ReadInt32(), indices=r.ReadInt32();
            if ((stride!=12 && stride!=28) || count<=0 || indices<=0 ||
                r.BaseStream.Length!=12L+(long)stride*count+2L*indices)
                throw new InvalidDataException(name);
            var pos=new Vector3[count];
            var uv=new List<Vector4>(count);
            var tris=new int[indices];
            for (int i=0;i<count;++i)
            {
                pos[i]=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                if(stride==28)uv.Add(new Vector4(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle()));
            }
            for(int i=0;i<indices;++i)tris[i]=r.ReadUInt16();
            var mesh=new Mesh { name="Generic_"+name, vertices=pos, triangles=tris };
            if (uv.Count>0)mesh.SetUVs(0,uv);
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
    public static void Bind(string dir)
    {
        Clear();
        sphere=ReadMesh(dir,"point");
        cone=ReadMesh(dir,"spot");
        material=CoreUtils.CreateEngineMaterial(Shader.Find("Hidden/GenericLive/Punctual"));
        block=new MaterialPropertyBlock();
    }
    public static void Clear()
    {
        EvidenceFrame=-1;
        records.Clear(); ordered.Clear();
        decals=null;decalCube=null;decalTexture=null;decalCount=0;
        CoreUtils.Destroy(material);
        CoreUtils.Destroy(sphere);
        CoreUtils.Destroy(cone);
        material=null;
        sphere=cone=null;
        block=null;
    }
    public static void Draw(CommandBuffer cmd, ref RenderingData data)
    {
        if (!material) return;
        var visible=data.lightData.visibleLights;
        // GPA 的 23 组直接光按点光、聚光分组，各组依灯到相机的距离递增。
        // R11G11B10 逐灯舍入，等距时固定为原组件注册顺序。
        var eye=data.cameraData.camera.transform.position;
        ordered.Clear();
        for(int i=0;i<visible.Length;++i)
        {
            var item=visible[i];
            if(item.light && records.TryGetValue(item.light,out var registered))
                ordered.Add(new Submission{index=i,registration=registered.registration,
                    spot=item.lightType==LightType.Spot,distance=(item.light.transform.position-eye).sqrMagnitude});
        }
        ordered.Sort();
        int count=0;
        foreach(var draw in ordered)
        {
            var v=visible[draw.index];
            var light=v.light;
            if (!light || !records.TryGetValue(light,out var props))continue;
            bool spot=v.lightType==LightType.Spot;
            if (!spot && v.lightType!=LightType.Point)continue;
            // 原版 m_RenderingLayers 低位 1 选择环境层，对应 GPU mask 的 bit4。
            if ((props.mask&1)==0)continue;
            var t=light.transform;
            float r=v.range, half=v.spotAngle*Mathf.Deg2Rad*0.5f;
            float sin=Mathf.Sin(half), cos=Mathf.Cos(half);
            // URP14 DeferredLights.kStencilShapeGuard / InitializeLightConstants_Common。
            float guard=Mathf.Lerp(1f,1.06067f,sin);
            float inv=spot?1f/Mathf.Max(.001f,Mathf.Cos(light.innerSpotAngle*Mathf.Deg2Rad*.5f)-cos):0;
            var mesh=spot?cone:sphere;
            var m=Matrix4x4.TRS(t.position,spot?t.rotation:Quaternion.identity,Vector3.one*(spot?1:r));
            block.Clear();
            GenericActorShadowFeature.SetSpotReceiver(block,light);
            block.SetVector("_Volume",new Vector4(sin,cos,guard,spot?r:0));
            block.SetVector("_LampPosition",t.position);
            block.SetVector("_LampAxis",-t.forward);
            block.SetVector("_LampColor",v.finalColor);
            var attenuation=new Vector4(1/(r*r),spot?inv:0,spot?-cos*inv:1,props.emission?1:0);
            var controls=new Vector4(props.animatedBack??props.back,props.animatedShadow??props.shadow,props.animatedSpec??props.spec,props.mask|16);
            block.SetVector("_LampAttenuation",attenuation);
            block.SetVector("_LampControls",controls);
            Vector4 position=t.position, axis=-t.forward;
            position.w=attenuation.x;
            axis.w=cos;
            GenericTransparentDraw.SetLight(count++,position,axis,v.finalColor,attenuation,controls);
            if (spot && light.cookie)
            {
                // PS49/209 cb1[12+4*i]。原图直接采样，UV 内缩半个纹素，等价于图集 tile 内部。
                var proj=Matrix4x4.Perspective(v.spotAngle,1,.001f,r);
                proj.SetColumn(2,-proj.GetColumn(2));
                block.SetMatrix("_CookieProjection",proj*m.inverse);
                block.SetTexture("_Gobo",light.cookie);
                block.SetVector("_GoboSize",new Vector4(1f/light.cookie.width,1f/light.cookie.height,1,0));
            }
            else block.SetVector("_GoboSize",Vector4.zero);
            cmd.DrawMesh(mesh,m,material,0,0,block);
            cmd.DrawMesh(mesh,m,material,0,1,block);
#if UNITY_EDITOR
            GenericSubmitTrace.Active?.Lamp(data.cameraData.camera,light,material,block,m);
#endif
            if(EvidenceFrame>=0 && props.animatedSpec.HasValue)
                Debug.Log($"[GenericPunctualSubmit] frame={EvidenceFrame} camera={data.cameraData.camera.name} id={props.id} power={light.intensity:R} radiance={v.finalColor.ToString("F5")} attenuation={attenuation.ToString("F5")} spec={controls.z:R}");
        }
        GenericTransparentDraw.SetCount(count);
        for(int i=0;i<decalCount;i++)
        {
            var d=decals[i];
            block.Clear();
            block.SetTexture("_DecalAtlas",decalTexture);
            block.SetVector("_DecalOrigin",d.origin);
            block.SetVector("_DecalRadiance",d.color);
            block.SetVector("_DecalArea",d.area);
            block.SetVector("_DecalUV",d.uv);
            cmd.DrawMesh(decalCube,d.transform,material,0,2,block);
#if UNITY_EDITOR
            GenericSubmitTrace.Active?.Volume(data.cameraData.camera,i,material,block,true,d.transform);
#endif
        }
    }
}
