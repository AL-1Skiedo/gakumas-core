"""原Uber与项目shader同输入WARP闸门。仅新增R7b目录，不运行Unity。"""
from pathlib import Path
import hashlib,json,gzip,subprocess,re
import numpy as np
from PIL import Image
ROOT=Path('D:/uma');OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b';SRC=ROOT/'render-out/_codex_sync/R6-post-source';R5=ROOT/'render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics'
SHADER=ROOT/'unity-live/project/Assets/R7bNativeGrading/GakumasNativeGrading.shader'
FXC='C:/Program Files (x86)/Windows Kits/10/bin/10.0.26100.0/x64/fxc.exe'
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def read(path):return np.frombuffer(gzip.decompress(path.read_bytes()),'<f4').reshape(544,1280,4)
def display(x):
    x=np.clip(x,0,1);return np.rint(np.where(x<=.0031308,12.92*x,1.055*np.power(x,1/2.4)-.055)*255).astype('u1')
def compile():
    hlsl=SHADER.read_text(encoding='utf-8').split('HLSLPROGRAM',1)[1].split('ENDHLSL',1)[0]
    path=OUT/'native-uber.hlsl';path.write_text(hlsl,encoding='utf-8')
    for entry,profile,dest in [('Vert','vs_5_0','fullscreen-vs.dxbc'),('Frag','ps_5_0','native-uber.dxbc')]:
        p=subprocess.run([FXC,'/nologo','/T',profile,'/E',entry,'/O3','/Fo',str(OUT/dest),str(path)],capture_output=True,text=True)
        (OUT/(entry+'-compile.log')).write_text(p.stdout+p.stderr);assert p.returncode==0,p.stdout+p.stderr
def main():
    compile();baked=json.loads((OUT/'bake.json').read_text());source=json.loads((ROOT/'render-out/_codex_sync/TASK004-R4B-ORIGINAL-POST-AUDIT.json').read_text())
    results={}
    for frame in [2100,2375,15,555]:
        f=OUT/f'f{frame:04d}';f.mkdir(exist_ok=True);rd=R5/f'f{frame:04d}';capture=json.loads((rd/'capture.json').read_text())
        hdr=read(rd/'scene-before-post.rgba32f.gz');assert np.isfinite(hdr).all()
        inp=f/'hdr.rgba32f';inp.write_bytes(hdr.tobytes());black=f/'bloom-black.rgba32f';np.zeros_like(hdr).tofile(black)
        v=source['perFrame'][str(frame)]['sourceVsEffective']['Vignette'];val=lambda name:v[name]['authoredEvaluated']
        cb=np.zeros((148,4),'<f4');cb[137]=[1/32,31,0,baked['frames'][str(frame)]['ev']]
        # 原722畸变关键字变体需有效分母；小角度极限表示零畸变，不改亮度。
        cb[143]=[0,0,1,1];cb[144]=[1e-6,1e-6,1,1];cb[145]=0
        cb[146]=[*val('color')[:3],1280/544 if val('rounded') else 1]
        cb[147]=[*val('center'),val('intensity')*3,val('smoothness')*5]
        cp=f/'uber.cb';cp.write_bytes(cb.tobytes());lut=Path(baked['frames'][str(frame)]['lut'])
        for label,ps in [('reference',SRC/'historical-UberPS.dxbc'),('candidate',OUT/'native-uber.dxbc')]:
            subprocess.run([str(OUT/'warp-pixel.exe'),str(ps),str(OUT/'fullscreen-vs.dxbc'),str(cp),str(lut),str(inp),str(black),str(f/label),'1280','544'],check=True)
        a=np.fromfile(f/'reference.rt0.rgba32f','<f4').reshape(544,1280,4);b=np.fromfile(f/'candidate.rt0.rgba32f','<f4').reshape(544,1280,4)
        finite=bool(np.isfinite(a).all() and np.isfinite(b).all());delta=np.abs(display(a[...,:3]).astype(int)-display(b[...,:3]).astype(int));err=abs(a[...,:3]-b[...,:3])
        Image.fromarray(display(a[...,:3])[::-1]).save(f/'reference.png');Image.fromarray(display(b[...,:3])[::-1]).save(f/'candidate.png')
        Image.fromarray(np.minimum(delta.max(axis=2)*32,255).astype('u1')).save(f/'error-codes-x32.png')
        results[str(frame)]={'maxCodeError':int(delta.max()),'over1CodeChannels':int((delta>1).sum()),'finite':finite,'rgbMaxError':float(err.max()),'rgbP99Error':float(np.quantile(err,.99)),
          'passed':bool(finite and delta.max()<=1),'inputs':{str(p):sha(p) for p in [inp,black,cp,lut]},'hdrCompressedSourceSHA256':sha(rd/'scene-before-post.rgba32f.gz'),'vignetteSourceFields':{k:val(k) for k in ['center','color','intensity','smoothness','rounded']},'evGain':float(cb[137,3]),'Bloom':'ZERO_APPROX_TEMP','RT':'RGBA32F isolated; formal R5 camera not run','UV':'WARP shared fullscreen VS top-left UV; P16 source parameters are a conditional mapping, not F02 same-draw CB'}
        (OUT/'uber-gates.json').write_text(json.dumps(results,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print(frame,results[str(frame)]['passed'],results[str(frame)]['maxCodeError'],results[str(frame)]['rgbMaxError'],flush=True)
        if not results[str(frame)]['passed']:break
if __name__=='__main__':main()
