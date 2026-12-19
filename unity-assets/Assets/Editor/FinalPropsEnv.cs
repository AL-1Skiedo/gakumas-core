using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEditor;
using TrueLive.All001;
using Object = UnityEngine.Object;

// Only scene instances and resources owned by this pass are touched.
public static class FinalPropsEnv
{
#pragma warning disable 0649
    [Serializable] sealed class MapLink { public int renderer; public string name; public Vector3 pos; public Vector4 st; }
    [Serializable] sealed class MapData { public MapLink[] links; }
    static void RestoreCutout(Material m)
    {
        if(!m.name.Contains("_stdco"))return;
        m.SetFloat("_AlphaClip",1f);m.SetFloat("_Cutoff",.5f);
        m.EnableKeyword("_ALPHATEST_ON");
    }
    static void AttachLightmap(LiveContext ctx)
    {
        var links=JsonUtility.FromJson<MapData>(File.ReadAllText(Dir+"lightmap.json")).links;
        var stage=(GameObject)ctx.ModuleMetrics["M5.stageRoot"];
        var shader=Shader.Find("Hidden/FinalPropsEnvLightmap");
        if(!shader || !shader.isSupported) throw new InvalidOperationException("Missing venue shader");
        var lightmap=new Texture2D(2048,2048,TextureFormat.BC6H,false,true);
        owned.Add(lightmap);
        lightmap.name="Lightmap-0_comp_light";
        lightmap.LoadRawTextureData(File.ReadAllBytes(Dir+"lightmap.bc6h"));
        lightmap.wrapMode=TextureWrapMode.Clamp;lightmap.Apply(false,true);
        int attached=0,missingUV=0,rail=0;
        foreach(var r in stage.GetComponentsInChildren<MeshRenderer>(true))
        {
            MapLink chosen=null;float distance=0.0001f;
            foreach(var l in links)
            {
                if(l.name!=r.name)continue;
                float delta=(l.pos-r.transform.position).sqrMagnitude;
                if(delta>=distance)continue;
                chosen=l;distance=delta;
            }
            if(chosen==null)
            {
                if(r.name.StartsWith("Geo_fence_",StringComparison.Ordinal))
                    foreach(var m in r.sharedMaterials)
                    {
                        if(!m || m.shader.name!="Gakumas/EnvironmentDefault" ||
                            !m.name.StartsWith("M8_m_live_fence_00_std",StringComparison.Ordinal))continue;
                        // No lightmap ST on these meshes. Approximate the missing local probe.
                        m.shader=shader;m.SetFloat("_SourceAG",1f);m.SetFloat("_LocalProbe",1f);rail++;
                        RestoreCutout(m);
                    }
                continue;
            }
            var mf=r.GetComponent<MeshFilter>();
            if(!mf||!mf.sharedMesh||!mf.sharedMesh.HasVertexAttribute(VertexAttribute.TexCoord1)){missingUV++;continue;}
            var slots=r.sharedMaterials;
            for(int i=0;i<slots.Length;i++)
            {
                var m=slots[i];
                if(!m||m.shader.name!="Gakumas/EnvironmentDefault"||!m.name.StartsWith("M8_",StringComparison.Ordinal))continue;
                // M8 builds a distinct transient material for each renderer slot.
                m.shader=shader;
                // Restore the openwork metal. Keep the auditorium and glass on their prior normals.
                bool tile=m.name.StartsWith("M8_m_live_tile_",StringComparison.Ordinal);
                m.SetFloat("_SourceAG",tile?1f:0f);
                if(tile)RestoreCutout(m);
                // Local indirect compensation for absent deferred occlusion on the runway.
                if(r.name=="Geo_dome_02_floorfront" || r.name=="Geo_dome_02_stg2")
                    m.SetFloat("_IndirectScale",.08f);
                if(r.name=="Geo_dome_02_floor")m.SetFloat("_IndirectScale",.65f);
                m.SetTexture("_OriginalVenueMap",lightmap);m.SetVector("_OriginalVenueST",chosen.st);
                attached++;
                if(r.name.StartsWith("Geo_dome",StringComparison.Ordinal))Debug.Log("[PropsEnv] lightmap renderer="+chosen.renderer+" "+r.name+" slot="+i);
            }
        }
        Debug.Log("[PropsEnv] lightmap slots="+attached+" missingUV="+missingUV+" railProbe="+rail);
    }
    [Serializable] sealed class Node { public int id,p; public string name; public Vector3 pos,scale; public Quaternion rot; public bool active; }
    [Serializable] sealed class Curve { public int t,attr; [NonSerialized] public Transform target; }
    [Serializable] sealed class Ref { public long m_PathID; }
    [Serializable] sealed class Draw { public int t,root; public int[] bones; public Ref m,mat; public bool enabled; }
    [Serializable] sealed class SceneData { public Node[] nodes; public Curve[] tracks; public Draw[] render; public int stride; }
    [Serializable] sealed class Effect { public int t,mat,start,end,seed; public string settings; [NonSerialized] public ParticleSystem system; [NonSerialized] public ParticleSystemRenderer draw; [NonSerialized] public int last=-2; }
    [Serializable] sealed class FXData { public Node[] nodes; public Effect[] fx; }
#pragma warning restore 0649
    const string Dir = "D:/uma/render-out/codex_rebuild/run-001/FINAL-work/props-env/";
    static GameObject root;
    static SceneData data;
    static Effect[] fx;
    static float[] values;
    static readonly Dictionary<int,Transform> nodes = new Dictionary<int,Transform>();
    static readonly Dictionary<long,Mesh> meshes = new Dictionary<long,Mesh>();
    static readonly Dictionary<long,Material> materials = new Dictionary<long,Material>();
    static readonly List<Object> owned = new List<Object>();
    static readonly List<SkinnedMeshRenderer> skin = new List<SkinnedMeshRenderer>();

