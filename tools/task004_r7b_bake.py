"""R7b 主路径：原 DXBC、冻结参数、原目标格式；不依赖候选源码。"""
from pathlib import Path
import hashlib,json,struct,subprocess,sys
import numpy as np
ROOT=Path('D:/uma')
OUT=ROOT/'render-out/task004_actor_r7/run-20261211-r7b'
SRC=ROOT/'render-out/_codex_sync/R6-post-source'
R5=ROOT/'render-out/task004_actor_r5/run-20261211-r5b/fixed/diagnostics'
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def main():
    target=OUT/'luts';target.mkdir()
    kernels=json.loads((SRC/'kernels.json').read_text())
    params=kernels['constantBuffers'][0]
    records={}
    assert sha(SRC/'KBuild-0-0.dxbc')=='e216cc2221555452b589dc0ed51249eba5d240f7c1f8970f9866f7f3b4f8b612'
    for frame in [2100,2375,15,555]:
        ep=R5/f'f{frame:04d}/post-processing/evidence.json';e=json.loads(ep.read_text())
        v={r['name']:[r['value'][a] for a in 'xyzw'] for r in e['builder']['vectors']}
        v['_Size']=[32,1/31,0,0];cb=bytearray(params['byteSize'])
        for p in params['params']:struct.pack_into('<4f',cb,p['offset'],*v[p['name']])
        key=hashlib.sha256(cb).hexdigest();bc=target/(key+'.cb')
        if not bc.exists():bc.write_bytes(cb)
        lut=target/(key+'.r11g11b10');repeat=target/(key+'.repeat.r11g11b10')
        if not lut.exists():
            for dest in [lut,repeat]:subprocess.run([str(SRC/'replay-packed.exe'),str(SRC/'KBuild-0-0.dxbc'),str(bc),str(dest),'26'],check=True)
        assert lut.read_bytes()==repeat.read_bytes(),'STOP_NONREPRODUCIBLE'
        if frame==2100:assert lut.read_bytes()==(OUT.parent/'run-20261211-r7a/cs-ref-first.r11g11b10').read_bytes(),'STOP_R7_REFERENCE_DRIFT'
        records[str(frame)]={'cbSHA256':key,'cb':str(bc),'lut':str(lut),'repeat':str(repeat),'lutSHA256':sha(lut),'repeatIdentical':True,'builderEvidenceSHA256':sha(ep),'ev':e['uber']['lutParams']['w'],'labels':{'LUT':'EXACT_ORIGINAL program output on WARP for supplied CB','CB':'APPROX_TEMP R5b saved builder vectors; not F02 CB'}}
    sys.path.insert(0,'D:/uma/tools/studio_pipeline')
    from wardrobe_ui_frames import Capture,u64
    history=json.loads((SRC/'historical-lut-resources.json').read_text())[0]
    historic=OUT/'historical-k0.r11g11b10'
    subprocess.run([str(SRC/'replay-packed.exe'),str(SRC/'KBuild-0-0.dxbc'),str(SRC/'historical-0-k0.cb'),str(historic),'26'],check=True)
    with (Path('D:/Documents/GPA')/history['capture']).open('rb') as f:
        cap=Capture(f);desc=cap.read(history['psT1Resource']);initial=u64(desc,52);raw=cap.read(initial)[4:]
    a=np.frombuffer(raw,'<u4');b=np.fromfile(historic,'<u4');same=int((a==b).sum())
    assert same==32766,(same,'STOP_HISTORICAL_INIT_MISMATCH')
    data={'frames':records,'historicalInitialization':{'matchingPackedTexels':same,'total':32768,'isPostDispatchReadback':False,'capture':history['capture'],'outputSHA256':sha(historic)},'bindingDeclarations':[l for l in (SRC/'KBuild-0-0.asm').read_text().splitlines() if l.startswith(('dcl_resource','dcl_sampler','dcl_uav'))]}
    (OUT/'bake.json').write_text(json.dumps(data,ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print(json.dumps(data,ensure_ascii=False))
if __name__=='__main__':main()
