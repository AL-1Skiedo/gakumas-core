"""用 Unity 自带 Mono 实际调用新编译的 SourceScalarCurve.Sample，验证全部有效源曲线采样。"""
import os
import struct
import subprocess
import numpy as np
from scipy.spatial.transform import Rotation

from verify_task003_rig_mic import CACHE, EDITOR, OUT, ROOT, read, sha, write

HARNESS = r'''using System;
using System.IO;
using TrueLive.Replay;
public static class CurveRunner {
    public static void Main(string[] args) {
        var module = System.Reflection.Assembly.LoadFrom(args[2]).GetType("TrueLive.All001.M3_MicrophoneModule", true);
        var guard = module.GetMethod("RequireDecodedBundle", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var bytes = File.ReadAllBytes(args[3]);
        guard.Invoke(null, new object[]{bytes, args[4]});
        bytes[bytes.Length-1] ^= 1;
        try {
            guard.Invoke(null, new object[]{bytes, args[4]});
            throw new Exception("M3 accepted mutated source");
        } catch (System.Reflection.TargetInvocationException error) {
            if (!(error.InnerException is InvalidDataException)) throw;
        }
        using (var reader = new BinaryReader(File.OpenRead(args[0])))
        using (var hands = new BinaryWriter(File.Create(args[5])))
        using (var writer = new BinaryWriter(File.Create(args[1]))) {
            int groups = reader.ReadInt32();
            for (int g=0;g<groups;g++) {
                int width = reader.ReadInt32();
                int samples = reader.ReadInt32();
                var curves = new SourceScalarCurve[width];
                for (int k=0;k<width;k++) {
                    var curve = new SourceScalarCurve();
                    int keys = reader.ReadInt32();
                    curve.value = reader.ReadSingle();
                    curve.times = new double[keys];
                    curve.coefficients = new double[4*keys];
                    for (int j=0;j<keys;j++) curve.times[j]=reader.ReadDouble();
                    for (int j=0;j<4*keys;j++) curve.coefficients[j]=reader.ReadDouble();
                    curves[k] = curve;
                }
                for (int f=0;f<samples;f++) {
                    double t=reader.ReadDouble();
                    foreach (var curve in curves) writer.Write(curve.Sample(t));
                    if (g == groups-1) {
                        var hand = new SourceHandEuler {curves=curves, stop=double.MaxValue};
                        var q = hand.Sample(t);
                        hands.Write(q.x); hands.Write(q.y); hands.Write(q.z); hands.Write(q.w);
                    }
                }
            }
        }
    }
}'''


