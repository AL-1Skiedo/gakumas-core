"""只读Present稀疏索引；骨骼语义未确认时不把通用指纹冒充骨骼。"""
from pathlib import Path
import mmap,struct,json,hashlib,sys,collections
import numpy as np
SRC=Path('D:/Documents/GPA/gakumas-2026-12-11--04-47-38-53536')
PRESENT=0x1D53218275F72
def main(out):
    info=json.loads((out/'stream-info.stdout.txt').read_text());expected=int(info['header']['numFrames']);hz=float(info['header']['tscHz']);header=struct.Struct('<QQQQ')
    for p in sorted(SRC.glob('thread-*'),key=lambda p:-p.stat().st_size):
        with p.open('rb') as f,mmap.mmap(f.fileno(),0,access=mmap.ACCESS_READ) as m:
            offsets=[];ticks=[];pos=0;sig=struct.pack('<Q',PRESENT)
            while (pos:=m.find(sig,pos))>=0:
                if pos+32<=len(m):
                    key,tick,_,size=header.unpack_from(m,pos)
                    if size==20:offsets.append(pos);ticks.append(tick)
                pos+=8
            if len(offsets)!=expected:continue
            assert np.all(np.diff(ticks)>0)
            sparse=[]
            for frame in range(2,len(offsets)+1,120):
                pos=offsets[frame-2]+52;end=offsets[frame-1];freq=collections.Counter();raw=hashlib.sha256();count=0
                while pos<end:
                    key,tick,ctx,n=header.unpack_from(m,pos);assert n<=end-pos-32
                    freq[hex(key)]+=1;raw.update(m[pos:pos+32+n]);count+=1;pos+=32+n
                sparse.append({'presentOrdinal1Based':frame,'timeFromFirstPresentSec':(ticks[frame-1]-ticks[0])/hz,'frameCalls':count,'callKeyCounts':dict(freq),'genericFrameSHA256':raw.hexdigest(),'skinOrBoneFingerprint':None,'postDispatchOrUberBinding':None})
            np.savez(out/'presents.npz',offsets=np.asarray(offsets,dtype='<u8'),ticks=np.asarray(ticks,dtype='<u8'))
            previews=[]
            for q in SRC.glob('screen-*.png'):
                i=int(q.stem.split('-')[1]);previews.append({'presentOrdinal1Based':i,'t':(ticks[i-1]-ticks[0])/hz,'file':q.name})
            r={'thread':p.name,'frameCount':len(offsets),'tickFrequencyFromMetadata':hz,'durationSec':(ticks[-1]-ticks[0])/hz,'ordinalConvention':'Present ordinal1-based; GPA CLI ordinal relation not yet proven. No frame-number pose matching.','sparseStep':120,'sparse':sparse,'previewTimes':sorted(previews,key=lambda r:r['presentOrdinal1Based']),'boneAlignment':'NOT_YET_EXTRACTED','semanticScope':'Generic fingerprint only, not a verified actor buffer or post event.'}
            (out/'stream-sparse-index.json').write_text(json.dumps(r,indent=2)+'\n');print('Present count',len(offsets),'duration',r['durationSec'],'sparse',len(sparse),'previewtime',r['previewTimes'][:6]);return
    raise RuntimeError('No present signature matched declared frame count')
if __name__=='__main__':main(Path(sys.argv[1]))
