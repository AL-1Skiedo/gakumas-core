"""固定同一select n/PTS，重算f2100四口径和两链ROI；不改冻结参考。"""
from pathlib import Path
import json,subprocess,shutil,gzip,re,hashlib
import numpy as np,cv2
from PIL import Image
from task004_r7b_register import lab,de2000
from task004_r8a2_guard import RUN,dump,load
R7=Path('D:/uma/render-out/task004_actor_r7/run-20261211-r7b')
VIDEO=Path('D:/uma/live-re/receiver-validation/previews/F02-observed-playing.mp4')
def main():
    out=RUN/'F02-phase';out.mkdir();phase={'selectN':2662,'PTS':1075968,'timeBase':'1/15360','basis':'沿用R7b全脸梯度ECC选定帧及其同一仿射；替换R8a误取n2663的邻帧ROI统计。','label':'APPROX_TEMP'}
    dump(out/'phaseForROI.json',phase)
    modes=[(r,m) for r in ['limited','full'] for m in ['bt709','bt601']]
    graph='[0:v]select=eq(n\\,2662),showinfo,split=4'+''.join(f'[s{i}]' for i in range(4))+';'
    graph+=';'.join(f'[s{i}]scale=in_range={r}:out_range=full:in_color_matrix={m},format=rgb24[o{i}]' for i,(r,m) in enumerate(modes))
    cmd=[shutil.which('ffmpeg'),'-hide_banner','-loglevel','info','-i',str(VIDEO),'-filter_complex',graph]
    for i,(r,m) in enumerate(modes):cmd+=['-map',f'[o{i}]','-frames:v','1','-fps_mode','passthrough',str(out/(r+'-'+m+'.png'))]
    p=subprocess.run(cmd,capture_output=True);(out/'decode.log').write_bytes(p.stderr);assert p.returncode==0,p.stderr.decode('utf-8','replace')
    actual=[int(x) for x in re.findall(rb'\bn:\s*\d+\s+pts:\s*(\d+)\s+pts_time:',p.stderr)];assert actual and actual[0]==phase['PTS'],actual
    reg=load(R7/'registration.json')['2100'];assert reg['chosen']['displayIndex']==phase['selectN'] and reg['chosen']['pts']==phase['PTS']
    warp=np.array(reg['chosen']['warp'],'f4');ids=np.frombuffer(gzip.decompress(Path('D:/uma/render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics/f2100/id-depth-alpha-facing.rgba32f.gz').read_bytes()),'<f4').reshape(544,1280,4)[::-1,:,0]
    images={k:np.array(Image.open(R7/'f2100'/n).convert('RGB')) for k,n in [('old','old-controlled-bloom0.png'),('new','candidate.png')]};stats={};detail={}
    for r,m in modes:
        source=out/(r+'-'+m+'.png');raw=np.array(Image.open(source).convert('RGB').crop((0,132,1920,948)).resize((1280,544),Image.Resampling.LANCZOS));aligned=cv2.warpAffine(raw,warp,(1280,544),flags=cv2.INTER_LINEAR|cv2.WARP_INVERSE_MAP);rows={}
        if (r,m)==('limited','bt601'):
            assert np.array_equal(np.array(Image.open(source)),np.array(Image.open(reg['chosen']['path']))),'同相位参考必须等于R7b选定原图'
            Image.fromarray(aligned).save(out/'F02-registered.png');Image.fromarray((.5*aligned+.5*images['new']).astype('u1')).save(out/'full-face-overlay.png')
        for slot in [7,10,13]:
            mask=ids==slot;ref=lab(aligned[mask]);refmed=np.median(ref,axis=0);rows[str(slot)]={'count':int(mask.sum()),'medianRGB':np.median(aligned[mask],axis=0).tolist(),'medianLab':refmed.tolist(),'medianC':float(np.median(np.hypot(ref[:,1],ref[:,2])))}
            if (r,m)==('limited','bt601'):
                chains={}
                for chain,img in images.items():
                    local=lab(img[mask]);lm=np.median(local,axis=0);lc=float(np.hypot(lm[1],lm[2]));rc=float(np.hypot(refmed[1],refmed[2]));dh=(np.degrees(np.arctan2(lm[2],lm[1])-np.arctan2(refmed[2],refmed[1]))+180)%360-180
                    chains[chain]={'medianLocalLab':lm.tolist(),'medianReferenceLab':refmed.tolist(),'deltaLstar':float(lm[0]-refmed[0]),'deltaCstar':lc-rc,'deltaHstarSigned':float(2*np.sqrt(lc*rc)*np.sin(np.radians(dh/2))),'deltaE2000P50P90':np.quantile(de2000(local,ref),[.5,.9]).tolist(),'phaseForROI':phase,'method':'APPROX_TEMP同一n2662/PTS1075968与全脸仿射；几何/遮挡残差仍存在'}
                detail[str(slot)]=chains
        stats[r+'-'+m]=rows
    dump(RUN/'F02-phase-corrected.json',{'phaseForROI':phase,'warp':warp.tolist(),'ECC':reg['chosen']['cc'],'sourcePixelEqualR7bSelected':True,'modes':stats,'decomposition':detail,'supersedes':{'file':'D:/uma/render-out/task004_actor_r8a/run-20261211-045857/F02-analysis.json','rows':'f2100全部四口径ROI和两链分解；旧值已被替换，原件保留'},'scope':'仅原视频显示参考，未裁定正确色矩阵；旧CPU/新WARP为R7b输出，非本轮Unity开启态验收。'})
    print('f2100 unified n2662/PTS1075968; all four modes and six decomposition rows recomputed',flush=True)
if __name__=='__main__':main()
