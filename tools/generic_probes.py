import numpy as np
# AUDIT B tetrahedra + hull rays; per-venue resolver.
class Probes:
 def __init__(self,assets,O):
  info=next(iter(assets['sceneLightmaps'].values()));pid=info['m_LightProbes'];raw=O.get(pid).read_typetree();d=raw['m_Data']
  self.O=O
  self.sh=np.array([list(row.values()) for row in raw['m_BakedCoefficients']]).reshape(-1,3,9)
  self.pos=np.array([list(p.values()) for p in d['m_Positions']])
  t=d['m_Tetrahedralization']['m_Tetrahedra']
  ids=np.array([[v[f'indices[{k}]']for k in range(4)] for v in t])
  self.ix=np.where((ids>=0).all(1)&(ids<len(self.pos)).all(1))[0]
  self.ids=ids[self.ix];pts=self.pos[self.ids]
  self.orig=pts[:,3];self.matrix=np.array([list(t[i]['matrix'].values())for i in self.ix]).reshape(-1,3,4)[:,:,:3]
  self.info={'id':pid,'nProbes':len(self.pos),'nTetrahedra':len(t),'nInterior':len(self.ids),'maxIdentityResidual':float(abs((self.matrix@np.swapaxes(pts[:,:3]-pts[:,3:4],1,2))-np.eye(3)).max())}
  self.ctr={}
  self.outer=np.where(ids[:,3]<0)[0];self.ext=ids[self.outer,:3];self.rays=np.array([list(row.values()) for row in d['m_Tetrahedralization']['m_HullRays']])[self.ext]
  self.points=self.pos[self.ext]
 def center(self,mesh):
  if mesh not in self.ctr:
   c=self.O.get(mesh).read().m_LocalAABB.m_Center;self.ctr[mesh]=[c.x,c.y,c.z,1.]
  return self.ctr[mesh]
 def solve(self,p):
  w=np.einsum('nij,nj->ni',self.matrix,p-self.orig);w=np.column_stack([w,1-w.sum(1)])
  k=w.min(1).argmax();ids=self.ids[k];u=w[k]
  ix=int(self.ix[k]);dist=None
  if u.min() < -1e-6:
   # Displace a hull face along the serialized vertex rays until its plane contains p.
   a,b,c=(self.points-p).transpose(1,0,2);x,y,z=self.rays.transpose(1,0,2)
   det=lambda a,b,c:np.einsum('ij,ij->i',np.cross(a,b),c)
   co=np.stack([det(x,y,z),det(x,y,c)+det(x,b,z)+det(a,y,z),det(x,b,c)+det(a,y,c)+det(a,b,z),det(a,b,c)],axis=1)
   for i in np.where((co.min(1)<=0)&(co.max(1)>=0))[0]:
    for root in np.roots(co[i]):
     if not np.isreal(root)or root.real<0:continue
     tt=float(root.real);tri=self.points[i]+tt*self.rays[i]
     w=np.linalg.lstsq(np.vstack((tri.T,np.ones(3))),np.r_[p,1],rcond=None)[0]
     if w.min()>=-1e-6 and abs(w@tri-p).max()<1e-5:
      ids=self.ext[i];ix=int(self.outer[i]);u=w;dist=tt;break
    if dist is not None:break
  q=np.einsum('i,ijk->jk',u,self.sh[ids])
  a=q[:,[3,1,2,0]].copy();a[:,3]-=q[:,6];b=q[:,[4,5,6,7]].copy();b[:,2]*=3;c=np.r_[q[:,8],1]
  return {'p':p.tolist(),'tetrahedron':ix,'hullExtrusion':dist,'probeIds':ids.tolist(),'weights':u.tolist(),'minWeight':float(u.min()),'packedSH':np.vstack((a,b,c)).tolist()}
 def test(self,mesh,buffer):
  v=np.frombuffer(buffer,dtype='<f4').reshape(-1,4);p=(v[:4].T@self.center(mesh))[:3]
  z=self.solve(p);z['maxAbsError']=float(abs(v[25:32]-z['packedSH']).max());return z

