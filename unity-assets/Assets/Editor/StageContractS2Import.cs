using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

public static class StageContractS2Import
{
    public const string Folder = "Assets/StageContractGeometry";
    static readonly Dictionary<string,Object> assets = new Dictionary<string,Object>();
    [Serializable] class Resource { public string id,key,alias,name,type; }
    [Serializable] class Bundle { public string key,file,sha256; }
    [Serializable] class Projector { public string id,material; public Props properties; }
    [Serializable] class Props {
        public int m_Enabled,m_ScaleMode; public uint m_DecalLayerMask;
        public Vector3 m_Size,m_Offset; public Vector2 m_UVScale,m_UVBias;
        public float m_DrawDistance,m_FadeScale,m_StartAngleFade,m_EndAngleFade,m_FadeFactor;
    }
    [Serializable] class Node { public string go,parent,path,mesh,meshFilter,renderer; public string[] slots;
        public bool enabled,active; public float[] pos,rot,scale; public Projector decal; }
    [Serializable] class Doc { public Bundle[] bundles; public Resource[] assets; public Node[] nodes; }
    [Serializable] class NodeResult { public string go,path,mesh,decalMaterial; public bool active,hasMeshFilter,hasRenderer,enabled,decal;
        public string[] slots; public float[] local,world; }
    [Serializable] class MeshResult { public string id,vertexSHA; public int vertexCount; public long indexCount; public float[] bboxMin,bboxMax; }
    [Serializable] class Result { public NodeResult[] nodes; public MeshResult[] meshes; }
    static Vector3 V(float[] a) => new Vector3(a[0],a[1],a[2]);
    static string AssetPath(string id, string ext) => Folder + "/" + id.Replace(':','_') + ext;
    static string H(byte[] b) {using(var hash=SHA256.Create())return BitConverter.ToString(hash.ComputeHash(b)).Replace("-","").ToLowerInvariant();}
    static float[] Arr(Vector3 v) => new[]{v.x,v.y,v.z};
    static float[] Matrix(Matrix4x4 m) => Enumerable.Range(0,16).Select(i=>m[i/4,i%4]).ToArray();
    static string Id(Object obj) => obj==null?null:Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(obj)).Replace('_',':');

    [Serializable] class Channel { public int attr,stream,offset,format,dim; }
    [Serializable] class Box { public float[] center,extents; public Bounds Bounds() => new Bounds(V(center),2*V(extents)); }
    [Serializable] class Sub : Box { public int first,count,top,baseVertex,firstVertex,vertexCount; }
    [Serializable] class SourceMesh : Box {
        public string id,name,alias,vertexBytesSHA,indexBytesSHA; public int format,vertexCount;
        public Channel[] channels; public Sub[] subs;
    }
    [Serializable] class SourceMat {
        public string id,name,sourceShader,shaderID,texture,textureID,textureSHA;
        public float[] color,scale,offset;
    }
    [Serializable] class Sources { public SourceMesh[] meshes; public SourceMat[] materials; }
    [Serializable] class MatCheck { public string id,sourceShader,shaderID,actualShader,shaderPath,texturePath,classification; public bool supported,albedoOK; }
    [Serializable] class Materials { public MatCheck[] rows; }
    static string RunDir => Environment.GetEnvironmentVariable("STAGE_S2_RUN");
    static string SourceDir => Path.Combine(RunDir,"decoded");
    static Doc Document() => JsonUtility.FromJson<Doc>(File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("STAGE_CONTRACT_INPUT"),"stage.json")));
    static Sources Inputs() => JsonUtility.FromJson<Sources>(File.ReadAllText(Path.Combine(SourceDir,"resources.json")));
    static void ImportMesh(SourceMesh src) {
        var vb=File.ReadAllBytes(Path.Combine(SourceDir,src.alias+".vb"));
        var ib=File.ReadAllBytes(Path.Combine(SourceDir,src.alias+".ib"));
        if(H(vb)!=src.vertexBytesSHA || H(ib)!=src.indexBytesSHA) throw new InvalidDataException(src.id);
        var mesh=new Mesh { name=src.name };
        mesh.SetVertexBufferParams(src.vertexCount,src.channels.Select(c=>new VertexAttributeDescriptor(
            (VertexAttribute)c.attr,(VertexAttributeFormat)c.format,c.dim,c.stream)).ToArray());
        if(mesh.GetVertexBufferStride(0)*src.vertexCount!=vb.Length ||
           src.channels.Any(c=>mesh.GetVertexAttributeOffset((VertexAttribute)c.attr)!=c.offset))
            throw new InvalidDataException("vertex layout "+src.id);
        mesh.SetVertexBufferData(vb,0,0,vb.Length,0,MeshUpdateFlags.DontRecalculateBounds);
        var fmt=(IndexFormat)src.format;
        mesh.SetIndexBufferParams(ib.Length/(fmt==IndexFormat.UInt16?2:4),fmt);
        mesh.SetIndexBufferData(ib,0,0,ib.Length,MeshUpdateFlags.DontRecalculateBounds);
        mesh.subMeshCount=src.subs.Length;
        for(int i=0;i<src.subs.Length;i++){
            var sub=src.subs[i]; var desc=new SubMeshDescriptor(sub.first,sub.count,(MeshTopology)sub.top);
            desc.baseVertex=sub.baseVertex;desc.firstVertex=sub.firstVertex;desc.vertexCount=sub.vertexCount;desc.bounds=sub.Bounds();
            mesh.SetSubMesh(i,desc,MeshUpdateFlags.DontRecalculateBounds);
        }
        mesh.bounds=src.Bounds();
        AssetDatabase.CreateAsset(mesh,AssetPath(src.id,".asset"));
        assets[src.id]=mesh;
    }
    static string DecalGraph="Packages/com.unity.render-pipelines.universal/Shaders/Decal.shadergraph";
    static string TextureKey(Material m) => new[]{"_BaseMap","Base_Map","_MainTex"}.FirstOrDefault(p=>m.HasProperty(p));
    static string AlbedoPath(SourceMat s) => Folder+"/"+s.texture;
    static void ImportMaterial(SourceMat src) {
        string dest=AlbedoPath(src);
        if(!File.Exists(dest)){
            File.Copy(Path.Combine(SourceDir,src.texture),dest);
            AssetDatabase.ImportAsset(dest,ImportAssetOptions.ForceSynchronousImport);
        }
        var tex=AssetDatabase.LoadAssetAtPath<Texture2D>(dest);
        var shader=Shader.Find(src.sourceShader);
        if(shader==null || !shader.isSupported){
            shader=src.sourceShader=="Environment/Decal/DecalDefault" ? AssetDatabase.LoadAssetAtPath<Shader>(DecalGraph) : null;
            if(shader==null || !shader.isSupported)shader=Shader.Find("Universal Render Pipeline/Unlit");
        }
        var mat=new Material(shader){name=src.name};string key=TextureKey(mat);
        if(key==null || tex==null)throw new InvalidDataException("Missing albedo property: "+shader.name+" / "+src.name);
        mat.SetTexture(key,tex);mat.SetTextureScale(key,new Vector2(src.scale[0],src.scale[1]));mat.SetTextureOffset(key,new Vector2(src.offset[0],src.offset[1]));
        if(mat.HasProperty("_BaseColor"))mat.SetColor("_BaseColor",new Color(src.color[0],src.color[1],src.color[2],src.color[3]));
        AssetDatabase.CreateAsset(mat,AssetPath(src.id,".mat"));assets[src.id]=mat;
    }
    static void CheckMaterials(Sources input) {
        var rows=input.materials.Select(s=>{
            var m=AssetDatabase.LoadAssetAtPath<Material>(AssetPath(s.id,".mat"));var sh=m.shader;string key=TextureKey(m);
            var texture=key==null?null:m.GetTexture(key);string path=AssetDatabase.GetAssetPath(sh);
            return new MatCheck{id=s.id,sourceShader=s.sourceShader,shaderID=s.shaderID,actualShader=sh.name,shaderPath=path,
                supported=sh.isSupported,albedoOK=AssetDatabase.GetAssetPath(texture)==AlbedoPath(s),texturePath=AssetDatabase.GetAssetPath(texture),
                classification=sh.name==s.sourceShader?"EXACT":path==DecalGraph?"MAPPED":"APPROX_TEMP"};
        }).ToArray();
        File.WriteAllText(Path.Combine(RunDir,"material-readback.json"),JsonUtility.ToJson(new Materials{rows=rows},true));
    }
    static GameObject Build(Doc doc)
    {
        var root=new GameObject("STAGE01");
        var map=new Dictionary<string,GameObject>();
        foreach(var n in doc.nodes){
            string path=n.path,id=n.go,par=n.parent;
            var go=new GameObject(path.Split('/').Last()); map[id]=go;
            go.transform.SetParent(string.IsNullOrEmpty(par)?root.transform:map[par].transform,false);
            go.transform.localPosition=V(n.pos);var q=n.rot;
            go.transform.localRotation=new Quaternion(q[0],q[1],q[2],q[3]);
            go.transform.localScale=V(n.scale);go.SetActive(n.active);
            if(!string.IsNullOrEmpty(n.meshFilter)) go.AddComponent<MeshFilter>().sharedMesh=(Mesh)assets[n.mesh];
            if(!string.IsNullOrEmpty(n.renderer)){
                var r=go.AddComponent<MeshRenderer>();r.enabled=n.enabled;
                r.sharedMaterials=n.slots.Select(v=>string.IsNullOrEmpty(v)?null:(Material)assets[v]).ToArray();
            }
            if(n.decal!=null && !string.IsNullOrEmpty(n.decal.id)){
                var d=n.decal;var p=d.properties;var dp=go.AddComponent<DecalProjector>();dp.enabled=p.m_Enabled!=0;
                dp.material=(Material)assets[d.material];dp.size=p.m_Size;dp.pivot=p.m_Offset;
                dp.drawDistance=p.m_DrawDistance;dp.fadeScale=p.m_FadeScale;
                dp.startAngleFade=p.m_StartAngleFade;dp.endAngleFade=p.m_EndAngleFade;
                dp.uvScale=p.m_UVScale;dp.uvBias=p.m_UVBias;
                dp.fadeFactor=p.m_FadeFactor;dp.scaleMode=(DecalScaleMode)p.m_ScaleMode;
                dp.renderingLayerMask=p.m_DecalLayerMask;
            }
        }
        return root;
    }
    static void Readback(GameObject root,Doc doc,string run)
    {
        var ns=new List<NodeResult>();var meshes=new List<MeshResult>();
        var groups=doc.nodes.GroupBy(n=>n.parent??"").ToDictionary(g=>g.Key,g=>g.ToArray());var parents=new Dictionary<Transform,string>{{root.transform,""}};
        foreach(var t in root.GetComponentsInChildren<Transform>(true)){
            if(t==root.transform)continue;
            string path=AnimationUtility.CalculateTransformPath(t,root.transform);
            var n=groups[parents[t.parent]][t.GetSiblingIndex()];parents[t]=n.go;var g=t.gameObject;
            var filter=g.GetComponent<MeshFilter>();var rend=g.GetComponent<MeshRenderer>();var decal=g.GetComponent<DecalProjector>();
            ns.Add(new NodeResult{go=n.go,path=path,active=g.activeSelf,mesh=filter==null?null:Id(filter.sharedMesh),hasMeshFilter=filter!=null,hasRenderer=rend!=null,
                  enabled=rend!=null && rend.enabled,slots=rend==null?null:rend.sharedMaterials.Select(Id).ToArray(),decal=decal!=null,decalMaterial=decal==null?null:Id(decal.material),
                  local=Matrix(Matrix4x4.TRS(t.localPosition,t.localRotation,t.localScale)),world=Matrix(t.localToWorldMatrix)});
        }
        foreach(var a in doc.assets.Where(t=>t.type=="Mesh")){
            string id=a.id;var mesh=AssetDatabase.LoadAssetAtPath<Mesh>(AssetPath(id,".asset"));
            using(var data=MeshUtility.AcquireReadOnlyMeshData(mesh))
            using(var vertices=new NativeArray<Vector3>(mesh.vertexCount,Allocator.Temp)){
                data[0].GetVertices(vertices);var bytes=new byte[vertices.Length*12];
                Vector3 lo=Vector3.positiveInfinity,hi=Vector3.negativeInfinity;
                for(int i=0;i<vertices.Length;i++){
                    var v=vertices[i];lo=Vector3.Min(lo,v);hi=Vector3.Max(hi,v);
                    Buffer.BlockCopy(Arr(v),0,bytes,i*12,12);
                }
                meshes.Add(new MeshResult{id=id,vertexCount=vertices.Length,indexCount=Enumerable.Range(0,mesh.subMeshCount).Sum(i=>(long)mesh.GetIndexCount(i)),
                    bboxMin=Arr(lo),bboxMax=Arr(hi),vertexSHA=H(bytes)});
            }
        }
        File.WriteAllText(Path.Combine(run,"editor-readback.json"),JsonUtility.ToJson(new Result{nodes=ns.ToArray(),meshes=meshes.ToArray()},true));
    }
    static void RenderViews(GameObject root,string run)
    {
        var rects=root.GetComponentsInChildren<Renderer>().Where(r=>r.enabled).ToArray();
        var bounds=rects[0].bounds;foreach(var r in rects)bounds.Encapsulate(r.bounds);
        var cam=new GameObject("Fixed orthographic stage inspection").AddComponent<Camera>();
        cam.clearFlags=CameraClearFlags.SolidColor;cam.backgroundColor=new Color(.12f,.13f,.15f);
        cam.orthographic=true;cam.nearClipPlane=.1f;cam.farClipPlane=500;cam.aspect=16f/9;cam.allowHDR=false;
        foreach(var pair in new[]{new{label="front",dir=new Vector3(.22f,.40f,-1)},new{label="reverse",dir=new Vector3(-.60f,.55f,1)}}){
            cam.transform.SetPositionAndRotation(bounds.center+pair.dir.normalized*130,Quaternion.LookRotation(-pair.dir));
            var e=bounds.extents;var right=cam.transform.right;var up=cam.transform.up;
            float halfV=Vector3.Dot(e,new Vector3(Mathf.Abs(up.x),Mathf.Abs(up.y),Mathf.Abs(up.z)));
            float halfH=Vector3.Dot(e,new Vector3(Mathf.Abs(right.x),Mathf.Abs(right.y),Mathf.Abs(right.z)));
            cam.orthographicSize=1.05f*Mathf.Max(halfV,halfH/cam.aspect);
            var rt=new RenderTexture(1280,720,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);rt.Create();cam.targetTexture=rt;cam.Render();
            RenderTexture.active=rt;var tex=new Texture2D(1280,720,TextureFormat.RGB24,false);
            tex.ReadPixels(new Rect(0,0,1280,720),0,0);tex.Apply();
            File.WriteAllBytes(Path.Combine(run,"albedo-"+pair.label+".png"),tex.EncodeToPNG());RenderTexture.active=null;cam.targetTexture=null;
            rt.Release();Object.DestroyImmediate(rt);Object.DestroyImmediate(tex);
        }
    }
    public static void Bake()
    {
        Doc doc=Document(); Sources src=Inputs();
        if(!AssetDatabase.IsValidFolder(Folder))AssetDatabase.CreateFolder("Assets","StageContractGeometry");
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        foreach(var mesh in src.meshes)ImportMesh(mesh);
        foreach(var mat in src.materials)ImportMaterial(mat);
        AssetDatabase.SaveAssets();
        var root=Build(doc);PrefabUtility.SaveAsPrefabAsset(root,Folder+"/Stage.prefab");
        if(!EditorSceneManager.SaveScene(SceneManager.GetActiveScene(),Folder+"/Stage.unity"))throw new IOException("Scene save failed");
        Debug.Log("STAGE_S2_BAKED");
    }
    public static void Verify()
    {
        var scene=EditorSceneManager.OpenScene(Folder+"/Stage.unity");
        var root=scene.GetRootGameObjects().Single();
        Readback(root,Document(),RunDir);CheckMaterials(Inputs());
        typeof(LiveAll001Orchestrator).GetMethod("SetupPipeline", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null,null);
        RenderViews(root,RunDir);
        Debug.Log("STAGE_S2_VERIFIED");
    }
}
