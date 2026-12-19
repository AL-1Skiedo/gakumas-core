using System.Collections.Generic;
using System.Linq;
using UnityEngine;

// One frame per actor. The original reflection matrix is I - 2xx^T on
// normals, where x is the current world right axis of the head bone.
public sealed class GenericHeadFrame
{
    static readonly int Axis=Shader.PropertyToID("_HeadXAxis");
    static readonly int Forward=Shader.PropertyToID("_HeadDirection");
    static readonly int Up=Shader.PropertyToID("_HeadUpDirection");
    readonly Transform head;
    readonly Material[] face,hair;
    public GenericHeadFrame(Transform node,IEnumerable<Material> materials)
    {
        head=node;
        var spec=materials.Where(m=>m && m.HasProperty(Axis)).Distinct().ToArray();
        face=spec.Where(m=>m.GetFloat("_ShaderType")==9).ToArray();
        hair=spec.Where(m=>m.GetFloat("_ShaderType")==8).ToArray();
    }
    public void Apply()
    {
        Vector3 x=head.right;
        foreach(var m in face)m.SetVector(Axis,x);
        foreach(var m in hair)
        {
            m.SetVector(Forward,head.forward);
            m.SetVector(Up,head.up);
        }
    }
}