    static void AddNodes(Node[] parts)
    {
        foreach(var n in parts)
        {
            var t = new GameObject(n.name).transform;
            t.SetParent(n.p == 0 ? root.transform : nodes[n.p], false);
            t.localPosition=n.pos; t.localRotation=n.rot; t.localScale=n.scale;
            t.gameObject.SetActive(n.active);
            nodes.Add(n.id,t);
        }
    }
    static Mesh LoadMesh(long id)
    {
        if(meshes.TryGetValue(id,out var m)) return m;
        using(var r=new BinaryReader(File.OpenRead(Dir+id+".mesh")))
        {
            int n=r.ReadInt32(), count=r.ReadInt32(), nb=r.ReadInt32();
            var p=new Vector3[n]; var uv=new Vector2[n]; var tris=new int[count];
            for(int i=0;i<n;i++) p[i]=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            for(int i=0;i<n;i++) uv[i]=new Vector2(r.ReadSingle(),r.ReadSingle());
            for(int i=0;i<count;i++) tris[i]=r.ReadInt32();
            m=new Mesh { name="Original-"+id }; owned.Add(m);
            m.vertices=p; m.uv=uv; m.triangles=tris;
            if(nb>0)
            {
                var w=new BoneWeight[n]; var b=new Matrix4x4[nb];
                for(int i=0;i<n;i++)
                {
                    w[i].weight0=r.ReadSingle();w[i].weight1=r.ReadSingle();w[i].weight2=r.ReadSingle();w[i].weight3=r.ReadSingle();
                }
                for(int i=0;i<n;i++)
                {
                    w[i].boneIndex0=r.ReadInt32();w[i].boneIndex1=r.ReadInt32();w[i].boneIndex2=r.ReadInt32();w[i].boneIndex3=r.ReadInt32();
                }
                for(int i=0;i<nb;i++) for(int j=0;j<16;j++) b[i][j/4,j%4]=r.ReadSingle();
                m.bindposes=b; m.boneWeights=w;
            }
            if(r.BaseStream.Position!=r.BaseStream.Length) throw new InvalidDataException("Mesh "+id);
            m.RecalculateNormals(); m.RecalculateBounds();
        }
        meshes.Add(id,m);return m;
    }
    static Material LoadMaterial(long id)
    {
        if(materials.TryGetValue(id,out var m)) return m;
        bool dust=id==109, particle=dust||id==99;
        string tex=id<0?"camera":id==100?"1243":id==101?"1239":id==104?"1230":id==107?"1242":id==112?"1250":id==116?"1251":id==124?"1231":dust?"1249":"1222";
        var t=new Texture2D(2,2,TextureFormat.RGBA32,true,false);owned.Add(t);
        if(!t.LoadImage(File.ReadAllBytes(Dir+tex+".png"),true)) throw new IOException(tex);
        m=new Material(Shader.Find(particle?"Hidden/FinalPropsEnvParticles":"Universal Render Pipeline/Lit"));owned.Add(m);
        m.name="OriginalProp-"+id; m.SetTexture("_BaseMap",t);
        if(particle)
        {
            m.SetFloat("_Dst",dust?(int)BlendMode.One:(int)BlendMode.OneMinusSrcAlpha);
            m.SetFloat("_Gain",dust?1.4221518f:2.99607849f);
        }
        else
        {
            m.SetFloat("_Smoothness",id<0?.42f:.12f);
            m.SetFloat("_ReceiveShadows",1f);
            if(id<0)
            {
                // Add missing ambient bounce using the original crane albedo.
                m.EnableKeyword("_EMISSION");m.SetTexture("_EmissionMap",t);
            }
        }
        materials.Add(id,m);return m;
    }

