using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // 仅服务当前通用主相机。通过 Render 的调用边界推进历史，批处理不依赖 Unity 的 Time.frameCount。
    public static class GenericTemporalAA
    {
        // P2594、P4910..4920、P5261 的 c5783a18 CB1[12].yz。
        public const float OriginalInfluence=0.05f, OriginalVariance=0.9f;
        static float influence=OriginalInfluence, variance=OriginalVariance;
        static bool enabled=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_TAA")!="0";
        static readonly string qa=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_TAA_QA");
        public static bool Enabled
        {
            get => enabled;
            set { if (value!=enabled) { enabled=value; Reset(); } }
        }
        public static float FrameInfluence
        {
            get => influence;
            set { if (!(value>=0 && value<=1)) throw new ArgumentOutOfRangeException(nameof(value)); influence=value; }
        }
        public static float VarianceClampScale
        {
            get => variance;
            set { if (!(value>=0) || float.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value)); variance=value; }
        }
        public static void RestoreDefaults()
        {
            influence=OriginalInfluence; variance=OriginalVariance; Reset();
        }
        public static int AccumulatedFrames { get; private set; }
        public static int SeedFrames { get; private set; }
        public static string LastStatus { get; private set; }="idle";
        public static int HistoryWidth => history?.rt ? history.rt.width : 0;
        public static int HistoryHeight => history?.rt ? history.rt.height : 0;

        static Material filter;
        static RTHandle history,additional;
        static Camera previous,pending;

        // Report only the jitter actually applied for this view. Seed frames and
        // the independent screen camera have no temporal projection offset.
        internal static bool ActiveProjection(Camera camera,out Matrix4x4 stableVP,out Vector2 offsetUV)
        {
            stableVP=currentVP;
            if (!pending || pending!=camera) { offsetUV=Vector2.zero; return false; }
            offsetUV=new Vector2(jitter.x/camera.pixelWidth,jitter.y/camera.pixelHeight);
            return true;
        }
        static RenderTexture target;
        // A held Timeline sample is explicitly declared by the stage. A render retry
        // or a second evaluation with the same frame number is never a cache hit.
        static bool hold, prepared;
        // TAA and velocity histories advance on rendered engine samples. Keep
        // number as the pose ID for Resolve/HasMotion and post-volume lookup.
        static int sampleIndex, lastIndex, preparedIndex;
        static bool preparedEngine, lastEngine;
        static double sampleTime, presentedTime;
        static Matrix4x4 presentedView, presentedProjection;
        static Rect presentedRect;
        static int presentedMask, presentedRevision, presentedShadowSize;
        static int MainShadowSize
        {
            get
            {
                var asset=UniversalRenderPipeline.asset;
                return asset ? asset.mainLightShadowmapResolution : 0;
            }
        }
        static uint presentedVersion;
        static float presentedInfluence, presentedVariance;
        public static void PrepareSample(Camera camera, int frame, string shot, double time, bool held, int engineSample=-1)
        {
            prepared=true;
            preparedEngine=engineSample>=0;
            preparedIndex=preparedEngine ? engineSample : frame;
            sampleTime=time;
            hold=held && preparedEngine==lastEngine && preparedIndex==lastIndex && frame==lastFrame && lastShot==shot && camera==previous;
        }
        public static bool HasHeldOutput(Camera camera, double time)
        {
            return enabled && hold && prepared && !pending && camera && previous==camera &&
                time==presentedTime && time==sampleTime && target && camera.targetTexture==target &&
                presentedRevision==GenericDeferredFeature.HistoryRevision && MainShadowSize==presentedShadowSize &&
                target.IsCreated() && target.updateCount==presentedVersion && history!=null &&
                history.rt && history.rt.IsCreated() && HistoryWidth==camera.pixelWidth &&
                HistoryHeight==camera.pixelHeight && camera.rect.Equals(presentedRect) &&
                camera.cullingMask==presentedMask && camera.worldToCameraMatrix.Equals(presentedView) &&
                camera.projectionMatrix.Equals(presentedProjection) &&
                presentedInfluence==influence && presentedVariance==variance;
        }
        static int lastFrame,number,draws,skinDraws,actorDraws,cutoutDraws,outlineDraws;
        static Vector4 previousEye,previousFade;
        static string lastShot;
        static bool blend,submitted;
        // A seed has no previous camera/pose. Never consume a stale motion RT.
        internal static bool HasMotion(Camera camera,int frame) =>
            pending && pending==camera && blend && number==frame;
        internal static RTHandle MotionSource(Camera camera,int frame) =>
            HasMotion(camera,frame) && submitted ? additional : null;
        static Matrix4x4 previousVP,currentVP;
        static Vector2 jitter;
        static Renderer[] stage,actors;
        static Renderer mic;
        static readonly Dictionary<Renderer,Pose> poses=new Dictionary<Renderer,Pose>();
        static readonly List<Material> slots=new List<Material>();

