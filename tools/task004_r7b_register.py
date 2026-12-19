"""全脸仿射/梯度配准及近刻相位选择；几何求解不使用颜色误差。"""
from pathlib import Path
import json,re,gzip,sys
import cv2,numpy as np
from PIL import Image
ROOT=Path('D:/uma');OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b';sys.path.insert(0,str(ROOT/'unity-live/tools'))
import task004_compare_frames as base
def lab(rgb):
    x=rgb/255.;x=np.where(x<=.04045,x/12.92,((x+.055)/1.055)**2.4)
    xyz=x@np.array([[.4124564,.3575761,.1804375],[.2126729,.7151522,.072175],[.0193339,.119192,.9503041]]).T/np.array([.95047,1,1.08883]);f=np.where(xyz>(6/29)**3,np.cbrt(xyz),xyz/(3*(6/29)**2)+4/29)
    return np.stack((116*f[...,1]-16,500*(f[...,0]-f[...,1]),200*(f[...,1]-f[...,2])),axis=-1)
def de2000(x,y):
    L1,a1,b1=np.moveaxis(x,-1,0);L2,a2,b2=np.moveaxis(y,-1,0);c1=np.hypot(a1,b1);c2=np.hypot(a2,b2);mean=(c1+c2)/2;g=.5*(1-np.sqrt(mean**7/(mean**7+25**7)));ap1=(1+g)*a1;ap2=(1+g)*a2;cp1=np.hypot(ap1,b1);cp2=np.hypot(ap2,b2);h1=np.mod(np.degrees(np.arctan2(b1,ap1)),360);h2=np.mod(np.degrees(np.arctan2(b2,ap2)),360)
    dl=L2-L1;dc=cp2-cp1;dh=h2-h1;dh=np.where(cp1*cp2==0,0,np.where(dh>180,dh-360,np.where(dh< -180,dh+360,dh)));dH=2*np.sqrt(cp1*cp2)*np.sin(np.radians(dh/2));lp=(L1+L2)/2;cp=(cp1+cp2)/2;hp=np.where(cp1*cp2==0,h1+h2,np.where(abs(h1-h2)<=180,(h1+h2)/2,np.where(h1+h2<360,(h1+h2+360)/2,(h1+h2-360)/2)))
    T=1-.17*np.cos(np.radians(hp-30))+.24*np.cos(np.radians(2*hp))+.32*np.cos(np.radians(3*hp+6))-.20*np.cos(np.radians(4*hp-63));sl=1+.015*(lp-50)**2/np.sqrt(20+(lp-50)**2);sc=1+.045*cp;sh=1+.015*cp*T;rt=-2*np.sqrt(cp**7/(cp**7+25**7))*np.sin(np.radians(60*np.exp(-((hp-275)/25)**2)));return np.sqrt((dl/sl)**2+(dc/sc)**2+(dH/sh)**2+rt*(dc/sc)*(dH/sh))
def gradient(image):
    gray=cv2.cvtColor(image,cv2.COLOR_RGB2GRAY).astype('f4')/255;gray=cv2.GaussianBlur(gray,(5,5),.9)
    return cv2.magnitude(cv2.Sobel(gray,cv2.CV_32F,1,0,ksize=3),cv2.Sobel(gray,cv2.CV_32F,0,1,ksize=3))
