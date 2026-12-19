"""Compare M1's cubic curves and live Hips-PosXZ binding against independent LateUpdate V/P."""
import argparse
import hashlib
import json
from pathlib import Path

import numpy as np


def load(path):
    return json.loads(Path(path).read_bytes())


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('config', type=Path)
parser.add_argument('observations', type=Path)
parser.add_argument('output', type=Path)
args = parser.parse_args()
cfg = load(args.config)
p = args.observations
d = Path(cfg['programDir'])
root = Path(cfg['actorRoot'])
t = load(d/'catalog.json')
c = load(cfg['cameraPath'])
performance = load(cfg['performancePath'])
assert performance['program'] == cfg['programId']
bind=load(p/'data-binding.json')
rt=np.fromfile(p/'programs'/bind['timing']['file'],dtype='<f8').reshape(-1,5)
vp=np.fromfile(p/'programs'/bind['runtimeCamera']['motion'],dtype='<f4').reshape(-1,2,4,4).swapaxes(2,3).astype(float)
xyz=np.linalg.inv(vp[:,0])[:,:3,3]
actor=load(root/'actor.json')
layout=np.fromfile(root/'layout-face.f32','<f4').reshape(-1,3+len(actor['targets']))[:,:3]
marker=np.fromfile(root/'pose.f32','<f4').reshape(-1,len(actor['nodes']),10)[:,next(i for i,n in enumerate(actor['nodes']) if n['name']=='BodyScaleRatio_DIS'),1]
entry=next(item for item in t['programs'] if item['id']==cfg['programId'])
stage=load(d/entry['stage'])
binds={a['camera']:a for a in performance['bindings']}
def sample(curve,tt):
 if not curve['times']: return np.zeros_like(tt)+curve['value']
 times=np.asarray(curve['times']); ix=np.maximum(0,np.searchsorted(times,tt,side='right')-1)
 a,b,h,v=np.asarray(curve['coefficients']).reshape(-1,4)[ix].T
 u=tt-times[ix];return np.where(times[ix]<-1e30,v,((a*u+b)*u+h)*u+v).astype('f4')
def vec(rows,tt):return np.column_stack([sample(r,tt) for r in rows[:3]])
out=[]; key=np.fromfile(d/stage['cameraMotion'],'<f4').reshape(-1,8)
for si,s in enumerate(c['shots']):
 j=np.flatnonzero((rt[:,0]>=s['start']+.06)&(rt[:,0]<s['end']-.04))
 tt=rt[j-1,0];local=np.clip((tt-s['animStart'])*s['speed']+s['clipIn'],0,s['stop'])
 raw=vec(s['curves'],local); hip=vec(c['move']['curves'],np.minimum(tt,c['move']['stop']));hip[:,1]=0
 idx=np.minimum(len(layout)-1,np.rint(tt*30).astype(int)); pivot=layout[idx]+hip
 a=entry['shots'][si]['animation']; n=np.clip((local-a['firstTime'])*a['fps'],0,a['frames']-1)
 w=np.stack([np.interp(n,np.arange(a['frames']),axis)for axis in key[a['frameOffset']:a['frameOffset']+a['frames'],:3].T],1).astype('f4')
 isbound=s['cameraKey'][2] in binds; scale=marker[idx,None].astype('f8')/.1 if isbound else 1
 adj=(pivot+(raw.astype('f8')-pivot)*scale).astype('f4') if isbound else raw
 out.extend(np.column_stack([j,tt,np.full(len(j),si+1),np.linalg.norm(raw-xyz[j],axis=1)*1000,np.linalg.norm(adj-xyz[j],axis=1)*1000,np.linalg.norm(w-xyz[j],axis=1)*1000]))
out=np.asarray(out)

args.output.mkdir(parents=True,exist_ok=True)
def stats(x):
    return {**dict(zip(('min','median','p95','p99','max'),np.percentile(x,[0,50,95,99,100]))),
            'atOrOver0.01mm':int(np.count_nonzero(x >= .01))}
def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()
inputs = [p/'data-binding.json',p/'programs'/bind['timing']['file'],p/'programs'/bind['runtimeCamera']['motion'],
          Path(cfg['cameraPath']),Path(cfg['performancePath']),root/'pose.f32',root/'layout-face.f32']
proof = dict(inputs={str(path):sha(path) for path in inputs}, observations=len(out), shots=len(c['shots']),
             coveredShots=len(np.unique(out[:,2])), bound=len(binds), rawMm=stats(out[:,3]),
             correctedMm=stats(out[:,4]), previousResampledMm=stats(out[:,5]),
             method='Offline Python replay of M1 scalar cubic sampling and native actor root + hip XZ height controller; no rendered Unity pose readback.',
             selection='Same as historical alignment. Use director clock from previous row for observed LateUpdate VP, include rows >= shot start + 60 ms and < end - 40 ms.',
             units='mm, Euclidean world distance to translation of inverse runtime view')
np.savetxt(args.output/'camera-observations.csv',out,delimiter=',',fmt=['%i','%.12g','%i','%.12g','%.12g','%.12g'],
           header='row,seconds,shot,rawMm,correctedMm,previousResampledMm',comments='')
(args.output/'camera-validation.json').write_text(json.dumps(proof,indent=2),encoding='utf-8')
print(proof['observations'],proof['correctedMm'])

