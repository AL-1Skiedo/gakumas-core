"""Append actor fields to the same sorted Native Volume program as the stage.
Usage: python generic_actor_volume.py source-config.json destination-dir
"""
import sys, json, collections
from pathlib import Path
import UnityPy
from build_stage_contract import Objects,ptr

# VL.Rendering.VLActorShadow::.ctor (d7/dump.cs + archived GameAssembly_mem_loadable.dll).
# In field order: ClampedFloat(1), ClampedFloat(1), Fixed, Vector2.zero, ClampedFloat(0).
# These initialize a fresh volume stack. Only m_OverrideState writes a profile entry.
SHADOW_CTOR={
 'shadowStrength':1.0,'useOffset':1.0,'directionalType':0,
 'lightDirectionalX':0.0,'lightDirectionalY':0.0,'facePartsShadowStrength':0.0,
}
def shadow_defaults(components,base):
 if not components or any(static for static,_,_ in components):return None
 for _,script,t in components:
  parameters={k:v['m_Value'] for k,v in t.items() if isinstance(v,dict) and 'm_OverrideState' in v}
  if (script['m_Namespace']!='VL.Rendering' or script['m_AssemblyName']!='vl-unity.Runtime' or
      parameters.keys()!={'shadowStrength','useOffset','directionalType','lightDirectional','facePartsShadowStrength'} or
      not isinstance(parameters['lightDirectional'],dict) or parameters['lightDirectional'].keys()!={'x','y'}):
   raise ValueError('Unsupported VLActorShadow schema for constructor defaults')
 for field,value in SHADOW_CTOR.items():
  name='actor.'+field
  if name in base:raise ValueError(('Ambiguous actor field',name))
  base[name]=(None,value)
 return dict(source='VL.Rendering.VLActorShadow::.ctor',archiveSHA256='aa7e2bd420c71f34f2ac43b7282a34fd6780d429e5a41ea491ddec850247b739',
             rva='0x817A6C0',fields=SHADOW_CTOR)

def read(p):return json.loads(Path(p).read_bytes())
def write(p,v):Path(p).write_text(json.dumps(v,ensure_ascii=False,allow_nan=False,separators=(',',':')),encoding='utf8')
def reflection_record(objects,volumes,static,j,component,role,value):
 # NoInterpCubemapParameter stores an object override, including an explicit null.
 # Keep the index into the original Volume tracks. Do not synthesize a color or time.
 profile=volumes['volumes'][j]['profile']
 if role not in ('reflectionTexture','eyeReflectionTexture'):
  raise ValueError(('Unknown actor texture override',profile,role))
 key=ptr(objects.get(component),value)
 rec=dict(volume=j,profile=profile,component=component,role=role,ptr=value,texture=key)
 if j in static:
  if not key:raise ValueError(('Missing static reflection cubemap',profile,role))
  target=objects.get(key)
  if target.type.name!='Cubemap':raise ValueError(('Expected Cubemap',profile,role,key,target.type.name))
  src=target.read_typetree()
  if src['m_ImageCount']!=6 or src['m_Width']<=0 or src['m_Width']!=src['m_Height']:
   raise ValueError(('Invalid cubemap dimensions',profile,key))
  return dict(rec,kind='static',name=src['m_Name'],width=src['m_Width'],mips=src['m_MipCount'])
 if key or value['m_FileID']!=0:raise ValueError(('Animated reflection cubemap not supported',profile,role))
 clips=[dict(track=t,clip=c) for t,row in enumerate(volumes['tracks'])
        for c,clip in enumerate(row['clips']) if clip['volume']==j]
 return dict(rec,kind='nullOverride',clips=clips)
def export(config,dst):
 cfg=read(config);a=read(cfg['atlasPath']);z=read(cfg['postPath']);o=Objects(a)
 for k,v in a['inputLocks'].items():
  if 'prefix' in v:o.locators[k]=v
 def T(i):return o.get(i).read_typetree()
 def P(i,p):return ptr(o.get(i),p)
 records={};counts=collections.Counter();hist=collections.Counter();base={}
 static={j['volume']:j['priority']for j in z['staticLayers']}
 reflections=[];shadows=[]
 if any(x['name'].startswith('actor.')for x in z['fields']):raise ValueError('Already contains actor binding')
 for j,q in enumerate(z['volumes']):
  i=q['profile'];entries={}
  for p in T(i)['components']:
   x=P(i,p)
   if not x:continue
   t=T(x);script=T(P(x,t['m_Script']));c=script['m_ClassName']
   if c not in ('VLActorShadow','VLActorParameter')or not t['active']or not t.get('m_Enabled',1):continue
   if c=='VLActorShadow':shadows.append((j in static,script,t))
   counts[c]+=1
   for k,m in t.items():
    if not isinstance(m,dict)or 'm_OverrideState'not in m:continue
    v=m['m_Value']
    if isinstance(v,dict)and 'm_PathID'in v:
     if m['m_OverrideState']:
      reflections.append(reflection_record(o,z,static,j,x,k,v))
     continue
    if m['m_OverrideState']:hist[k]+=1
    for ch,u in (v.items()if isinstance(v,dict)else [('',v)]):
     name='actor.'+k+ch.upper()
     if j in static and (name not in base or static[j]>base[name][0]):base[name]=(static[j],float(u))
     if m['m_OverrideState']:entries[name]=float(u)
  records[j]=entries
 constructor=shadow_defaults(shadows,base)
 idx={}
 for k,(_,v) in sorted(base.items()):
  idx[k]=len(z['fields'])
  z['fields'].append(dict(name=k,initial=v,known=True,mode=int(k in ('actor.directionalType','actor.mainLightSpace'))))
 for j,kv in records.items():
  for n,v in kv.items():z['volumes'][j]['entries'].append(dict(field=idx[n],value=v))
 if not counts['VLActorParameter'] or not counts['VLActorShadow']:raise ValueError('no native actor volumes')
 z['actorSource']={'counts':counts,'overrideProfiles':hist,'scalars':len(base),'sources':{k:a['inputLocks'][k]['sha256'] for k in [cfg['timeline'],cfg['venue']]}}
 if constructor:z['actorSource']['shadowConstructor']=constructor
 z['actorReflectionOverrides']=reflections
 z['actorSource']['animatedNullReflectionClips']=sum(len(r.get('clips',[])) for r in reflections)
 dst.mkdir(exist_ok=True,parents=True);out=dst/(config.stem+'-native-volume.json')
 write(out,z);cfg['postPath']=str(out.resolve());write(dst/(config.stem+'-native.json'),cfg);print(config,z['actorSource'])
if __name__=='__main__':
 UnityPy.config.FALLBACK_UNITY_VERSION='2022.3.21f1'
 export(Path(sys.argv[1]),Path(sys.argv[2]))

