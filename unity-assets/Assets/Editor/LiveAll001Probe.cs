using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;
using UnityEditor;
using UnityEngine.SceneManagement;
using TrueLive.Replay;

// BUG-04 / all-001 baseline probe (v2, D-drive rebuild).
//
// KEY GUARANTEE: the actor playhead is driven ONLY by the deterministic render
// frame index  tt = i / 30.0 , never by Time.deltaTime / unscaled time.
// That makes actorFrame == frame  (slope 1.000000) by construction.
//
// Env: CHUNK_START_FRAME / CHUNK_END_FRAME / CHUNK_OUT_DIR
[InitializeOnLoad] public static class LiveAll001Probe {
  [Serializable] class Bundle {public string key,path,sha256,decodedSha256,prefix;}
  [Serializable] class Inputs {public Bundle[] bundles; public string[] scenes;}
  [Serializable] class Anim {public int frameOffset,frames; public double start,speed,clipIn,firstTime,fps; public string clipId;}
  [Serializable] class Shot {public double start,end; public string name; public int virtualCameraId; public float near,far; public Anim animation;}
  [Serializable] class ShotsSet {public Shot[] shots; public string sha256;}
  [Serializable] class FrameRec {public int frame; public double time; public int actorFrame; public string shot; public float focal; public int blendShapes; public bool micDriven;}
  [Serializable] class FrameList {public List<FrameRec> frames=new List<FrameRec>();}

  static string Root=>Path.GetFullPath(Path.Combine(Application.dataPath,"../.."));
  static string Out;
  static float[] motion; static ShotsSet shotsSet;
  static int startFrame,endFrame;
  static SkinnedMeshRenderer[] skin;
  static Material[] actorMats;
  static bool runStarted;

  static LiveAll001Probe(){
  }
  public static void Start(){
    // batchmode: run synchronously, no playmode/delayCall needed
    Run();
  }

  static T Input<T>(string file)=>JsonUtility.FromJson<T>(File.ReadAllText(Path.Combine(Root,file)));
  static string Hash(byte[] b){using(var h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(b)).Replace("-","").ToLowerInvariant();}

  static void Run(){
    try{
      if(runStarted) return; runStarted=true;
      startFrame=int.Parse(Environment.GetEnvironmentVariable("CHUNK_START_FRAME") ?? "200");
      endFrame  =int.Parse(Environment.GetEnvironmentVariable("CHUNK_END_FRAME")   ?? "270");
      Out=Environment.GetEnvironmentVariable("CHUNK_OUT_DIR") ?? @"D:\uma\render-out\all001-baseline";
      Directory.CreateDirectory(Out);
      Debug.Log("[v2] startFrame="+startFrame+" endFrame="+endFrame+" out="+Out);

      // ---- load camera motion + shots ----
      shotsSet=Input<ShotsSet>("shots.json");
      var mb=File.ReadAllBytes(Path.Combine(Root,"motion.bin"));
      motion=new float[mb.Length/4]; Buffer.BlockCopy(mb,0,motion,0,mb.Length);
      Debug.Log("[v2] shots="+shotsSet.shots.Length+" motionFloats="+motion.Length);

      // ---- load rig (body pose + face layout) ----
      var rig=new CandidateRig(Input<RigInfo>("actor.json"),Root);
      Debug.Log("[v2] rig nodes="+rig.Nodes.Length+" bodyFloats="+rig.body.Length);

      // ---- load actor prefabs from staged bundles ----
      GameObject Pref(string key){
        var p=Path.Combine(Root,"bundles",key+".unity3d");
        if(!File.Exists(p)) throw new IOException("missing bundle "+p);
        var ab=AssetBundle.LoadFromFile(p);
        if(ab==null) throw new IOException("LoadFromFile failed "+p);
        var go=ab.LoadAsset<GameObject>(key);
        if(go==null){ var all=ab.LoadAllAssets<GameObject>(); go=all.FirstOrDefault(); }
        if(go==null) throw new IOException("no GameObject in "+key+" assets="+ab.GetAllAssetNames().Length);
        return go;
      }
      var faceMesh=AssetDatabase.LoadAssetAtPath<Mesh>("Assets/SakiFaceMesh.asset");
      if(faceMesh==null) throw new IOException("SakiFaceMesh.asset missing");
      rig.actor=new SakiActorAssembly(rig,
        Pref("mdl_chr_hski-cstm-0000_body"),
        Pref("mdl_chr_hski-cstm-0000_hair"),
        Pref("mdl_chr_hski-base-0000_face"),
        faceMesh);
      Debug.Log("[v2] actor assembled; body="+(rig.actor.Body!=null)+" hair="+(rig.actor.Hair!=null)+" face="+(rig.actor.Face!=null)+" mic="+(rig.actor.Microphone!=null));

      // ---- simple flat material so the actor is visible without the game shader ----
      var sh=AssetDatabase.LoadAssetAtPath<Shader>("Assets/ActorBase.shader");
      if(sh==null) sh=Shader.Find("Unlit/Texture");
      actorMats=new[]{ new Material(sh) };
      foreach(var m in actorMats){ if(m.HasProperty("_Color")) m.SetColor("_Color",Color.white); }
      skin=new[]{rig.actor.Body,rig.actor.Hair,rig.actor.HairProp,rig.actor.Face};

      // ---- camera ----
      var camObj=new GameObject("All001 Camera");
      var cam=camObj.AddComponent<Camera>();
      cam.enabled=true; cam.clearFlags=CameraClearFlags.SolidColor; cam.backgroundColor=new Color(0.02f,0.03f,0.07f);
      cam.usePhysicalProperties=true; cam.sensorSize=new Vector2(36,24); cam.gateFit=Camera.GateFitMode.Vertical;
      cam.nearClipPlane=0.1f; cam.farClipPlane=1000f;
      int W=1280,H=544;
      var rt=new RenderTexture(W,H,24); rt.Create(); cam.targetTexture=rt;

      // ---- fill light so the actor is lit ----
      var sun=new GameObject("Sun").AddComponent<Light>();
      sun.type=LightType.Directional; sun.intensity=1.2f; sun.color=Color.white;
      sun.transform.rotation=Quaternion.Euler(35,140,0);
      RenderSettings.ambientMode=UnityEngine.Rendering.AmbientMode.Flat;
      RenderSettings.ambientLight=new Color(0.35f,0.38f,0.5f);

      // ---- override all actor renderer materials to the simple unlit shader ----
      foreach(var sk in skin){
        if(!sk) continue;
        var mats = new Material[sk.sharedMesh.subMeshCount];
        for(int k=0;k<mats.Length;k++) mats[k]=actorMats[0];
        sk.sharedMaterials = mats;
        sk.updateWhenOffscreen = true;
      }

      // ---- render loop : DETERMINISTIC frame time ----
      var list=new FrameList();
      double fps=30.0;
      for(int i=startFrame;i<endFrame;i++){
        double tt = i / fps;                       // <-- 1:1, no wall clock

        // camera
        var s=shotsSet.shots.LastOrDefault(x=>tt>=x.start) ?? shotsSet.shots[0];
        var a=s.animation;
        double cf=Math.Max(0,Math.Min(a.frames-1,((tt-a.start)*a.speed+a.clipIn-a.firstTime)*a.fps));
        int lo=(int)cf, hi=Math.Min(lo+1,a.frames-1); float lerp=(float)(cf-lo);
        Func<int,float> read=k=>Mathf.Lerp(motion[(a.frameOffset+lo)*8+k],motion[(a.frameOffset+hi)*8+k],lerp);
        var pos=new Vector3(read(0),read(1),read(2));
        var rot=new Quaternion(read(3),read(4),read(5),read(6));
        cam.transform.SetPositionAndRotation(pos,rot);
        cam.focalLength=read(7);

        // actor : same tt
        int af=rig.Set(tt);

        // draw via full camera render
        cam.targetTexture=rt;
        cam.Render();
        var tex=new Texture2D(W,H,TextureFormat.RGB24,false);
        var prev=RenderTexture.active; RenderTexture.active=rt;
        tex.ReadPixels(new Rect(0,0,W,H),0,0); tex.Apply();
        RenderTexture.active=prev;
        File.WriteAllBytes(Path.Combine(Out,"frame-"+i.ToString("D4")+".png"),tex.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(tex);

        var rd=new FrameRec{frame=i,time=tt,actorFrame=af,shot=s.name,focal=cam.focalLength,
                            blendShapes=rig.actor.Face? rig.actor.Face.sharedMesh.blendShapeCount:0,
                            micDriven=rig.actor.Microphone!=null};
        list.frames.Add(rd);
        if(i%10==0) Debug.Log("[v2] frame "+i+" actorFrame="+af+" shot="+s.name);
      }
      File.WriteAllText(Path.Combine(Out,"frames.json"),JsonUtility.ToJson(list,true));
      Debug.Log("[v2] DONE frames="+list.frames.Count);
      EditorApplication.Exit(0);
    }catch(Exception e){
      Debug.LogError("[v2] FAILED "+e);
      try{ File.WriteAllText(Path.Combine(Out??".","failure.txt"),e.ToString()); }catch{}
      EditorApplication.Exit(3);
    }
  }
}
