using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

// 依据原 LiveLightBasic.OnApply、ProFlareBatchForSRPData.ScheduleFlares、
// ProFlareUpdateJob 及 ProFlareUpdateElementJob，投影由本帧相机生成。
public static class GenericFlares
{
    [Serializable] public class Clip { public double start,end; }
    [Serializable] public class Key
    {
        public float time,value,inSlope,outSlope,inWeight,outWeight;
        public int weightedMode;
    }
    [Serializable] public class Element
    {
        public Vector4 uv;
        public Vector2 size;
        public Color tint;
        public float angle,scale,position,speed,spin,centerScale,centerAlpha,edgeScale,edgeAlpha;
        public Vector3 offset,anamorphic;
        public bool simpleOffset,rotate;
    }
    [Serializable] public class Source
    {
        public string id,go,device,image;
        public int index;
        public Clip[] clips;
        public Element[] elements;
        public Color tint;
        public bool useScale,scaleDistance,fadeDistance,scaleAngle,fadeAngle;
        public float scale,brightness,fade,maxDistance,maxAngle,center,edge,bias,scaleSpeed,brightnessSpeed;
        public Key[] angleCurve,edgeCurve;
        [NonSerialized] public Transform anchor;
        [NonSerialized] internal float localScale;
        [NonSerialized] internal bool active;
        [NonSerialized] internal AnimationCurve edgeFn,angleFn;
        static AnimationCurve Curve(Key[] data)
        {
            if(data==null || data.Length==0)return null;
            var keys=new Keyframe[data.Length];
            for(int i=0;i<data.Length;i++)
            {
                var k=data[i];
                keys[i]=new Keyframe(k.time,k.value,k.inSlope,k.outSlope,k.inWeight,k.outWeight)
                    {weightedMode=(WeightedMode)k.weightedMode};
            }
            return new AnimationCurve(keys);
        }
        internal void Prepare(){angleFn=Curve(angleCurve);edgeFn=Curve(edgeCurve);}
        // LiveLightBasic.OnApply +0050..00ae and +03eb..0507.
        static float Channel(float x)=>x>0.004f?x:0;
        public void Drive(int selection,float size,Vector3 rgb,float power)
        {
            active=selection==index;
            if(!active)return;
            localScale=size;
            tint=new Color(Channel(rgb.x*power),Channel(rgb.y*power),Channel(rgb.z*power),Channel(power));
        }
        internal bool Visible(double seconds)
        {
            if(!string.IsNullOrEmpty(device))return active && anchor.gameObject.activeInHierarchy;
            localScale=anchor.localScale.x;
            if(clips.Length==0)return anchor.gameObject.activeInHierarchy;
            if(anchor.parent && !anchor.parent.gameObject.activeInHierarchy)return false;
            foreach(var c in clips)if(seconds>=c.start && seconds<c.end)return true;
            return false;
        }
    }
    [StructLayout(LayoutKind.Sequential)] struct Input
    {
        public uint visible;
        public Vector3 lens;
        public float scaleSpeed,brightnessSpeed;
    }
    [StructLayout(LayoutKind.Sequential)] struct Quad
    {
        public uint slot,color;
        public Vector2 size;
        public Vector3 position;
        public float angle;
        public Vector4 uv;
    }
    const int GroupSize=16;
    static readonly int Depth=Shader.PropertyToID("_CameraDepthTexture");
    static readonly int InputId=Shader.PropertyToID("_FlareInputs");
    static readonly int Factors=Shader.PropertyToID("_FlareFactors");
    static readonly int QuadId=Shader.PropertyToID("_FlareQuads");
    static readonly int Step=Shader.PropertyToID("_FlareStep");
    static readonly int InverseAspect=Shader.PropertyToID("_FlareInverseAspect");
    static readonly List<Batch> batches=new List<Batch>();
    static int frame;
    static string shot;
    static double fps, directorSeconds;
    static int sampleIndex;
    static float engineStep;
    static bool trace;
    static ComputeShader compute;
    static int kernel;