    static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_NATIVE_PROPS_AND_ENV")=="1";
    public static void Initialize(LiveContext ctx)
    {
        if(!Enabled)return;
        root=new GameObject("FinalPropsEnv");
        AttachLightmap(ctx);
        var legacy=GameObject.Find("M6_EffectRoot");
        if(legacy)foreach(var r in legacy.GetComponentsInChildren<MeshRenderer>(true))
            if(r.name.StartsWith("M6_Eff_dust_",StringComparison.Ordinal)||r.name.StartsWith("M6_Eff_paper_",StringComparison.Ordinal))r.enabled=false;
        data=JsonUtility.FromJson<SceneData>(File.ReadAllText(Dir+"nodes.json"));
        values=new float[4660*data.stride];
        byte[] raw=File.ReadAllBytes(Dir+"props.f32");
        if(raw.Length!=values.Length*4) throw new InvalidDataException("props.f32 length");
        Buffer.BlockCopy(raw,0,values,0,raw.Length);
        AddNodes(data.nodes);
        foreach(var c in data.tracks)c.target=nodes[c.t];
        foreach(var d in data.render)
        {
            var obj=nodes[d.t].gameObject;
            var mesh=LoadMesh(d.m.m_PathID);
            Renderer r;
            if(d.bones.Length!=0)
            {
                var s=obj.AddComponent<SkinnedMeshRenderer>();
                var bones=new Transform[d.bones.Length];
                for(int i=0;i<bones.Length;i++)bones[i]=nodes[d.bones[i]];
                s.bones=bones;s.rootBone=d.root!=0?nodes[d.root]:bones[0];
                s.sharedMesh=mesh;s.updateWhenOffscreen=true;
                s.localBounds=new Bounds(Vector3.zero,Vector3.one*5f);
                skin.Add(s);r=s;
            }
            else
            {
                obj.AddComponent<MeshFilter>().sharedMesh=mesh;
                r=obj.AddComponent<MeshRenderer>();
            }
            r.sharedMaterial=LoadMaterial(d.mat.m_PathID);r.enabled=d.enabled;
            r.shadowCastingMode=ShadowCastingMode.Off;
        }
        var effects=JsonUtility.FromJson<FXData>(File.ReadAllText(Dir+"fx.json"));
        AddNodes(effects.nodes);fx=effects.fx;
        foreach(var a in fx)
        {
            var child=new GameObject("OriginalEmitter");
            child.transform.SetParent(nodes[a.t],false);
            // The existing geometry probe asks every renderer for a MeshFilter.
            // Billboard systems have no static mesh. Keep sharedMesh null.
            child.AddComponent<MeshFilter>();
            var ps=child.AddComponent<ParticleSystem>();a.system=ps;
            ps.Stop(true,ParticleSystemStopBehavior.StopEmittingAndClear);
            FinalPropsEnvSettings.Apply(ps,a.settings);
            var main=ps.main;main.playOnAwake=false; main.stopAction=ParticleSystemStopAction.None;
            ps.useAutoRandomSeed=false;ps.randomSeed=unchecked((uint)(a.seed!=0?a.seed:a.t));
            var pr=ps.GetComponent<ParticleSystemRenderer>();a.draw=pr;a.last=-2;pr.sharedMaterial=LoadMaterial(a.mat);pr.enabled=false;
            Debug.Log("[PropsEnv] emitter="+a.t+" size="+main.startSize.constantMax+" rate="+ps.emission.rateOverTime.constantMax+" frame="+a.start);
        }
        Debug.Log("[PropsEnv] meshes="+meshes.Count+" draws="+data.render.Length+" skins="+skin.Count+" curves="+data.tracks.Length);
    }
    public static void Evaluate(int frame)
    {
        if(root==null)return;
        foreach(var pair in materials)
            if(pair.Key<0)pair.Value.SetColor("_EmissionColor",4f*Shader.GetGlobalVector("_VLLightmapColor"));
        int k=Mathf.Clamp(frame,0,4659)*data.stride;
        foreach(var c in data.tracks)
        {
            Vector3 v=new Vector3(values[k],values[k+1],values[k+2]);k+=3;
            switch(c.attr)
            {
                case 1:c.target.localPosition=v;break;
                case 2:c.target.localRotation=new Quaternion(v.x,v.y,v.z,values[k++]).normalized;break;
                case 3:c.target.localScale=v;break;
                case 4:c.target.localRotation=Quaternion.Euler(v);break;
            }
        }
        foreach(var s in skin)s.forceMatrixRecalculationPerRender=true;
        foreach(var a in fx)
        {
            var ps=a.system;
            bool active=frame>=a.start && frame<a.end;
            a.draw.enabled=active;
            if(!active){a.last=-2;continue;}
            if(frame==a.last)continue;
            // Integer absolute fixed steps prevent drift and keep contiguous playback linear.
            bool seek=frame!=a.last+1;
            float step=Time.fixedDeltaTime;
            int end=Mathf.RoundToInt((frame-a.start)/(30f*step));
            int begin=seek?0:Mathf.RoundToInt((a.last-a.start)/(30f*step));
            ps.Simulate((end-begin)*step,false,seek,true);
            ps.Pause(false);
            a.last=frame;
            if(frame==15 || frame==555 || frame==1200 || frame==2100 || frame==2375 || frame==3200 || frame==4200)
                Debug.Log($"[PropsEnv] f={frame} emitter={a.t} live={ps.particleCount} seed={ps.randomSeed}");
        }
    }
    public static void Cleanup()
    {
        if(root!=null)Object.DestroyImmediate(root);
        for(int i=owned.Count-1;i>=0;i--) if(owned[i]!=null)Object.DestroyImmediate(owned[i]);
        root=null;data=null;values=null;fx=null;nodes.Clear();meshes.Clear();materials.Clear();owned.Clear();skin.Clear();
    }
}


