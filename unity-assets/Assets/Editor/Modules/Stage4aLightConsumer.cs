using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using UnityEditor;

namespace TrueLive.All001
{
    // 此入口只消费固定源合同；原生叠轨必须有独立的已求值源组件。
    sealed class Stage4aLightConsumer : IDisposable
    {
        [Serializable] sealed class Op { public string op, component; public float[] value, offset, worldOffset; }
        [Serializable] sealed class Lamp
        {
            public string component, gameObject, cookiePPtr;
            public bool serializedActiveHierarchy, serializedEnabled;
            public int lightType;
            public float range, outerConeDeg, innerConeDeg;
            public Op position, forward, premultipliedLinearRGB;
        }
        [Serializable] sealed class DefaultValue { public string component,gameObject; public bool sourceEnabled,activeHierarchy; public float[] rgb; }
        [Serializable] sealed class Defaults { public DefaultValue[] lights; }
        readonly Dictionary<string,DefaultValue> defaults;

        [Serializable] sealed class Frame { public int frame; public Lamp[] nativeLights; }
        [Serializable] sealed class Record
        {
            public int frame, requested, resolvedColors, enabled, cookieAssignments;
            public int world, addHeadWorld, addHipsWorldXZ, worldDirection, aimAtHead, sourceSamples;
            public string[] fallbackLedger;
            public string[] missingColors, missingPose, missingCookies, signedColorStatus;
            public Vector3 headWorld, hipsWorld;
        }
        const string CookieCAB = "CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b.sharedAssets:";
        static readonly Dictionary<string,string> CookieNames = new Dictionary<string,string>
        {
            {CookieCAB+"1217","eff_gobo_atlas_all-001_03"}, {CookieCAB+"1218","eff_gobo_atlas_all-001_01"},
            {CookieCAB+"1219","eff_gobo_atlas_all-001_02"}
        };
        readonly LiveContext ctx;
        readonly string directory;
        readonly GameObject root;
        readonly Transform head, hips;
        readonly Dictionary<string,Texture2D> cookies;
        readonly Dictionary<string,Light> lights = new Dictionary<string,Light>();
        readonly Dictionary<int,Light> sourceLights = new Dictionary<int,Light>();
        readonly List<PlayableDirector> directors = new List<PlayableDirector>();
        StreamReader reader;
        string shard;
        int nextFrame, cachedFrame = -1;
        Frame cached;
        readonly GenericLightRig generic;
        public static bool Enabled => LiveSongConfig.Enabled || Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_ENABLED") == "1";
        public static Func<int,bool> AllowMissingWarmup;
        public Stage4aLightConsumer(LiveContext context, Dictionary<string,Texture2D> routedCookies)
        {
            ctx = context;
            if(LiveSongConfig.Enabled){generic=new GenericLightRig(ctx);return;}
            var defaultsPath=Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_DEFAULTS"); var source = string.IsNullOrEmpty(defaultsPath) ? null : JsonUtility.FromJson<Defaults>(File.ReadAllText(defaultsPath));
            defaults=source==null?new Dictionary<string,DefaultValue>():source.lights.ToDictionary(x=>x.component);
            if(source!=null && defaults.Count!=281) throw new InvalidDataException("Stage4a static source count");
            directory = Environment.GetEnvironmentVariable("GAKUMAS_STAGE4A_DIR");
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("GAKUMAS_STAGE4A_DIR");
            root = new GameObject("M5_Stage4a_NativeLights");
            head = ctx.Rig?.Nodes.SingleOrDefault(n => n != null && n.name == "Head");
            hips = ctx.Rig?.Nodes.SingleOrDefault(n => n != null && n.name == "Hips");
            cookies = routedCookies;
            if (ctx.VenueScene.IsValid() && ctx.VenueScene.isLoaded)
                foreach (var go in ctx.VenueScene.GetRootGameObjects())
                    foreach (var l in go.GetComponentsInChildren<Light>(true))
                    {
                        var key = GlobalObjectId.GetGlobalObjectIdSlow(l);
                        if (key.targetObjectId <= int.MaxValue) sourceLights[(int)key.targetObjectId] = l;
                    }
            if (ctx.TimelineScene.IsValid() && ctx.TimelineScene.isLoaded)
                foreach (var go in ctx.TimelineScene.GetRootGameObjects())
                    directors.AddRange(go.GetComponentsInChildren<PlayableDirector>(true));
        }
        static Vector3 Vec(float[] value)
        {
            if (value == null || value.Length != 3) throw new InvalidDataException("Stage4a vector length");
            return new Vector3(value[0],value[1],value[2]);
        }
        Frame Read(int frame)
        {
            if (frame == cachedFrame) return cached;
            string raw = null;
            var path = Path.Combine(directory,"f"+frame.ToString("D4")+".jsonl");
            if (!File.Exists(path) && !File.Exists(Path.Combine(directory,"aggregate.json"))) path = Path.Combine(directory,"gold-f"+frame.ToString("D4")+".jsonl");
            if (File.Exists(path)) raw = File.ReadAllText(path, Encoding.UTF8);
            else
            {
                int i=frame/466, first=i*466, last=first+465;
                var name=Path.Combine(directory,string.Format(CultureInfo.InvariantCulture,"shard-{0:D2}-{1:D4}-{2:D4}.jsonl",i,first,last));
                if (!File.Exists(name))
                {
                    if (AllowMissingWarmup != null && AllowMissingWarmup(frame)) return null;
                    throw new FileNotFoundException("Stage4a missing requested frame "+frame,name);
                }
                if (shard != name || frame < nextFrame)
                {
                    reader?.Dispose();reader=new StreamReader(name,Encoding.UTF8,true,131072);shard=name;nextFrame=first;
                }
                while(nextFrame<=frame)
                {
                    raw=reader.ReadLine(); if(raw==null) throw new EndOfStreamException(name);
                    nextFrame++;
                }
            }
            var value=JsonUtility.FromJson<Frame>(raw);
            if(value == null || value.frame!=frame || value.nativeLights==null || value.nativeLights.Length!=281 ||
               value.nativeLights.Select(l=>l.component).Distinct().Count()!=281)
                throw new InvalidDataException("Stage4a frame or light ownership mismatch: "+frame);
            cached=value;cachedFrame=frame;return value;
        }
        bool SourceColor(string component,int frame,out Vector3 color)
        {
            color=Vector3.zero;
            var key=component.Split(':');
            if(key.Length!=2 || key[0]!="CAB-cf11eb6f3c2a9d46bbdcc77619f02f9b" || !int.TryParse(key[1],out var id) || !sourceLights.TryGetValue(id,out var source))return false;
            // Require the evaluated director that binds the source hierarchy, not a coincident scene time.
            bool bound=directors.Any(d=>d.playableGraph.IsValid() && Math.Abs(d.time-frame/30.0)<0.0001 &&
                d.playableAsset!=null && d.playableAsset.outputs.Any(o=>{
                    var obj=d.GetGenericBinding(o.sourceObject);
                    var node=obj as GameObject ?? (obj as Component)?.gameObject;
                    return node!=null && (source.transform==node.transform || source.transform.IsChildOf(node.transform));
                }));
            if(!bound)return false;
            var c=source.color.linear*source.intensity;color=new Vector3(c.r,c.g,c.b);return true;
        }
        public void Apply(int number)
        {
            if(generic!=null){generic.Evaluate(number);return;}
            var state=Read(number);
            if (state == null) { root.SetActive(false); return; }
            root.SetActive(true);
            var fallback=new List<string>();
            var missingColors=new List<string>();var missingPose=new List<string>();var missingCookies=new List<string>();var signed=new List<string>();
            var log=new Record {frame=number,requested=state.nativeLights.Length,headWorld=head==null?Vector3.zero:head.position,hipsWorld=hips==null?Vector3.zero:hips.position};
            foreach(var row in state.nativeLights)
            {
                if(!lights.TryGetValue(row.component,out var light))
                {
                    var go=new GameObject("S4A|"+row.component);
                    go.transform.SetParent(root.transform,false);light=go.AddComponent<Light>();
                    light.shadows=LightShadows.None;lights.Add(row.component,light);
                }
                bool valid=true;bool forcedOff=false;
                Vector3 pos;
                switch(row.position.op)
                {
                    case "world":pos=Vec(row.position.value);log.world++;break;
                    case "addHeadWorld":pos=log.headWorld+Vec(row.position.offset);valid=head!=null;log.addHeadWorld++;break;
                    case "addHipsWorldXZ":pos=new Vector3(log.hipsWorld.x,0,log.hipsWorld.z)+Vec(row.position.offset);valid=hips!=null;log.addHipsWorldXZ++;break;
                    default:throw new InvalidDataException("Stage4a position "+row.position.op);
                }
                light.transform.position=pos;Vector3 forward;
                switch(row.forward.op)
                {
                    case "worldDirection":forward=Vec(row.forward.value);log.worldDirection++;break;
                    case "aimAtHead":forward=log.headWorld+Vec(row.forward.worldOffset)-pos;valid &= head!=null;log.aimAtHead++;break;
                    default:throw new InvalidDataException("Stage4a direction "+row.forward.op);
                }
                if(forward.sqrMagnitude>1e-12f)
                    light.transform.rotation=Quaternion.LookRotation(forward,Mathf.Abs(Vector3.Dot(forward.normalized,Vector3.up))>.999f?Vector3.forward:Vector3.up);
                else if(row.lightType!=2)valid=false;
                if(!valid)missingPose.Add(row.component);
                light.type=(LightType)row.lightType;light.range=row.range;
                if(light.type==LightType.Spot){light.spotAngle=row.outerConeDeg;light.innerSpotAngle=row.innerConeDeg;}
                light.cookie=null;
                if(row.cookiePPtr!=null && row.cookiePPtr.Length>0)
                {
                    if(CookieNames.TryGetValue(row.cookiePPtr,out var name) && cookies.TryGetValue(name,out var tex) && tex!=null)
                    { light.cookie=tex;log.cookieAssignments++; }
                    else {missingCookies.Add(row.component+"="+row.cookiePPtr);valid=false;}
                }
                var op=row.premultipliedLinearRGB;Vector3 rgb;
                if(op.op=="value")rgb=Vec(op.value);
                else if(op.op=="sampleBoundNativePremultiplied" && op.component==row.component)
                {
                    if(SourceColor(op.component,number,out rgb))log.sourceSamples++;
                    else
                    {
                        if (!defaults.TryGetValue(row.component,out var d) || d.gameObject!=row.gameObject)
                            { missingColors.Add(row.component); valid=false; rgb=Vector3.zero; } else {
                        rgb=Vec(d.rgb);
                        forcedOff=!d.sourceEnabled || !d.activeHierarchy || Mathf.Max(rgb.x,Mathf.Max(rgb.y,rgb.z))<=0;
                        if(forcedOff)rgb=Vector3.zero;
                        fallback.Add(row.component+(forcedOff?" SERIALIZED_DEFAULT_BLACK_DISABLED":" SERIALIZED_DEFAULT_POSITIVE")); }
                    }
                }
                else throw new InvalidDataException("Stage4a premultiplied op "+op.op);
                float magnitude=Mathf.Max(rgb.x,Mathf.Max(rgb.y,rgb.z));
                float minimum=Mathf.Min(rgb.x,Mathf.Min(rgb.y,rgb.z));
                if(!float.IsFinite(magnitude) || !float.IsFinite(minimum))throw new InvalidDataException("Stage4a RGB");
                if(minimum<0 && magnitude<=0)magnitude=minimum;
                else if(minimum<0){forcedOff=true;magnitude=0;rgb=Vector3.zero;fallback.Add(row.component+" ENGINE_NON_NEGATIVE_CLAMP");}
                if(magnitude!=0)
                    light.color=new Color(rgb.x/magnitude,rgb.y/magnitude,rgb.z/magnitude,1).gamma;
                else light.color=Color.black;
                light.intensity=magnitude;
                if(magnitude<0)
                {
                    signed.Add(row.component+" requested="+magnitude.ToString("R",CultureInfo.InvariantCulture)+" observed="+light.intensity.ToString("R",CultureInfo.InvariantCulture));
                    if(light.intensity!=magnitude){forcedOff=true;light.color=Color.black;light.intensity=0;fallback.Add(row.component+" ENGINE_NON_NEGATIVE_CLAMP");}
                }
                if(valid)log.resolvedColors++;
                light.enabled=valid && !forcedOff && row.serializedActiveHierarchy && row.serializedEnabled;
                if(light.enabled)log.enabled++;
            }
            ctx.StageDrivenLights=lights.Count;
            ctx.StageLitLights=lights.Values.Count(l=>l.enabled && l.intensity!=0);
            log.fallbackLedger=fallback.ToArray();
            log.signedColorStatus=signed.ToArray();
            log.missingColors=missingColors.ToArray();log.missingPose=missingPose.ToArray();log.missingCookies=missingCookies.ToArray();
            var outPath=Path.Combine(ctx.OutDir,"stage4a-consumed");
            Directory.CreateDirectory(outPath);
            File.WriteAllText(Path.Combine(outPath,"f"+number.ToString("D4")+".json"),JsonUtility.ToJson(log));
        }
        public void Dispose()
        {
            generic?.Dispose();
            reader?.Dispose();
            if(root!=null)UnityEngine.Object.DestroyImmediate(root);
        }
    }
}