def main():
    result={};_,refmeta=base.f02_references()
    # 标准CIE测试对验证独立DeltaE实现。
    assert abs(float(de2000(np.array([50,2.6772,-79.7751]),np.array([50,0,-82.7485])))-2.0425)<.0001
    for frame,index in [(2100,2660),(2375,3012)]:
        f=OUT/f'f{frame:04d}';new=np.array(Image.open(f/'candidate.png'));old=np.array(Image.open(f/'old-controlled-bloom0.png'));ids=np.frombuffer(gzip.decompress((ROOT/f'render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics/f{frame:04d}/id-depth-alpha-facing.rgba32f.gz').read_bytes()),'<f4').reshape(544,1280,4)[::-1,:,0]
        face=np.isin(ids,[7,10,13]);ys,xs=np.where(face);x0,x1,y0,y1=xs.min(),xs.max()+1,ys.min(),ys.max()+1
        tx0,ty0,tx1,ty1=base.DETAILS[frame]['Face'];tx0,tx1=tx0*2/3,tx1*2/3;ty0,ty1=(ty0-132)*2/3,(ty1-132)*2/3
        initial=np.array([[(tx1-tx0)/(x1-x0),0,tx0-x0*(tx1-tx0)/(x1-x0)],[0,(ty1-ty0)/(y1-y0),ty0-y0*(ty1-ty0)/(y1-y0)]],dtype='f4')
        targetmask=np.zeros(face.shape,'u1');targetmask[max(0,int(ty0)-20):min(544,int(ty1)+20),max(0,int(tx0)-20):min(1280,int(tx1)+20)]=255
        template=gradient(new);candidates=[];log=(f/'phase/decode.log').read_text(encoding='utf-8');pts=[int(q) for q in re.findall(r'\bn:\s*\d+\s+pts:\s*(\d+)\s+pts_time:',log)]
        for i,p in enumerate(sorted((f/'phase').glob('frame-*.png'))):
            target=np.array(Image.open(p).convert('RGB').crop(base.ACTIVE).resize(base.SIZE,Image.Resampling.LANCZOS));warp=initial.copy()
            try:cc,warp=cv2.findTransformECC(template,gradient(target),warp,cv2.MOTION_AFFINE,(cv2.TERM_CRITERIA_EPS|cv2.TERM_CRITERIA_COUNT,120,1e-5),targetmask,5)
            except cv2.error:cc=-1
            det=float(np.linalg.det(warp[:,:2]));valid=np.isfinite(warp).all() and .4<det<1.8
            candidates.append({'path':str(p),'displayIndex':index-3+i,'pts':pts[i] if i<len(pts) else None,'cc':float(cc),'warp':warp.tolist(),'validAffine':bool(valid),'target':target})
        chosen=max((q for q in candidates if q['validAffine']),key=lambda q:q['cc'])
        warp=np.array(chosen['warp'],'f4');warped=cv2.warpAffine(chosen['target'],warp,(1280,544),flags=cv2.INTER_LINEAR|cv2.WARP_INVERSE_MAP,borderMode=cv2.BORDER_CONSTANT)
        support=cv2.warpAffine(np.ones((544,1280),'u1'),warp,(1280,544),flags=cv2.INTER_NEAREST|cv2.WARP_INVERSE_MAP)>0
        edge1=cv2.Canny(new,60,140);edge2=cv2.Canny(warped,60,140);distance=cv2.distanceTransform(255-edge2,cv2.DIST_L2,3);m=face&support&(edge1>0)
        rows={}
        for slot in [7,10,13]:
            mask=(ids==slot)&support
            dn=de2000(lab(new[mask]),lab(warped[mask]));do=de2000(lab(old[mask]),lab(warped[mask]));rows[str(slot)]={'count':int(mask.sum()),'newP50P90':np.quantile(dn,[.5,.9]).tolist(),'oldP50P90':np.quantile(do,[.5,.9]).tolist()}
        overlay=(.5*new+.5*warped).astype('u1');cv2.drawContours(overlay,cv2.findContours(face.astype('u1'),cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_SIMPLE)[0],-1,(0,255,255),1)
        Image.fromarray(overlay).save(f/'full-face-registration-overlay.png');Image.fromarray(warped).save(f/'F02-registered.png');Image.fromarray(np.concatenate([chosen['target'],old,new],axis=1)).save(f/'F02-old-new.png')
        result[str(frame)]={'label':'APPROX_TEMP','scope':'Whole 7/10/13 face support and full Face-box affine initialization; ECC fits gradient over full face target region, no Eyes-only translation, no color optimization. One shared warp for both chains. Expression/occlusion differences remain.','phaseCandidates':[{k:v for k,v in q.items() if k!='target'} for q in candidates],'chosen':{k:v for k,v in chosen.items() if k!='target'},'phaseOffsetMs':(chosen['pts']-frame*512)/15.36 if chosen['pts'] else None,'faceCoverage':float(support[face].mean()),'faceEdgeMedianDistancePx':float(np.median(distance[m])) if m.any() else None,'slots':rows,'visualSignoff':None,'warning':'Conditional affine correspondence only; residual anatomy and source color-matrix ambiguity prevent exact pixel-parity claim.'}
        print(frame,'CC',chosen['cc'],'offset',result[str(frame)]['phaseOffsetMs'],'edges',result[str(frame)]['faceEdgeMedianDistancePx'],rows,flush=True)
    (OUT/'registration.json').write_text(json.dumps(result,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
if __name__=='__main__':main()