def execute():
    source=ROOT/'manifest/task003-actor-camera-curves.json'
    parsed=read(source)
    shots=parsed['shots']
    times=np.arange(4660)/30
    active=np.searchsorted([s['start'] for s in shots],times,side='right')-1
    groups=[(s['curves'],np.clip((times[active==i]-s['animStart'])*s['speed']+s['clipIn'],0,s['stop'])) for i,s in enumerate(shots)]
    # f4659 的面部正常入口沿用已声明的缓存尾帧，不冒充原脸曲线结果。
    groups.append((parsed['face']['curves'],np.minimum(times[:-1],parsed['face']['stop'])))
    move=parsed.get('move')
    if move:
        groups.append((move['curves'],np.minimum(times[:-1],move['stop'])))
        t=3088/30
        z=move['curves'][2]
        key=np.asarray(z['times'])[np.searchsorted(z['times'],t)-1]
        probes=np.array([np.nextafter(key,-np.inf),key,t])
        groups.append((move['curves'],probes))
    hand=parsed['hand']
    groups.append((hand['curves'],np.minimum(times[:-1],hand['stop'])))
    path=CACHE/'scalar-samples.bin'
    expected=[]
    with path.open('wb') as out:
        out.write(struct.pack('<i',len(groups)))
        for curves,ts in groups:
            out.write(struct.pack('<ii',len(curves),len(ts)))
            ref=np.empty((len(ts),len(curves)),dtype='<f4')
            for col,c in enumerate(curves):
                tt=np.array(c['times'],dtype='<f8')
                cf=np.array(c['coefficients'],dtype='<f8').reshape(-1,4)
                out.write(struct.pack('<if',len(tt),c.get('value',0)))
                out.write(tt.tobytes());out.write(cf.tobytes())
                if not len(tt):
                    ref[:,col]=c['value']
                    continue
                ix=np.maximum(0,np.searchsorted(tt,ts,side='right')-1)
                dt=ts-tt[ix]
                dt[tt[ix]<-1e30]=0
                a,b,c0,d=cf[ix].T
                ref[:,col]=((a*dt+b)*dt+c0)*dt+d
            out.write(np.asarray(ts,dtype='<f8').tobytes())
            expected.append(ref.ravel())
    src=CACHE/'CurveRunner.cs'
    src.write_text(HARNESS,encoding='utf8')
    result=CACHE/'scalar-result.f32'
    mono=EDITOR/'Data/MonoBleedingEdge/bin/mono.exe'
    csc=EDITOR/'Data/DotNetSdkRoslyn/csc.dll'
    dotnet=EDITOR/'Data/NetCoreRuntime/dotnet.exe'
    env=dict(os.environ,TEMP=str(ROOT/'.tmp_cache'),TMP=str(ROOT/'.tmp_cache'),
             MONO_PATH=os.pathsep.join([str(CACHE),str(EDITOR/'Data/Managed/UnityEngine')]))
    exe=CACHE/'CurveRunner.exe'
    refs=[line for line in (CACHE/'Assembly-CSharp.rsp').read_text('utf-8-sig').splitlines() if line.startswith('-r:')]
    rsp=CACHE/'CurveRunner.rsp'
    rsp.write_text('\n'.join(['-nologo','-nostdlib+','-target:exe','-out:"'+str(exe)+'"',*refs,
                              '-r:"'+str(CACHE/'Assembly-CSharp.dll')+'"','"'+str(src)+'"']),encoding='utf-8-sig')
    mic=read(ROOT/'manifest/task003-rig-mic-inputs.json')
    hand_output=CACHE/'hand-result.f32'
    commands=[[str(dotnet),str(csc),'@'+str(rsp)],
              [str(mono),str(exe),str(path),str(result),str(CACHE/'Assembly-CSharp-Editor.dll'),
               str(ROOT/'bundles'/(mic['bundleKey']+'.unity3d')),mic['decodedSHA256'],str(hand_output)]]
    logs=[]
    for cmd in commands:
        completed=subprocess.run(cmd,cwd=ROOT/'project',env=env,stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
        logs.append(dict(command=cmd,exit=completed.returncode,output=completed.stdout.decode('utf8','replace')))
        if completed.returncode:
            raise RuntimeError(logs[-1])
    actual=np.fromfile(result,'<f4')
    reference=np.concatenate(expected)
    assert np.all(np.isfinite(actual)) and len(actual)==len(reference)
    err=np.abs(actual.astype('float64')-reference)
    assert not err.any(),float(err.max())
    jump=expected[-2].reshape(3,3)[:,2]
    assert jump[0]!=jump[1] and jump[1]==jump[2]
    actual_hand=np.fromfile(hand_output,'<f4').reshape(-1,4)
    expected_hand=Rotation.from_euler('xyz',expected[-1].reshape(-1,3),degrees=True).as_quat()
    angular=np.degrees((Rotation.from_quat(expected_hand).inv()*Rotation.from_quat(actual_hand)).magnitude())
    assert len(angular)==4659 and angular.max()<2e-5
    write(OUT/'TASK003-MANAGED-CURVES.json',dict(groups=len(groups),cameraScalars=4660*8,faceScalars=4659*84,
        moveScalars=4659*3 if move else 0,handScalars=4659*3,handQuaternionSamples=len(angular),maxHandVsScipyDeg=float(angular.max()),
        stepProbeScalars=9,moveZStepRegression=dict(frame=3088,sampleTimes=probes.tolist(),actualZ=jump.tolist(),
                       keyToFrameMicroseconds=(t-key)*1e6),
        count=len(actual),maxAbsoluteError=float(err.max()),compiledAssemblySHA256=sha(CACHE/'Assembly-CSharp.dll'),
        compiledEditorSHA256=sha(CACHE/'Assembly-CSharp-Editor.dll'),micBundleGuard={'validDecodedBundle':'PASS','oneBitChanged':'REJECTED', 'sourceBytesModifiedOnDisk':False},
        sourceManifestSHA256=sha(source),harnessSourceSHA256=sha(src),managedFloatValuesSHA256=sha(result),
        commands=logs,scope='实际运行已编译的生产 C# Sample 函数，与 Python 数值逐项核对。镜头选择、时间和 JSON 解码由测试调用方提供；不含 Unity 原生 Transform、Camera 和场景。'))
    print(len(actual),float(err.max()))


if __name__=='__main__':
    execute()