#if !UNITY_EDITOR
        // An epoch covers the synchronous camera render and its post-render history capture only.
        static long epoch;
        static Pose[] stageSlots;
        static GameObject[] stageOwners;
        // poses is append-only until Dispose. Keep its actual draw order, including
        // equal-depth ties. Actor membership is rebuilt on every velocity pass.
        static readonly List<KeyValuePair<Renderer,Pose>> motionOrder=new List<KeyValuePair<Renderer,Pose>>();
        static readonly List<KeyValuePair<Renderer,Pose>> outlineOrder=new List<KeyValuePair<Renderer,Pose>>();
        static void PrepareMotionOrder()
        {
            outlineOrder.Clear();
            if(motionOrder.Count==poses.Count)return;
            motionOrder.Clear();
            foreach(var pair in poses)motionOrder.Add(pair);
        }
        static bool StageVisible(Renderer r,GameObject owner) =>
            r && owner.activeInHierarchy && r.enabled && !r.forceRenderingOff;
        internal static Mesh BakeShadowMesh(SkinnedMeshRenderer skin)
        {
            if(!pending || GenericDeferredFeature.MonitorCapture || !poses.TryGetValue(skin,out Pose p))return null;
            return p.BakeShadow(skin);
        }
        static void CaptureStage()
        {
            for(int i=0;i<stage.Length;++i)
            {
                var r=stage[i];
                var p=stageSlots[i];
                if(p!=null && p.rigidEpoch==epoch)
                {
                    if(p.rigidVisible){p.frame=sampleIndex;p.matrix=p.current;}
                    continue;
                }
                if(!StageVisible(r,stageOwners[i]))continue;
                if(p==null)
                {
                    if(!poses.TryGetValue(r,out p))poses.Add(r,p=new Pose());
                    stageSlots[i]=p;
                    p.owner=stageOwners[i];
                }
                p.Sample(r,sampleIndex,false);
            }
        }
