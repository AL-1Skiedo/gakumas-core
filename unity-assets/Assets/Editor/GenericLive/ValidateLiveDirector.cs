using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using TrueLive.All001;

// Editor-only numerical test. This never applies actor height correction or renders a frame.
// Use -executeMethod ValidateLiveDirector.Run and set M9_OUT_DIR to a child of the config directory.
public static class ValidateLiveDirector
{
    sealed class Case
    {
        public int shot;
        public string kind;
        public double time;
        public Case(int index,string label,double t) { shot=index; kind=label; time=t; }
    }
    static string Digest(string path)
    {
        using(var hash=SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(File.ReadAllBytes(path))).Replace("-","").ToLowerInvariant();
    }
    // Independent consumer of source JSON. Avoid LiveShot.Apply, SourceScalarCurve.Sample,
    // and JsonUtility here so a reader precision problem is visible at the cut.
    static float Value(JToken curve,double t)
    {
        var times=(JArray)curve["times"];
        if(times.Count==0)return (float)(double)curve["value"];
        int n=times.Count-1;
        while(n>0 && (double)times[n]>t)n--;
        double key=(double)times[n];
        var coeff=(JArray)curve["coefficients"];
        int start=4*n;
        double dt=key < -1e30 ? 0 : t-key;
        double z=(double)coeff[start+3]+dt*(double)coeff[start+2]+dt*dt*(double)coeff[start+1]+dt*dt*dt*(double)coeff[start];
        return (float)z;
    }
    static double QError(Quaternion a,Quaternion b)
    {
        double sign=Quaternion.Dot(a,b)<0 ? -1.0 : 1.0;
        double x=a.x-sign*b.x,y=a.y-sign*b.y,z=a.z-sign*b.z,w=a.w-sign*b.w;
        return Math.Sqrt(x*x+y*y+z*z+w*w);
    }
    static object Test(string path,StreamWriter log,ref int failed)
    {
        var song=JsonUtility.FromJson<LiveSongConfig>(File.ReadAllText(path));
        song.directorPath=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path),song.directorPath));
        var doc=JObject.Parse(File.ReadAllText(song.directorPath));
        var shots=(JArray)doc["shots"];
        var cases=new List<Case>();
        double Start(int k)=>(double)shots[k]["start"];
        double End(int k)=>(double)shots[k]["end"];
        for(int i=0;i<shots.Count;i++)
        {
            double t=Start(i),len=End(i)-t;
            if(i>0)cases.Add(new Case(i-1,"before",t-Math.Min(1e-6,(t-Start(i-1))/4)));
            cases.Add(new Case(i,"cut",t));
            cases.Add(new Case(i,"after",t+Math.Min(1e-6,len/4)));
            cases.Add(new Case(i,"middle",t+len/2));
        }
        cases.Add(new Case(shots.Count-1,"tail",End(shots.Count-1)-1e-6));
        if(doc["childHold"] is JObject child)
        {
            int last=shots.Count-1;
            double hold=(double)doc["holdAt"],end=(double)child["childEnd"],master=(double)child["masterEnd"];
            if(!(hold<end && end==End(last) && end<master))throw new InvalidDataException("Invalid hold interval");
            cases.Add(new Case(last,"hold-tick",hold));
            cases.Add(new Case(last,"child-end",end));
            cases.Add(new Case(last,"hold-middle",(end+master)/2));
            cases.Add(new Case(last,"master-tail",master-1e-6));
        }
        for(int i=0;i<shots.Count;i++)
        {
            if(!(shots[i]["relativeHeight"] is JObject height))continue;
            var keys=height["curves"].SelectMany(curve=>curve["times"].Values<double>())
                .Where(t=>t>=Start(i) && t<End(i)).Distinct().OrderBy(t=>t).ToArray();
            for(int j=0;j<keys.Length;j++)
            {
                cases.Add(new Case(i,"height-key-"+j,keys[j]));
                if(j>0)cases.Add(new Case(i,"height-between-"+j,(keys[j-1]+keys[j])/2));
            }
        }
        for(int i=shots.Count-1;i>=0;i--)cases.Add(new Case(i,"reverse-cut",Start(i)));
        var owner=new GameObject("Director validation");
        var camera=owner.AddComponent<Camera>();
        camera.enabled=false;
        camera.usePhysicalProperties=true;
        int errors=0;
        var maxima=new double[6];
        try
        {
            using(var director=new LiveCameraTimeline(camera,song,beforeActorAdjustment:true))
            {
                var field=typeof(LiveCameraTimeline).GetField("track",BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
                if(field==null)throw new MissingFieldException("Camera Timeline track");
                var track=(LiveCameraTrack)field.GetValue(director);
                if(!track.Mixer.IsValid() || track.Mixer.GetInputCount()!=shots.Count)throw new InvalidOperationException("Input count");
                foreach(var c in cases)
                {
                    var shot=shots[c.shot];
                    int index=c.shot;
                    double t=c.time;
                    string kind=c.kind,expected=(string)shot["name"],timeline=song.timeline;
                    try
                    {
                        var actual=director.Evaluate(t);
                        var mixer=track.Mixer;
                        double maxWeightError=0;
                        var weights=new List<object>();
                        for(int k=0;k<shots.Count;k++)
                        {
                            float w=mixer.GetInputWeight(k);
                            maxWeightError=Math.Max(maxWeightError,Math.Abs(w-(k==index ? 1 : 0)));
                            if(w!=0)weights.Add(new {k,w,local=mixer.GetInput(k).GetTime()});
                        }
                        double local=mixer.GetInput(index).GetTime();
                        double want=(Math.Min(t, (double?)doc["holdAt"] ?? double.PositiveInfinity)-(double)shot["animStart"])*(double)shot["speed"]+(double)shot["clipIn"];
                        double u=Math.Min((double)shot["stop"],Math.Max(0,want));
                        float[] values=shot["curves"].Select(x=>Value(x,u)).ToArray();
                        var xyz=new Vector3(values[0],values[1],values[2]);
                        var q=new Quaternion(values[3],values[4],values[5],values[6]).normalized*
                            Quaternion.AngleAxis((float)shot["dutch"],Vector3.forward);
                        var p=camera.transform.position;
                        var r=camera.transform.rotation;
                        var shift=camera.lensShift;
                        double near=camera.nearClipPlane,far=camera.farClipPlane,focal=camera.focalLength;
                        double optics=new[]{Math.Abs(near-(float)shot["near"]),Math.Abs(far-(float)shot["far"]),
                            Math.Abs((double)shift.x-(float)shot["shiftX"]),Math.Abs((double)shift.y-(float)shot["shiftY"])}.Max();
                        var errorsHere=new double[]{maxWeightError,Math.Abs(local-want),Vector3.Distance(p,xyz),
                            QError(r,q),Math.Abs(focal-values[7]),optics};
                        for(int k=0;k<maxima.Length;k++)maxima[k]=Math.Max(maxima[k],errorsHere[k]);
                        bool pass=actual.name==expected && actual.cameraKey.SequenceEqual(shot["cameraKey"].Values<string>()) &&
                            errorsHere[0]<=1e-6 && errorsHere[1]<=1e-9 && errorsHere[2]<=1e-5 &&
                            errorsHere[3]<=1e-5 && errorsHere[4]<=1e-4 && errorsHere[5]<=1e-5;
                        object relativeHeight=null;
                        if(shot["relativeHeight"] is JObject h)
                        {
                            double childTime=Math.Min(t,(double?)doc["holdAt"] ?? double.PositiveInfinity);
                            double clock=Math.Min(childTime,(double)h["stop"]);
                            float lo=Value(h["curves"][0],clock),hi=Value(h["curves"][1],clock);
                            var ext=actual.relativeHeight;
                            var pair=ext.At(childTime);
                            var tests=new[]{140f,155f,170f}.Select(cm=>{
                                float scale=cm/155f*0.8981165289878845f;
                                float y=RelativeCameraHeight.PositionY(p.y,pair,scale);
                                double reference=xyz.y+lo+(hi-lo)*(cm-140.0)/30.0;
                                return new {cm,y,reference,error=Math.Abs(y-reference)};
                            }).ToArray();
                            pass=pass && ext.actorIndex==(int)h["actorIndex"] &&
                                ext.controllerKey.SequenceEqual(h["controllerKey"].Values<string>()) &&
                                Math.Abs(pair.x-lo)<=1e-6 && Math.Abs(pair.y-hi)<=1e-6 && tests.All(x=>x.error<=1e-5);
                            relativeHeight=new {ext.actorIndex,clock,lo,hi,tests};
                        }
                        if(!pass)errors++;
                        log.WriteLine(JsonConvert.SerializeObject(new {timeline,index,kind,t,expected,actual=actual.name,actual.cameraKey,
                            local,want,weights,source=values,position=new[]{p.x,p.y,p.z},rotation=new[]{r.x,r.y,r.z,r.w},
                            focal,near,far,shift=new[]{shift.x,shift.y},errors=errorsHere,relativeHeight,pass}));
                    }
                    catch(Exception ex)
                    {
                        errors++;
                        log.WriteLine(JsonConvert.SerializeObject(new {timeline,index,kind,t,expected,pass=false,error=ex.ToString()}));
                    }
                }
            }
        }
        finally { UnityEngine.Object.DestroyImmediate(owner); }
        failed+=errors;
        return new {song.timeline,song.programId,sourceSha256=(string)doc["sourceSha256"],inputSha256=Digest(song.directorPath),
            shots=shots.Count,samples=cases.Count,failures=errors,maxima,pass=errors==0};
    }
    public static void Run()
    {
        string dir=Path.GetFullPath(Environment.GetEnvironmentVariable("M9_OUT_DIR")??throw new InvalidOperationException("M9_OUT_DIR"));
        Directory.CreateDirectory(dir);
        int failed=0;
        var songs=new List<object>();
        using(var log=new StreamWriter(Path.Combine(dir,"director-samples.jsonl"),false))
        {
            string list=Environment.GetEnvironmentVariable("GENERIC_DIRECTOR_SCHEDULE");
            string[] paths=string.IsNullOrEmpty(list) ? new[]{"solo.json","trio.json"} : File.ReadAllLines(list);
            if(paths.Length==0)throw new InvalidDataException("Empty camera batch");
            foreach(string file in paths)
            {
                try { songs.Add(Test(Path.Combine(Directory.GetParent(dir).FullName,file),log,ref failed)); }
                catch(Exception ex) { failed++; songs.Add(new {file,pass=false,error=ex.ToString()}); }
                log.Flush();
            }
        }
        var result=new {unity=Application.unityVersion,scope="Camera Timeline before performer adjustment, without rendering",
            errorOrder=new[]{"weight","localSeconds","position","quaternionChord","focalLength","nearFarShift"},
            tolerances=new[]{1e-6,1e-9,1e-5,1e-5,1e-4,1e-5},songs,failed,pass=failed==0};
        var json=JsonConvert.SerializeObject(result,Formatting.Indented);
        File.WriteAllText(Path.Combine(dir,"director-checks.json"),json);
        Debug.Log(json);if(failed==0)File.WriteAllText(Path.Combine(dir,"done.txt"),"director checks passed");
        if(Application.isBatchMode)EditorApplication.Exit(failed==0?0:3);
        else if(failed!=0)throw new InvalidOperationException("Camera validation failed");
    }
}
