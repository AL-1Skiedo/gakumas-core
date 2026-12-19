"""新旧同输入分段值；LogC只报告坐标，不作亮度解释。"""
from pathlib import Path
import json,gzip,runpy,sys
import numpy as np
from PIL import Image
ROOT=Path('D:/uma');LIVE=ROOT/'unity-live';OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b';R5=ROOT/'render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics'
sys.path.insert(0,str(LIVE/'tools'))
from task004_r7b_uber import display
legacy=runpy.run_path(str(LIVE/'.tmp_cache/task004-r6-solo-ldr.py'))
Y=np.array([.2126,.7152,.0722])
XYZ=np.array([[.4124564,.3575761,.1804375],[.2126729,.7151522,.072175],[.0193339,.119192,.9503041]])
def read(p,w=1280,h=544):return np.frombuffer(gzip.decompress(p.read_bytes()),'<f4').reshape(h,w,4)
def color(x):
    if not len(x):return None
    rgb=x.mean(axis=0,dtype=np.float64);xyz=rgb@XYZ.T;total=xyz.sum()
    return {'meanRGB':rgb.tolist(),'meanLinearY':float(rgb@Y),'meanXYZ_xy':(xyz[:2]/total).tolist() if total>1e-12 else None}
def main():
    result={}
    for frame in [2100,2375,15,555]:
        f=OUT/f'f{frame:04d}';rd=R5/f'f{frame:04d}';pre=read(rd/'scene-before-post.rgba32f.gz')[...,:3];ids=read(rd/'id-depth-alpha-facing.rgba32f.gz')[...,0]
        match=(read(rd/'probe-before-post.rgba32f.gz')[...,:3]==pre).all(axis=-1)
        ev=json.loads((rd/'post-processing/evidence.json').read_text());vectors={q['name']:np.array(list(q['value'].values())) for q in ev['uber']['vectors']}
        va,vb=vectors['_Vignette_Params1'],vectors['_Vignette_Params2'];yy,xx=np.mgrid[:544,:1280];d=abs(np.stack(((xx+.5)/1280,(yy+.5)/544),axis=-1)-vb[:2])*vb[2];d[...,0]*=va[3]
        weight=np.clip(1-np.sum(d*d,axis=-1),0,1)**vb[3];vg=pre*(va[:3]+(1-va[:3])*weight[...,None]);ex=vg*ev['uber']['lutParams']['w']
        tone=legacy['aces_tonemap'](ex);lut=read(rd/'post-processing/internal-lut-mip0.rgba32f.gz',1024,32)[...,:3];grade=legacy['lut2d'](tone,lut)
        old={'beforePost':pre,'afterVignette':vg,'afterEV':ex,'afterToneACES':tone,'afterLUT':grade,'formalRT':grade.astype('f4')}
        new={'beforePost':pre}
        for name,idx in [('composed',1),('afterVignette',2),('afterEV',3),('afterLogC',4),('afterLUT',5),('formalRT',0)]:
            new[name]=np.fromfile(f/f'candidate.rt{idx}.rgba32f','<f4').reshape(544,1280,4)[...,:3]
        assert all(np.isfinite(x).all() for x in new.values())
        expected=new['afterVignette']*np.float32(ev['uber']['lutParams']['w']);ev_error=float(abs(new['afterEV']-expected).max());assert ev_error<1e-6
        Image.fromarray(display(new['formalRT'])[::-1]).save(f/'candidate.png');ref=np.fromfile(f/'reference.rt0.rgba32f','<f4').reshape(544,1280,4)[...,:3];Image.fromarray(display(ref)[::-1]).save(f/'reference.png')
        Image.fromarray(display(old['formalRT'])[::-1]).save(f/'old-controlled-bloom0.png');np.asarray(old['formalRT'],'<f4').tofile(f/'old-controlled.rt.rgba32f')
        rows={}
        for slot in [7,10,13]:
            mask=(ids==slot)&match;coords=new['afterLogC'][mask];grid=np.clip(coords,0,1)*31
            rows[str(slot)]={'pixelCount':int(mask.sum()),'old':{k:color(x[mask]) for k,x in old.items()},'new':{k:color(x[mask]) for k,x in new.items() if k!='afterLogC'},'LogC':{'domain':'COORDINATE_DOMAIN_NOT_LUMINANCE','P5_P50_P95_perRGB':np.quantile(coords,[.05,.5,.95],axis=0).tolist() if len(coords) else None,'gridIndexP5_P50_P95':np.quantile(grid,[.05,.5,.95],axis=0).tolist() if len(coords) else None,'gridFloorMinMax':np.stack([np.floor(grid).min(axis=0),np.floor(grid).max(axis=0)]).astype(int).tolist() if len(coords) else None,'outside01Ratio':float(np.mean((coords<0)|(coords>1))) if len(coords) else None},'oldLogC':'N/A; ACES output RGB indexes its 2D LDR LUT'}
        closure=None
        if frame==2100:
            observed=read(rd/'without-bloom.rgba32f.gz')[...,:3];diff=abs(grade-observed);closure={'oldCPU_vs_R5_BloomOff_RGB_p99':float(np.quantile(diff,.99)),'max':float(diff.max()),'note':'Actual R5 Dof Off; numeric replay includes source LUT sampling precision and saved half-float RT.'}
        result[str(frame)]={'slots':rows,'oneEVMaxError':ev_error,'allNewStagesFinite':True,'closure':closure,'scope':'Same frozen preHDR. New is actual WARP MRT32F, old is CPU reconstruction of R5 ACES/actual2D LUT, both Bloom=0 and no DoF. Not a new formal Unity camera render. Saved display PNG flips native async-readback rows.','R6BloomBias':'Bloom=0 APPROX_TEMP; known local face Y contribution about +.002 to +.004 when enabled; do not add as compensation.'}
    (OUT/'segments.json').write_text(json.dumps(result,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print({f:{s:r['new']['formalRT']['meanLinearY'] if r['pixelCount'] else None for s,r in v['slots'].items()} for f,v in result.items()})
if __name__=='__main__':main()
