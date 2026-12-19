using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using UnityEngine;
using NV=System.Numerics.Vector3;
#pragma warning disable 0649

namespace TrueLive.All001
{
    // Component-only QA. This entry loads the real shader, textures, local bind poses
    // and cue stream. The camera is a roll reference only. No shot is rendered.
    public static class LaserProbe
    {
        [Serializable] sealed class Item { public string path,sha; }
        [Serializable] sealed class ListFile { public Item[] programs; }
        [Serializable] sealed class Marker { public string id,bone; public int slot; }
        [Serializable] sealed class Range { public int first,last; }
        [Serializable] sealed class Source
        {
            public Marker[] actors;
            public Range[] windows;
            public string programSHA,streamSHA;
        }
        static string Check(string file,string expected)
        {
            using var hash=SHA256.Create();
            using var stream=File.OpenRead(file);
            string digest=BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
            if(digest!=expected) throw new InvalidDataException("Probe source SHA mismatch "+file);
            return digest;
        }
        static string Q(Quaternion v)=>$"{v.x:R},{v.y:R},{v.z:R},{v.w:R}";
        static void Inspect(Item item,string dest)
        {
            Check(item.path,item.sha);
            var input=JsonUtility.FromJson<Source>(File.ReadAllText(item.path));
            Environment.SetEnvironmentVariable("GAKUMAS_LIVE_CONFIG",item.path);
            LiveSongConfig.Reset();
            Directory.CreateDirectory(dest);
            Environment.SetEnvironmentVariable("M9_OUT_DIR",dest);
            var cfg=LiveSongConfig.Current;
            Check(cfg.motionPath,input.programSHA);
            Check(cfg.stageStream,input.streamSHA);
            var context=new LiveContext{ActorRenderers=Array.Empty<SkinnedMeshRenderer>()};
            var camera=new GameObject("Probe roll reference");
            try
            {
                context.MainCamera=camera.AddComponent<Camera>();
                context.MainCamera.enabled=false;
                GenericStage.Build(context);
                int slots=input.actors.Length==0?0:input.actors.Max(v=>v.slot)+1;
                var origins=new NV[slots];
                context.CastNodes=new Transform[slots][];
                for(int slot=0;slot<slots;++slot)
                {
                    var markers=input.actors.Where(v=>v.slot==slot).ToArray();
                    context.CastNodes[slot]=markers.Select(v=>GenericStage.Find(v.id)).ToArray();
                    var root=markers.SingleOrDefault(v=>string.IsNullOrEmpty(v.bone));
                    if(root!=null)
                    {
                        var p=GenericStage.Find(root.id).position;
                        origins[slot]=new NV(p.x,p.y,p.z);
                    }
                }
                string text=File.ReadAllText(cfg.motionPath);
                var m=JsonUtility.FromJson<LightProgram>(text);
                StageDevices.Bind(m,context,text);
                foreach(var mat in m.lasers.Select(l=>l.ObservedRenderer.sharedMaterial).Distinct())
                {
                    if(!GenericStage.OriginalLaser(mat) || !mat.GetTexture("_BaseMap") || !mat.GetTexture("_NoiseMap") ||
                        !mat.SetPass(0))throw new InvalidDataException("Missing native laser pass or textures");
                    Debug.Log($"[LaserProbeMaterial] timeline={cfg.timeline} shader={mat.shader.name} pass={mat.GetPassName(0)} main={mat.GetTexture("_BaseMap").name} noise={mat.GetTexture("_NoiseMap").name} near={mat.GetFloat("_SoftParticleNear"):R} far={mat.GetFloat("_SoftParticleFar"):R}");
                }
                int count=0,enabled=0,lit=0;
                using var writer=new StreamWriter(Path.Combine(dest,"device.tsv"));
                writer.WriteLine("frame\taddress\troot\tenabled\tactive\tvisible\tvertices\tindices\th\tv");
                foreach(var range in input.windows)
                for(int frame=range.first;frame<=range.last;frame++)
                {
                    LiveSongConfig.SetSample(frame,frame/cfg.fps);
                    m.EvaluateLasers(frame/cfg.fps,context.MainCamera,origins);
                    foreach(var device in m.lasers)
                    {
                        var renderer=device.ObservedRenderer;
                        var mesh=renderer.GetComponent<MeshFilter>().sharedMesh;
                        var h=GenericStage.Find(device.h).localRotation;
                        var v=GenericStage.Find(device.v).localRotation;
                        uint indices=mesh.subMeshCount==0?0:mesh.GetIndexCount(0);
                        if(renderer.enabled)
                        {
                            ++enabled;
                            if(device.visible<=0 || indices==0 || mesh.vertexCount==0)throw new InvalidDataException("Empty enabled laser "+device.root);
                            if(renderer.gameObject.activeInHierarchy)++lit;
                        }
                        ++count;
                        writer.WriteLine($"{frame}\t{device.address}\t{device.root}\t{renderer.enabled}\t{renderer.gameObject.activeInHierarchy}\t{device.visible}\t{mesh.vertexCount}\t{indices}\t{Q(h)}\t{Q(v)}");
                    }
                }
                Debug.Log($"[LaserProbe] timeline={cfg.timeline} samples={count} enabled={enabled} active={lit}");
                if(enabled==0)throw new InvalidDataException("No enabled lasers in interval");
            }
            finally { GenericStage.Cleanup();UnityEngine.Object.DestroyImmediate(camera); }
        }
        public static void Run()
        {
            var prior=CultureInfo.CurrentCulture;
            string file=Environment.GetEnvironmentVariable("GAKUMAS_LIVE_CONFIG");
            string directory=Environment.GetEnvironmentVariable("M9_OUT_DIR");
            try
            {
                CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
                string dest=Environment.GetEnvironmentVariable("GAKUMAS_LASER_RESULT");
                var source=JsonUtility.FromJson<ListFile>(File.ReadAllText(Environment.GetEnvironmentVariable("GAKUMAS_LASER_PROBE")));
                if(source.programs.Length==0 || (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any()))
                    throw new InvalidDataException("Laser probe requires inputs and a fresh output directory");
                foreach(var item in source.programs)Inspect(item,Path.Combine(dest,Path.GetFileNameWithoutExtension(item.path)));
                File.WriteAllText(Path.Combine(dest,"complete.txt"),source.programs.Length.ToString());
            }
            finally
            {
                CultureInfo.CurrentCulture=prior;
                Environment.SetEnvironmentVariable("GAKUMAS_LIVE_CONFIG",file);
                Environment.SetEnvironmentVariable("M9_OUT_DIR",directory);
            }
        }
    }
}
#pragma warning restore 0649