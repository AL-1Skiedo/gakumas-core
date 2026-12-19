using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

public static class SakiFaceBinding
{
    static readonly string[] FaceBones={"Head_Face","LeftEye","RightEye","Tongue1","Tongue2","Tongue3","Tongue4"};
    public static SkinnedMeshRenderer Attach(Transform replayRig,GameObject sourceFacePrefab,Mesh recoveredMesh)
    {
        var transforms=replayRig.GetComponentsInChildren<Transform>(true);
        var anchor=transforms.Single(t=>t.name=="VLSkinningRenderer");
        var original=sourceFacePrefab.GetComponentsInChildren<MeshRenderer>(true).Single(r=>r.name=="VLSkinningRenderer");
        var materials=original.sharedMaterials;
        if(materials.Length!=recoveredMesh.subMeshCount||materials.Any(m=>!m))throw new ArgumentException("missing original face material slot");
        var child=new GameObject("RecoveredFaceRenderer");child.transform.SetParent(anchor,false);
        child.layer=original.gameObject.layer;
        var result=child.AddComponent<SkinnedMeshRenderer>();result.sharedMesh=recoveredMesh;result.sharedMaterials=materials;
        // The recreated renderer has no prefab to inherit lighting and reflection layers from.
        if(Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_PIPELINE")=="1")
            result.renderingLayerMask=original.renderingLayerMask;
        result.bones=FaceBones.Select(n=>transforms.Single(t=>t.name==n)).ToArray();result.rootBone=result.bones[0];
        result.quality=SkinQuality.Bone4;result.updateWhenOffscreen=true;
        return result;
    }
    public static void SetWeights(SkinnedMeshRenderer target,IReadOnlyList<float> sourcePercent)
    {
        if(sourcePercent.Count!=target.sharedMesh.blendShapeCount)throw new ArgumentException("source weight length mismatch");
        for(int i=0;i<sourcePercent.Count;i++) {
            float w=sourcePercent[i];
            target.SetBlendShapeWeight(i,w*.01f>=.001f?w:0f);
        }
    }
}
