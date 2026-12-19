using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using TrueLive.Replay;

// Diagnostic: dump camera pose + actor root/bounds at frame 252
public static class LiveAll001Diag {
  [Serializable] class Anim {public int frameOffset,frames; public double start,speed,clipIn,firstTime,fps; public string clipId;}
  [Serializable] class Shot {public double start,end; public string name; public int virtualCameraId; public float near,far; public Anim animation;}
  [Serializable] class ShotsSet {public Shot[] shots; public string sha256;}
  static string Root=>Path.GetFullPath(Path.Combine(Application.dataPath,"../.."));

  public static void Run(){
    var shotsSet=JsonUtility.FromJson<ShotsSet>(File.ReadAllText(Path.Combine(Root,"shots.json")));
    var mb=File.ReadAllBytes(Path.Combine(Root,"motion.bin"));
    var motion=new float[mb.Length/4]; Buffer.BlockCopy(mb,0,motion,0,mb.Length);

    var rig=new CandidateRig(JsonUtility.FromJson<RigInfo>(File.ReadAllText(Path.Combine(Root,"actor.json"))),Root);
    GameObject Pref(string key){
      var ab=AssetBundle.LoadFromFile(Path.Combine(Root,"bundles",key+".unity3d"));
      var go=ab.LoadAsset<GameObject>(key) ?? ab.LoadAllAssets<GameObject>().FirstOrDefault();
      return go;
    }
    var faceMesh=AssetDatabase.LoadAssetAtPath<Mesh>("Assets/SakiFaceMesh.asset");
    rig.actor=new SakiActorAssembly(rig,Pref("mdl_chr_hski-cstm-0000_body"),Pref("mdl_chr_hski-cstm-0000_hair"),Pref("mdl_chr_hski-base-0000_face"),faceMesh);

    double t = 252/30.0;
    rig.Set(t);
    var s=shotsSet.shots.LastOrDefault(x=>t>=x.start) ?? shotsSet.shots[0];
    var a=s.animation;
    double cf=Math.Max(0,Math.Min(a.frames-1,((t-a.start)*a.speed+a.clipIn-a.firstTime)*a.fps));
    int lo=(int)cf, hi=Math.Min(lo+1,a.frames-1); float lerp=(float)(cf-lo);
    Func<int,float> read=k=>Mathf.Lerp(motion[(a.frameOffset+lo)*8+k],motion[(a.frameOffset+hi)*8+k],lerp);
    var camPos=new Vector3(read(0),read(1),read(2));
    var camRot=new Quaternion(read(3),read(4),read(5),read(6));
    float focal=read(7);

    var sb=new System.Text.StringBuilder();
    sb.AppendLine("=== FRAME 252 DIAG ===");
    sb.AppendLine($"camera pos={camPos}  rot={camRot.eulerAngles}  focal={focal}");
    sb.AppendLine($"shot={s.name} near={s.near} far={s.far}");
    sb.AppendLine($"actor Root pos={rig.Root.transform.position}");
    // find Head, Hips, Root_Body positions
    foreach(var nm in new[]{"Head","Hips","Root_Body","mdl_chr_hski-cstm-0000_body","mdl_chr_hski-base-0000_face","mdl_chr_hski-cstm-0000_hair"}){
      var n=rig.Nodes.FirstOrDefault(x=>x.name==nm);
      if(n) sb.AppendLine($"  node[{nm}] world={n.position} local={n.localPosition}");
    }
    // bounds of skin renderers
    sb.AppendLine("=== skin renderers ===");
    foreach(var sk in new[]{rig.actor.Body,rig.actor.Hair,rig.actor.HairProp,rig.actor.Face}){
      if(!sk){sb.AppendLine("  (null)"); continue;}
      sb.AppendLine($"  {sk.name}: enabled={sk.enabled} verts={(sk.sharedMesh? sk.sharedMesh.vertexCount:-1)} bounds={sk.bounds} submesh={(sk.sharedMesh? sk.sharedMesh.subMeshCount:0)} mats={sk.sharedMaterials.Length}");
    }
    // direction camera looks
    Vector3 fwd = camRot * Vector3.forward;
    sb.AppendLine($"camera forward={fwd}");
    Vector3 toHead = (rig.Nodes.First(x=>x.name=="Head").position - camPos);
    sb.AppendLine($"head rel cam = {toHead}  dist={toHead.magnitude}");
    sb.AppendLine($"head in front of cam = {(Vector3.Dot(fwd, toHead.normalized) > 0)}");

    File.WriteAllText(Path.Combine(Root,"diag.txt"), sb.ToString());
    Debug.Log("[diag] wrote diag.txt");
    EditorApplication.Exit(0);
  }
}