    sealed class Batch : IDisposable
    {
        readonly Source[] sources;
        readonly Quad[] quads;
        readonly Input[] mainInputs,feedInputs;
        int feedSample=-1;
        string feedShot;
        Camera feedCamera;
        readonly Material material;
        readonly ComputeBuffer inputBuffer,quadBuffer,process;
        ComputeBuffer feedFactors;
        int lastSample=-1;
        Camera lastCamera;
        string lastShot;
        public Batch(Source[] owners,Texture2D atlas,Shader shader)
        {
            sources=owners;
            int count=0;
            foreach(var s in sources){count+=s.elements.Length;s.Prepare();}
            quads=new Quad[count];
            var inputs=mainInputs=new Input[((owners.Length+GroupSize-1)/GroupSize)*GroupSize];
            try
            {
                material=CoreUtils.CreateEngineMaterial(shader);
                material.SetTexture("_MainTex",atlas);
#if !UNITY_EDITOR
                quadBuffer=StudioBufferOwners.Record(new ComputeBuffer(Math.Max(1,count),Marshal.SizeOf<Quad>()));
#else
                quadBuffer=new ComputeBuffer(Math.Max(1,count),Marshal.SizeOf<Quad>());
#endif
                feedInputs=new Input[inputs.Length];
#if !UNITY_EDITOR
                inputBuffer=StudioBufferOwners.Record(new ComputeBuffer(inputs.Length,Marshal.SizeOf<Input>()));
#else
                inputBuffer=new ComputeBuffer(inputs.Length,Marshal.SizeOf<Input>());
#endif
#if !UNITY_EDITOR
                process=StudioBufferOwners.Record(new ComputeBuffer(inputs.Length,2*sizeof(float)));
#else
                process=new ComputeBuffer(inputs.Length,2*sizeof(float));
#endif
                material.SetBuffer(QuadId,quadBuffer);
                material.SetBuffer(Factors,process);
            }
            catch {Dispose();throw;}
        }
        public void Dispose()
        {
            CoreUtils.Destroy(material);
            inputBuffer?.Dispose();quadBuffer?.Dispose();process?.Dispose();feedFactors?.Dispose();
        }
        public void Draw(CommandBuffer cmd,Camera cam,RenderTexture cameraDepth,float opacity)
        {
            bool feed=GenericDeferredFeature.MonitorCapture;
            var inputs=feed?feedInputs:mainInputs;
            bool contiguous=feed ? feedCamera==cam && feedSample+1==sampleIndex && feedShot==shot :
                                   lastCamera==cam && lastSample+1==sampleIndex && lastShot==shot;
            if(!contiguous)Array.Clear(inputs,0,inputs.Length);
            double seconds=directorSeconds;
            var vp=GL.GetGPUProjectionMatrix(cam.projectionMatrix,false)*cam.worldToCameraMatrix;
            // ScheduleFlares supplies the same stable viewport point to the
            // occlusion kernel and to the element transforms. Undo only the
            // projection shift applied by the current camera render.
            TrueLive.All001.GenericTemporalAA.ActiveProjection(cam,out _,out var projectionOffset);
            var eye=cam.transform.position;
            var forward=cam.transform.forward;
            int count=0,lit=0;
            for(int i=0;i<sources.Length;i++)
            {
                Source s=sources[i];
                // ScheduleFlares clears the visibility word alone. Hidden sources retain their lens and rates.
                inputs[i].visible=0;
                // ScheduleFlares +02e6..0332, +0e38..0e5c.
                if(!s.Visible(seconds) || s.scale<.01f || s.localScale<.01f ||
                    s.brightness<.001f || s.tint.maxColorComponent<.001f)continue;
                Vector3 world=s.anchor.position;
                var delta=world-eye;
                float dist=Vector3.Dot(delta,forward);
                if(dist<=cam.nearClipPlane || dist>cam.farClipPlane)continue;
                var p=vp*new Vector4(world.x,world.y,world.z,1);
                if(p.w<=0)continue;
                var lens=new Vector3(p.x/p.w*.5f+.5f,p.y/p.w*.5f+.5f,p.z/p.w);
                lens.x-=projectionOffset.x;
                lens.y-=projectionOffset.y;
                // ScheduleFlares leaves the incoming rates and lens untouched outside
                // the extended viewport. Only the visibility word was cleared above.
                if(!(lens.x+s.fade>0f && lens.x-s.fade<1f &&
                     lens.y+s.fade>0f && lens.y-s.fade<1f))continue;
                inputs[i]=new Input{visible=1,lens=lens,scaleSpeed=s.scaleSpeed,brightnessSpeed=s.brightnessSpeed};
                float radius=Mathf.Max(Mathf.Abs(lens.x-.5f),Mathf.Abs(lens.y-.5f));
                float off=radius<=.5f?1:Mathf.Clamp01(1-(radius-.5f)/s.fade);
                float center=s.center>0?Mathf.Clamp01(1-radius/s.center):0;
                float edge=0;
                if(s.edge>0 && s.edgeFn!=null)
                {
                    float edgeT=(radius-.5f+s.bias+s.edge)/(2*s.edge);
                    edge=s.edgeFn.Evaluate(edgeT>0 && edgeT<1?edgeT:0);
                }
                float angle=1;
                if(s.maxAngle>0)
                {
                    angle=1-Mathf.Min(s.maxAngle,Vector3.Angle(s.anchor.forward,-delta))/(s.maxAngle*.5f);
                    if(s.angleFn!=null)angle=s.angleFn.Evaluate(angle);
                }
                float distance=s.maxDistance>0?1-dist/s.maxDistance:1;
                if(distance<.001f)continue;
                float scale=(s.scaleDistance?distance:1)*(s.scaleAngle?angle:1);
                if(scale<=0)continue;
                float alpha=(s.fadeDistance?distance*off:1)*(s.fadeAngle?angle:1);
                var pos=new Vector3((lens.x-.5f)*cam.aspect*2,(lens.y-.5f)*2,0);
                int first=count;
                foreach(var e in s.elements)
                {
                    float boost=Mathf.Max(0,1+center*e.centerScale+edge*e.edgeScale)*scale;
                    if(boost<=.001f)continue;
                    Color tint=s.tint*e.tint;
                    tint.a=(tint.a+center*e.centerAlpha+edge*e.edgeAlpha)*alpha;
                    if(opacity!=1) tint.a*=opacity;
                    Color32 c=tint;
                    if(c.a==0 || (c.r|c.g|c.b)==0)continue;
                    float extent=e.scale*.01f*s.scale*boost*(s.useScale?s.localScale:1);
                    Vector3 pivot=pos*(-e.position);
                    float rotation=e.angle+(pos.x+pos.y)*e.speed+(float)seconds*e.spin;
                    if(!e.simpleOffset)
                    {
                        pivot+=Vector3.Scale(pos-pivot,e.anamorphic)+e.offset;
                        if(e.rotate)rotation+=Mathf.Atan2(pos.y-pivot.y,pos.x-pivot.x)*Mathf.Rad2Deg;
                    }
                    quads[count++]=new Quad{slot=(uint)i,color=(uint)(c.r|c.g<<8|c.b<<16|c.a<<24),
                        size=e.size*extent,position=pivot,angle=rotation,uv=e.uv};
                }
                if(count==first)continue;
                lit++;
                if(trace)Debug.Log($"[GenericFlareSource] f={frame} id={s.id} xy={lens.x*cam.pixelWidth:F2},{(1-lens.y)*cam.pixelHeight:F2} z={lens.z:R} sprites={count-first} tint={quads[first].color:x8} size={quads[first].size.x:R}");
            }
#if !UNITY_EDITOR
            if(feed && feedFactors==null)feedFactors=StudioBufferOwners.Record(new ComputeBuffer(inputs.Length,2*sizeof(float)));
#else
            if(feed && feedFactors==null)feedFactors=new ComputeBuffer(inputs.Length,2*sizeof(float));
#endif
            var factors=feed?feedFactors:process;
            material.SetBuffer(Factors,factors);
            if(feed){feedSample=sampleIndex;feedCamera=cam;feedShot=shot;}
            if(!feed){lastSample=sampleIndex;lastCamera=cam;lastShot=shot;}
            if(Application.isEditor || trace)Debug.Log($"[GenericFlares] f={frame} owners={lit} quads={count} history={contiguous}");
            // 原 P16 的空批次保持所有历史值，跳帧后首次可见则重新初始化。
            if(count==0){if(!contiguous){if(feed)feedCamera=null;else lastCamera=null;}return;}
            cmd.SetBufferData(inputBuffer,inputs);
            cmd.SetBufferData(quadBuffer,quads,0,0,count);
            // URP 用 RTHandle 持有 DSV，按全局名构造临时 RT 标识符无法取到该资源。
            cmd.SetComputeTextureParam(compute,kernel,Depth,new RenderTargetIdentifier(cameraDepth),0,RenderTextureSubElement.Depth);
            cmd.SetComputeBufferParam(compute,kernel,InputId,inputBuffer);
            cmd.SetComputeBufferParam(compute,kernel,Factors,factors);
            cmd.SetComputeFloatParam(compute,Step,contiguous?engineStep:-1);
            cmd.DispatchCompute(compute,kernel,inputs.Length/GroupSize,1,1);
            material.SetFloat(InverseAspect,1/cam.aspect);
            cmd.DrawProcedural(Matrix4x4.identity,material,0,MeshTopology.Triangles,count*6);
        }
    }
    public static void Frame(int current,string currentShot,double rate) => Frame(current,currentShot,rate,current/rate);
    public static void Frame(int current,string currentShot,double rate,double seconds)
        => Frame(current,currentShot,rate,seconds,current,(float)(1/rate));
    public static void Frame(int current,string currentShot,double rate,double seconds,int index,float dt)
    {
        if(index<0 || !(dt>=0) || float.IsInfinity(dt))throw new ArgumentOutOfRangeException("Invalid flare clock");
        frame=current;shot=currentShot;fps=rate;directorSeconds=seconds;
        sampleIndex=index;engineStep=dt;
    }
    public static void Bind(Source[] owners,Func<string,Texture2D> texture,ComputeShader depth)
    {
        Clear();
        var shader=Shader.Find("Hidden/GenericLive/Flare");
        if(!shader || !depth)throw new InvalidDataException("缺少 ProFlare 着色器");
        compute=depth;kernel=depth.FindKernel("Update");
        trace=Environment.GetEnvironmentVariable("GAKUMAS_LIGHT_EVIDENCE")=="1";
        var byAtlas=new Dictionary<string,List<Source>>();
        foreach(var s in owners)
        {
            if(!byAtlas.TryGetValue(s.image,out var group))byAtlas[s.image]=group=new List<Source>();
            group.Add(s);
        }
        try
        {
            foreach(var group in byAtlas)batches.Add(new Batch(group.Value.ToArray(),texture(group.Key),shader));
        }
        catch {Clear();throw;}
    }
    public static void Draw(CommandBuffer cmd,Camera camera,RenderTexture cameraDepth,float opacity=1)
    {
        if(!camera || fps<=0)return;
        if(!cameraDepth)throw new InvalidOperationException("ProFlare 相机深度不可用");
        foreach(var batch in batches)batch.Draw(cmd,camera,cameraDepth,opacity);
    }
    public static void Clear()
    {
        foreach(var batch in batches)batch.Dispose();
        batches.Clear();compute=null;shot=null;fps=0;
    }
}
