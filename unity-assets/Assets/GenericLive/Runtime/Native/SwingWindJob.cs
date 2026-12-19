#if !UNITY_EDITOR
using Unity.Mathematics;

namespace TrueLive.All001
{
    // One clock per actor. Job time is accumulated from actual integration
    // steps, never reconstructed from a clip offset or director time.
    internal sealed class SwingWindJob
    {
        internal float JobTime {get;private set;}
        internal int Steps {get;private set;}
        internal int WindSteps {get;private set;}
        internal int Forces {get;private set;}
        internal int PeakNode {get;private set;}
        internal float3 PeakForce {get;private set;}
        internal void BeginFrame()
        {
            PeakNode=-1;
            PeakForce=default;
        }
        internal int Discontinuities {get;private set;}
        internal bool Discrete {get;private set;}
        int generation=-1,discardThrough,baseSteps;
        float3 origin,scale;
        quaternion rotation;
        WindRecipe.Clip active;
        WindRecipe.WindStep windStep;
        quaternion inverseRoot;
        float evaluationTime;
        internal void Begin(int reset,int tick,int serial,WindRecipe.Clip snapshot,
            float3 rootPosition,quaternion rootRotation,float3 rootScale,float delta,int rate=0)
        {
            if(reset!=generation)
            {
                generation=reset;
                JobTime=0;
                baseSteps=Steps;
                discardThrough=serial;
                Discrete=tick!=0;
                if(Discrete) Discontinuities++;
            }
            origin=rootPosition;
            rotation=rootRotation;
            scale=rootScale;
            active=serial>discardThrough ? snapshot : null;
            // Count committed steps in this generation. Pre-roll counts, repeated renders do not.
            evaluationTime=rate>0 ? (float)((Steps-baseSteps+1)/(double)rate) : JobTime+delta;
            if(active!=null){
                windStep=new WindRecipe.WindStep(active,evaluationTime);
                inverseRoot=math.inverse(rotation);
            }
        }
        internal float3 Force(float3 self,bool enabled,float childWind,int node=-1)
        {
            if(active==null || !enabled || childWind==0) return default;
            var world=origin+math.rotate(rotation,scale*self);
            var force=math.rotate(inverseRoot,windStep.Power(world)*childWind);
            float power=math.lengthsq(force);
            if(!math.isfinite(power))throw new System.InvalidOperationException("Non-finite global wind force");
            if(power>0)
            {
                Forces++;
                if(power>math.lengthsq(PeakForce))
                {
                    PeakForce=force;
                    PeakNode=node;
                }
            }
            return force;
        }
        internal void Commit()
        {
            JobTime=evaluationTime;
            Steps++;
            if(active!=null) WindSteps++;
        }
    }
}
#endif
