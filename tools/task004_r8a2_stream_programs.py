"""只读扫描Stream内嵌DXBC；区分已创建程序与实际窗口绑定证据。"""
from pathlib import Path
import mmap,struct,hashlib,bisect,collections
import numpy as np
from task004_r8a2_guard import RUN,dump
SRC=Path('D:/Documents/GPA/gakumas-2026-12-11--04-47-38-53536')
H=struct.Struct('<QQQQ')
CS='e216cc2221555452b589dc0ed51249eba5d240f7c1f8970f9866f7f3b4f8b612'
PS='e3444f4e'
def main():
    npz=np.load('D:/uma/render-out/task004_actor_r8a/run-20261211-045857/presents.npz');offsets=npz['offsets'];out=RUN/'stream-programs';out.mkdir();rows=[]
    with (SRC/'thread-50032-1').open('rb') as f,mmap.mmap(f.fileno(),0,access=mmap.ACCESS_READ) as m:
        positions=[];p=0
        while (p:=m.find(b'DXBC',p))>=0:
            if p+32<len(m):
                one,length,count=struct.unpack_from('<III',m,p+20)
                if one==1 and 32<=length<=16*1024*1024 and 0<count<32 and p+length<=len(m):positions.append((p,length,count))
            p+=4
        print('valid DXBC candidates',len(positions),flush=True)
        cursor=0
        for p,length,count in positions:
            while cursor+32<=p:
                key,tick,ctx,n=H.unpack_from(m,cursor)
                if cursor+32+n>p:break
                assert n<=len(m)-cursor-32;cursor+=32+n
            assert cursor+32<=p<cursor+32+n
            code=m[p:p+length];digest=hashlib.sha256(code).hexdigest();stage=None
            for i in range(count):
                offset=struct.unpack_from('<I',m,p+32+4*i)[0]
                if offset+12<=length and m[p+offset:p+offset+4] in [b'SHEX',b'SHDR']:stage=struct.unpack_from('<I',m,p+offset+8)[0]>>16
            suffix=m[p+length:cursor+32+n];prefix=m[cursor+32:p]
            handle=struct.unpack_from('<Q',suffix,len(suffix)-12)[0] if len(suffix)==37 and len(prefix)==17 else None
            row={'DXBCoffset':p,'bytes':length,'sha256':digest,'shaderStage':{0:'PS',1:'VS',2:'GS',3:'HS',4:'DS',5:'CS'}.get(stage),'callRecordOffset':cursor,'callKey':hex(key),'bodyBytes':n,'prefixBytes':len(prefix),'suffixBytes':len(suffix),'createdHandle':handle,'firstPresentOrdinalAfterCreation':bisect.bisect_left(offsets,p)+1,'label':'EXACT_ORIGINAL inline DXBC bytes; creation is not alone bound-event proof'};rows.append(row)
            if digest==CS or digest.startswith(PS):(out/(digest+'.dxbc')).write_bytes(code)
        byhandle={r['createdHandle']:r for r in rows if r['createdHandle'] is not None};bound=[];windowcalls=[]
        # 只报告缩略图所在内容窗口；绝不冒称f2100/f2375已对齐。
        for ordinal in [5011,5012,5013]:
            pos=int(offsets[ordinal-2])+52;end=int(offsets[ordinal-1]);freq=collections.Counter();bindings=[]
            while pos<end:
                key,tick,ctx,n=H.unpack_from(m,pos);assert pos+32+n<=end;freq[hex(key)]+=1
                if n>=16:
                    handle=struct.unpack_from('<Q',m,pos+40)[0]
                    if handle in byhandle:
                        r=byhandle[handle]
                        if r['sha256']==CS or r['sha256'].startswith(PS):bindings.append({'presentOrdinal1Based':ordinal,'recordOffset':pos,'callKey':hex(key),'bodyBytes':n,'shaderHandle':handle,'shaderStage':r['shaderStage'],'DXBCSHA256':r['sha256'],'semantic':'pointer match at second body QWORD; call name/dispatch semantics require owning API identification'})
                pos+=32+n
            bound+=bindings;windowcalls.append({'ordinal':ordinal,'counts':dict(freq)})
        dump(RUN/'stream-program-content.json',{'thread':'thread-50032-1','programs':rows,'originalKBuildMatches':[r for r in rows if r['sha256']==CS],'originalUberMatches':[r for r in rows if r['sha256'].startswith(PS)],'windowPointerMatches':bound,'windowCallKeys':windowcalls,'scope':'只读元程序内容和候选指针使用证据；非完整GPA事件/资源ID，不得把创建即绑定或该窗口即目标时刻。'})
        print('DXBCscan complete',len(rows),'KBuild',sum(r['sha256']==CS for r in rows),'Uber',sum(r['sha256'].startswith(PS) for r in rows),'window candidates',len(bound),flush=True)
if __name__=='__main__':main()
