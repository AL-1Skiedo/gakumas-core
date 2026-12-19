using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace TrueLive.Replay
{
    public sealed class SakiActorAssembly
    {
        public SkinnedMeshRenderer Body { get; }
        public SkinnedMeshRenderer Hair { get; }
        public SkinnedMeshRenderer HairProp { get; }
        public SkinnedMeshRenderer Face { get; }
        public MeshRenderer Microphone { get; }

        public SakiActorAssembly(CandidateRig replay,GameObject sourceBody,GameObject sourceHair,GameObject sourceFace,Mesh editableFace,GameObject sourceMicrophone=null)
        {
            var nodes=replay.Nodes.ToDictionary(n=>n.name,StringComparer.Ordinal);
            var body=sourceBody.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var hair=sourceHair.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var face=sourceFace.GetComponentsInChildren<MeshRenderer>(true).Single(r=>r.name=="VLSkinningRenderer");
            var sources=new[]{body.Single(r=>r.name=="Geo_Body"),hair.Single(r=>r.name=="Geo_Hair"),hair.Single(r=>r.name=="Geo_HairProp")};
            foreach(var s in sources)
            {
                if(!s.sharedMesh||s.bones.Length!=s.sharedMesh.bindposes.Length||!s.rootBone||!nodes.ContainsKey(s.rootBone.name)||
                   s.bones.Any(b=>!b||!nodes.ContainsKey(b.name))||s.sharedMaterials.Length!=s.sharedMesh.subMeshCount||s.sharedMaterials.Any(m=>!m))
                    throw new InvalidOperationException("Incomplete source renderer "+s.name);
            }
            if(!editableFace||face.sharedMaterials.Length!=editableFace.subMeshCount||face.sharedMaterials.Any(m=>!m))
                throw new InvalidOperationException("Incomplete source face");
            Transform GeometryParent(string name)
            {
                var slot=replay.info.nodes.Single(n=>n.name==name);
                if(slot.parent<0||slot.parent>=replay.Nodes.Length)
                    throw new InvalidOperationException("No source geometry parent for "+name);
                return replay.Nodes[slot.parent];
            }
            var bodyRoot=GeometryParent(sources[0].name);
            var hairRoot=GeometryParent(sources[1].name);
            var faceRoot=GeometryParent(face.name);
            if(bodyRoot.Find("Geo_Body")||hairRoot.Find("Geo_Hair")||hairRoot.Find("Geo_HairProp")||faceRoot.Find("VLSkinningRenderer"))
                throw new InvalidOperationException("Actor geometry already attached");
            SkinnedMeshRenderer Bind(SkinnedMeshRenderer source,Transform parent)
            {
                // The clone keeps the original native renderer fields, shared mesh and material slots.
                var obj=UnityEngine.Object.Instantiate(source.gameObject,parent,false);
                obj.name=source.name;var result=obj.GetComponent<SkinnedMeshRenderer>();
                result.bones=source.bones.Select(t=>nodes[t.name]).ToArray();result.rootBone=nodes[source.rootBone.name];
                return result;
            }
            Body=Bind(sources[0],bodyRoot);Hair=Bind(sources[1],hairRoot);HairProp=Bind(sources[2],hairRoot);
            var anchor=new GameObject(face.name).transform;anchor.SetParent(faceRoot,false);
            anchor.localPosition=face.transform.localPosition;anchor.localRotation=face.transform.localRotation;anchor.localScale=face.transform.localScale;
            Face=SakiFaceBinding.Attach(replay.Root.transform,sourceFace,editableFace);
            if(sourceMicrophone){
                var original=sourceMicrophone.GetComponentsInChildren<MeshRenderer>(true).Single(r=>r.name=="Geo_Microphone");
                var mic=UnityEngine.Object.Instantiate(original.gameObject,nodes["Prop_Microphone"],false);
                mic.name=original.name;Microphone=mic.GetComponent<MeshRenderer>();
            }
        }
    }
}


