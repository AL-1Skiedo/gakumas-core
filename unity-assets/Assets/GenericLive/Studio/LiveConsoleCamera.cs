using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace TrueLive.All001
{
    public enum ConsoleView { Director, FreeCam, Orbit, Overview }
    public enum ConsoleFocus { Track, Actor, Manual }
    public enum ConsolePreset { Front, Left, Right, Above, Close }

    // 仅保存单次预览的覆盖。未传入控制器时，所有生产入口沿用源 Volume 和原生绘制。
    public sealed class LiveConsoleEffects
    {
        public ConsoleFocus Focus;
        public bool DoF=true, Bloom=true, Lut=true, Fog=true, Flares=true;
        public bool Lights=true, Beams=true, Crowd=true, Props=true, Physics=true;
        public Vector3 Target;
        public float Distance, Aperture, FlareOpacity=1;
        public float? BloomIntensity, Saturation, DepthDensity, SphereDensity;
        public float TrackFocus, TrackAperture, TrackBloom, TrackSaturation, TrackDepth, TrackSphere;
        public bool DrewDoF, DrewBloom, DrewLut, DrewFog, DrewBeams, DrewFlares, DrewCrowd;
        public bool LightsActive;
        public Vector4 Lens;
        public int DrawnFrames;
    }

    // 相机、镜头索引和演员挂点不依赖 UnityEditor。相机运动参数只影响操控手感。
    public sealed class LiveConsoleCamera
    {
        [Serializable] public sealed class Shot { public string name; public double start,end; public string[] shotKey; }
        [Serializable] sealed class Bone { public string humanName,boneName; }
        [Serializable] sealed class Avatar { public Bone[] humanBones; }
        [Serializable] sealed class Program { public Shot[] shots; public Avatar humanoid; }
        struct Pose
        {
            public Vector3 p;
            public Quaternion q;
            public Vector2 shift;
            public float focal,near,far;
            public Pose(Camera c)
            {
                p=c.transform.position; q=c.transform.rotation; shift=c.lensShift;
                focal=c.focalLength; near=c.nearClipPlane; far=c.farClipPlane;
            }
            public void Restore(Camera c)
            {
                c.transform.SetPositionAndRotation(p,q);
                c.nearClipPlane=near; c.farClipPlane=far; c.focalLength=focal; c.lensShift=shift;
            }
        }
        readonly Camera camera;
        readonly Transform head,chest;
        readonly double fps;
        readonly int last;
        Pose director,custom;
        bool captured;
        Vector3 forward;
        Bounds rigBounds;
        Pose establishing;
        float pitch,yaw,radius;
        public ConsoleView View { get; private set; }
        public ConsolePreset Preset { get; private set; }
        public readonly Shot[] Shots;
        public Vector3 Offset;
        public bool Chest;
        public float Speed=1;
        public float? VerticalFov;
        public float Radius => radius;
        public Transform Anchor => Chest ? chest : head;
        public Vector3 Target => Anchor.position+Offset;
        public string ShotKey(string directorName) => View==ConsoleView.Director ? directorName :
            View==ConsoleView.Overview ? View+"/"+Preset : View.ToString();
        public int FirstFrame(int index)
        {
            double start=Shots[index].start;
            int frame=Math.Max(0,(int)Math.Floor(start*fps));
            // 与 M1 的双精度 tt >= start 完全同义，尤其避免边界四舍五入后仍命中上一镜。
            while(frame<last && frame/fps<start) frame++;
            return Math.Min(frame,last);
        }
        public LiveConsoleCamera(Camera camera,string cameraPath,Transform[] bones,double fps,int count)
        {
            this.camera=camera; this.fps=fps; last=count-1;
            var doc=JsonUtility.FromJson<Program>(File.ReadAllText(cameraPath));
            Shots=doc.shots;
            if(Shots==null || Shots.Length==0) throw new InvalidDataException("镜头表为空");
            Transform Bind(string human)
            {
                string binding=doc.humanoid?.humanBones?.FirstOrDefault(b=>b.humanName==human)?.boneName ?? human;
                return bones.FirstOrDefault(b=>b && b.name==binding);
            }
            head=Bind("Head"); chest=Bind("Chest") ?? Bind("UpperChest") ?? Bind("Spine");
            if(!head || !chest) throw new InvalidDataException("相机缺少 Avatar 的 Head 或 Chest 绑定");
        }
        public void CaptureDirector(Renderer[] actors)
        {
            director=new Pose(camera);
            if(captured) return;
            captured=true;
            rigBounds=new Bounds(head.position,Vector3.zero);
            foreach(var r in actors) if(r) rigBounds.Encapsulate(r.bounds);
            establishing=director;
            forward=Vector3.ProjectOnPlane(camera.transform.forward,Vector3.up).normalized;
            if(forward==Vector3.zero) forward=Vector3.forward;
        }
        public void Switch(ConsoleView view)
        {
            if(view==View) return;
            View=view;
            if(view==ConsoleView.Director) return;
            custom=new Pose(camera);
            if(view==ConsoleView.Orbit)
            {
                var delta=Target-custom.p;
                // 首次进入时让主体至少填满能容纳全身的构图，不继承远景的场馆尺度。
                float fit=rigBounds.extents.y/Mathf.Tan(camera.fieldOfView*Mathf.Deg2Rad/2);
                radius=Mathf.Max(camera.nearClipPlane,Mathf.Min(delta.magnitude,fit+rigBounds.extents.z));
                if(delta.sqrMagnitude>0) custom.q=Quaternion.LookRotation(delta);
            }
            custom.shift=Vector2.zero;
            var euler=custom.q.eulerAngles;
            pitch=Mathf.DeltaAngle(0,euler.x); yaw=euler.y;
            if(view==ConsoleView.Overview) SetPreset(Preset);
        }
        public void SetPreset(ConsolePreset which)
        {
            Preset=which;
            // 取首镜沿水平面到主舞台的视距。设备包围盒还包含观众席与外场灯，不能用来框选表演区。
            custom=establishing;
            custom.shift=Vector2.zero;
            var b=rigBounds;
            var right=Vector3.Cross(Vector3.up,forward);
            if(which!=ConsolePreset.Close)
            {
                Vector3 origin=establishing.p;
                var horizontal=Vector3.ProjectOnPlane(origin-b.center,Vector3.up);
                float depth=horizontal.magnitude;
                var front=-horizontal.normalized;
                if(depth<=custom.near) { front=forward; depth=(origin-b.center).magnitude; }
                if(which==ConsolePreset.Above)
                    custom.p=b.center+Vector3.up*depth;
                else if(which==ConsolePreset.Front)
                    custom.p=origin;
                else
                {
                    // 两个侧翼位于台口和首镜之间，朝舞台中央构图。
                    var side=which==ConsolePreset.Left ? -right : right;
                    custom.p=Vector3.Lerp(origin,b.center+side*depth,0.5f);
                }
                custom.q=Quaternion.LookRotation(b.center-custom.p,which==ConsolePreset.Above ? front : Vector3.up);
                return;
            }
            var dir=forward;
            custom.q=Quaternion.LookRotation(dir,Vector3.up);
            var inv=Quaternion.Inverse(custom.q);
            float tangent=camera.sensorSize.y/(2*custom.focal);
            float distance=0;
            for(int i=0;i<8;i++)
            {
                var xyz=new Vector3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1);
                var corner=inv*Vector3.Scale(b.extents,xyz);
                distance=Mathf.Max(distance,Mathf.Max(Mathf.Abs(corner.x)/camera.aspect,Mathf.Abs(corner.y))/tangent-corner.z,
                    custom.near-corner.z);
            }
            custom.p=b.center-dir*distance;
            custom.far=Mathf.Max(custom.far,distance+b.extents.magnitude);
        }
        public void Rotate(Vector2 degrees)
        {
            yaw=Mathf.Repeat(yaw+degrees.x,360);
            pitch=Mathf.Clamp(pitch+degrees.y,-89.99f,89.99f);
            custom.q=Quaternion.Euler(pitch,yaw,0);
        }
        public void Wheel(float ticks)
        {
            if(View==ConsoleView.Orbit) radius=Mathf.Clamp(radius*Mathf.Pow(2,ticks/8),custom.near,custom.far);
            else if(View==ConsoleView.FreeCam) Speed=Mathf.Clamp(Speed*Mathf.Pow(2,-ticks/8),.01f,1000);
        }
        public void Move(Vector3 axes,float seconds,bool fast)
        {
            if(View!=ConsoleView.FreeCam) return;
            custom.p+=custom.q*Vector3.ClampMagnitude(axes,1)*Speed*seconds*(fast?4:1);
        }
        public void Apply()
        {
            if(View==ConsoleView.Director) director.Restore(camera);
            else
            {
                if(View==ConsoleView.Orbit) custom.p=Target-custom.q*Vector3.forward*radius;
                custom.Restore(camera);
            }
            if(VerticalFov.HasValue)
                camera.focalLength=Camera.FieldOfViewToFocalLength(VerticalFov.Value,camera.sensorSize.y);
        }
    }

    // 挂点只拥有自己创建的副本。调用者可在创建后接入该角色自己的 Rig 与动画控制器。
    public sealed class LiveActorSlots : IDisposable
    {
        readonly Dictionary<string,GameObject> actors=new Dictionary<string,GameObject>(StringComparer.Ordinal);
        public IEnumerable<string> Names => actors.Keys;
        public GameObject Attach(string slot,GameObject prefab,Transform parent,Vector3 local,Quaternion rotation)
        {
            if(!prefab || string.IsNullOrWhiteSpace(slot) || actors.ContainsKey(slot))
                throw new ArgumentException("角色槽名重复或缺少 Prefab");
            var instance=UnityEngine.Object.Instantiate(prefab,parent,false);
            instance.hideFlags=HideFlags.DontSave;
            instance.transform.SetLocalPositionAndRotation(local,rotation);
            actors.Add(slot,instance);
            return instance;
        }
        public void Detach(string slot)
        {
            if(!actors.TryGetValue(slot,out var instance)) return;
            actors.Remove(slot);
            if(!instance) return;
            if(Application.isPlaying) UnityEngine.Object.Destroy(instance);
            else UnityEngine.Object.DestroyImmediate(instance);
        }
        public void Dispose() { foreach(var key in actors.Keys.ToArray()) Detach(key); }
    }
}
