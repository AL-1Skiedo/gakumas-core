using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

public static class PlayableGapVerification
{
    [Serializable] class Node { public string id, parent, name; public Vector3 position, scale; public Quaternion rotation; }
    [Serializable] class Map { public string humanEnum, bone; }
    [Serializable] class InputCfg { public Node[] nodes; public Map[] mapping; public string bundlePath, clipName; }

    static Avatar BuildAvatar(GameObject root, Map[] mapping)
    {
        var human = mapping.Select(m => new HumanBone
        {
            humanName = HumanTrait.BoneName[(int)(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), m.humanEnum)],
            boneName = m.bone,
            limit = new HumanLimit { useDefaultValues = true }
        }).ToArray();
        return AvatarBuilder.BuildHumanAvatar(root, new HumanDescription
        {
            human = human,
            skeleton = root.GetComponentsInChildren<Transform>().Select(t => new SkeletonBone
            {
                name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale
            }).ToArray(),
            upperArmTwist = 0.5f, lowerArmTwist = 0.5f, upperLegTwist = 0.5f, lowerLegTwist = 0.5f,
            armStretch = 0.05f, legStretch = 0.05f, feetSpacing = 0f, hasTranslationDoF = false
        });
    }

    static double MaxPosDiff(Transform[] bones, Vector3[] refPos)
    {
        double m = 0;
        for (int i = 0; i < bones.Length; i++) m = Math.Max(m, Vector3.Distance(bones[i].localPosition, refPos[i]));
        return m;
    }
    static double MaxRotDiff(Transform[] bones, Quaternion[] refRot)
    {
        double m = 0;
        for (int i = 0; i < bones.Length; i++) m = Math.Max(m, 1.0 - Math.Abs(Quaternion.Dot(bones[i].localRotation, refRot[i])));
        return m;
    }

    static string DigestFile(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var hash = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    static void WriteDefaultPose(InputCfg cfg, string inputJsonPath, string outPosePath, out Vector3[] bakedPos, out Quaternion[] bakedRot, out Vector3[] bakedScale)
    {
        var root = new GameObject("DefaultPoseActor");
        Avatar avatar = null;
        PlayableGraph graph = default;
        try
        {
            var transforms = cfg.nodes.ToDictionary(n => n.id, n => new GameObject(n.name).transform);
            foreach (var n in cfg.nodes)
            {
                var t = transforms[n.id];
                t.SetParent(n.parent == "0" ? root.transform : transforms[n.parent], false);
                t.localPosition = n.position; t.localRotation = n.rotation; t.localScale = n.scale;
            }
            var bones = cfg.nodes.Select(n => transforms[n.id]).ToArray();
            avatar = BuildAvatar(root, cfg.mapping);
            var animator = root.AddComponent<Animator>();
            animator.avatar = avatar;
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.writeDefaultValuesOnDisable = false;

            graph = PlayableGraph.Create("GenericDefaultPose");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var outputMixer = AnimationMixerPlayable.Create(graph, 3);
            var layerMixer = AnimationLayerMixerPlayable.Create(graph, 8);
            graph.Connect(layerMixer, 0, outputMixer, 1);
            outputMixer.SetInputWeight(0, 0f);
            outputMixer.SetInputWeight(1, 1f);
            outputMixer.SetInputWeight(2, 0f);
            var clipMixer = AnimationMixerPlayable.Create(graph, 1);
            graph.Connect(clipMixer, 0, layerMixer, 0);
            layerMixer.SetInputWeight(0, 1f);
            clipMixer.SetInputWeight(0, 0f);
            AnimationPlayableOutput.Create(graph, "Actor", animator).SetSourcePlayable(outputMixer);
            graph.Play();
            graph.Evaluate(0);

            bakedPos = bones.Select(b => b.localPosition).ToArray();
            bakedRot = bones.Select(b => b.localRotation).ToArray();
            bakedScale = bones.Select(b => b.localScale).ToArray();
            if (!string.IsNullOrEmpty(outPosePath))
            {
                string tmp = outPosePath + ".tmp";
                using (var w = new BinaryWriter(File.Create(tmp)))
                {
                    foreach (var t in bones)
                    {
                        var p = t.localPosition; var q = t.localRotation; var s = t.localScale;
                        w.Write(p.x); w.Write(p.y); w.Write(p.z);
                        w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                        w.Write(s.x); w.Write(s.y); w.Write(s.z);
                    }
                }
                File.Copy(tmp, outPosePath, true);
                File.Delete(tmp);
                File.WriteAllLines(outPosePath + ".sha256", new[] { DigestFile(inputJsonPath), DigestFile(outPosePath) });
            }
        }
        finally
        {
            if (graph.IsValid()) graph.Destroy();
            if (root != null) UnityEngine.Object.DestroyImmediate(root);
            if (avatar != null) UnityEngine.Object.DestroyImmediate(avatar);
        }
    }

    public static void BakeDefaultPose()
    {
        var args = Environment.GetCommandLineArgs();
        int iIn = Array.IndexOf(args, "-defaultPoseInput");
        int iOut = Array.IndexOf(args, "-defaultPoseOutput");
        string inPath = iIn >= 0 ? args[iIn + 1] : Environment.GetEnvironmentVariable("DEFAULT_POSE_INPUT");
        string outPath = iOut >= 0 ? args[iOut + 1] : Environment.GetEnvironmentVariable("DEFAULT_POSE_OUTPUT");
        var cfg = JsonUtility.FromJson<InputCfg>(File.ReadAllText(inPath));
        WriteDefaultPose(cfg, inPath, outPath, out _, out _, out _);
        Debug.Log("[BakeDefaultPose] Wrote " + outPath);
        EditorApplication.Exit(0);
    }

    public static void Run()
    {
        string segDir = Environment.GetEnvironmentVariable("PROBE_SEG_DIR")
            ?? @"D:\uma\render-out\unity_live_core\run-001\migration6\capabilities\autocast\segmented-inputs\tln_live_all-014\Actor_00";
        string outPath = Environment.GetEnvironmentVariable("PROBE_OUT")
            ?? @"D:\uma\render-out\unity_live_core\run-001\migration6\capabilities\autocast\segmented-inputs\playable-gap-probe.json";
        string defaultOut = Environment.GetEnvironmentVariable("DEFAULT_POSE_OUTPUT")
            ?? Path.Combine(segDir, "default-pose.f32");

        string input000 = Path.Combine(segDir, "000", "input.json");
        var cfg2 = JsonUtility.FromJson<InputCfg>(File.ReadAllText(input000));
        WriteDefaultPose(cfg2, input000, defaultOut, out var coldPos, out var coldRot, out var coldScale);
        var existing = new HashSet<int>(Resources.FindObjectsOfTypeAll<AnimationClip>().Select(c => c.GetInstanceID()));
        var ab = AssetBundle.LoadFromFile(cfg2.bundlePath);
        Avatar avatar = null;
        GameObject root = null;
        PlayableGraph graph = default;
        HumanPoseHandler handler = null;
        Mesh dummyMesh = null;
        AnimationClip blendClip = null;
        try
        {
            ab.LoadAllAssets();
            var clips = Resources.FindObjectsOfTypeAll<AnimationClip>()
                .Where(c => !existing.Contains(c.GetInstanceID()))
                .ToDictionary(c => c.name, c => c);
            var clip0 = clips["mot_live_chr_cmmn_all-014_00_in_b_000"];
            var clip1 = clips["mot_live_chr_cmmn_all-014_00_in_b_001"];
            var clip2 = clips["mot_live_chr_cmmn_all-014_00_in_b_002"];
            var clip3 = clips["mot_live_chr_cmmn_all-014_00_in_b_003"];
            var clip4 = clips["mot_live_chr_cmmn_all-014_00_in_b_004"];

            root = new GameObject("Actor_00");
            var transforms = cfg2.nodes.ToDictionary(n => n.id, n => new GameObject(n.name).transform);
            foreach (var n in cfg2.nodes)
            {
                var t = transforms[n.id];
                t.SetParent(n.parent == "0" ? root.transform : transforms[n.parent], false);
                t.localPosition = n.position; t.localRotation = n.rotation; t.localScale = n.scale;
            }
            var bones = cfg2.nodes.Select(n => transforms[n.id]).ToArray();
            var bindPos = cfg2.nodes.Select(n => n.position).ToArray();
            var bindRot = cfg2.nodes.Select(n => n.rotation).ToArray();
            int hipsIdx = Array.FindIndex(cfg2.nodes, n => n.name == "Hips");

            // Add a child SkinnedMeshRenderer with 1 blendshape to test default scalar reset on weight=0
            var faceGo = new GameObject("FaceBlendTest");
            faceGo.transform.SetParent(root.transform, false);
            var smr = faceGo.AddComponent<SkinnedMeshRenderer>();
            dummyMesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };
            dummyMesh.AddBlendShapeFrame("TestShape", 100f, new[] { Vector3.up, Vector3.up, Vector3.up }, null, null);
            smr.sharedMesh = dummyMesh;
            smr.SetBlendShapeWeight(0, 42f);

            blendClip = new AnimationClip();
            blendClip.SetCurve("FaceBlendTest", typeof(SkinnedMeshRenderer), "blendShape.TestShape", AnimationCurve.Constant(0, 1, 80f));

            avatar = BuildAvatar(root, cfg2.mapping);
            var animator = root.AddComponent<Animator>();
            animator.avatar = avatar;
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.writeDefaultValuesOnDisable = false;

            graph = PlayableGraph.Create("MotionDefinePlayerProbe");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var outputMixer = AnimationMixerPlayable.Create(graph, 3);
            var layerMixer = AnimationLayerMixerPlayable.Create(graph, 8);
            graph.Connect(layerMixer, 0, outputMixer, 1);
            outputMixer.SetInputWeight(0, 0f);
            outputMixer.SetInputWeight(1, 1f);
            outputMixer.SetInputWeight(2, 0f);

            var clipMixer = AnimationMixerPlayable.Create(graph, 3);
            graph.Connect(clipMixer, 0, layerMixer, 0);
            layerMixer.SetInputWeight(0, 1f);

            var p2 = AnimationClipPlayable.Create(graph, clip2); p2.SetApplyFootIK(false); p2.SetApplyPlayableIK(false); p2.SetSpeed(0);
            var p3 = AnimationClipPlayable.Create(graph, clip3); p3.SetApplyFootIK(false); p3.SetApplyPlayableIK(false); p3.SetSpeed(0);
            var pb = AnimationClipPlayable.Create(graph, blendClip); pb.SetSpeed(0);
            graph.Connect(p2, 0, clipMixer, 0);
            graph.Connect(p3, 0, clipMixer, 1);
            graph.Connect(pb, 0, clipMixer, 2);

            AnimationPlayableOutput.Create(graph, "Actor", animator).SetSourcePlayable(outputMixer);
            graph.Play();
            handler = new HumanPoseHandler(avatar, root.transform);
            var hp = new HumanPose();

            // 1. f276: clip2 active (w=1), blendClip active (w=1)
            p2.Play(); p2.SetTime(3.1); clipMixer.SetInputWeight(0, 1f);
            p3.Pause(); clipMixer.SetInputWeight(1, 0f);
            pb.Play(); pb.SetTime(0); clipMixer.SetInputWeight(2, 1f);
            graph.Evaluate(0);
            var f276Pos = bones.Select(b => b.localPosition).ToArray();
            var f276Rot = bones.Select(b => b.localRotation).ToArray();
            handler.GetHumanPose(ref hp);
            float f276Blend = smr.GetBlendShapeWeight(0);
            float f276MuscleMax = hp.muscles.Max(Math.Abs);

            // 2. f277_after_f276: all weights = 0, all paused (exact MotionDefinePlayerTimelineTrackLayerBehaviour at f277)
            p2.Pause(); clipMixer.SetInputWeight(0, 0f);
            p3.Pause(); clipMixer.SetInputWeight(1, 0f);
            pb.Pause(); clipMixer.SetInputWeight(2, 0f);
            graph.Evaluate(0);
            handler.GetHumanPose(ref hp);
            var f277After = new
            {
                maxPosDiffFromColdDefault = MaxPosDiff(bones, coldPos),
                maxRotDiffFromColdDefault = MaxRotDiff(bones, coldRot),
                maxPosDiffFromBind = MaxPosDiff(bones, bindPos),
                maxRotDiffFromBind = MaxRotDiff(bones, bindRot),
                maxPosDiffFromF276 = MaxPosDiff(bones, f276Pos),
                maxRotDiffFromF276 = MaxRotDiff(bones, f276Rot),
                hipsLocalPos = new[] { bones[hipsIdx].localPosition.x, bones[hipsIdx].localPosition.y, bones[hipsIdx].localPosition.z },
                hipsBindPos = new[] { bindPos[hipsIdx].x, bindPos[hipsIdx].y, bindPos[hipsIdx].z },
                blendShapeWeight = smr.GetBlendShapeWeight(0),
                muscleMaxAbs = hp.muscles.Max(Math.Abs)
            };

            // 3. Partial weight 0.5 on clip2 (clip3=0, blendClip=0)
            p2.Play(); p2.SetTime(3.1); clipMixer.SetInputWeight(0, 0.5f);
            graph.Evaluate(0);
            var halfPosExpected = Enumerable.Range(0, bones.Length).Select(i => Vector3.Lerp(coldPos[i], f276Pos[i], 0.5f)).ToArray();
            var halfRotExpected = Enumerable.Range(0, bones.Length).Select(i => Quaternion.Slerp(coldRot[i], f276Rot[i], 0.5f)).ToArray();
            var partial05 = new
            {
                maxPosDiffFromHalfDefaultF276 = MaxPosDiff(bones, halfPosExpected),
                maxRotDiffFromHalfDefaultF276 = MaxRotDiff(bones, halfRotExpected),
                maxPosDiffFromF276 = MaxPosDiff(bones, f276Pos),
                maxRotDiffFromF276 = MaxRotDiff(bones, f276Rot),
                blendShapeWeight = smr.GetBlendShapeWeight(0)
            };

            // 4. f141: clip0 w=1.0, clip1 w=2.3418767e-17 paused; f303: clip3 w=0.0279999804, clip4 w=0.972000003
            var p0 = AnimationClipPlayable.Create(graph, clip0); p0.SetApplyFootIK(false); p0.SetApplyPlayableIK(false); p0.SetSpeed(0);
            var p1 = AnimationClipPlayable.Create(graph, clip1); p1.SetApplyFootIK(false); p1.SetApplyPlayableIK(false); p1.SetSpeed(0);
            var p4 = AnimationClipPlayable.Create(graph, clip4); p4.SetApplyFootIK(false); p4.SetApplyPlayableIK(false); p4.SetSpeed(0);

            var m141 = AnimationMixerPlayable.Create(graph, 2);
            graph.Connect(p0, 0, m141, 0); graph.Connect(p1, 0, m141, 1);
            graph.Disconnect(layerMixer, 0); graph.Connect(m141, 0, layerMixer, 0);
            p0.Play(); p0.SetTime(4.7); m141.SetInputWeight(0, 1.0f);
            p1.Pause(); p1.SetTime(0.0); m141.SetInputWeight(1, 2.3418767e-17f);
            graph.Evaluate(0);
            var f141Hips = bones[hipsIdx].localPosition;

            // Compare f141 with clip0 alone (w=1.0)
            m141.SetInputWeight(1, 0f); graph.Evaluate(0);
            var f141SoloDiff = Vector3.Distance(f141Hips, bones[hipsIdx].localPosition);

            var m303 = AnimationMixerPlayable.Create(graph, 2);
            graph.Connect(p3, 0, m303, 0); graph.Connect(p4, 0, m303, 1);
            graph.Disconnect(layerMixer, 0); graph.Connect(m303, 0, layerMixer, 0);
            p3.Play(); p3.SetTime(0.8666666348775234); m303.SetInputWeight(0, 0.027999980375170708f);
            p4.Play(); p4.SetTime(2.8610229563241774e-7); m303.SetInputWeight(1, 0.972000002861023f);
            graph.Evaluate(0);
            var f303HipsPos = bones[hipsIdx].localPosition;
            var f303HipsRot = bones[hipsIdx].localRotation;

            // Compare f303 with separate clip3 + clip4 slerp/lerp
            m303.SetInputWeight(0, 1f); m303.SetInputWeight(1, 0f); graph.Evaluate(0);
            var c3Pos = bones[hipsIdx].localPosition; var c3Rot = bones[hipsIdx].localRotation;
            m303.SetInputWeight(0, 0f); m303.SetInputWeight(1, 1f); graph.Evaluate(0);
            var c4Pos = bones[hipsIdx].localPosition; var c4Rot = bones[hipsIdx].localRotation;

            var report = new
            {
                unity = Application.unityVersion,
                f276 = new { blendShapeWeight = f276Blend, muscleMaxAbs = f276MuscleMax, hipsPos = new[] { f276Pos[hipsIdx].x, f276Pos[hipsIdx].y, f276Pos[hipsIdx].z } },
                f277_after_f276 = f277After,
                partial_weight_0_5 = partial05,
                f141 = new { hipsPos = new[] { f141Hips.x, f141Hips.y, f141Hips.z }, diffVsClip0Solo = f141SoloDiff },
                f303 = new
                {
                    hipsPos = new[] { f303HipsPos.x, f303HipsPos.y, f303HipsPos.z },
                    diffVsSlerp = Vector3.Distance(f303HipsPos, Vector3.Lerp(c3Pos, c4Pos, 0.972000002861023f)),
                    rotDiffVsSlerp = 1.0 - Math.Abs(Quaternion.Dot(f303HipsRot, Quaternion.Slerp(c3Rot, c4Rot, 0.972000002861023f)))
                }
            };
            File.WriteAllText(outPath, JsonConvert.SerializeObject(report, Formatting.Indented));
            Debug.Log("[PlayableGapVerification] " + JsonConvert.SerializeObject(report));
            EditorApplication.Exit(0);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            File.WriteAllText(outPath + ".err", ex.ToString());
            EditorApplication.Exit(2);
        }
        finally
        {
            if (handler != null) handler.Dispose();
            if (graph.IsValid()) graph.Destroy();
            if (root != null) UnityEngine.Object.DestroyImmediate(root);
            if (avatar != null) UnityEngine.Object.DestroyImmediate(avatar);
            if (dummyMesh != null) UnityEngine.Object.DestroyImmediate(dummyMesh);
            if (blendClip != null) UnityEngine.Object.DestroyImmediate(blendClip);
            if (ab != null) ab.Unload(true);
        }
    }
}
