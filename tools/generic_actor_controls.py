"""Extract VirtualActor material channels and the live position constraint inputs."""
from generic_actor_volume import read,write,Objects,ptr,UnityPy
import sys,zlib,runpy,collections
from pathlib import Path
def bind(path,out):
 cfg=read(path);a=read(cfg['atlasPath']);z=read(cfg['postPath']);o=Objects(a)
 o.locators.update({k:v for k,v in a['inputLocks'].items()if 'prefix'in v})
 def T(i):return o.get(i).read_typetree()
 def P(i,p):return ptr(o.get(i),p)
 nodes={q['go']:q for q in a['nodes']};trs={q['tr']:q for q in nodes.values()}
 slots={};controllers={};anim={}
 for n in nodes.values():
  if n['parent'] or n['bundle']!=cfg['timeline']:continue
  for p in T(n['go'])['m_Component']:
   i=P(n['go'],p['component'])
   if o.get(i).type.name!='MonoBehaviour':continue
   t=T(i)
   if '_binds'in t and 'index'in t:
    script=P(i,t.get('m_Script'))
    if not script or T(script)['m_ClassName']!='CampusVirtualActorController':continue
    if not t['m_Enabled'] or t['index']<0 or t['index'] in controllers or n['go'] in slots:raise ValueError(('invalid actor slot',i))
    slots[n['go']]=t['index'];controllers[t['index']]=t
 decode=runpy.run_path(cfg['streamDecoder'])['decode_clip']
 hashes={zlib.crc32((k+'.'+v).encode()):(k,v)for k in ['_color','_outlineColor']for v in 'rgba'}
 for r in a['trackRows']:
  g=r.get('targetGo')
  if g not in slots or r['muted']or not r['script'].endswith('.AnimationTrack'):continue
  t=T(r['id']);i=P(r['id'],t['m_InfiniteClip'])
  if not i:continue
  clip=T(i);idx=0;frames=decode(clip)['frames'];slot=slots[g]
  for b in clip['m_ClipBindingConstant']['genericBindings']:
   if b['typeID']==114 and b['path']==0 and b['attribute']in hashes:
    field,ch=hashes[b['attribute']]
    keys=[(f['time'],k)for f in frames for k in f['keys']if k['index']==idx and f['time']<1e30]
    if not keys:
     data=clip['m_MuscleClip']['m_Clip']['data']
     j=idx-data['m_StreamedClip']['curveCount']-data['m_DenseClip']['m_CurveCount']
     if j<0:raise ValueError((i,idx,'unexpected dense actor field'))
     keys=[(0,dict(c0=0,c1=0,c2=0,value=data['m_ConstantClip']['data'][j]))]
    q=dict(offset=t['m_InfiniteClipTimeOffset'],times=[x for x,k in keys],coefficients=[k[key]for x,k in keys for key in ('c0','c1','c2','value')])
    rec=anim.setdefault(slot,dict(slot=slot,clip=i,track=r['id'],channels={}))
    assert rec['clip']==i
    rec['channels'][field+ch]=q
   idx+=({1:3,2:4,3:3,4:3}.get(b['attribute'],1) if b['typeID']==4 else 1)
 for slot,r in anim.items():
  channels=r.pop('channels');r['rgba']=[]
  for key in ['_color','_outlineColor']:
   for ch in 'rgba':
    r['rgba'].append(channels.get(key+ch,dict(offset=0,times=[0],coefficients=[0,0,0,controllers[slot][key][ch]])))
 z['actorAnimation']=list(anim.values())
 m=read(cfg['motionPath']);cons=collections.Counter()
 for tr in m.get('campus',[]):
  for c in tr['clips']:
   k=c['anchor']
   if not c['controlTransform']:continue
   if not k:
    raw=T(c['id'])['behaviour']['_anchorReference']
    ref=int(raw['exposedName'])&0xffffffff
    assert not raw['defaultValue']['m_PathID']
    for obj in o.bundle(cfg['timeline']).objects:
     if obj.type.name!='PlayableDirector':continue
     for key,pointer in obj.read_typetree()['m_ExposedReferences']['m_References']:
      if str(key).lstrip('-').isdigit()and int(key)&0xffffffff==ref and pointer['m_PathID']:raise ValueError(('Lost anchor',key))
    c['emptyReference']=True
    continue
   for p in nodes[k]['components']:
    if o.get(p).type.name!='PositionConstraint':continue
    raw=T(p)
    if not raw['m_Active']or not raw['m_Enabled']:continue
    assert all(raw['m_AffectTranslation'+ch]for ch in 'XYZ')and raw['m_Weight']==1
    inputs=raw['m_Sources'];offset=raw['m_TranslationOffset']
    if all(x['sourceTransform']['m_PathID'] for x in inputs):
     sources=[trs[P(p,x['sourceTransform'])]['go'] for x in inputs]
     weights=[x['weight'] for x in inputs]
     if not sources or min(weights)<0 or not sum(weights)>0:raise ValueError(('invalid position sources',p))
     if all(g in slots for g in sources):
      c['constraintSlots']=[slots[g] for g in sources];c['constraintWeights']=weights
     else:
      # Preserve the source GameObject so the runtime samples its current animated parents.
      c['sceneConstraintSources']=[dict(slot=slots.get(g,-1),go=g,weight=w) for g,w in zip(sources,weights,strict=True)]
    else:
     assert len(inputs)==1 and c['actor']>=0 and inputs[0]['weight']==1
     assert any(v['name']==c['bone']for v in controllers[c['actor']]['_binds'])
    c['constraintOffset']=offset;cons[p]+=1
 fn=out/(path.stem+'-channels.json');write(fn,z);cfg['postPath']=str(fn.resolve())
 if cons:
  fn=out/(path.stem+'-constraints.json');write(fn,m);cfg['motionPath']=str(fn.resolve())
 write(out/(path.stem+'-inputs.json'),cfg)
 print(path,slots,[(r['slot'],len(r['rgba']),[len(c['times'])for c in r['rgba']])for r in anim.values()],cons)
if __name__=='__main__':
 UnityPy.config.FALLBACK_UNITY_VERSION='2022.3.21f1'
 for p in sys.argv[1:]:bind(Path(p),Path.cwd())


