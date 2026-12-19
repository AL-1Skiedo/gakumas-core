using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    // All four components read the same evaluated stack as the standard LUT and bloom.
    internal sealed class NativePost4 : IDisposable
    {
        const string R="VLRGBBlockNoise.", W="VLWaveJitterGlitch.", C="VLChromaticAberration.", S="VLStarStreak.";
        readonly GenericVolumeProgram volume;
        readonly Material noise, chromatic, star;
        readonly RTHandle[] buffer=new RTHandle[2];
        readonly MaterialPropertyBlock props=new MaterialPropertyBlock();
        readonly Vector4[] kernel=new Vector4[4];
        readonly string qa=Environment.GetEnvironmentVariable("GAKUMAS_POST4_QA");
        readonly HashSet<string> recorded=new HashSet<string>();
        bool validated;
        public float SampleSeconds;
        public int StarType => (int)volume[S+"type"];

        public NativePost4(GenericVolumeProgram program,AssetBundle source)
        {
            volume=program;
            Material Open(string name)
            {
                var shader=source.LoadAsset<Shader>("native/"+name.ToLowerInvariant()+".shader");
                if(!shader || shader.name!="Hidden/VL/PostEffect/"+name)
                    throw new InvalidDataException("Missing original "+name);
                return CoreUtils.CreateEngineMaterial(shader);
            }
            try
            {
                if(!string.IsNullOrEmpty(qa) && (!Path.IsPathRooted(qa) || !Directory.Exists(qa)))
                    throw new InvalidDataException("Expected existing absolute post QA directory");
                noise=Open("Noise");
                chromatic=Open("ChromaticAberration");
                star=Open("StarStreak");
            }
            catch { Dispose(); throw; }
        }

        // Validate the active SubShader after URP starts, not during asset loading.
        void Validate()
        {
            if(validated)return;
            void Check(Material m,params string[] passes)
            {
                if(!m || !m.shader.isSupported || m.passCount!=passes.Length)
                    throw new InvalidDataException("Original post shader unavailable "+m);
                for(int i=0;i<passes.Length;++i)
                    if(!string.Equals(passes[i],m.GetPassName(i)??"",StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Original pass order "+m.shader.name+" "+i);
            }
            Check(noise,"Noise (RGB Block Noise)","Noise (Wave Jitter Glitch)");
            Check(chromatic,"ChromaticAberration");
            // These passes are unnamed in the original serialized object. GetPassName
            // synthesizes labels on load. AcquireBundle verifies the bytes against
            // this exact archive whose ordered states are checked by the exporter.
            if(volume.Post4Digest!="aaa149a7a48b3b62e5bf1f9e6c3d20f5fc9c2b5a6905f87031be7feb892c4bb6" ||
               !star || !star.shader.isSupported || star.passCount!=3)
                throw new InvalidDataException("StarStreak archive or pass layout mismatch");
            Debug.Log($"[Post4StarSource] pathID=72 names='{star.GetPassName(0)}'|'{star.GetPassName(1)}'|'{star.GetPassName(2)}'");
            validated=true;
            Debug.Log($"[Post4Source] sha={volume.Post4Digest} noise={noise.passCount} chromatic={chromatic.passCount} star={star.passCount}");
        }

        bool Inspect => !string.IsNullOrEmpty(qa) && !GenericDeferredFeature.MonitorCapture;
        void Read(CommandBuffer cmd,RenderTexture target,int frame,string suffix)
        {
            string key=$"f{frame:D5}-{suffix}-{target.width}x{target.height}.rgba16f";
            if(!recorded.Add(key))return;
            string path=Path.Combine(qa,key);
            cmd.RequestAsyncReadback(target,0,GraphicsFormat.R16G16B16A16_SFloat,r=>
            {
                if(r.hasError) { Debug.LogError("[Post4QA] "+path); return; }
                using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
                {
                    var bytes=r.GetData<byte>().ToArray();
                    file.Write(bytes,0,bytes.Length);
                }
            });
        }

        void Draw(CommandBuffer cmd,RenderTexture src,RTHandle dst,Material m,int pass,bool add=false)
        {
            if(src==dst.rt)throw new InvalidOperationException("Native post read/write alias");
            props.SetTexture("_BlitTexture",src);
            props.SetVector("_BlitScaleBias",new Vector4(1,1,0,0));
            cmd.SetRenderTarget(dst.nameID,add?RenderBufferLoadAction.Load:RenderBufferLoadAction.DontCare,
                RenderBufferStoreAction.Store);
            cmd.SetViewport(new Rect(0,0,dst.rt.width,dst.rt.height));
            cmd.DrawProcedural(Matrix4x4.identity,m,pass,MeshTopology.Triangles,3,1,props);
        }

        // SetupVLBloom 7aaeabc..7aaec19 reuses down[0] only after the last upsample.
        // DrawStarStreak 7aa7790 and 7aa73f0 reuse up[1] and down[1] as quarter-size buffers.
        public void AddStreak(CommandBuffer cmd,int frame,RenderTexture source,RTHandle[] down,RTHandle[] up)
        {
            Validate();
            int type=StarType, iterations=(int)volume[S+"iteration"];
            if(type!=1 && type!=2)throw new NotSupportedException("VLStarStreak type "+type);
            if(iterations<1 || source.width<4 || source.height<4)
                throw new InvalidDataException("Invalid VLStarStreak iteration count or raster");
            bool inspect=Inspect;
            if(inspect)Read(cmd,up[0].rt,frame,"bloom-before");
            var param=new Vector4(Mathf.GammaToLinearSpace(volume[S+"threshold"]),volume[S+"spectrum"],0,0);
            var color=new Vector4(volume[S+"color.r"],volume[S+"color.g"],volume[S+"color.b"],volume[S+"color.a"]);
            float atten=volume[S+"atten"];
            props.Clear();
            props.SetVector("_BlitTexture_TexelSize",new Vector4(1f/source.width,1f/source.height,source.width,source.height));
            props.SetVector("_StarStreakParam",param);
            Draw(cmd,source,down[0],star,0);
            if(inspect)Read(cmd,down[0].rt,frame,"star-seed");
            float angle=(volume[S+"rotation"]+(type==2?45f:0f))*Mathf.Deg2Rad;
            float x=Mathf.Cos(angle),y=Mathf.Sin(angle);
            void Ray(float dx,float dy)
            {
                dx/=source.width>>2; dy/=source.height>>2;
                RenderTexture input=down[0].rt;
                float stride=1;
                for(int i=0;i<iterations;++i,stride*=4)
                {
                    for(int tap=0;tap<4;++tap)
                        kernel[tap]=new Vector4(tap*dx*stride,tap*dy*stride,Mathf.Pow(atten,tap*stride),tap*stride);
                    bool last=i==iterations-1;
                    RTHandle dst=last ? up[0] : ((i&1)==0 ? up[1] : down[1]);
                    props.Clear();
                    props.SetVectorArray("_StarStreakBlurParams",kernel);
                    if(last)
                    {
                        props.SetVector("_StarStreakParam",param);
                        props.SetVector("_Bloom_Color",color);
                    }
                    Draw(cmd,input,dst,star,last?2:1,last);
                    input=dst.rt;
                }
            }
            Ray(x,y);Ray(-x,-y);
            if(type==2) { Ray(-y,x);Ray(y,-x); }
            if(inspect)Read(cmd,up[0].rt,frame,"bloom-after");
            if(Application.isEditor && !GenericDeferredFeature.MonitorCapture)
                Debug.Log($"[Post4Star] f={frame} type={type} rays={type*2} iterations={iterations} threshold={param.x:R} spectrum={param.y:R} atten={atten:R} rotation={volume[S+"rotation"]:R} quarter={source.width>>2}x{source.height>>2} draws={1+type*2*iterations}");
        }

        float Envelope(string key)
        {
            float mode=volume[key+"intervalType"],frequency=volume[key+"frequency"];
            if(mode==0)return 1;
            if(mode==2)
            {
                uint v=unchecked((uint)BitConverter.SingleToInt32Bits(SampleSeconds));
                if(v==0)v=0x6e624eb7u;
                v^=v<<13; v^=v>>17; v^=v<<5;
                frequency*=BitConverter.Int32BitsToSingle((int)((v>>9)|0x3f800000u))-1f;
            }
            else if(mode!=1)throw new NotSupportedException("Noise interval "+mode);
            return Mathf.Cos(SampleSeconds*frequency)*.5f+.5f;
        }

        // Constants at 85e1744 and 85e1748 are independent of the camera raster.
        static Vector4 Offset(float split)=>new Vector4(split*(1f/1920f),split*(1f/1080f),0,0);

        public RenderTexture Apply(CommandBuffer cmd,int frame,RenderTexture source)
        {
            Validate();
            float rgb=volume[R+"rgbSplit"],wave=volume[W+"intensity"],split=volume[C+"rgbSplit"];
            int mask=(rgb>0?1:0)|(wave>0?2:0)|(split>0?4:0);
            float waveGain=wave>0?Envelope(W):0,splitGain=split>0?Envelope(C):0;
            bool inspect=Inspect;
            if(inspect)Read(cmd,source,frame,"source");
            if(mask!=0)
            {
                var desc=source.descriptor;
                desc.depthBufferBits=0;desc.depthStencilFormat=GraphicsFormat.None;desc.msaaSamples=1;
                desc.useMipMap=desc.autoGenerateMips=desc.bindMS=desc.useDynamicScale=false;
                for(int i=0;i<buffer.Length;i++)
                    RenderingUtils.ReAllocateIfNeeded(ref buffer[i],desc,FilterMode.Bilinear,TextureWrapMode.Clamp,name:"NativePost4_"+i);
            }
            RenderTexture Run(int enabled)
            {
                int n=0;
                var src=source;
                void Blit(Material m,int pass)
                {
                    var dst=buffer[n++&1];
                    Draw(cmd,src,dst,m,pass);
                    src=dst.rt;
                }
                if((enabled&1)!=0)
                {
                    props.Clear();
                    props.SetVector("_OffsetUV",Offset(rgb));
                    props.SetFloat("_StepFrequency",volume[R+"stepFrequency"]);
                    props.SetFloat("_TileOffsetX",volume[R+"tileOffsetX"]);
                    props.SetFloat("_TileOffsetY",volume[R+"tileOffsetY"]);
                    props.SetFloat("_Aspect",(float)source.width/source.height);
                    props.SetFloat("_Attenuation",volume[R+"attenuation"]);
                    props.SetFloat("_Saturation",volume[R+"saturation"]);
                    Blit(noise,0);
                }
                if((enabled&2)!=0)
                {
                    props.Clear();
                    props.SetFloat("_WaveIntensity",wave*waveGain);
                    props.SetFloat("_Granularity",volume[W+"granularity"]);
                    props.SetFloat("_WaveSpeed",volume[W+"waveSpeed"]);
                    props.SetFloat("_Split",volume[W+"rgbSplit"]);
                    Blit(noise,1);
                }
                if((enabled&4)!=0)
                {
                    props.Clear();
                    var scale=Offset(split*splitGain);
                    Vector4 Direction(string key)=>new Vector4(scale.x*volume[C+key+".x"],scale.y*volume[C+key+".y"],0,0);
                    props.SetVector("_RedDirection",Direction("redDirection"));
                    props.SetVector("_GreenDirection",Direction("greenDirection"));
                    props.SetVector("_BlueDirection",Direction("blueDirection"));
                    Blit(chromatic,0);
                }
                return src;
            }
            // Each diagnostic draw starts from the same unmodified source. The final
            // production chain always runs independently with the actual Volume mask.
            if(inspect)
            {
                if(rgb>0)Read(cmd,Run(1),frame,"rgb-only");
                if(wave>0)Read(cmd,Run(2),frame,"wave-only");
                if(split>0)Read(cmd,Run(4),frame,"chromatic-only");
            }
            var output=Run(mask);
            if(inspect)Read(cmd,output,frame,"combined");
            if(Application.isEditor && !GenericDeferredFeature.MonitorCapture && (inspect || mask!=0 || StarType!=0))
                Debug.Log($"[Post4] f={frame} t={SampleSeconds:R} rgb={rgb:R} wave={wave:R} split={split:R} waveGain={waveGain:R} splitGain={splitGain:R} mask={mask} star={StarType}");
            return output;
        }

        public void Dispose()
        {
            if(recorded.Count!=0)AsyncGPUReadback.WaitAllRequests();
            foreach(var rt in buffer)rt?.Release();
            CoreUtils.Destroy(noise);
            CoreUtils.Destroy(chromatic);
            CoreUtils.Destroy(star);
        }
    }
}
