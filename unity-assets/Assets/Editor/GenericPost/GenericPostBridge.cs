using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    public static class GenericPostBridge
    {
        static GenericPostFeature feature;
        static UniversalRendererData owner;
        static GenericVolumeProgram program;
        static string post4Digest,dofDigest;
        static TrueLive.Replay.GenericActorLighting actors;
        static GenericPostFrame values;
        static GenericPostProbe probe;
        static readonly Dictionary<string,Transform> nodes=new Dictionary<string,Transform>(StringComparer.Ordinal);
        static Transform[] bound;
        public static Color Indirect => values.Indirect;

        public static void Install(UniversalRendererData rendererData, string volumeProgramPath)
        {
            if (!LiveSongConfig.Enabled) return;
            Cleanup();
            try
            {
                program=new GenericVolumeProgram(volumeProgramPath);
                if(program.HasActor)actors=new TrueLive.Replay.GenericActorLighting();
                values=new GenericPostFrame();
                feature=ScriptableObject.CreateInstance<GenericPostFeature>();
                feature.hideFlags=HideFlags.HideAndDontSave;
                feature.Bind(AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/R7NativeGrading/GakumasNativeGrading.compute"));
                if(!string.IsNullOrEmpty(program.Post4Digest))
                {
                    var bundle=GenericStage.AcquireBundle(Convert.FromBase64String(program.Post4Bundle),program.Post4Digest);
                    post4Digest=program.Post4Digest;
                    feature.BindPost4(program,bundle);
                }
                if(!string.IsNullOrEmpty(program.DofDigest))
                {
                    var source=GenericStage.AcquireBundle(Convert.FromBase64String(program.DofBundle),program.DofDigest);
                    dofDigest=program.DofDigest;
                    feature.BindDof(source);
                }
                probe=GenericPostProbe.Create();
                if (probe!=null) feature.Observe=probe.Capture;
                owner=rendererData;
                owner.rendererFeatures.Add(feature);
            }
            catch { Cleanup(); throw; }
        }

        static float Focus(LiveContext ctx)
        {
            var shot=program.ActiveShot;
            if (shot!=null && !string.IsNullOrEmpty(shot.sceneTransform) &&
                shot.sceneFocus!=null && shot.sceneFocus.localBase!=null && shot.sceneFocus.localBase.Length>0)
            {
                if(!string.IsNullOrEmpty(shot.target))
                    throw new InvalidDataException("Conflicting scene and actor targets for "+shot.camera);
                var view=ctx.MainCamera;
                var point=shot.sceneFocus.WorldPosition(program.Time);
                return Mathf.Max(view.nearClipPlane,Vector3.Distance(view.transform.position,point)+shot.offset);
            }
            if (shot==null || string.IsNullOrEmpty(shot.target)) return program["dof.focalPoint"];
            var camera=ctx.MainCamera;
            var binding=shot.positionBinding;
            var pointWorld=binding!=null && binding.sources!=null && binding.sources.Length>0
                ? binding.Resolve(source=>FocusSourcePosition(ctx,source))
                : FocusSourcePosition(ctx,shot.target);
            // A constrained ancestor supplies the world origin. The exported child
            // carries its own authored local track and only intervening translations.
            if(binding?.sources!=null && binding.sources.Length>0 && shot.sceneFocus?.localBase!=null
                && shot.sceneFocus.localBase.Length>0)
                pointWorld+=shot.sceneFocus.WorldPosition(program.Time);
            return Mathf.Max(camera.nearClipPlane,Vector3.Distance(camera.transform.position,pointWorld)+shot.offset);
        }
        static Vector3 FocusSourcePosition(LiveContext ctx,string target)
        {
            if(target=="@camera")return ctx.MainCamera.transform.position;
            var rigNodes=ctx.Rig?.Nodes;
            if(ctx.CastNodes!=null && int.TryParse(target.Split('/')[0],out var slot))rigNodes=ctx.CastNodes[slot];
            if (rigNodes==null) throw new InvalidDataException("跟焦目标缺少演员骨架 " + target);
            if (bound!=rigNodes)
            {
                nodes.Clear(); bound=rigNodes;
                foreach (var node in bound)
                    if (node) nodes[node.name]=nodes.ContainsKey(node.name) ? null : node;
            }
            var key=target.Substring(target.LastIndexOf('/')+1);
            if(key=="@root")return rigNodes[0].position;
            Vector3 position;
            if (nodes.TryGetValue(key,out Transform bone) && bone) position=bone.position;
            else if (key=="FocusedEye" && nodes.TryGetValue("LeftEye",out var l) && l &&
                     nodes.TryGetValue("RightEye",out var r) && r)
            {
                // APPROX_TEMP 无独立虚拟眼节点时取两眼中点，不重放固定视角焦距表。
                position=Vector3.Lerp(l.position,r.position,.5f);
            }
            else throw new InvalidDataException("无法唯一绑定跟焦节点 " + target);
            return position;
        }

        public static void Evaluate(LiveContext ctx, int frame, double timeSec, bool dof=true,
            LiveConsoleEffects preview=null,bool sampleTimeline=true)
        {
            if (!LiveSongConfig.Enabled) return;
            if (!feature || program==null) throw new InvalidOperationException("尚未安装通用后期");
            var cam=ctx.MainCamera;
            cam.GetUniversalAdditionalCameraData().renderPostProcessing=false;
            if(sampleTimeline) program.Evaluate(timeSec);
            GenericDeferredFeature.VirtualFrame(program,frame);
            if((ctx.CastNodes!=null || ctx.ActorRenderers!=null) && actors==null)
                throw new InvalidDataException("Run generic_actor_volume.py for the native actor volume program.");
            if(actors!=null)
            {
                actors.Evaluate(program,cam,ctx.CastNodes!=null);
                program.ApplyActorControls(ctx.CastNodes,ctx.ManagedActorMaterials);
                if(Application.isEditor && sampleTimeline)
                    Debug.Log($"[ActorVolume] f={frame} t={program.Time:R} direct={program["actor.lightColorR"]:R} add={program["actor.additiveLightScale"]:R} eye={program["actor.eyeHighlightColorR"]:R} angle={program["actor.mainLightAngleX"]:R} shade={program["actor.shadeApplyRatio"]:R}");
            }
            float focus=dof || preview!=null ? Focus(ctx) : program["dof.focalPoint"];
            if(preview!=null)
            {
                preview.TrackFocus=focus;
                preview.TrackAperture=program["dof.fNumber"];
                preview.TrackBloom=program["vlBloom.intensity"];
                preview.TrackDepth=program["depthFog.density"];
                preview.TrackSphere=program["sphereFog.density"];
                preview.TrackSaturation=program["colorAdjustments.saturation"];
                // 自动跟焦直接匹配景深使用的 LinearEyeDepth。原轨道的距离求值保持不动。
                if(preview.Focus==ConsoleFocus.Actor) focus=Vector3.Dot(cam.transform.forward,preview.Target-cam.transform.position);
                if(preview.Focus==ConsoleFocus.Manual) focus=preview.Distance;
                if(preview.Focus!=ConsoleFocus.Track)
                    focus=Mathf.Max(cam.nearClipPlane,focus);
                // 镜头进入被摄物时焦平面不能落在焦距以内，退到无景深，保留原轨道诊断。
                if((preview.Focus==ConsoleFocus.Manual || program["dof.useFNumber"]!=0) &&
                    focus<=cam.focalLength/1000f) dof=false;
            }
            values.Update(program,cam,frame,focus,dof,preview);
            // Preserve the unconverted track values alongside the submitted
            // shader constants. Inactive flare shapes need no size channels.
            if (sampleTimeline && preview==null && Environment.GetEnvironmentVariable("GAKUMAS_FRAME_TIMINGS")=="1"
                && Environment.GetEnvironmentVariable("GAKUMAS_POST_EVIDENCE")=="1")
            {
                string Flare(string key) => program[key+".type"]==0 ? "off" :
                    FormattableString.Invariant($"{program[key+".type"]:R},{program[key+".size.0"]:R},{program[key+".size.1"]:R}");
                Debug.Log(FormattableString.Invariant($"[PostTracks] f={frame} t={program.Time:R} bloom={program["vlBloom.threshold"]:R},{program["vlBloom.diffusion"]:R},{program["vlBloom.intensity"]:R} levels={values.BloomIterations} dof={values.LensQuality},{program["dof.maxBlurSpread"]:R},{program["dof.foregroundBlurExtrude"]:R} flare0={Flare("paraffin.flare0")} flare1={Flare("paraffin.flare1")} ellipses={values.Ellipses} chroma={program["chromatic.intensity"]:R}"));
            }
            if(preview!=null)preview.Lens=values.Lens;
            feature.Post4Time(timeSec);
            feature.Select(cam,ctx.ActorRenderers,ctx.MicRenderer,values);
        }

        public static void Cleanup()
        {
            actors?.Dispose(); actors=null;
            if (owner && feature) owner.rendererFeatures.Remove(feature);
            try { probe?.Dispose(); }
            finally
            {
                if (feature) { feature.Dispose(); UnityEngine.Object.DestroyImmediate(feature); }
                if(dofDigest!=null){GenericStage.ReleaseBundle(dofDigest);dofDigest=null;}
                if(post4Digest!=null){GenericStage.ReleaseBundle(post4Digest);post4Digest=null;}
                nodes.Clear(); bound=null; owner=null; feature=null; probe=null; values=null; program=null;
            }
        }
    }
}
