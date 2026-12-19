using System;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
namespace TrueLive.Replay { [Serializable] public class RigNode{public string name;public int parent;} [Serializable]public class FaceTarget{public string name;public int index;} [Serializable]public class Slot{public string name,map;public bool visible;} [Serializable]public class Part{public string name;public Slot[] slots;} [Serializable]public class RigInfo{public string pose;public RigNode[] nodes;public FaceTarget[] targets;public Part[] parts;}
[Serializable]
public sealed class SourceScalarCurve
{
    public double[] times;
    public double[] coefficients;
    public float value;

    public float Sample(double time)
    {
        if (times.Length == 0) return value;
        int at = Array.BinarySearch(times, time);
        if (at < 0) at = Math.Max(0, (~at) - 1);
        int o = 4 * at;
        if (times[at] < -1e30) return (float)coefficients[o+3];
        double dt = time - times[at];
        return (float)(((coefficients[o] * dt + coefficients[o+1]) * dt + coefficients[o+2]) * dt + coefficients[o+3]);
    }
}

[Serializable]
public sealed class SourceFaceCurves
{
    public string[] names;
    public double stop;
    public SourceScalarCurve[] curves;
}

[Serializable]
public class SourceTransformCurves
{
    public string node;
    public double stop;
    public SourceScalarCurve[] curves;
}

[Serializable]
public sealed class SourceHandEuler : SourceTransformCurves
{
    public string rotationOrder;
    public Quaternion Sample(double time)
    {
        double t = Math.Min(time, stop);
        double halfRad = Math.PI / 360.0;
        double x = curves[0].Sample(t) * halfRad, y = curves[1].Sample(t) * halfRad, z = curves[2].Sample(t) * halfRad;
        double sx = Math.Sin(x), sy = Math.Sin(y), sz = Math.Sin(z);
        double cx = Math.Cos(x), cy = Math.Cos(y), cz = Math.Cos(z);
        // 原 localEulerAnglesRaw；P16 的 5015 个时刻验证同一组合 Rz * Ry * Rx。
        return new Quaternion((float)(sx*cy*cz-cx*sy*sz), (float)(cx*sy*cz+sx*cy*sz),
                              (float)(cx*cy*sz-sx*sy*cz), (float)(cx*cy*cz+sx*sy*sz));
    }
}

[Serializable] public sealed class SourceAvatarDescription
    {
        [Serializable] public sealed class Node
        {
            public string name, hierarchyPath;
            public int parent;
            public float[] position, rotation, scale;
        }
        [Serializable] public sealed class Mapping
        {
            public string humanName, boneName;
            public float[] min, max, center;
            public float axisLength;
            public int useDefault;
        }
        [Serializable] public sealed class Scalars
        {
            public float upperArmTwist, lowerArmTwist, upperLegTwist, lowerLegTwist, armStretch, legStretch, feetSpacing;
            public bool hasTranslationDoF;
        }
        public string owner, aliasPath, aliasSha256, assetName;
        public double stop;
        public Scalars humanScalars;
        public Mapping[] humanBones;
        public Node[] skeleton;
        static Vector3 V(float[] p){return new Vector3(p[0],p[1],p[2]);}
        static Quaternion Q(float[] p){return new Quaternion(p[0],p[1],p[2],p[3]);}
        public Avatar Build(out Transform[] nodes,out GameObject root)
        {
            nodes=skeleton.Select(n=>new GameObject(n.name).transform).ToArray();
            root=nodes.Single(n=>n.name==owner).gameObject;
            for(int i=0;i<skeleton.Length;i++)
            {
                Node n=skeleton[i];var tr=nodes[i];
                if(n.parent>=0)tr.SetParent(nodes[n.parent],false);
                tr.localPosition=V(n.position);tr.localRotation=Q(n.rotation);tr.localScale=V(n.scale);
            }
            var h=humanScalars;
            var description=new HumanDescription{
                upperArmTwist=h.upperArmTwist,lowerArmTwist=h.lowerArmTwist,upperLegTwist=h.upperLegTwist,lowerLegTwist=h.lowerLegTwist,
                armStretch=h.armStretch,legStretch=h.legStretch,feetSpacing=h.feetSpacing,hasTranslationDoF=h.hasTranslationDoF,
                human=humanBones.Select(b=>new HumanBone{humanName=b.humanName,boneName=b.boneName,
                    limit=new HumanLimit{useDefaultValues=b.useDefault!=0,min=V(b.min),max=V(b.max),center=V(b.center),axisLength=b.axisLength}}).ToArray(),
                skeleton=skeleton.Select(b=>new SkeletonBone{name=b.name,position=V(b.position),rotation=Q(b.rotation),scale=V(b.scale)}).ToArray()};
            return AvatarBuilder.BuildHumanAvatar(root,description);
        }
    }

// 这里复用 R04 原生验证的独立层级、HumanDescription 和手动 PlayableGraph。
// 图没有渲染器；输出按骨名写回演出骨架，头发/布料及道具保持各自的消费顺序。
public sealed class SourceHumanoidReplay : IDisposable
{
    private GameObject root;
    private Avatar avatar;
    private AssetBundle bundle;
    private PlayableGraph graph;
    private AnimationClipPlayable playable;
    private Transform[] source, destination;
    private readonly double stop;
    private double lastTime = double.NaN;

