"""F02四种解码口径与ROI差异分解；不更改冻结参考。"""
from pathlib import Path
import subprocess,shutil,json,sys,gzip,hashlib
import numpy as np,cv2
from PIL import Image
ROOT=Path('D:/uma');LIVE=ROOT/'unity-live';R7=ROOT/'render-out/task004_actor_r7/run-20261211-r7b';VIDEO=ROOT/'live-re/receiver-validation/previews/F02-observed-playing.mp4'
sys.path.insert(0,str(LIVE/'tools'));from task004_r7b_register import lab,de2000
def main(out):
    target=out/'F02-decode';target.mkdir()
    probe=subprocess.check_output([shutil.which('ffprobe'),'-v','error','-select_streams','v:0','-show_entries','stream=codec_name,pix_fmt,color_range,color_space,color_transfer,color_primaries,width,height,avg_frame_rate,r_frame_rate:format=duration','-of','json',str(VIDEO)])
    (target/'ffprobe.json').write_bytes(probe)
    modes=[(r,m) for r in ['limited','full'] for m in ['bt709','bt601']];graph='[0:v]select=eq(n\\,2660)+eq(n\\,2663)+eq(n\\,3012),split=4'+''.join(f'[s{i}]' for i in range(4))+';'
    graph+=';'.join(f'[s{i}]scale=in_range={r}:out_range=full:in_color_matrix={m},format=rgb24[o{i}]' for i,(r,m) in enumerate(modes))
    cmd=[shutil.which('ffmpeg'),'-hide_banner','-loglevel','error','-i',str(VIDEO),'-filter_complex',graph]
    for i,(r,m) in enumerate(modes):cmd+=['-map',f'[o{i}]','-frames:v','3','-fps_mode','passthrough',str(target/f'{r}-{m}-%02d.png')]
    p=subprocess.run(cmd,capture_output=True,text=True);(target/'decode.log').write_text(p.stderr,encoding='utf-8');assert p.returncode==0,p.stderr
    reg=json.loads((R7/'registration.json').read_text());statistics={};decomposition={};baseline={}
    for frame,picno in [(2100,2),(2375,3)]:
        fp=R7/f'f{frame:04d}';warp=np.array(reg[str(frame)]['chosen']['warp'],'f4')
        ids=np.frombuffer(gzip.decompress((ROOT/f'render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics/f{frame:04d}/id-depth-alpha-facing.rgba32f.gz').read_bytes()),'<f4').reshape(544,1280,4)[::-1,:,0]
        images={'old':np.array(Image.open(fp/'old-controlled-bloom0.png')),'new':np.array(Image.open(fp/'candidate.png'))}
        fstats={}
        for r,m in modes:
            raw=np.array(Image.open(target/f'{r}-{m}-{picno:02d}.png').convert('RGB').crop((0,132,1920,948)).resize((1280,544),Image.Resampling.LANCZOS))
            aligned=cv2.warpAffine(raw,warp,(1280,544),flags=cv2.INTER_LINEAR|cv2.WARP_INVERSE_MAP)
            row={}
            for slot in [7,10,13]:
                mask=ids==slot;refLab=lab(aligned[mask]);c=np.hypot(refLab[:,1],refLab[:,2]);row[str(slot)]={'count':int(mask.sum()),'medianRGB':np.median(aligned[mask],axis=0).tolist(),'medianLab':np.median(refLab,axis=0).tolist(),'medianC':float(np.median(c))}
                if (r,m)==('limited','bt601'):
                    detail={}
                    for chain,image in images.items():
                        local=lab(image[mask]);refMedian=np.median(refLab,axis=0);localMedian=np.median(local,axis=0)
                        lc=float(np.hypot(localMedian[1],localMedian[2]));rc=float(np.hypot(refMedian[1],refMedian[2]));dh=(np.degrees(np.arctan2(localMedian[2],localMedian[1])-np.arctan2(refMedian[2],refMedian[1]))+180)%360-180
                        if frame==2375:delta=de2000(local,np.broadcast_to(refMedian,local.shape));method='ROI pixels to F02 ROI median anchor; no weak-registration pixel correspondence claim'
                        else:delta=de2000(local,refLab);method='APPROX_TEMP shared whole-face affine correspondence'
                        detail[chain]={'medianLocalLab':localMedian.tolist(),'medianReferenceLab':refMedian.tolist(),'deltaLstar':float(localMedian[0]-refMedian[0]),'deltaCstar':lc-rc,'deltaHstarSigned':float(2*np.sqrt(lc*rc)*np.sin(np.radians(dh/2))),'signedHueAngleDegrees':float(dh),'deltaE2000P50P90':np.quantile(delta,[.5,.9]).tolist(),'deltaEMethod':method}
                    decomposition.setdefault(str(frame),{})[str(slot)]=detail
            fstats[r+'-'+m]=row
        statistics[str(frame)]=fstats
        primary=target/f'limited-bt601-{1 if frame==2100 else 3:02d}.png';pts=1075200 if frame==2100 else 1215744;frozen=ROOT/f'render-out/task004_actor_r1/f02-reference/f{frame:04d}-pts{pts}.png'
        delta=abs(np.array(Image.open(primary).convert('RGB')).astype(int)-np.array(Image.open(frozen).convert('RGB')).astype(int));baseline[str(frame)]={'baselinePrimaryPixelMaxCodeDifference':int(delta.max()),'originalBaseline':'limited × BT.601 by explicit R1 convention; tags may be absent, do not infer correct capture encoding','phaseForROI':reg[str(frame)]['chosen']['pts'],'referencePixelTruth':'compressed display video, not linear GPA RT'}
    report={'schema':'task004-r8a-f02-decode/1','ffprobe':json.loads(probe),'modes':statistics,'baselineVerification':baseline,'decomposition':decomposition,'labels':'APPROX_TEMP','signs':'Local minus reference; deltaH*=2sqrt(C_local*C_ref)sin(shortest(h_local-h_ref)/2). These are median-Lab color differences; percentiles method stated per frame.','scope':'R7b isolated newWARP and oldCPU chains. No newly verified Unity/GPA same-frame pixel truth; f2375 only ROI statistics. Portrait/landscape GPU properties require actual target frame.'}
    (out/'F02-analysis.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print('F02 decode baseline check',baseline,flush=True)
if __name__=='__main__':main(Path(sys.argv[1]))
