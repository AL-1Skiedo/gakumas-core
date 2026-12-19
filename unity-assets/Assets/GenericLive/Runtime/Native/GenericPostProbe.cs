#if !UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Experimental.Rendering;

namespace TrueLive.All001
{
    // 只读 QA 旁路。仅经验证开关显式启用。旧清单从不参与帧值更新、调度或采样。
    sealed class GenericPostProbe : IDisposable
    {
#pragma warning disable 0649
        [Serializable] sealed class Manifest { public Entry[] entries; }
        [Serializable] sealed class Entry
        {
            public int frame;
            public string cbSHA256, gradingCBPath, lutSHA256, lutPath;
        }
#pragma warning restore 0649
        [Serializable] sealed class Result
        {
            public int frame, texels, matchingTexels;
            public string format, gradeSHA, expectedGradeSHA, lutSHA, expectedLutSHA, error;
            public double gradeMaxAbs, lutMaxAbs, lutMeanAbs;
            public Color indirect;
            public bool dof, physical;
            public Vector4 fog, colorFog, sphere, colorSphere, lens, bias, extra, settings, tint;
            public Vector4[] uber, ellipses;
        }
        readonly string source, output;
        readonly Dictionary<int,Entry> entries;
        readonly HashSet<int> queued=new HashSet<int>();

        internal static GenericPostProbe Create()
        {
            string frames=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_POST_QA");
            if (string.IsNullOrWhiteSpace(frames)) return null;
            string file=Environment.GetEnvironmentVariable("GAKUMAS_GENERIC_POST_REFERENCE");
            if (string.IsNullOrWhiteSpace(file)) throw new InvalidDataException("未指定分级 QA 对照清单");
            return new GenericPostProbe(file,new HashSet<int>(frames.Split(',').Select(int.Parse)));
        }

        GenericPostProbe(string path,HashSet<int> requested)
        {
            source=Path.GetDirectoryName(Path.GetFullPath(path));
            output=Path.Combine(LiveSongConfig.Current.outputPath,"p3");
            Directory.CreateDirectory(output);
            entries=JsonUtility.FromJson<Manifest>(File.ReadAllText(path)).entries
                .Where(e=>requested.Contains(e.frame)).ToDictionary(e=>e.frame);
            if (entries.Count!=requested.Count) throw new InvalidDataException("分级 QA 对照清单缺帧");
        }

        static string Digest(byte[] bytes)
        {
            using (var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }

        byte[] Verified(string name,string sha)
        {
            byte[] bytes=File.ReadAllBytes(Path.Combine(source,name));
            if (Digest(bytes)!=sha) throw new InvalidDataException("分级 QA 对照摘要不符 " + name);
            return bytes;
        }

        internal void Capture(CommandBuffer cmd,RenderTexture lut,GenericPostFrame frame)
        {
            if (!entries.TryGetValue(frame.Number,out var e) || !queued.Add(frame.Number)) return;
            var r=new Result {
                frame=frame.Number,format=lut.graphicsFormat.ToString(), expectedGradeSHA=e.cbSHA256,expectedLutSHA=e.lutSHA256,
                indirect=frame.Indirect,fog=frame.Fog,colorFog=frame.ColorFog,sphere=frame.Sphere,colorSphere=frame.ColorSphere,
                lens=frame.Lens,bias=frame.Bias,extra=frame.Extra,dof=frame.DoF,physical=frame.Physical,
                settings=frame.BloomSettings,tint=frame.BloomTint,
                uber=new[]{frame.Uber[137],frame.Uber[145],frame.Uber[146],frame.Uber[147]},
                ellipses=new Vector4[3*frame.Ellipses]
            };
            for (int i=0;i<r.ellipses.Length;i++) r.ellipses[i]=frame.Ellipse(i/3,i%3);
            byte[] expected=Verified(e.gradingCBPath,e.cbSHA256);
            float[] cb=frame.Grade.SelectMany(x=>new[]{x.x,x.y,x.z,x.w}).ToArray();
            byte[] raw=new byte[cb.Length*4]; Buffer.BlockCopy(cb,0,raw,0,raw.Length);
            r.gradeSHA=Digest(raw);
            for (int i=0;i<cb.Length;i++) r.gradeMaxAbs=Math.Max(r.gradeMaxAbs,Math.Abs(cb[i]-BitConverter.ToSingle(expected,i*4)));
            bool packed=lut.graphicsFormat==GraphicsFormat.B10G11R11_UFloatPack32;
            cmd.RequestAsyncReadback(lut,0,request=>
            {
                try
                {
                    if (request.hasError) throw new IOException("GPU 回读失败");
                    byte[] bytes=new byte[request.layerCount*request.layerDataSize];
                    for (int i=0;i<request.layerCount;i++)
                    {
                        var slice=request.GetData<byte>(i);
                        for (int j=0;j<slice.Length;j++) bytes[i*request.layerDataSize+j]=slice[j];
                    }
                    Compare(bytes,packed,Verified(e.lutPath,e.lutSHA256),r);
                }
                catch (Exception ex) { r.error=ex.Message; Debug.LogError(ex); }
                File.WriteAllText(Path.Combine(output,"lut-"+r.frame+".json"),JsonUtility.ToJson(r,true));
                Debug.Log($"[GenericPost] f={r.frame} LUT={r.matchingTexels}/{r.texels} max={r.lutMaxAbs} gradeMax={r.gradeMaxAbs}");
            });
        }

        static float Decode(uint bits,int channel)
        {
            uint half=channel==0 ? (bits&0x7ff)<<4 : channel==1 ? ((bits>>11)&0x7ff)<<4 : (bits>>22)<<5;
            return Mathf.HalfToFloat((ushort)half);
        }

        static void Compare(byte[] actual,bool packed,byte[] reference,Result r)
        {
            r.lutSHA=Digest(actual);
            r.texels=reference.Length/4;
            if (r.texels!=32*32*32 || actual.Length!=r.texels*(packed?4:8)) throw new InvalidDataException("LUT 体积不符");
            for (int i=0;i<r.texels;i++)
            {
                uint expected=BitConverter.ToUInt32(reference,4*i);
                uint value=packed ? BitConverter.ToUInt32(actual,4*i) : 0;
                bool same=true;
                for (int c=0;c<3;c++)
                {
                    float a=packed ? Decode(value,c) : Mathf.HalfToFloat(BitConverter.ToUInt16(actual,i*8+2*c));
                    if (!float.IsFinite(a)) throw new InvalidDataException("LUT 非有限数");
                    double d=Math.Abs(a-Decode(expected,c));
                    if (d!=0) same=false;
                    r.lutMaxAbs=Math.Max(r.lutMaxAbs,d); r.lutMeanAbs+=d;
                }
                if (same) r.matchingTexels++;
            }
            r.lutMeanAbs/=3*r.texels;
        }

        public void Dispose()
        {
            if (queued.Count>0) AsyncGPUReadback.WaitAllRequests();
        }
    }
}
#endif
