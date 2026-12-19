using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UnityEngine;

namespace TrueLive.All001
{
    // 编辑态独立音频设备，避免 UnityEditor.AudioUtil 的全局 StopAllPreviewClips 干扰其他预览。
    // 游标是双声道采样帧。源文件只读，播放、暂停和跳播均使用同一块导演时钟 PCM。
    public sealed class LiveWaveTransport : IDisposable
    {
        [Serializable] sealed class Clip { public double m_Start,m_Duration,m_ClipIn,m_TimeScale; public string asset; }
        [Serializable] sealed class Track { public string name,script,id; public int muted; public Clip[] clips; }
        [Serializable] sealed class Atlas { public Track[] trackRows; }
        [Serializable] sealed class Config { public string audioCalibrationPath; }
        [Serializable] sealed class Calibration { public Sources inputs; }
        [Serializable] sealed class Sources { public Master masterWav; }
        [Serializable] sealed class Master { public string path,sha256; public int sampleRate,channels; }
        public const int Hz=48000;
        const int FrameBytes=4;
        byte[] pcm;
        readonly double fps;
        readonly int frames;
        public readonly string FilePath, Hash, TrackID, ClipID;
        public readonly int StartSample, ClipInSample, SampleCount, SourceSamples;
        public int Cursor { get; private set; }
        public bool Playing { get; private set; }
        public bool Released => pcm==null && device==IntPtr.Zero && header==IntPtr.Zero && !pin.IsAllocated;
        public bool DeviceOpen => device!=IntPtr.Zero;
        public int Frame => Math.Min(frames-1,(int)Math.Floor(Cursor*fps/Hz));
        public int AtFrame(int frame) => Math.Min(SampleCount-1,Samples(Math.Max(0,Math.Min(frames-1,frame))/fps));
        public static bool Configured(string config) => !string.IsNullOrWhiteSpace(JsonUtility.FromJson<Config>(
            File.ReadAllText(config))?.audioCalibrationPath);
        static int Samples(double time) => checked((int)Math.Round(time*Hz,MidpointRounding.AwayFromZero));

