using System;
using UnityEngine;
using Curve=UnityEngine.ParticleSystem.MinMaxCurve;
using Tint=UnityEngine.ParticleSystem.MinMaxGradient;

// Runtime decoder for source MinMaxCurves, gradients, trails and separate size axes.
public static class VenueEmitterSettings
{
#pragma warning disable 0649
    [Serializable] sealed class Scalar
    {
        public int minMaxState; public float scalar,minScalar; public AnimationCurve minCurve,maxCurve;
        public bool positiveInfinity;
        public static implicit operator Curve(Scalar a)
        {
            switch(a.minMaxState)
            {
                case 0:return new Curve(a.positiveInfinity?float.PositiveInfinity:a.scalar);
                case 1:return new Curve(a.scalar,a.maxCurve);
                case 2:return new Curve(a.scalar,a.minCurve,a.maxCurve);
                case 3:return new Curve(a.minScalar,a.scalar);
                default:throw new ArgumentException("Invalid FX curve");
            }
        }
    }
    [Serializable] sealed class Ramp
    {
        public Color key0,key1,key2,key3,key4,key5,key6,key7;
        public int ctime0,ctime1,ctime2,ctime3,ctime4,ctime5,ctime6,ctime7;
        public int atime0,atime1,atime2,atime3,atime4,atime5,atime6,atime7;
        public int m_Mode,m_NumColorKeys,m_NumAlphaKeys;
        public Gradient Read()
        {
            var v=new[]{key0,key1,key2,key3,key4,key5,key6,key7};
            var tc=new[]{ctime0,ctime1,ctime2,ctime3,ctime4,ctime5,ctime6,ctime7};
            var ta=new[]{atime0,atime1,atime2,atime3,atime4,atime5,atime6,atime7};
            var c=new GradientColorKey[m_NumColorKeys];var a=new GradientAlphaKey[m_NumAlphaKeys];
            for(int i=0;i<c.Length;i++)c[i]=new GradientColorKey(v[i],tc[i]/65535f);
            for(int i=0;i<a.Length;i++)a[i]=new GradientAlphaKey(v[i].a,ta[i]/65535f);
            var g=new Gradient();g.SetKeys(c,a);g.mode=(GradientMode)m_Mode;return g;
        }
    }
    [Serializable] sealed class Colors
    {
        public Color minColor,maxColor;public Ramp minGradient,maxGradient;public int minMaxState;
        public static implicit operator Tint(Colors a)
        {
            switch(a.minMaxState){
                case 0:return new Tint(a.maxColor);
                case 1:return new Tint(a.maxGradient.Read());
                case 2:return new Tint(a.minColor,a.maxColor);
                case 3:return new Tint(a.minGradient.Read(),a.maxGradient.Read());
                case 4:return new Tint(a.maxGradient.Read()){mode=ParticleSystemGradientMode.RandomColor};
                default:throw new ArgumentException("Invalid FX gradient");
            }
        }
    }
    [Serializable] sealed class Radius { public float value; }
    [Serializable] sealed class Burst { public float time,repeatInterval,probability; public int cycleCount; public Scalar countCurve; }
    [Serializable] sealed class Module
    {
        public bool enabled,separateAxes,rotation3D,size3D,inWorldSpace,multiplyDragByParticleSize,multiplyDragByParticleVelocity,damping;
        public int maxNumParticles,type,tilesX,tilesY,animationType,rowMode,rowIndex,octaves,quality;
        public Vector3 m_Position,m_Rotation,m_Scale,boxThickness; public Vector2 range;
        public Radius radius,arc;
        public float angle,length,radiusThickness,randomDirectionAmount,randomPositionAmount,sphericalDirectionAmount;
        public float cycles,dampen,frequency,octaveMultiplier,octaveScale,randomizeRotationDirection;
        public Scalar startSizeY,startSizeZ,widthOverTrail,lifetime;
        public Colors colorOverTrail,colorOverLifetime;
        public float ratio,minVertexDistance,shadowBias;
        public int mode,textureMode,ribbonCount;
        public bool worldSpace,dieWithParticles,sizeAffectsWidth,sizeAffectsLifetime,inheritParticleColor,generateLightingData,splitSubEmitterRibbons,attachRibbonsToTransform;
        public Scalar startLifetime,startSpeed,startSize,startRotationX,startRotationY,startRotation,gravityModifier;
        public Scalar rateOverTime,rateOverDistance,curve,x,y,z,frameOverTime,startFrame;
        public Scalar orbitalX,orbitalY,orbitalZ,orbitalOffsetX,orbitalOffsetY,orbitalOffsetZ,radial,speedModifier;
        public Scalar magnitude,drag,strength,scrollSpeed,positionAmount,rotationAmount,sizeAmount;
        public Colors startColor,gradient;public Burst[] m_Bursts;
    }
    [Serializable] sealed class CustomData
    {
        public bool enabled;
        public int mode0,mode1,vectorComponentCount0,vectorComponentCount1;
        public Colors color0,color1;
        public Scalar vector0_0,vector0_1,vector0_2,vector0_3,vector1_0,vector1_1,vector1_2,vector1_3;
        public void Bind(ParticleSystem ps)
        {
            var data=ps.customData;
            data.enabled=enabled;
            if(!enabled)return;
            ApplyStream(data,ParticleSystemCustomData.Custom1,mode0,vectorComponentCount0,color0,
                new[]{vector0_0,vector0_1,vector0_2,vector0_3});
            ApplyStream(data,ParticleSystemCustomData.Custom2,mode1,vectorComponentCount1,color1,
                new[]{vector1_0,vector1_1,vector1_2,vector1_3});
        }
        static void ApplyStream(ParticleSystem.CustomDataModule data,ParticleSystemCustomData stream,
            int mode,int count,Colors color,Scalar[] vector)
        {
            var kind=(ParticleSystemCustomDataMode)mode;
            data.SetMode(stream,kind);
            if(kind==ParticleSystemCustomDataMode.Color)data.SetColor(stream,color);
            if(kind!=ParticleSystemCustomDataMode.Vector)return;
            data.SetVectorComponentCount(stream,count);
            for(int j=0;j<count;j++)data.SetVector(stream,j,vector[j]);
        }
    }
    [Serializable] sealed class Settings
    {
        public float lengthInSec,simulationSpeed; public bool looping,prewarm;
        public int moveWithTransform,scalingMode;
        public Scalar startDelay;
        public CustomData CustomDataModule;
        public Module TrailModule;
        public Module InitialModule,ShapeModule,EmissionModule,SizeModule,RotationModule,ColorModule;
        public Module UVModule,VelocityModule,ClampVelocityModule,NoiseModule,ColorBySpeedModule,RotationBySpeedModule;
    }
#pragma warning restore 0649
    public static void Apply(ParticleSystem ps,string settings)
    {
        var s=JsonUtility.FromJson<Settings>(settings);
        var a=s.InitialModule;var main=ps.main;
        main.playOnAwake=false;main.duration=s.lengthInSec;main.simulationSpeed=s.simulationSpeed;
        main.loop=s.looping;main.prewarm=s.prewarm;main.startDelay=s.startDelay;
        main.scalingMode=(ParticleSystemScalingMode)s.scalingMode;
        main.simulationSpace=(ParticleSystemSimulationSpace)s.moveWithTransform;
        main.startLifetime=a.startLifetime;main.startSpeed=a.startSpeed;main.startColor=a.startColor;
        main.startSize3D=a.size3D;main.startSize=a.startSize;
        if(a.size3D){main.startSizeY=a.startSizeY;main.startSizeZ=a.startSizeZ;}
        main.startRotation3D=a.rotation3D;
        if(a.rotation3D){main.startRotationX=a.startRotationX;main.startRotationY=a.startRotationY;main.startRotationZ=a.startRotation;}
        else main.startRotation=a.startRotation;
        main.flipRotation=a.randomizeRotationDirection;main.maxParticles=a.maxNumParticles;main.gravityModifier=a.gravityModifier;
        s.CustomDataModule?.Bind(ps);
        a=s.ShapeModule;var shape=ps.shape;shape.enabled=a!=null && a.enabled;
        if(shape.enabled){
        shape.shapeType=(ParticleSystemShapeType)a.type;
        shape.position=a.m_Position;shape.rotation=a.m_Rotation;shape.scale=a.m_Scale;
        if(a.type==5)shape.boxThickness=a.boxThickness;
        else {shape.radius=a.radius.value;shape.radiusThickness=a.radiusThickness;shape.angle=a.angle;shape.length=a.length;shape.arc=a.arc.value;}
        shape.randomDirectionAmount=a.randomDirectionAmount;shape.randomPositionAmount=a.randomPositionAmount;
        shape.sphericalDirectionAmount=a.sphericalDirectionAmount;
        }
        a=s.EmissionModule;var em=ps.emission;em.enabled=a!=null && a.enabled;
        if(em.enabled){
        em.rateOverTime=a.rateOverTime;em.rateOverDistance=a.rateOverDistance;
        if(a.m_Bursts!=null && a.m_Bursts.Length!=0)
        {
            var bursts=new ParticleSystem.Burst[a.m_Bursts.Length];
            for(int i=0;i<bursts.Length;i++){
                var b=a.m_Bursts[i];
                bursts[i]=new ParticleSystem.Burst(b.time,(Curve)b.countCurve,b.cycleCount,b.repeatInterval){probability=b.probability};
            }
            em.SetBursts(bursts);
        }
        }
        a=s.SizeModule;
        if(a!=null && a.enabled){
            var size=ps.sizeOverLifetime;size.enabled=true;size.separateAxes=a.separateAxes;size.size=a.curve;
            if(a.separateAxes){size.y=a.y;size.z=a.z;}
        }
        a=s.RotationModule;
        if(a!=null && a.enabled){
        var rot=ps.rotationOverLifetime;rot.enabled=true;rot.separateAxes=a.separateAxes;
        rot.x=a.x;rot.y=a.y;rot.z=a.curve;
        }
        a=s.ColorModule;
        if(a!=null && a.enabled){var col=ps.colorOverLifetime;col.enabled=true;col.color=a.gradient;}
        a=s.UVModule;
        if(a!=null && a.enabled){
            var uv=ps.textureSheetAnimation;uv.enabled=true;uv.numTilesX=a.tilesX;uv.numTilesY=a.tilesY;
            uv.animation=(ParticleSystemAnimationType)a.animationType;uv.rowMode=(ParticleSystemAnimationRowMode)a.rowMode;
            uv.rowIndex=a.rowIndex;uv.frameOverTime=a.frameOverTime;uv.startFrame=a.startFrame;uv.cycleCount=Mathf.RoundToInt(a.cycles);
        }
        a=s.VelocityModule;
        if(a!=null && a.enabled){
            var v=ps.velocityOverLifetime;v.enabled=true;v.space=a.inWorldSpace?ParticleSystemSimulationSpace.World:ParticleSystemSimulationSpace.Local;
            v.x=a.x;v.y=a.y;v.z=a.z;v.orbitalX=a.orbitalX;v.orbitalY=a.orbitalY;v.orbitalZ=a.orbitalZ;
            v.orbitalOffsetX=a.orbitalOffsetX;v.orbitalOffsetY=a.orbitalOffsetY;v.orbitalOffsetZ=a.orbitalOffsetZ;
            v.radial=a.radial;v.speedModifier=a.speedModifier;
        }
        a=s.ClampVelocityModule;
        if(a!=null && a.enabled){
            var c=ps.limitVelocityOverLifetime;c.enabled=true;c.separateAxes=false;c.limit=a.magnitude;c.dampen=a.dampen;c.drag=a.drag;
            c.space=a.inWorldSpace?ParticleSystemSimulationSpace.World:ParticleSystemSimulationSpace.Local;
            c.multiplyDragByParticleSize=a.multiplyDragByParticleSize;c.multiplyDragByParticleVelocity=a.multiplyDragByParticleVelocity;
        }
        a=s.NoiseModule;
        if(a!=null && a.enabled){
            var n=ps.noise;n.enabled=true;n.quality=(ParticleSystemNoiseQuality)a.quality;n.frequency=a.frequency;
            n.damping=a.damping;n.octaveCount=a.octaves;n.octaveMultiplier=a.octaveMultiplier;n.octaveScale=a.octaveScale;
            n.strength=a.strength;n.scrollSpeed=a.scrollSpeed;n.positionAmount=a.positionAmount;n.rotationAmount=a.rotationAmount;n.sizeAmount=a.sizeAmount;
        }
        a=s.RotationBySpeedModule;
        if(a!=null && a.enabled){var r=ps.rotationBySpeed;r.enabled=true;r.separateAxes=a.separateAxes;r.range=a.range;r.z=a.curve;}
        a=s.ColorBySpeedModule;
        if(a!=null && a.enabled){var c=ps.colorBySpeed;c.enabled=true;c.range=a.range;c.color=a.gradient;}
        a=s.TrailModule;
        if(a!=null && a.enabled){
            var tr=ps.trails;
            tr.enabled=true;tr.mode=(ParticleSystemTrailMode)a.mode;tr.ratio=a.ratio;tr.lifetime=a.lifetime;
            tr.minVertexDistance=a.minVertexDistance;tr.textureMode=(ParticleSystemTrailTextureMode)a.textureMode;
            tr.ribbonCount=a.ribbonCount;tr.shadowBias=a.shadowBias;tr.worldSpace=a.worldSpace;
            tr.dieWithParticles=a.dieWithParticles;tr.sizeAffectsWidth=a.sizeAffectsWidth;
            tr.sizeAffectsLifetime=a.sizeAffectsLifetime;tr.inheritParticleColor=a.inheritParticleColor;
            tr.generateLightingData=a.generateLightingData;tr.splitSubEmitterRibbons=a.splitSubEmitterRibbons;
            tr.attachRibbonsToTransform=a.attachRibbonsToTransform;tr.colorOverLifetime=a.colorOverLifetime;
            tr.widthOverTrail=a.widthOverTrail;tr.colorOverTrail=a.colorOverTrail;
        }
    }
}
