#if !UNITY_EDITOR
using UnityEngine;
using System;
using System.IO;
using System.Linq;
using TrueLive.Replay;
using Object=UnityEngine.Object;
namespace TrueLive.All001
{
    // Catalog contains pose data and camera clips only. All scene rendering runs through M5/M7/M8.
    internal sealed class GenericCastModule:ILiveModule
    {
        [Serializable] public class Program {public string id,stage;}
        [Serializable] public class Library {public Program[] programs;}
        [Serializable] public class Stage {public float previewSensorHeight;}
        public string Id=>"Cast";
        public int Order=>10;
        GameObject root;
        internal GenericLiveCast cast;
        public bool PhysicsEnabled=true;
        [Serializable] public class FaceSet {public FaceLayer[] layers;}
        [Serializable] public class FaceLayer
        {
            public int slot,width,height,mips,vertices,filter,wrap;
            public bool linear;
            public string image,material,texture,uv;
            public LivePerformance.Curve curve;
            public bool useMaterialWeight;
            [NonSerialized] public Material target;
            [NonSerialized] public Texture2D map;
            public void Bind(Transform root,string folder)
            {
                if (useMaterialWeight)
                {
                    if (curve?.times?.Length>0 || curve?.coefficients?.Length>0)
                        throw new InvalidDataException("Conflicting LayerMap weight sources");
                }
                else if (curve?.times==null || curve.times.Length==0 || curve.coefficients==null ||
                         curve.coefficients.Length!=curve.times.Length*4)
                    throw new InvalidDataException("Missing or invalid LayerMap weight curve");
                var draw=root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Single(r=>
                    r.sharedMesh.vertexCount==vertices && r.sharedMaterials.Any(m=>m.name==material));
                target=draw.sharedMaterials.First(m=>m.name==material);
                byte[] raw=File.ReadAllBytes(Path.Combine(folder,uv));
                if(raw.Length!=vertices*8)throw new InvalidDataException("Layer UV1");
                var values=new float[vertices*2];Buffer.BlockCopy(raw,0,values,0,raw.Length);
                var channels=new Vector2[vertices];
                for(int i=0;i<vertices;i++)channels[i]=new Vector2(values[2*i],values[2*i+1]);
                draw.sharedMesh.uv2=channels;
                map=new Texture2D(width,height,TextureFormat.BC7,mips,linear)
                    {name=texture,wrapMode=(TextureWrapMode)wrap,filterMode=(FilterMode)filter};
                map.LoadRawTextureData(File.ReadAllBytes(Path.Combine(folder,image)));
                map.Apply(false,true);
                target.SetTexture("_LayerMap",map);
                target.EnableKeyword("_LAYERMAP_ON");
            }
        }
        FaceLayer[] layers=Array.Empty<FaceLayer>();
        LiveCameraTimeline director;
        Program program;
        ActorWindPass wind;
        public void Initialize(LiveContext ctx)
        {
            var c=LiveSongConfig.Current;
            program=JsonUtility.FromJson<Library>(File.ReadAllText(c.castProgram)).programs.Single(x=>x.id==c.programId);
            var folder=Path.GetDirectoryName(c.castProgram);
            var stage=JsonUtility.FromJson<Stage>(File.ReadAllText(Path.Combine(folder,program.stage)));
            var camera=ctx.MainCamera=new GameObject("Director").AddComponent<Camera>();
            camera.enabled=false;camera.usePhysicalProperties=true;camera.allowMSAA=false;
            camera.sensorSize=new Vector2(36,stage.previewSensorHeight);camera.gateFit=Camera.GateFitMode.Vertical;
            director=new LiveCameraTimeline(camera,c);
            root=new GameObject("Cast");
            cast=GenericLiveCast.Open(folder,program.stage,root.transform);cast.Camera=camera;
            if(!string.IsNullOrEmpty(c.faceBindings))
            {
                layers=JsonUtility.FromJson<FaceSet>(File.ReadAllText(c.faceBindings)).layers;
                foreach(var layer in layers)layer.Bind(cast.GetRoot(layer.slot),Path.GetDirectoryName(c.faceBindings));
            }
            if(!string.IsNullOrEmpty(c.actorWindPath))
                wind=new ActorWindPass(camera,c.actorWindPath,slot=>cast.GetRoot(slot)
                    .GetComponentsInChildren<Transform>(true).Single(t=>t.name=="Hips"));
            ctx.CastNodes=Enumerable.Range(0,cast.Count).Select(i=>cast.GetRoot(i).GetComponentsInChildren<Transform>(true)).ToArray();
            ctx.ActorRenderers=root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            ctx.ManagedActorMaterials.AddRange(ctx.ActorRenderers.SelectMany(r=>r.sharedMaterials).Distinct());
            Debug.Log($"[GenericCast] slots={cast.Count} renderers={ctx.ActorRenderers.Length} materials={ctx.ManagedActorMaterials.Count}");
        }
        public void EvaluateFrame(LiveContext ctx,int frameIndex,double t)
        {
            var camera=ctx.MainCamera;
            var directorTime=SampleCost.Track(SamplePart.Director);
            var s=director.Evaluate(t);
            directorTime.Dispose();
            if(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_CAMERA_QA")=="1")
                Debug.Log(FormattableString.Invariant($"[CameraBinding] frame={frameIndex} start={s.start:R} key={string.Join(":",s.cameraKey)}"));
            ctx.CurrentShotName=s.name;ctx.CurrentActorFrame=frameIndex;ctx.CurrentFocalLength=camera.focalLength;
            using(SampleCost.Track(SamplePart.Wind))wind?.Prepare(t);
            cast.Evaluate(t,PhysicsEnabled);
            foreach(var layer in layers)
            {
                // Surface already applied the original material floats, including _LayerWeight.
                if (layer.useMaterialWeight) continue;
                float value=layer.curve.Sample(t);
                layer.target.SetFloat("_LayerWeight",value);
                if(Application.isEditor)Debug.Log($"[FaceLayer] frame={frameIndex} slot={layer.slot} texture={layer.map.name} value={value:R}");
            }
        }
        public void WriteReport(LiveContext ctx,string dir)=>File.WriteAllText(Path.Combine(dir,"cast.txt"),cast.Status);
        public void Cleanup(LiveContext ctx)
        {
            foreach(var layer in layers)if(layer.map)Object.DestroyImmediate(layer.map);
            director?.Dispose();director=null;
            wind?.Dispose();wind=null;
            cast?.Dispose();if(root)Object.DestroyImmediate(root);
            if(ctx.MainCamera)Object.DestroyImmediate(ctx.MainCamera.gameObject);
        }
    }
}
#endif