        public LiveWaveTransport(string config,string atlasPath,double fps,int frames)
        {
            this.fps=fps; this.frames=frames;
            var path=JsonUtility.FromJson<Config>(File.ReadAllText(config)).audioCalibrationPath;
            path=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(config),path));
            var master=JsonUtility.FromJson<Calibration>(File.ReadAllText(path))?.inputs?.masterWav;
            if(master==null || master.sampleRate!=Hz || master.channels!=2) throw new InvalidDataException("未登记原版 48 kHz 立体声母带");
            FilePath=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path),master.path));
            // 既有 Atlas 同时含整数和布尔 muted。统一词法后再由 JsonUtility 解码字段。
            var text=System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(atlasPath),
                @"""muted""\s*:\s*(true|false)\b",m=>"\"muted\":"+(m.Groups[1].Value=="true"?"1":"0"));
            var track=JsonUtility.FromJson<Atlas>(text).trackRows
                .Single(t=>t.name=="BGM" && t.script=="UnityEngine.Timeline.AudioTrack" && t.muted==0);
            var clip=track.clips.Single();
            if(clip.m_TimeScale!=1 || clip.m_Duration<=0 || clip.m_Start<0 || clip.m_ClipIn<0)
                throw new NotSupportedException("仅支持单段原速 BGM");
            TrackID=track.id; ClipID=clip.asset;
            StartSample=Samples(clip.m_Start); ClipInSample=Samples(clip.m_ClipIn);
            SampleCount=Samples(frames/fps);
            using(var stream=File.OpenRead(FilePath))
            using(var reader=new BinaryReader(stream))
            {
                using(var sha=SHA256.Create()) Hash=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
                if(!string.Equals(Hash,master.sha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("BGM SHA-256 不符");
                stream.Position=0;
                if(reader.ReadUInt32()!=0x46464952 || reader.ReadUInt32()+8L!=stream.Length || reader.ReadUInt32()!=0x45564157)
                    throw new InvalidDataException("无效 RIFF WAVE");
                bool format=false;
                while(stream.Position+8<=stream.Length)
                {
                    uint id=reader.ReadUInt32(), size=reader.ReadUInt32();
                    long end=stream.Position+size;
                    if(end>stream.Length) throw new InvalidDataException("音频块越界");
                    if(id==0x20746d66 && size>=16)
                        format=reader.ReadUInt16()==1 && reader.ReadUInt16()==2 && reader.ReadInt32()==Hz &&
                            reader.ReadInt32()==FrameBytes*Hz && reader.ReadUInt16()==FrameBytes && reader.ReadUInt16()==16;
                    if(id==0x61746164 && format && size%FrameBytes==0)
                    {
                        SourceSamples=checked((int)(size/FrameBytes));
                        int length=Math.Min(SampleCount-StartSample,Samples(clip.m_Duration));
                        if(length<=0 || ClipInSample+length>SourceSamples) throw new InvalidDataException("BGM 时域越界");
                        pcm=new byte[checked(SampleCount*FrameBytes)];
                        stream.Position+=ClipInSample*FrameBytes;
                        int index=StartSample*FrameBytes, left=length*FrameBytes;
                        while(left>0)
                        {
                            int count=reader.Read(pcm,index,left);
                            if(count==0) throw new EndOfStreamException();
                            left-=count; index+=count;
                        }
                        break;
                    }
                    stream.Position=end+(size&1);
                }
                if(pcm==null) throw new InvalidDataException("需要原生 48 kHz 双声道 PCM16");
            }
        }

        public uint StereoSample(int sample) => BitConverter.ToUInt32(pcm,checked(sample*FrameBytes));
        public void Seek(int frame)
        {
            bool resume=Playing;
            Stop();
            Cursor=AtFrame(frame);
            if(resume) Play();
        }
        public void Play()
        {
            if(Playing) return;
            if(Cursor>=SampleCount) Cursor=0;
            Begin(Cursor,SampleCount-Cursor);
        }
        // 烟测仅把原曲开始前的静音区间送给设备，绝不调节系统音量。
        public void PlaySilentLead()
        {
            if(Playing || Cursor<0 || Cursor>=StartSample) throw new InvalidOperationException("当前游标不在静音前导");
            for(int i=Cursor;i<StartSample;i++) if(StereoSample(i)!=0) throw new InvalidDataException("前导区非静音");
            Begin(Cursor,StartSample-Cursor);
        }
        public void Pause() { try { if(Playing) Poll(); } finally { Stop(); } }
        public void Poll()
        {
            if(!Playing) return;
            var pos=new Time { kind=2 };
            Check(waveOutGetPosition(device,ref pos,12),"读取游标");
            long samples=pos.kind==2 ? pos.value : pos.kind==4 ? pos.value/FrameBytes :
                pos.kind==1 ? pos.value*(long)Hz/1000 : throw new InvalidOperationException("未知音频时钟");
            Cursor=(int)Math.Min(endSample,start+samples);
            if(Cursor>=endSample || (Marshal.PtrToStructure<Header>(header).flags & 1)!=0)
            {
                Cursor=endSample;
                Stop();
            }
        }

        [StructLayout(LayoutKind.Sequential,Pack=2)]
        struct Format { public ushort tag,channels; public uint rate,bytes; public ushort align,bits,extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public IntPtr data;
            public uint length,recorded;
            public UIntPtr user;
            public uint flags,loops;
            public IntPtr next;
            public UIntPtr reserved;
        }
        [StructLayout(LayoutKind.Sequential)] struct Time { public uint kind,value,unused; }
        [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr dev,uint id,ref Format f,UIntPtr callback,UIntPtr instance,uint flags);
        [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr dev,IntPtr h,int size);
        [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr dev,IntPtr h,int size);
        [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr dev,IntPtr h,int size);
        [DllImport("winmm.dll")] static extern uint waveOutGetPosition(IntPtr dev,ref Time time,int size);
        [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr dev);
        [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr dev);
        IntPtr device,header;
        GCHandle pin;
        bool prepared;
        int start,endSample;
        static readonly int HeaderSize=Marshal.SizeOf<Header>();
        static void Check(uint result,string verb)
        {
            if(result!=0) throw new IOException("WinMM "+verb+" 错误 "+result);
        }
        void Begin(int first,int count)
        {
            if(device!=IntPtr.Zero)Stop();
            if(pcm==null) throw new ObjectDisposedException(nameof(LiveWaveTransport));
            if(Application.platform!=RuntimePlatform.WindowsEditor && Application.platform!=RuntimePlatform.WindowsPlayer)
                throw new PlatformNotSupportedException("当前音频输出使用 Windows WinMM");
            var f=new Format{tag=1,channels=2,rate=Hz,bytes=Hz*FrameBytes,align=FrameBytes,bits=16};
            try
            {
                Check(waveOutOpen(out var opened,uint.MaxValue,ref f,UIntPtr.Zero,UIntPtr.Zero,0),"打开输出");
                device=opened;
                header=Marshal.AllocHGlobal(HeaderSize);
                pin=GCHandle.Alloc(pcm,GCHandleType.Pinned);
                var h=new Header { data=IntPtr.Add(pin.AddrOfPinnedObject(),first*FrameBytes),length=(uint)(count*FrameBytes) };
                Marshal.StructureToPtr(h,header,false);
                Check(waveOutPrepareHeader(device,header,HeaderSize),"准备");
                prepared=true; start=first; endSample=first+count;
                Check(waveOutWrite(device,header,HeaderSize),"提交");
                Playing=true;
            }
            catch { Stop(); throw; }
        }
        public void Stop()
        {
            Playing=false;
            uint reset=0,unprepare=0,close=0;
            if(device!=IntPtr.Zero)
            {
                reset=waveOutReset(device);
                if(prepared)unprepare=waveOutUnprepareHeader(device,header,HeaderSize);
                if(unprepare==0)prepared=false;
                close=waveOutClose(device);
                if(close==0) { device=IntPtr.Zero; prepared=false; }
            }
            // 驱动仍在使用缓冲时必须保留 pin，等待下一次停止或 Dispose 重试。
            if(!prepared)
            {
                if(header!=IntPtr.Zero) Marshal.FreeHGlobal(header);
                header=IntPtr.Zero;
                if(pin.IsAllocated) pin.Free();
            }
            Check(reset,"停止"); Check(unprepare,"归还缓冲"); Check(close,"关闭");
        }
        public void Dispose() { Stop(); pcm=null; }
    }
}
