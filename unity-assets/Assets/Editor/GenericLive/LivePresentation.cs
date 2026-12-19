using UnityEngine;
using System;
using System.IO;

// Live3DPresenter takes the duration of the master director.
// LiveScenePresenter.OnTime crosses duration - 0.8f; FadeBlackTintAsync
// is a normal, scaled linear tween. Compose after TAA, outside all feeds.
internal sealed class LivePresentation:IDisposable
{
    [Serializable] sealed class Masters {public Song[] songs;}
    [Serializable] sealed class Song {public string timeline,sourceSha256; public double duration;}
    [Serializable] sealed class Identity {public string sourceSha256;}
    readonly double cutoff;
    const float Seconds=.3f;
    readonly Material overlay;
    readonly GenericTitan titan;
    double previous=-1,elapsed;
    int last=-1;
    bool closing;
    float visibility;
    public LivePresentation(LiveSongConfig config)
    {
        var master=JsonUtility.FromJson<Masters>(File.ReadAllText(config.masterPath));
        var selected=Array.Find(master.songs,x=>x.timeline==config.timeline);
        var source=JsonUtility.FromJson<Identity>(File.ReadAllText(config.directorPath));
        if(selected==null || selected.sourceSha256!=source.sourceSha256 || !(selected.duration>0))
            throw new InvalidDataException("Missing or inconsistent master director");
        cutoff=(float)selected.duration-.8f;
        if(!string.IsNullOrEmpty(config.titanPath))titan=new GenericTitan(config.titanPath,config.timeline,source.sourceSha256);
        var shader=Shader.Find("Hidden/GenericLive/SceneVisibility");
        if(!shader || !shader.isSupported)throw new InvalidDataException("SceneVisibility");
        overlay=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
        Debug.Log($"[LivePresentation] {selected.timeline} duration={selected.duration:R} cutoff={cutoff:R}");
    }
    public void Composite(RenderTexture target,int frame,double director,Camera camera)
    {
        int id=LiveSongConfig.EngineSample(frame);
        if(previous!=director || last!=id)
        {
            bool end=director>=cutoff;
            if(last>=0 && id==last+1 && director>=previous)
            {
                if(end!=closing)elapsed=0;
                else elapsed+=LiveSongConfig.EngineDelta;
            }
            else elapsed=end ? director-cutoff : director;
            closing=end;previous=director;last=id;
            float progress=Mathf.Clamp01((float)(elapsed/Seconds));
            visibility=end ? 1-progress : progress;
        }
        titan?.Composite(target,frame,director,camera);
        if(visibility>=1)return;
        RenderTexture old=RenderTexture.active;
        try {
            RenderTexture.active=target;
            overlay.SetFloat("_Visibility",visibility);
            if(!overlay.SetPass(0))throw new InvalidOperationException("Scene visibility pass");
            Graphics.DrawProceduralNow(MeshTopology.Triangles,3,1);
        }finally{RenderTexture.active=old;}
    }
    public void Dispose(){titan?.Dispose();if(overlay)UnityEngine.Object.DestroyImmediate(overlay);}
}