#endif
        // 使用上一次成功出图的真实变形顶点。相机手动 Render 之间 Unity 不一定推进引擎帧号。
        sealed class Pose : IDisposable
        {
            public Mesh source;
            public Matrix4x4 matrix;
            public ComputeBuffer positions,tangents;
            List<Vector4> directions;
            public bool actor;
            Mesh baked;
            List<Vector3> points;
            public int frame;
#if !UNITY_EDITOR
            long bakedEpoch=-1;
            Mesh bakedSource;
            public GameObject owner;
            public long rigidEpoch=-1;
            public bool rigidVisible;
            public Matrix4x4 current;
            public Mesh BakeShadow(SkinnedMeshRenderer skin)
            {
                if(!baked || source!=skin.sharedMesh)return null;
                skin.BakeMesh(baked,false);
                bakedEpoch=epoch;bakedSource=source;
                return baked;
            }
            // Read the current state on every draw, even if the mesh has never moved.
            // Reuse only within the same render; hidden objects do not advance history.
            public bool Moving(Renderer r)
            {
                rigidEpoch=epoch;
                rigidVisible=StageVisible(r,owner);
                if(!rigidVisible)return false;
                current=r.localToWorldMatrix;
                return frame==lastIndex && !SameMatrix(in matrix,in current);
            }
            // Exact scalar comparison, no tolerance, including the last row.
            // Preserve Matrix4x4.Equals for unusual non-finite values.
            static bool SameMatrix(in Matrix4x4 a,in Matrix4x4 b)
            {
                if(a.m03==b.m03 && a.m13==b.m13 && a.m23==b.m23 && a.m33==b.m33 &&
                   a.m00==b.m00 && a.m10==b.m10 && a.m20==b.m20 && a.m30==b.m30 &&
                   a.m01==b.m01 && a.m11==b.m11 && a.m21==b.m21 && a.m31==b.m31 &&
                   a.m02==b.m02 && a.m12==b.m12 && a.m22==b.m22 && a.m32==b.m32)return true;
                return a.Equals(b);
            }
#endif
            public void Sample(Renderer r,int index,bool isActor)
            {
                frame=index;
                actor=isActor;
                matrix=r.localToWorldMatrix;
                if (!(r is SkinnedMeshRenderer skin)) return;
                source=skin.sharedMesh;
                matrix=skin.transform.localToWorldMatrix;
                if (!source || source.vertexCount==0) return;
                if (!baked)
                {
                    baked=new Mesh { name="GenericTaaPreviousPose",hideFlags=HideFlags.HideAndDontSave };
                    baked.MarkDynamic();
                    points=new List<Vector3>(source.vertexCount);
                }
#if !UNITY_EDITOR
                if(bakedEpoch!=epoch || source!=bakedSource)skin.BakeMesh(baked,false);
#else
                skin.BakeMesh(baked,false);
#endif
                baked.GetVertices(points);
                if (points.Count!=source.vertexCount) throw new InvalidOperationException("TAA 蒙皮顶点数变化");
                if (positions==null || positions.count!=points.Count)
                {
#if !UNITY_EDITOR
                if(positions!=null)StudioResources.Free("TAA.positions");
#endif
                    positions?.Release();
#if !UNITY_EDITOR
                    positions=StudioBufferOwners.Record(new ComputeBuffer(points.Count,sizeof(float)*3));
#else
                    positions=new ComputeBuffer(points.Count,sizeof(float)*3);
#endif
#if !UNITY_EDITOR
                    StudioResources.Buffer("TAA.positions",positions.count,positions.stride);
#endif
                }
                positions.SetData(points);
                if (!actor) return;
                if (directions==null) directions=new List<Vector4>(points.Count);
                baked.GetTangents(directions);
                if (directions.Count==0)
                    for (int i=0;i<points.Count;++i) directions.Add(Vector4.zero);
                if (directions.Count!=points.Count) throw new InvalidOperationException("TAA tangent count mismatch");
                if (tangents==null || tangents.count!=points.Count)
                {
#if !UNITY_EDITOR
                if(tangents!=null)StudioResources.Free("TAA.tangents");
#endif
                    tangents?.Release();
#if !UNITY_EDITOR
                    tangents=StudioBufferOwners.Record(new ComputeBuffer(points.Count,sizeof(float)*4));
#else
                    tangents=new ComputeBuffer(points.Count,sizeof(float)*4);
#endif
#if !UNITY_EDITOR
                    StudioResources.Buffer("TAA.tangents",tangents.count,tangents.stride);
#endif
                }
                tangents.SetData(directions);
            }
            public void Dispose()
            {
#if !UNITY_EDITOR
                if(positions!=null)StudioResources.Free("TAA.positions");
#endif
                positions?.Release();
#if !UNITY_EDITOR
                if(tangents!=null)StudioResources.Free("TAA.tangents");
#endif
                tangents?.Release();
                if (baked) CoreUtils.Destroy(baked);
            }
        }
        public static void RegisterStage(Renderer[] renderers)
        {
            Reset();
            stage=renderers;
#if !UNITY_EDITOR
            // Component class and owner are immutable for the life of a Renderer.
            // Never filter on activation, forceRenderingOff or transform state.
            stage=renderers==null?null:Array.FindAll(renderers,
                r=>r && (r is MeshRenderer || r is SkinnedMeshRenderer));
            stageSlots=stage==null?null:new Pose[stage.Length];
            stageOwners=stage==null?null:new GameObject[stage.Length];
            if(stage!=null)for(int i=0;i<stage.Length;++i)stageOwners[i]=stage[i].gameObject;
#endif
        }
        static bool Visible(Renderer r) => r && r.enabled && !r.forceRenderingOff && r.gameObject.activeInHierarchy;
        static void Snapshot(Renderer r,bool isActor)
        {
            if (!Visible(r) || (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer))) return;
            if (!poses.TryGetValue(r,out Pose pose)) poses.Add(r,pose=new Pose());
            pose.Sample(r,sampleIndex,isActor);
        }
        static void ObjectVelocities(CommandBuffer cmd,RTHandle depth,bool outline=false,bool legacy=false)
        {
            CoreUtils.SetRenderTarget(cmd,additional,depth);
#if !UNITY_EDITOR
            if(!outline)PrepareMotionOrder();
            var order=outline?outlineOrder:motionOrder;
            for(int i=0;i<order.Count;++i)
#else
            foreach (var pair in poses)
#endif
            {
#if !UNITY_EDITOR
                var pair=order[i];
                if(!outline && pair.Value.actor && pair.Value.tangents!=null && pair.Key is SkinnedMeshRenderer)
                    outlineOrder.Add(pair);
#endif
                var r=pair.Key;
                var pose=pair.Value;
#if !UNITY_EDITOR
                // Outline velocities only use actor poses. Avoid querying stage renderer visibility again.
                if (outline && !pose.actor) continue;
#endif
#if !UNITY_EDITOR
                if(!outline && !pose.actor && r is MeshRenderer)
                {
                    if(!pose.Moving(r))continue;
                }
                else if(!Visible(r) || pose.frame!=lastIndex)continue;
#else
                if (!Visible(r) || pose.frame!=lastIndex) continue;
#endif
                if (outline && (!pose.actor || pose.tangents==null || !(r is SkinnedMeshRenderer))) continue;
                int pass=1;
                if (r is SkinnedMeshRenderer skin)
                {
                    if (!skin.sharedMesh || pose.source!=skin.sharedMesh || pose.positions==null ||
                        pose.positions.count!=skin.sharedMesh.vertexCount) continue;
                    cmd.SetGlobalBuffer("_TaaPositions",pose.positions);
                    if (outline) cmd.SetGlobalBuffer("_TaaTangents",pose.tangents);
                    pass=2;
                }
#if !UNITY_EDITOR
                else if(pose.actor && pose.matrix.Equals(r.localToWorldMatrix))continue;
#else
                else if (pose.matrix.Equals(r.localToWorldMatrix)) continue;
#endif
                cmd.SetGlobalMatrix("_TaaPreviousObject",pose.matrix);
                uint flags=(r.renderingLayerMask>>4)&255u;
                cmd.SetGlobalFloat("_TaaObjectFlags",flags+(pose.actor?256u:0u));
                r.GetSharedMaterials(slots);
                for (int slot=0;slot<slots.Count;++slot)
                {
                    Material mat=slots[slot];
                    if (!mat) continue;
                    int exact=pass==2 && pose.actor && !legacy ? mat.FindPass(outline?"ActorOutlineMotion":"ActorMotion") : -1;
                    if (outline)
                    {
                        if (exact<0 || mat.FindPass("Outline")<0 || !mat.GetShaderPassEnabled("Outline")) continue;
                        cmd.DrawRenderer(r,mat,slot,exact);
                        ++outlineDraws;
                        continue;
                    }
                    if (exact>=0)
                    {
                        cmd.DrawRenderer(r,mat,slot,exact);
                        ++actorDraws;
                        if (mat.IsKeywordEnabled("_ALPHATEST_ON")) ++cutoutDraws;
                    }
                    else cmd.DrawRenderer(r,filter,slot,pass);
                    ++draws;
                    if (pass==2) ++skinDraws;
                }
            }
            slots.Clear();
        }

        static float Halton(int index,int radix)
        {
            float factor=1f/radix,value=0;
            while (index>0) { value+=(index%radix)*factor; factor/=radix; index/=radix; }
            return value;
        }
        // CalculateJitter uses the render clock. No captured external phase offset is assumed.
        public static Vector2 Jitter(int frame)
        {
            int sample=(frame&1023)+1;
            return new Vector2(Halton(sample,2)-0.5f,Halton(sample,3)-0.5f);
        }
        public static void Reset()
        {
            previous=null; target=null; lastShot=null;
            prepared=hold=false;
            presentedTime=double.NaN;
            LastStatus="reset";
        }
        public static void ClearStatistics()
        {
            SeedFrames=AccumulatedFrames=0;
        }
        public static void Dispose()
        {
            Reset();
            foreach (var pose in poses.Values) pose.Dispose();
            poses.Clear(); slots.Clear(); stage=actors=null; mic=null;
#if !UNITY_EDITOR
            stageSlots=null;
            stageOwners=null;
            motionOrder.Clear();
            outlineOrder.Clear();
            if(history!=null)StudioResources.Free("TAA.History");
            if(additional!=null)StudioResources.Free("TAA.Motion");
            if(filter)StudioResources.Free("TAA.Filter");
#endif
            history?.Release(); history=null;
            additional?.Release(); additional=null;
            if (filter) CoreUtils.Destroy(filter);
            filter=null;
        }
        static string SeedReason(Camera camera,int index,string shot,bool engine)
        {
            if (previous!=camera) return "start";
            if (lastEngine!=engine) return "clock";
            if (index!=lastIndex+1) return index==lastIndex ? "repeat" : "seek";
            if (lastShot!=shot) return "cut";
            if (target!=camera.targetTexture || HistoryWidth!=camera.pixelWidth || HistoryHeight!=camera.pixelHeight) return "size";
            if (!history.rt.IsCreated()) return "lost";
            return null;
        }
        public static void Render(Camera camera,int frame,string shot)
        {
            if (!camera) throw new ArgumentNullException(nameof(camera));
            if (!enabled) { Reset(); LastStatus="off"; camera.Render(); return; }
            if (pending) throw new InvalidOperationException("禁止嵌套 TAA 主相机");
            if (!camera.targetTexture) throw new InvalidOperationException("TAA 主相机缺少输出 RT");
            if (lastFrame==frame && lastShot==shot && HasHeldOutput(camera,sampleTime))
            {
                hold=prepared=false;
                LastStatus="held";
                return;
            }
            bool engine=prepared && preparedEngine;
            sampleIndex=engine ? preparedIndex : frame;
            double stamp=prepared ? sampleTime : double.NaN;
            hold=prepared=false;
            var seed=SeedReason(camera,sampleIndex,shot,engine);
            blend=seed==null;
            number=frame;
            draws=skinDraws=actorDraws=cutoutDraws=outlineDraws=0;
            submitted=false;
            var projection=camera.projectionMatrix;
            bool physical=camera.usePhysicalProperties;
            bool transparentJitter=camera.useJitteredProjectionMatrixForTransparentRendering;
            currentVP=GL.GetGPUProjectionMatrix(projection,true)*camera.worldToCameraMatrix;
            jitter=blend ? Jitter(sampleIndex) : Vector2.zero;
            GenericActorShadowFeature.PrepareShadowView(camera);
            pending=camera;
            try
            {
                if (blend)
                {
                    var shift=new Vector3(jitter.x*(2f/camera.pixelWidth),jitter.y*(2f/camera.pixelHeight),0);
                    camera.projectionMatrix=Matrix4x4.Translate(shift)*projection;
                    camera.useJitteredProjectionMatrixForTransparentRendering=true;
                }
#if !UNITY_EDITOR
                ++epoch;
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("CameraRender",1);
#endif
                camera.Render();
#if !UNITY_EDITOR
                CpuPassCost.Mark("CameraRender",-1);
#endif
                if (!submitted) throw new InvalidOperationException("TAA 未收到对应相机的透明合成结果");
#if !UNITY_EDITOR
                CpuPassCost.Mark("StageSnapshot",1);
#endif
#if !UNITY_EDITOR
                if(stage!=null)CaptureStage();
#else
                if (stage!=null) foreach (var r in stage) Snapshot(r,false);
#endif
#if !UNITY_EDITOR
                CpuPassCost.Mark("StageSnapshot",-1);
                CpuPassCost.Mark("ActorSnapshot",1);
#endif
                if (actors!=null) foreach (var r in actors) Snapshot(r,true);
                Snapshot(mic,true);
#if !UNITY_EDITOR
                CpuPassCost.Mark("ActorSnapshot",-1);
#endif
                previous=camera; target=camera.targetTexture; previousVP=currentVP;
                previousEye=Shader.GetGlobalVector("_CameraPos");
                previousFade=Shader.GetGlobalVector("_OutlineDistFade");
                lastFrame=frame; lastShot=shot; lastIndex=sampleIndex; lastEngine=engine;
                presentedTime=stamp;
                presentedProjection=projection;
                presentedView=camera.worldToCameraMatrix;
                presentedRect=camera.rect;
                presentedMask=camera.cullingMask;
                presentedVersion=target.updateCount;
                presentedShadowSize=MainShadowSize;
                presentedRevision=GenericDeferredFeature.HistoryRevision;
                presentedInfluence=influence;
                presentedVariance=variance;
                if (blend) ++AccumulatedFrames; else ++SeedFrames;
                LastStatus=blend ? "accumulate" : "seed-"+seed;
                if (!string.IsNullOrEmpty(qa))
                    Debug.Log($"[GenericTAA] f={frame} mode={LastStatus} size={HistoryWidth}x{HistoryHeight} shot={shot} jitterX={jitter.x:R} jitterY={jitter.y:R} draws={draws} skin={skinDraws} actor={actorDraws} cutouts={cutoutDraws} outlines={outlineDraws} current={influence:R} sigma={variance:R}");
            }
            catch { Reset(); throw; }
            finally
            {
                GenericActorShadowFeature.FinishShadowView();
                pending=null;
                if (blend)
                {
                    camera.ResetProjectionMatrix();
                    if (physical) camera.usePhysicalProperties=true;
                    camera.useJitteredProjectionMatrixForTransparentRendering=transparentJitter;
                }
            }
        }

        static void Draw(CommandBuffer cmd,RTHandle output,int pass)
        {
            CoreUtils.SetRenderTarget(cmd,output);
            cmd.DrawProcedural(Matrix4x4.identity,filter,pass,MeshTopology.Triangles,3);
        }

        // P2594 pass 42 → 43 → 44 → 45。透明合成已读完原 opaque，可复用它承接 TAA 结果。
        internal static RTHandle Resolve(CommandBuffer cmd,Camera camera,int frame,RTHandle source,RTHandle scratch,
                                         RTHandle depth,Renderer[] renderers,Renderer microphone)
        {
            if (!pending || pending!=camera) return source;
            if (frame!=number || submitted) throw new InvalidOperationException("TAA 时间轴与后期不一致");
            submitted=true;
            actors=renderers; mic=microphone;
            var desc=source.rt.descriptor;
            if (desc.width!=camera.pixelWidth || desc.height!=camera.pixelHeight || desc.graphicsFormat!=GraphicsFormat.B10G11R11_UFloatPack32)
                throw new InvalidOperationException("TAA 需要全分辨率 R11G11B10 HDR");
            bool allocated=RenderingUtils.ReAllocateIfNeeded(ref history,desc,FilterMode.Bilinear,TextureWrapMode.Clamp,name:"GenericTaaHistory");
#if !UNITY_EDITOR
            if(allocated)StudioResources.Rt("TAA.History",history.rt);
#endif
            if (!blend)
            {
                // 单帧只给未来可能出现的连续帧保种。原合成纹理原样送往景深，避免额外量化。
                cmd.CopyTexture(source.nameID,history.nameID);
                return source;
            }
            if (allocated) throw new InvalidOperationException("TAA 历史在连续渲染中被意外重建");
            if (!filter)
            {
                var shader=Shader.Find("Hidden/GenericLive/TemporalAA");
                if (!shader || !shader.isSupported) throw new InvalidOperationException("TAA 着色器不可用");
                filter=CoreUtils.CreateEngineMaterial(shader);
#if !UNITY_EDITOR
                StudioResources.Mat("TAA.Filter",filter);
#endif
            }
            desc.graphicsFormat=GraphicsFormat.R16G16B16A16_SFloat;
#if !UNITY_EDITOR
            if(RenderingUtils.ReAllocateIfNeeded(ref additional,desc,FilterMode.Point,TextureWrapMode.Clamp,name:"GenericTaaMotion"))
                StudioResources.Rt("TAA.Motion",additional.rt);
#else
            RenderingUtils.ReAllocateIfNeeded(ref additional,desc,FilterMode.Point,TextureWrapMode.Clamp,name:"GenericTaaMotion");
#endif
            cmd.SetGlobalMatrix("_TaaCurrentVP",currentVP);
            cmd.SetGlobalMatrix("_TaaPreviousVP",previousVP);
            cmd.SetGlobalVector("_TaaTexel",new Vector4(1f/desc.width,1f/desc.height,desc.width,desc.height));
            cmd.SetGlobalVector("_TaaJitter",new Vector4(jitter.x,jitter.y,jitter.x/desc.width,jitter.y/desc.height));
            cmd.SetGlobalVector("_TaaParams",new Vector4(0,influence,variance,0));
            bool inspect=qa=="all" || (!string.IsNullOrEmpty(qa) && Array.IndexOf(qa.Split(','),frame.ToString())>=0);
            VelocityAudit audit=null;
            if (inspect && Environment.GetEnvironmentVariable("GENERIC_VELOCITY_QA")=="1")
            {
                audit=new VelocityAudit(frame);
                Draw(cmd,additional,0);
                ObjectVelocities(cmd,depth,legacy:true);
                audit.Capture(cmd,0);
                draws=skinDraws=0;
            }
            cmd.SetGlobalVector("_TaaPreviousEye",previousEye);
            cmd.SetGlobalVector("_TaaPreviousFade",previousFade);
            Draw(cmd,additional,0);
#if !UNITY_EDITOR
            CpuPassCost.Mark("ObjectVelocities",1);
#endif
            ObjectVelocities(cmd,depth);
#if !UNITY_EDITOR
            CpuPassCost.Mark("ObjectVelocities",-1);
#endif
            audit?.Capture(cmd,1);
#if !UNITY_EDITOR
            CpuPassCost.Mark("OutlineVelocities",1);
#endif
            ObjectVelocities(cmd,depth,outline:true);
#if !UNITY_EDITOR
            CpuPassCost.Mark("OutlineVelocities",-1);
#endif
            audit?.Capture(cmd,2);
            cmd.SetGlobalTexture("_TaaAdditional",additional.nameID);
            cmd.SetGlobalTexture("_TaaCurrent",source.nameID);
            cmd.SetGlobalTexture("_TaaHistory",history.nameID);
            Draw(cmd,scratch,3);
            cmd.SetGlobalTexture("_TaaCurrent",scratch.nameID);
            Draw(cmd,history,4);
            if (inspect)
                Observe(cmd,source.rt,scratch.rt,additional.rt,frame);
            return scratch;
        }

        // Explicit offline diagnostic only. Compare three real RGBAHalf GPU buffers.
        sealed class VelocityAudit
        {
            readonly int frame;
            readonly uint[][] samples=new uint[3][];
            public VelocityAudit(int frame) { this.frame=frame; }
            public void Capture(CommandBuffer cmd,int index)
            {
                cmd.RequestAsyncReadback(additional.rt,0,request=>{
                    if (request.hasError) { Debug.LogError("[VelocityQA] readback failed"); return; }
                    samples[index]=request.GetData<uint>().ToArray();
                    if (samples[0]==null || samples[1]==null || samples[2]==null) return;
                    byte[] mask=new byte[samples[0].Length/2];
                    int body=0,outline=0,flags=0,depth=0,covered=0;
                    for (int n=0;n<mask.Length;++n)
                    {
                        int k=n*2;
                        if (samples[0][k]!=samples[1][k]) { ++body; mask[n]|=1; }
                        if (samples[1][k]!=samples[2][k]) { ++outline; mask[n]|=2; }
                        uint delta=samples[0][k+1]^samples[2][k+1];
                        if ((delta>>16)!=0) { ++flags; mask[n]|=4; }
                        if ((delta&65535)!=0) { ++depth; mask[n]|=8; }
                        if ((samples[0][k+1]>>16)<0x5c00 && (samples[2][k+1]>>16)>=0x5c00) ++covered;
                    }
                    Debug.Log($"[VelocityQA] f={frame} bodyXY={body} outlineXY={outline} flags={flags} depth={depth} addedActor={covered}");
                    var dir=Environment.GetEnvironmentVariable("M9_OUT_DIR");
                    if (string.IsNullOrEmpty(dir)) return;
                    var path=System.IO.Path.Combine(dir,$"velocity-{frame}.u8");
                    if (!System.IO.File.Exists(path))
                        using (var file=new System.IO.FileStream(path,System.IO.FileMode.CreateNew))
                            file.Write(mask,0,mask.Length);
                });
            }
        }

        // 可选离线验收，只输出统计，无图像落盘。用原格式比较实际发生变化的像素，识别 NaN 或无穷。
        static void Observe(CommandBuffer cmd,RenderTexture src,RenderTexture dst,RenderTexture motion,int frame)
        {
            uint[] before=null,after=null;
            void Compare()
            {
                if (before==null || after==null) return;
                int changed=0,invalid=0;
                for (int i=0;i<after.Length;++i)
                {
                    if (before[i]!=after[i]) ++changed;
                    uint p=after[i];
                    if ((p&0x7c0u)==0x7c0u || (p&0x3e0000u)==0x3e0000u || (p&0xf8000000u)==0xf8000000u) ++invalid;
                }
                Debug.Log($"[GenericTAAQA] f={frame} pixels={after.Length} changed={changed} invalid={invalid}");
            }
            cmd.RequestAsyncReadback(src,0,request=>{
                if (request.hasError) { Debug.LogError("[GenericTAAQA] source"); return; }
                before=request.GetData<uint>().ToArray(); Compare();
            });
            cmd.RequestAsyncReadback(dst,0,request=>{
                if (request.hasError) { Debug.LogError("[GenericTAAQA] result"); return; }
                after=request.GetData<uint>().ToArray(); Compare();
            });
            cmd.RequestAsyncReadback(motion,0,request=>{
                if (request.hasError) { Debug.LogError("[GenericTAAQA] motion"); return; }
                var raw=request.GetData<ushort>();
                int moved=0,invalid=0,actor=0;
                for (int k=0;k<raw.Length;k+=4)
                {
                    if (((raw[k]|raw[k+1])&0x7fff)!=0) ++moved;
                    if ((raw[k]&0x7c00)==0x7c00 || (raw[k+1]&0x7c00)==0x7c00) ++invalid;
                    if (raw[k+3]>=0x5c00) ++actor; // half(256)
                }
                Debug.Log($"[GenericTAAQA] f={frame} moving={moved} skinnedCoverage={actor} invalidMotion={invalid}");
            });
        }
    }
}
