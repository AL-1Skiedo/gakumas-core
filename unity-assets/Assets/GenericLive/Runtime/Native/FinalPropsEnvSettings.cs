#if !UNITY_EDITOR
using System;
using UnityEngine;
using Curve=UnityEngine.ParticleSystem.MinMaxCurve;
using Tint=UnityEngine.ParticleSystem.MinMaxGradient;

public static class FinalPropsEnvSettings
{
#pragma warning disable 0649
    [Serializable] sealed class K { public float time,value,inSlope,outSlope,inWeight,outWeight;public int weightedMode; }
    [Serializable] sealed class Keys
    {
        public K[] m_Curve;
        public AnimationCurve Read()
        {
            var keys=new Keyframe[m_Curve.Length];
            for(int i=0;i<keys.Length;i++){
                var a=m_Curve[i];
                keys[i]=new Keyframe(a.time,a.value,a.inSlope,a.outSlope,a.inWeight,a.outWeight){weightedMode=(WeightedMode)a.weightedMode};
            }
            return new AnimationCurve(keys);
        }
    }
    [Serializable] sealed class Scalar
    {
        public int minMaxState; public float scalar,minScalar; public Keys minCurve,maxCurve;
        public static implicit operator Curve(Scalar a)
        {
            switch(a.minMaxState)
            {
                case 0:return new Curve(a.scalar);
                case 1:return new Curve(a.scalar,a.maxCurve.Read());
                case 2:return new Curve(a.scalar,a.minCurve.Read(),a.maxCurve.Read());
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
        public Scalar startLifetime,startSpeed,startSize,startRotationX,startRotationY,startRotation,gravityModifier;
        public Scalar rateOverTime,rateOverDistance,curve,x,y,z,frameOverTime,startFrame;
        public Scalar orbitalX,orbitalY,orbitalZ,orbitalOffsetX,orbitalOffsetY,orbitalOffsetZ,radial,speedModifier;
        public Scalar magnitude,drag,strength,scrollSpeed,positionAmount,rotationAmount,sizeAmount;
        public Colors startColor,gradient;public Burst[] m_Bursts;
    }
    [Serializable] sealed class Settings
    {
        public float lengthInSec,simulationSpeed; public bool looping,prewarm;
        public int moveWithTransform,scalingMode;
        public Scalar startDelay;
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
        main.startRotation3D=a.rotation3D;
        if(a.rotation3D){main.startRotationX=a.startRotationX;main.startRotationY=a.startRotationY;main.startRotationZ=a.startRotation;}
        else main.startRotation=a.startRotation;
        main.flipRotation=a.randomizeRotationDirection;main.maxParticles=a.maxNumParticles;main.gravityModifier=a.gravityModifier;
        a=s.ShapeModule;var shape=ps.shape;shape.enabled=a.enabled;shape.shapeType=(ParticleSystemShapeType)a.type;
        shape.position=a.m_Position;shape.rotation=a.m_Rotation;shape.scale=a.m_Scale;
        if(a.type==5)shape.boxThickness=a.boxThickness;
        else {shape.radius=a.radius.value;shape.radiusThickness=a.radiusThickness;shape.angle=a.angle;shape.length=a.length;shape.arc=a.arc.value;}
        shape.randomDirectionAmount=a.randomDirectionAmount;shape.randomPositionAmount=a.randomPositionAmount;
        shape.sphericalDirectionAmount=a.sphericalDirectionAmount;
        a=s.EmissionModule;var em=ps.emission;em.enabled=a.enabled;em.rateOverTime=a.rateOverTime;em.rateOverDistance=a.rateOverDistance;
        if(a.m_Bursts!=null && a.m_Bursts.Length!=0)
        {
            var bursts=new ParticleSystem.Burst[a.m_Bursts.Length];
            for(int i=0;i<bursts.Length;i++){
                var b=a.m_Bursts[i];
                bursts[i]=new ParticleSystem.Burst(b.time,(Curve)b.countCurve,b.cycleCount,b.repeatInterval){probability=b.probability};
            }
            em.SetBursts(bursts);
        }
        a=s.SizeModule;var size=ps.sizeOverLifetime;size.enabled=a.enabled;size.separateAxes=a.separateAxes;size.size=a.curve;
        a=s.RotationModule;var rot=ps.rotationOverLifetime;rot.enabled=a.enabled;rot.separateAxes=a.separateAxes;
        rot.x=a.x;rot.y=a.y;rot.z=a.curve;
        a=s.ColorModule;var col=ps.colorOverLifetime;col.enabled=a.enabled;col.color=a.gradient;
        a=s.UVModule;
        if(a.enabled){
            var uv=ps.textureSheetAnimation;uv.enabled=true;uv.numTilesX=a.tilesX;uv.numTilesY=a.tilesY;
            uv.animation=(ParticleSystemAnimationType)a.animationType;uv.rowMode=(ParticleSystemAnimationRowMode)a.rowMode;
            uv.rowIndex=a.rowIndex;uv.frameOverTime=a.frameOverTime;uv.startFrame=a.startFrame;uv.cycleCount=Mathf.RoundToInt(a.cycles);
        }
        a=s.VelocityModule;
        if(a.enabled){
            var v=ps.velocityOverLifetime;v.enabled=true;v.space=a.inWorldSpace?ParticleSystemSimulationSpace.World:ParticleSystemSimulationSpace.Local;
            v.x=a.x;v.y=a.y;v.z=a.z;v.orbitalX=a.orbitalX;v.orbitalY=a.orbitalY;v.orbitalZ=a.orbitalZ;
            v.orbitalOffsetX=a.orbitalOffsetX;v.orbitalOffsetY=a.orbitalOffsetY;v.orbitalOffsetZ=a.orbitalOffsetZ;
            v.radial=a.radial;v.speedModifier=a.speedModifier;
        }
        a=s.ClampVelocityModule;
        if(a.enabled){
            var c=ps.limitVelocityOverLifetime;c.enabled=true;c.separateAxes=false;c.limit=a.magnitude;c.dampen=a.dampen;c.drag=a.drag;
            c.space=a.inWorldSpace?ParticleSystemSimulationSpace.World:ParticleSystemSimulationSpace.Local;
            c.multiplyDragByParticleSize=a.multiplyDragByParticleSize;c.multiplyDragByParticleVelocity=a.multiplyDragByParticleVelocity;
        }
        a=s.NoiseModule;
        if(a.enabled){
            var n=ps.noise;n.enabled=true;n.quality=(ParticleSystemNoiseQuality)a.quality;n.frequency=a.frequency;
            n.damping=a.damping;n.octaveCount=a.octaves;n.octaveMultiplier=a.octaveMultiplier;n.octaveScale=a.octaveScale;
            n.strength=a.strength;n.scrollSpeed=a.scrollSpeed;n.positionAmount=a.positionAmount;n.rotationAmount=a.rotationAmount;n.sizeAmount=a.sizeAmount;
        }
        a=s.RotationBySpeedModule;
        if(a.enabled){var r=ps.rotationBySpeed;r.enabled=true;r.separateAxes=a.separateAxes;r.range=a.range;r.z=a.curve;}
        a=s.ColorBySpeedModule;
        if(a.enabled){var c=ps.colorBySpeed;c.enabled=true;c.range=a.range;c.color=a.gradient;}
        if(Mathf.Abs(main.startSize.constantMax-s.InitialModule.startSize.scalar)>1e-5f
           || Mathf.Abs(em.rateOverTime.constantMax-s.EmissionModule.rateOverTime.scalar)>1e-5f)
            throw new InvalidOperationException("FinalPropsEnv particle settings readback failed");
    }
}
#endif
