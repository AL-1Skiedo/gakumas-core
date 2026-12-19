#if !UNITY_EDITOR
using System;
using System.IO;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;
using UnityEngine.Video;
using Object=UnityEngine.Object;

internal sealed class ScreenVideoClip : PlayableAsset,ITimelineClipAsset
{
    public ClipCaps clipCaps=>ClipCaps.Looping;
    public override Playable CreatePlayable(PlayableGraph graph,GameObject go)=>Playable.Create(graph);
}

[TrackBindingType(typeof(VideoPlayer))]
[TrackClipType(typeof(ScreenVideoClip))]
internal sealed class ScreenVideoTrack : TrackAsset
{
    [NonSerialized] internal VideoPlayer player;
    [NonSerialized] internal VideoClip source;
    [NonSerialized] internal bool loop;
    [NonSerialized] internal ScriptPlayable<ScreenVideoMixer> mixer;
    [NonSerialized] internal Playable input;
    public override Playable CreateTrackMixer(PlayableGraph graph,GameObject go,int inputCount)
    {
        if(!player)return input=Playable.Create(graph,inputCount);
        mixer=ScreenVideoMixer.Create(graph,player,source,loop,inputCount);
        return input=mixer;
    }
}

// Build on the main thread while loading the song. Tick once per engine step.
// Keep graph time continuous except for explicit source timeline seeks.
// Use Texture only after asynchronous preparation and Unity's decoder update.
internal sealed class ScreenVideoTimeline : IDisposable
{
    readonly ScreenVideoAsset binding;
    readonly GameObject go;
    readonly TimelineAsset asset;
    readonly ScreenVideoTrack track;
    readonly TimelineClip clip;
    PlayableGraph graph;
    ScriptPlayable<TimelinePlayable> root;
    public VideoPlayer Player {get;}
    public readonly VideoClip Source;
    public ScreenVideoAsset Binding=>binding;
    public Texture Texture
    {
        get
        {
            if(!Player)return null;
            var b=track.mixer.GetBehaviour();
            if(b.LastError!=null)throw new InvalidOperationException("Native video failed: "+b.LastError);
            return b.Current;
        }
    }
    public double Clock => root.GetTime();
    public double LocalTime => track.input.GetInputWeight(0)>0
        ? track.input.GetInput(0).GetTime() : double.NaN;

    public ScreenVideoTimeline(string locator,bool realtime)
    {
        try
        {
            binding=JsonUtility.FromJson<ScreenVideoAsset>(File.ReadAllText(locator));
            if(binding==null || !(binding.duration>0) || !(binding.start>=0))
                throw new InvalidDataException("Invalid screen movie binding");
            binding.path=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(locator),binding.path));
            Source=binding.Load();
            Debug.Log($"[ScreenVideo] asset={binding.asset} clip={Source.name} id={Source.GetInstanceID()} count={Source.frameCount} fps={Source.frameRate:R} seconds={Source.length:R} loop={binding.loop} realtime={realtime}");
            go=new GameObject("Monitor video"){hideFlags=HideFlags.HideAndDontSave};
            if(realtime)Player=go.AddComponent<VideoPlayer>();
            asset=ScriptableObject.CreateInstance<TimelineAsset>();
            track=asset.CreateTrack<ScreenVideoTrack>(null,"Monitor");
            track.player=Player;track.source=Source;track.loop=binding.loop;
            clip=track.CreateClip<ScreenVideoClip>();
            clip.start=binding.start;clip.duration=binding.duration;
            graph=PlayableGraph.Create("Monitor");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            root=TimelinePlayable.Create(graph,asset.GetOutputTracks(),go,false,true);
            root.SetDuration(binding.start+binding.duration);
            if(!track.input.IsValid() || track.input.GetInputCount()!=1)
                throw new InvalidOperationException("Expected one monitor input");
            graph.Play();
        }
        catch { Dispose();throw; }
    }
    public void BindClock(){track.mixer.GetBehaviour().clockBound=true;}
    public void Tick(float elapsed)
    {
        if(!(elapsed>=0) || float.IsInfinity(elapsed))throw new ArgumentOutOfRangeException(nameof(elapsed));
        graph.Evaluate(elapsed);
    }
    public void Seek(double seconds)
    {
        if(!(seconds>=0) || double.IsInfinity(seconds))throw new ArgumentOutOfRangeException(nameof(seconds));
        root.SetTime(seconds);
        graph.Evaluate(0);
    }
    public void Pause(){root.Pause();graph.Evaluate(0);}
    public void Resume(){root.Play();}
    public void Dispose()
    {
        if(graph.IsValid())graph.Destroy();
        if(clip?.asset)Object.DestroyImmediate(clip.asset);
        if(track)Object.DestroyImmediate(track);
        if(asset)Object.DestroyImmediate(asset);
        if(go)Object.DestroyImmediate(go);
        binding?.Dispose();
    }
}
#endif
