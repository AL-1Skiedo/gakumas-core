using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace TrueLive.All001
{
    // 一个场景持有一个帧对象，GPU 常量和椭圆结构均原地更新。
    public sealed class GenericPostFrame
    {
        public const int Size = 32;
        public readonly Vector4[] Grade = new Vector4[28], Uber = new Vector4[148];
        public Vector4 Fog, ColorFog, Sphere, ColorSphere, Lens, Bias, Extra;
        public float Blades, Curvature, Rotation;
        public bool DoF, Physical;
        public bool Distort { get; private set; }
        public float ShutterAngle {get; private set;}
        public int MotionSamples {get; private set;}
        public bool MotionActive=>ShutterAngle>0 && MotionSamples>0;
        public Color Indirect;
        public LiveConsoleEffects Preview {get; private set;}
        internal readonly GakumasVLBloomPass.Frame bloom = new GakumasVLBloomPass.Frame();
        readonly GakumasVLBloomPass.Ellipse[] both = { new GakumasVLBloomPass.Ellipse(), new GakumasVLBloomPass.Ellipse() };
        readonly GakumasVLBloomPass.Ellipse[] one = new GakumasVLBloomPass.Ellipse[1];
        public int Number => bloom.frame;
        public Vector4 BloomSettings => bloom.settings;
        float diffusion;
        public int BloomIterations { get; private set; }
        // SetupVLBloom uses the longer half-resolution axis. Its fractional
        // filter width is computed before clamping the number of levels.
        internal void SetBloomRaster(int width, int height)
        {
            int extent=Mathf.Max(width>>1,height>>1);
            if(extent<1) throw new InvalidOperationException("Bloom requires a nonempty half-resolution target");
            float log=(float)Math.Log(extent,2)+Mathf.Min(10,diffusion)-10;
            int whole=Mathf.FloorToInt(log);
            BloomIterations=Mathf.Clamp(whole,2,GenericBloomPass.LegacyIterations);
            bloom.settings.y=(.5f+log)-whole;
        }
        public Vector4 BloomTint => bloom.tint;
        public int Ellipses => bloom.ellipses.Length;
        public Vector4 Ellipse(int index, int channel)
        {
            var e=bloom.ellipses[index];
            return channel==0 ? e.transform : channel==1 ? e.inner : e.outer;
        }

        public GenericPostFrame()
        {
            // 对应工程 URP14 ColorGradingLutPass 的中性白平衡、调色盘和通道混合。
            Grade[0]=new Vector4(Size,1f/(Size-1),0,0);
            Grade[2]=ColorUtils.ColorBalanceToLMSCoeffs(0,0);
            Grade[4]=new Vector4(1,0,0,0);
            Grade[5]=new Vector4(0,1,0,0);
            Grade[6]=new Vector4(0,0,1,0);
            var neutral=new Vector4(1,1,1,0);
            (Grade[8],Grade[9],Grade[10])=ColorUtils.PrepareLiftGammaGain(neutral,neutral,neutral);
            (Grade[15],Grade[16])=ColorUtils.PrepareSplitToning(Color.gray,Color.gray,0);
        }

        static float Fourth(float x) { float y=x*x; return y*y; }
        static Vector4 Linear(float r,float g,float b,float w) =>
            new Vector4(Mathf.GammaToLinearSpace(r),Mathf.GammaToLinearSpace(g),Mathf.GammaToLinearSpace(b),w);

        // URP LensDistortion.IsActive and SetupLensDistortion. The constant
        // buffer can retain nonzero values after a switch to an undistorted shot.
        void DistortionVolume(GenericVolumeProgram v)
        {
            Distort=false;
            Uber[143]=Uber[144]=Vector4.zero;
            if(!v.HasLensDistortion) return;
            float intensity=v["lensDistortion.intensity"];
            float x=v["lensDistortion.xMultiplier"], y=v["lensDistortion.yMultiplier"];
            if(Mathf.Abs(intensity)<=0 || (x<=0 && y<=0)) return;
            float scale=v["lensDistortion.scale"];
            if(!(scale>0)) throw new InvalidOperationException("Invalid LensDistortion scale");
            float amount=1.6f*Mathf.Max(Mathf.Abs(intensity*100f),1f);
            float theta=Mathf.Deg2Rad*Mathf.Min(160f,amount);
            Uber[143]=new Vector4(2f*v["lensDistortion.center.0"]-1f,2f*v["lensDistortion.center.1"]-1f,
                Mathf.Max(x,1e-4f),Mathf.Max(y,1e-4f));
            Uber[144]=new Vector4(intensity>=0 ? theta : 1f/theta,
                2f*Mathf.Tan(theta*.5f),1f/scale,intensity*100f);
            Distort=true;
        }

        void GradeVolume(GenericVolumeProgram v, float aspect)
        {
            Vector4 Wheel(string name) => new Vector4(v.GradeOr(name+".0",1),v.GradeOr(name+".1",1),
                v.GradeOr(name+".2",1),v.GradeOr(name+".3",0));
            Color Tone(string name) => new Color(v.GradeOr(name+".0",.5f),v.GradeOr(name+".1",.5f),
                v.GradeOr(name+".2",.5f),v.GradeOr(name+".3",1));
            Vector4 Mixer(string channel,int row) => new Vector4(
                v.GradeOr(channel+"OutRedIn",row==0?100:0),v.GradeOr(channel+"OutGreenIn",row==1?100:0),
                v.GradeOr(channel+"OutBlueIn",row==2?100:0),0)*.01f;
            Grade[2]=ColorUtils.ColorBalanceToLMSCoeffs(v.GradeOr("whiteBalance.temperature",0),v.GradeOr("whiteBalance.tint",0));
            Grade[4]=Mixer("channelMixer.red",0);
            Grade[5]=Mixer("channelMixer.green",1);
            Grade[6]=Mixer("channelMixer.blue",2);
            (Grade[8],Grade[9],Grade[10])=ColorUtils.PrepareLiftGammaGain(
                Wheel("liftGammaGain.lift"),Wheel("liftGammaGain.gamma"),Wheel("liftGammaGain.gain"));
            (Grade[15],Grade[16])=ColorUtils.PrepareSplitToning(Tone("splitToning.shadows"),
                Tone("splitToning.highlights"),v.GradeOr("splitToning.balance",0));
            Grade[3]=Linear(v["colorAdjustments.colorFilter.0"],v["colorAdjustments.colorFilter.1"],
                v["colorAdjustments.colorFilter.2"],v["colorAdjustments.colorFilter.3"]);
            Grade[7]=new Vector4(v["colorAdjustments.hueShift"]/360f,1+(Preview?.Saturation ?? v["colorAdjustments.saturation"])/100f,
                1+v["colorAdjustments.contrast"]/100f,0);
            var s=new Vector4(v["smh.shadows.0"],v["smh.shadows.1"],v["smh.shadows.2"],v["smh.shadows.3"]);
            var m=new Vector4(v["smh.midtones.0"],v["smh.midtones.1"],v["smh.midtones.2"],v["smh.midtones.3"]);
            var h=new Vector4(v["smh.highlights.0"],v["smh.highlights.1"],v["smh.highlights.2"],v["smh.highlights.3"]);
            (Grade[11],Grade[12],Grade[13])=ColorUtils.PrepareShadowsMidtonesHighlights(s,m,h);
            Grade[14]=new Vector4(v["smh.shadowsStart"],v["smh.shadowsEnd"],v["smh.highlightsStart"],v["smh.highlightsEnd"]);

            // 冻结的 VL Uber 恒等 UV 路径只读 137 和 145..147。色散按当前组件启用，不依赖历史程序编号。
            Uber[137]=new Vector4(1f/Size,Size-1,0,(float)Math.Pow(2,v["colorAdjustments.postExposure"]));
            Uber[145]=new Vector4(Mathf.Max(0,v["chromatic.intensity"])*.05f,0,0,0);
            Uber[146]=new Vector4(v["vignette.color.0"],v["vignette.color.1"],v["vignette.color.2"],
                v["vignette.rounded"]!=0 ? aspect : 1);
            Uber[147]=new Vector4(v["vignette.center.0"],v["vignette.center.1"],
                v["vignette.intensity"]*3,v["vignette.smoothness"]*5);
        }

        // 这里的对数和色彩均按已对账的 build_fullsong_native_post.py 公式计算。
        void BloomVolume(GenericVolumeProgram v, float aspect)
        {
            diffusion=v["vlBloom.diffusion"];
            float amplitude=(float)(Math.Pow(2,(Preview?.BloomIntensity ?? v["vlBloom.intensity"])/10.0)-1);
            bloom.settings=new Vector4(Mathf.GammaToLinearSpace(v["vlBloom.threshold"]),
                0,amplitude,amplitude>.001f ? 1f/amplitude : 1f);
            var tint=Linear(v["vlBloom.color.0"],v["vlBloom.color.1"],v["vlBloom.color.2"],v["vlBloom.color.3"]);
            // SetupVLBloom 0x7AAE68A calls ColorUtils.Luminance (0x79F40C0).
            // Preserve the native single-precision order and scale all four components.
            float green=tint.y*.7151522f;
            float red=tint.x*.2126729f;
            float blue=tint.z*.072175f;
            float luminance=(green+red)+blue;
            bloom.tint=luminance>0f ? tint*(1f/luminance) : Vector4.one;
            int count=0;
            if (TryFlare(v,aspect,"paraffin.flare0",both[count])) count++;
            if (TryFlare(v,aspect,"paraffin.flare1",both[count])) count++;
            one[0]=both[0];
            bloom.ellipses=count==2 ? both : count==1 ? one : Array.Empty<GakumasVLBloomPass.Ellipse>();
        }

        static bool TryFlare(GenericVolumeProgram v,float aspect,string key,GakumasVLBloomPass.Ellipse ellipse)
        {
            float type=v[key+".type"];
            if (type==0) return false;
            if (type!=1) throw new NotSupportedException("未绑定的 VLParaffin 形状 " + type);
            float sx=v[key+".size.0"], sy=v[key+".size.1"];
            // DrawFlare 0x7AA71C9..0x7AA71E7 accepts the exact lower bound.
            if (sx<.001f || sy<.001f) return false;
            float a=v[key+".fixToBaseAspect"]!=0 ? aspect/v["paraffin.baseAspect"] : 1;
            ellipse.transform=new Vector4(-v[key+".center.0"]/a,-v[key+".center.1"],a/sx,1/sy);
            ellipse.inner=Linear(v[key+".color0.0"],v[key+".color0.1"],v[key+".color0.2"],0);
            ellipse.outer=Linear(v[key+".color1.0"],v[key+".color1.1"],v[key+".color1.2"],0);
            return true;
        }

        public int LensQuality;
        public bool MrtLens => LensQuality==1 || LensQuality==2;
        public bool MrtFore,MrtBack;
        public Vector4 MrtCurve,MrtCocOffset;
        public float MrtSpread,MrtExtrude,MrtFNumber;

        // VLPostProcessPass.SetDOFCurveProperty and DepthOfFieldData.ctor.
        // The thin-lens calculation is double in mm. The two extents are
        // stored in single precision before computing the range.
        void MrtVolume(GenericVolumeProgram v,Camera camera,float focus,float spread,float foreground,bool manual)
        {
            float near=camera.nearClipPlane,far=camera.farClipPlane;
            if(!(near>0 && far>near && foreground>=0 && float.IsFinite(spread) && float.IsFinite(foreground)))
                throw new InvalidDataException("VLDOF MRT clip or blur domain");
            var eye=camera.transform;
            float distance=camera.WorldToViewportPoint(eye.position+eye.forward*focus).z;
            if(!(distance>0) || !float.IsFinite(distance))throw new InvalidDataException("VLDOF focal depth");
            MrtBack=LensQuality>0;
            MrtFore=LensQuality>1 && focus>near+Mathf.Epsilon;
            float back,front,smooth;
            MrtFNumber=0;
            if(Physical)
            {
                float mm=camera.usePhysicalProperties ? camera.focalLength :
                    12f/Mathf.Tan((camera.fieldOfView*.5f*Mathf.PI)/180f);
                MrtFNumber=manual ? Preview.Aperture : v["dof.fNumber"];
                if(!(mm>0 && MrtFNumber>0 && float.IsFinite(mm) && float.IsFinite(MrtFNumber)))
                    throw new InvalidDataException("VLDOF physical lens");
                double d=1000d*distance, square=(double)mm*mm, u=(.03d*MrtFNumber)*d;
                back=(float)((u*d)/(square-u)/1000d);
                front=(float)((u*d)/(square+u)/1000d);
                MrtBack &= back>=0;
                MrtFore &= front>=0;
                smooth=Mathf.Max(.05f,.5f*(Mathf.Max(0,back)+Mathf.Max(0,front)));
            }
            else
            {
                smooth=v["dof.smoothness"];
                back=front=v["dof.focalSize"];
                if(back/(far-near)>.99f)MrtBack=MrtFore=false;
            }
            float center=distance/far;
            float slope=1f/(smooth*center);
            if(!(slope>0 && float.IsFinite(slope) && float.IsFinite(back) && float.IsFinite(front)))
                throw new InvalidDataException("VLDOF MRT extent");
            if(!MrtFore && !MrtBack)
                throw new InvalidDataException("VLDOF MRT has no finite enabled plane");
            float fade=1-2*Mathf.Min(.5f,spread);
            MrtCurve=new Vector4(slope,MrtFore ? front/(far-near) : 2f,MrtBack ? back/(far-near) : 2f,center);
            MrtCocOffset=new Vector4(-fade*fade,0,0,0);
            MrtSpread=Mathf.Max(.5f,spread);
            MrtExtrude=foreground;
            Lens=new Vector4(focus,slope,0,spread);
            Extra=Bias=Vector4.zero;
        }

        void LensVolume(GenericVolumeProgram v, Camera camera, float focus, bool dof)
        {
            float spread=v["dof.maxBlurSpread"], foreground=v["dof.foregroundBlurExtrude"];
            bool manual=Preview?.Focus==ConsoleFocus.Manual;
            Physical=manual || v["dof.useFNumber"]!=0;
            float quality=v["dof.quality"];
            if(quality!=0 && quality!=1 && quality!=2 && quality!=3)
                throw new NotSupportedException("Unknown VLDOF quality "+quality);
            LensQuality=(int)quality;
            DoF=dof && quality>0 && focus>0 && spread>0;
            Blades=v["dof.bladeCount"]; Curvature=v["dof.bladeCurvature"]; Rotation=v["dof.bladeRotation"];
            if (!DoF) { Lens=new Vector4(focus,0,0,0); Extra=Bias=Vector4.zero; return; }
            if(MrtLens){MrtVolume(v,camera,focus,spread,foreground,manual);return;}
            if (v["dof.quality"]!=3 || Blades<3) throw new NotSupportedException("VLDOF 核变体未验证");
            // 原 CoC 程序 2 的线性深度和归一模糊半径。程序 5 按 URP14 BokehDepthOfField 换算物理镜头。
            float far=camera.farClipPlane, near=camera.nearClipPlane;
            float extent=v["dof.focalSize"]*far/(far-near);
            float f=camera.focalLength/1000f;
            float coefficient=Physical ?
                (camera.focalLength/(manual ? Preview.Aperture : v["dof.fNumber"]))*f/(focus-f) : 1f/(focus*v["dof.smoothness"]);
            if (!(coefficient>0) || !float.IsFinite(coefficient)) throw new InvalidOperationException("VLDOF 镜头参数无效");
            float fade=Mathf.Max(0,1-2*spread);
            Bias=new Vector4(extent,extent,-fade*fade,0);
            Lens=new Vector4(focus,coefficient,0,spread/72);
            Extra=new Vector4(Physical ? coefficient : 0, foreground,1,Mathf.Min(1,4*foreground*foreground));
        }

        public void Update(GenericVolumeProgram v, Camera camera, int frame, float focus, bool dof,LiveConsoleEffects preview=null)
        {
            Preview=preview;
            bloom.frame=frame;
            ShutterAngle=v.ShutterOverridden ? v["motion.shutterAngle"] : 0;
            MotionSamples=v.ShutterOverridden ? (int)v["motion.sampleCount"] : 0;
            float intensity=v["lightmap.intensity"];
            Indirect=new Color(v["lightmap.color.0"]*intensity,v["lightmap.color.1"]*intensity,
                v["lightmap.color.2"]*intensity,v["lightmap.reflectionScale"]);
            Fog=preview?.Fog==false ? Vector4.zero : new Vector4(
                Fourth(preview?.DepthDensity ?? v["depthFog.density"]),v["depthFog.applySkybox"],
                Fourth(preview?.SphereDensity ?? v["sphereFog.density"]),0);
            ColorFog=Linear(v["depthFog.color.0"],v["depthFog.color.1"],v["depthFog.color.2"],v["depthFog.maxAmount"]);
            Sphere=new Vector4(v["sphereFog.position.0"],v["sphereFog.position.1"],v["sphereFog.position.2"],v["sphereFog.radius"]);
            ColorSphere=Linear(v["sphereFog.color.0"],v["sphereFog.color.1"],v["sphereFog.color.2"],v["sphereFog.maxAmount"]);
            DistortionVolume(v);
            GradeVolume(v,camera.aspect);
            BloomVolume(v,camera.aspect);
            SetBloomRaster(camera.pixelWidth,camera.pixelHeight);
            LensVolume(v,camera,focus,dof);
            if(Application.isEditor && Environment.GetEnvironmentVariable("GAKUMAS_POST_EVIDENCE")=="1")
                Debug.Log($"[GenericPostSample] f={frame} focus={focus:R} dof={DoF} bloom={BloomSettings.x:R},{BloomSettings.y:R},{BloomSettings.z:R},{BloomSettings.w:R} exposure={Uber[137].w:R} chroma={Uber[145].x:R} gradeSize={Size}");
        }
    }
}
