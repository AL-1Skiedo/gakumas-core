"""限界副路径：误差图与一段HSV高层重写；主路径始终用原程序烘焙。"""
from pathlib import Path
import numpy as np,json,re,subprocess,time,os
os.environ['MPLCONFIGDIR']='D:/uma/render-out/task004_actor_r7/run-20261211-r7b/mpl-config'
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt
ROOT=Path('D:/uma');OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b';OLD=OUT.parent/'run-20261211-r7a';SRC=ROOT/'render-out/_codex_sync/R6-post-source'
def main():
    began=time.monotonic();a=np.fromfile(OLD/'cs-ref-first.r11g11b10','<u4').reshape(32,32,32);b=np.fromfile(OLD/'cs-new-v2.r11g11b10','<u4').reshape(32,32,32)
    errors=np.stack([abs(((a>>s)&((1<<n)-1)).astype(int)-((b>>s)&((1<<n)-1)).astype(int)) for s,n in [(0,11),(11,11),(22,10)]],axis=-1)
    fig,axes=plt.subplots(2,3,figsize=(12,7));stats={}
    for c,label in enumerate('RGB'):
        im=axes[0,c].imshow(errors[...,c].mean(axis=0),origin='lower');fig.colorbar(im,ax=axes[0,c]);axes[0,c].set_title(label+' mean ULP across B');axes[0,c].set_xlabel('R grid');axes[0,c].set_ylabel('G grid')
        axes[1,c].plot(errors[...,c].mean(axis=(0,1)),label='R');axes[1,c].plot(errors[...,c].mean(axis=(0,2)),label='G');axes[1,c].plot(errors[...,c].mean(axis=(1,2)),label='B');axes[1,c].legend();axes[1,c].set_title(label+' grouped LogC grid segment')
        stats[label]={'p50':float(np.median(errors[...,c])),'p90':float(np.quantile(errors[...,c],.9)),'max':int(errors[...,c].max()),'byR':errors[...,c].mean(axis=(0,1)).tolist(),'byG':errors[...,c].mean(axis=(0,2)).tolist(),'byB':errors[...,c].mean(axis=(1,2)).tolist()}
    fig.tight_layout();fig.savefig(OUT/'R7-v2-error-distribution.png',dpi=140);plt.close(fig)
    color=(OUT/'public-hdrp17/Color.hlsl').read_text(encoding='utf-8-sig')
    funcs=[]
    for name in ['RgbToHsv','HsvToRgb']:
        match=re.search(r'real3 '+name+r'\([^)]*\)\s*\{',color);start=match.start();p=match.end();depth=1
        while depth:
            if color[p]=='{':depth+=1
            if color[p]=='}':depth-=1
            p+=1
        funcs.append(color[start:p].replace('real','float'))
    old=(ROOT/'unity-live/project/Assets/R7NativeGrading/GakumasNativeGrading.compute').read_text(encoding='utf-8')
    start=re.search(r'    // 原汇编行 \d+: mul r2.xyw,',old).start();end=re.search(r'    // 原汇编行 \d+: store_uav_typed',old).start()
    replacement='''    // 仅替换RGB↔HSV段；对照HDRP17.0.4 ColorGrade及Color.hlsl。
    // 原指令立即数及VL无曲线变体以归档DXBC为准。
    float3 hsv=RgbToHsv(r0.xyz*r1.xyz);
    hsv.x+=_NativeGradeCB[7].x;
    hsv.x=hsv.x>1 ? hsv.x-1 : hsv.x;
    hsv.x=hsv.x<0 ? hsv.x+1 : hsv.x;
    float3 rgb=HsvToRgb(hsv);
    float luma=dot(rgb,float3(.2126729,.7151522,.0721750));
    r0.xyz=max(mad(_NativeGradeCB[7].yyy,rgb-luma,luma),0);
    r0.w=1;
'''
    candidate='\n'.join(funcs)+'\n'+old[:start]+replacement+old[end:];path=OUT/'side-hsv.compute';path.write_text(candidate,encoding='utf-8')
    fxc='C:/Program Files (x86)/Windows Kits/10/bin/10.0.26100.0/x64/fxc.exe';dx=OUT/'side-hsv.dxbc'
    compile=subprocess.run([fxc,'/nologo','/T','cs_5_0','/E','KBuild','/O3','/Fo',str(dx),str(path)],capture_output=True,text=True);(OUT/'side-compile.log').write_text(compile.stdout+compile.stderr)
    record={'originalBindings':[x for x in (SRC/'KBuild-0-0.asm').read_text().splitlines() if x.startswith(('dcl_resource','dcl_sampler','dcl_uav'))],'curvesMissingBindingHypothesis':'REJECTED: original kernel0 has no resource/sampler declaration; only UAV u0, and replay binds it.','distribution':stats,'publicBaseline':'Unity Graphics 6000.0/staging HDRP17.0.4, downloaded provenance recorded','VLdifferences':'Native kernel0 has no curve/external sampling; uses LogC/Rec709 nonACES grade order; exact original mode0 remains main path.','oneSegment':'RGB-HSV: R7 destination-mask component selection differs from canonical RGB permutation. Heatmap alone does not uniquely establish this as all error. Only this segment rewritten once.','compileExit':compile.returncode}
    if compile.returncode==0:
        dest=OUT/'side-hsv.r11g11b10';subprocess.run([str(SRC/'replay-packed.exe'),str(dx),str(SRC/'conditional-f2100-k0.cb'),str(dest),'26'],check=True)
        q=np.fromfile(dest,'<u4').reshape(32,32,32);ratio=float((q==a).mean());ulp=[int(abs(((a>>s)&((1<<n)-1)).astype(int)-((q>>s)&((1<<n)-1)).astype(int)).max()) for s,n in [(0,11),(11,11),(22,10)]]
        record.update(equalRatio=ratio,maxULP=ulp,passed=ratio>=.999 and max(ulp)<=1)
    record['elapsedSeconds']=time.monotonic()-began;record['status']='SIDE_PATH_CLOSED_NO_FURTHER_REWRITE';record['mainPathUnaffected']=True
    (OUT/'side.json').write_text(json.dumps(record,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print({k:v for k,v in record.items() if k!='distribution'})
if __name__=='__main__':main()