    public SourceHumanoidReplay(SourceAvatarDescription spec, string folder, Transform[] nodes)
    {
        stop = spec.stop;
        try
        {
            var file = Path.GetFullPath(Path.Combine(folder, spec.aliasPath));
            byte[] bytes = File.ReadAllBytes(file);
            using (var hash = SHA256.Create())
            {
                var digest = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
                if (!string.Equals(digest, spec.aliasSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Humanoid animation alias hash differs");
            }
            bundle = AssetBundle.LoadFromMemory(bytes);
            if (!bundle) throw new InvalidDataException("Cannot load native Humanoid clip alias");
            var clip = bundle.LoadAsset<AnimationClip>(spec.assetName);
            if (!clip || !clip.isHumanMotion || clip.name != spec.assetName)
                throw new InvalidDataException("Expected original Humanoid animation clip");
            avatar = spec.Build(out var originalNodes, out root);
            if (!avatar || !avatar.isValid || !avatar.isHuman)
                throw new InvalidDataException("R04 Humanoid Avatar rejected");
            var original = originalNodes.ToDictionary(n => n.name);
            var target = nodes.ToDictionary(n => n.name);
            source = spec.humanBones.Select(b => original[b.boneName]).ToArray();
            destination = spec.humanBones.Select(b => target[b.boneName]).ToArray();
            if (source.Length != 54 || destination.Distinct().Count() != source.Length)
                throw new InvalidDataException("Expected 54 unique R04 human bones");
            var animator = root.AddComponent<Animator>();
            animator.avatar = avatar;
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            graph = PlayableGraph.Create("All001SourceHumanoid");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            playable = AnimationClipPlayable.Create(graph, clip);
            playable.SetApplyFootIK(false);
            playable.SetApplyPlayableIK(false);
            playable.SetSpeed(0);
            AnimationPlayableOutput.Create(graph, "SourceBody", animator).SetSourcePlayable(playable);
            graph.Play();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Apply(double time)
    {
        double local = Math.Min(time, stop);
        if (local != lastTime)
        {
            playable.SetTime(local);
            graph.Evaluate(0);
            lastTime = local;
        }
        for (int i = 0; i < source.Length; i++)
        {
            destination[i].localPosition = source[i].localPosition;
            destination[i].localRotation = source[i].localRotation;
        }
    }

    public void Dispose()
    {
        if (graph.IsValid()) graph.Destroy();
        if (Application.isPlaying)
        {
            if (root) UnityEngine.Object.Destroy(root);
            if (avatar) UnityEngine.Object.Destroy(avatar);
        }
        else
        {
            if (root) UnityEngine.Object.DestroyImmediate(root);
            if (avatar) UnityEngine.Object.DestroyImmediate(avatar);
        }
        if (bundle) bundle.Unload(true);
    }
}

public class CandidateRig
{
    public Transform[] Nodes;
    public GameObject Root;
    public float[] body, face;
    public RigInfo info;
    public SakiActorAssembly actor;
    private readonly SourceFaceCurves faceCurves;
    public SourceHumanoidReplay Humanoid { get; set; }
    private readonly SourceTransformCurves move;
    private readonly SourceHandEuler hand;
    private readonly Transform moveNode;
    private readonly Transform hipsNode;
    private readonly Transform handNode;
    private readonly int frameCount, faceStride;

    public CandidateRig(RigInfo data, string path, SourceFaceCurves sourceFace = null, SourceTransformCurves sourceMove = null,
                        SourceHandEuler sourceHand = null)
    {
        info = data;
        faceCurves = sourceFace;
        if (info.targets.Select(t => t.name).Distinct().Count() != info.targets.Length ||
            info.targets.Select(t => t.index).Distinct().Count() != info.targets.Length)
            throw new InvalidDataException("Duplicate face target");
        if (sourceFace != null && (sourceFace.curves.Length != info.targets.Length ||
            !info.targets.Select(t => t.name).SequenceEqual(sourceFace.names)))
            throw new InvalidDataException("Source face binding order differs");
        Root = new GameObject("Candidate actor slot");
        Nodes = info.nodes.Select(x => new GameObject(x.name.StartsWith("Geo_") || x.name == "VLSkinningRenderer"
            ? "SourceNode_" + x.name : x.name).transform).ToArray();
        for (int i = 0; i < Nodes.Length; i++)
            Nodes[i].SetParent(info.nodes[i].parent < 0 ? Root.transform : Nodes[info.nodes[i].parent], false);
        move = sourceMove;
        if (move != null)
        {
            moveNode = Nodes.Single(n => n.name == move.node && n.parent.name == "Root_Body");
            hipsNode = Nodes.Single(n => n.name == "Hips" && n.parent.name == "Reference");
            if (move.curves.Length != 3) throw new InvalidDataException("Move translation requires three curves");
        }
        hand = sourceHand;
        if (hand != null)
        {
            handNode = Nodes.Single(n => n.name == hand.node && n.parent.name == "LeftHand");
            if (hand.curves.Length != 3 || hand.rotationOrder != "extrinsic XYZ: Rz*Ry*Rx")
                throw new InvalidDataException("Invalid source hand rotation");
        }
        body = Read(info.pose);
        face = Read(Path.Combine(path, "layout-face.f32"));
        frameCount = body.Length / (10 * Nodes.Length);
        faceStride = 3 + info.targets.Length;
        if (frameCount == 0 || body.Length != frameCount * 10 * Nodes.Length || face.Length != frameCount * faceStride)
            throw new InvalidDataException("Incomplete pose or face frames");
        Set(0);
    }

    static float[] Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length % 4 != 0) throw new InvalidDataException(path);
        var floats = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }

    public int Set(double time)
    {
        if (double.IsNaN(time) || double.IsInfinity(time) || time < 0)
            throw new ArgumentOutOfRangeException(nameof(time));
        int frame = (int)Math.Min(Math.Round(time * 30), frameCount - 1);
        int o = frame * Nodes.Length * 10;
        foreach (var node in Nodes)
        {
            node.localPosition = new Vector3(body[o], body[o+1], body[o+2]);
            node.localRotation = new Quaternion(body[o+3], body[o+4], body[o+5], body[o+6]);
            node.localScale = new Vector3(body[o+7], body[o+8], body[o+9]);
            o += 10;
        }
        if (Humanoid != null && frame < frameCount - 1) Humanoid.Apply(time);
        if (move != null && frame < frameCount - 1)
        {
            double local = Math.Min(time, move.stop);
            var position = new Vector3(move.curves[0].Sample(local), move.curves[1].Sample(local), move.curves[2].Sample(local));
            moveNode.localPosition = position;
            // 压缩前 P16 原数据的每一行均有 Hips.xz == Move.xz；Y 仍保留身体重定向结果。
            hipsNode.localPosition = new Vector3(position.x, hipsNode.localPosition.y, position.z);
        }
        if (hand != null && frame < frameCount - 1) handNode.localRotation = hand.Sample(time);
        o = frame * faceStride;
        Root.transform.position = new Vector3(face[o], face[o+1], face[o+2]);
        if (actor != null)
        {
            for (int j = 0; j < info.targets.Length; j++)
            {
                var target = info.targets[j];
                int index = actor.Face.sharedMesh.GetBlendShapeIndex(target.name);
                if (index != target.index)
                    throw new InvalidDataException("Face shape identity differs: " + target.name);
                // 末输出帧超出原动作范围，保留已有尾帧缓存。
                float weight = faceCurves != null && frame < frameCount - 1
                    ? faceCurves.curves[j].Sample(Math.Min(time, faceCurves.stop)) : face[o+3+j];
                actor.Face.SetBlendShapeWeight(index, weight);
            }
        }
        return frame;
    }
}
}
