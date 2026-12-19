"""为已安装的另一场馆建立 PPtr 目录。仅读标准明文 UnityFS，依赖不全时拒绝替换。"""
from generic_stage import read,tree,vec,Path,json,sys,os,hashlib
import UnityPy,gc,base64
def source(path,name):
    data=path.read_bytes()
    if not data.startswith(b'UnityFS'):
        raise ValueError(f'{path} 不是明文 UnityFS 包；请先使用独立的外部解包流程准备明文 UnityFS 资源。')
    return data
def inspect(path,name=None):
    env=UnityPy.load(source(path,name))
    files=[f for f in env.file.files.values() if hasattr(f,'objects')]
    return env,{f.name:[e.path.split('/')[-1] for e in f.externals] for f in files}
def add(atlas,key,path,cabs):
    h=hashlib.sha256(path.read_bytes()).hexdigest()
    atlas['inputLocks'][key]=dict(path=str(path),sha256=h,decodedSha256=hashlib.sha256(source(path,key)).hexdigest(),prefix=base64.b64encode(source(path,key)[:256]).decode())
    atlas['bundleFiles'][key]={cab:dict(externals=refs) for cab,refs in cabs.items()}
def prepare(config,installed,catalog,key):
    cfg=read(config);base=config.parent
    locks=read(base/cfg['atlasPath'])
    atlas=dict(inputLocks={},bundleFiles={},nodes=[],sceneComponents={})
    entry=next(x for x in read(installed)['files'] if x['name']==key)
    path=Path(entry['file']);scene,cabs=inspect(path)
    add(atlas,key,path,cabs)
    known=set().union(*[set(c) for c in locks['bundleFiles'].values()],set(cabs))
    needs={e for refs in cabs.values() for e in refs if e.startswith('CAB-')}-known
    db={x['md5']:x['name'] for x in read(catalog)['assetBundleList'] if x['name'].startswith('fbx_mdl_env_')}
    cache=base/'cab-index.json'
    index=read(cache) if cache.exists() else {}

    folder=next(p for p in path.parents if p.name=='octo')/'v1'
    found=[Path(d)/f for d,_,fs in os.walk(folder) for f in fs if f in db]
    hint=key.split('_live_')[1].split('-')[0]
    found.sort(key=lambda p:(hint not in db[p.name], 'live-' not in db[p.name],p.stat().st_size))
    for p in found:
        if not needs:break
        if p.name not in index:
            env,files=inspect(p,db[p.name]);index[p.name]=files
            del env
            gc.collect()
        if needs.intersection(index[p.name]):
            print(db[p.name],flush=True)
            add(atlas,db[p.name],p,index[p.name])
            needs.difference_update(index[p.name])
    cache.write_text(json.dumps(index),'utf8')
    ts={};gos={}
    for obj in scene.objects:
        typ=obj.type.name
        if typ not in ('Transform','RectTransform','GameObject','MeshRenderer','MeshFilter','SkinnedMeshRenderer'):continue
        k=obj.assets_file.name+':'+str(obj.path_id)
        v=tree(obj)
        if typ=='GameObject':gos[k]=v
        elif typ in ('Transform','RectTransform'):ts[k]=v
        else:
            rec=dict(type=typ,bundle=key,m_GameObject=v['m_GameObject'])
            if 'm_Mesh' in v:rec['m_Mesh']=v['m_Mesh']
            atlas['sceneComponents'][k]=rec
    def full(t):
        a=ts[t];p=a['m_Father']
        return (full(p)+'/' if p else '')+gos[a['m_GameObject']]['m_Name']
    for t,v in ts.items():
        go=v['m_GameObject']
        atlas['nodes'].append(dict(go=go,tr=t,bundle=key,path=full(t),parent=ts[v['m_Father']]['m_GameObject'] if v['m_Father'] else None,
          components=[q['component'] for q in gos[go]['m_Component']],active=bool(gos[go]['m_IsActive']),local=[vec(v['m_Local'+k]) for k in ('Position','Rotation','Scale')]))
    atlas['unresolvedExternalFiles']=sorted(needs)
    print(len(atlas['nodes']),len(atlas['sceneComponents']),needs)
    (base/(key+'.json')).write_text(json.dumps(atlas,ensure_ascii=False),'utf8')
    cfg.update(venue=key,venueIndex=key+'.json',motionPath=key+'/motion.json',textureList=key+'/textures.json')
    locks['nodes']=[n for n in locks['nodes'] if n['bundle']==cfg['timeline']]+atlas['nodes']
    for k in ('inputLocks','bundleFiles'):locks[k].update(atlas[k])
    (base/(key+'-motion-input.json')).write_text(json.dumps(locks,ensure_ascii=False),'utf8')
    (base/(key+'-config.json')).write_text(json.dumps(cfg,indent=2),'utf8')
if __name__=='__main__':prepare(Path(sys.argv[1]),*sys.argv[2:])
