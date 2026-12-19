"""只查询已有文件句柄的进程归属；不修改文件、进程或注册表。"""
import ctypes as c,ctypes.wintypes as w,json,sys
from pathlib import Path
import psutil
def main(out):
    k=c.WinDLL('kernel32',use_last_error=True);nt=c.WinDLL('ntdll')
    k.OpenProcess.argtypes=[w.DWORD,w.BOOL,w.DWORD];k.OpenProcess.restype=w.HANDLE
    k.GetCurrentProcess.restype=w.HANDLE
    k.DuplicateHandle.argtypes=[w.HANDLE,w.HANDLE,w.HANDLE,c.POINTER(w.HANDLE),w.DWORD,w.BOOL,w.DWORD];k.DuplicateHandle.restype=w.BOOL
    k.GetFileType.argtypes=[w.HANDLE];k.GetFileType.restype=w.DWORD
    k.GetFinalPathNameByHandleW.argtypes=[w.HANDLE,w.LPWSTR,w.DWORD,w.DWORD];k.GetFinalPathNameByHandleW.restype=w.DWORD
    k.CloseHandle.argtypes=[w.HANDLE]
    class Entry(c.Structure):
        _fields_=[('Object',c.c_void_p),('PID',c.c_size_t),('Handle',c.c_size_t),('Access',w.ULONG),('Backtrace',w.USHORT),('Type',w.USHORT),('Attributes',w.ULONG),('Reserved',w.ULONG)]
    size=2**20;needed=w.ULONG()
    while True:
        buf=c.create_string_buffer(size);status=nt.NtQuerySystemInformation(64,buf,size,c.byref(needed))
        if status==0:break
        if status not in (-1073741820,-1073741823):raise OSError(hex(status&0xffffffff))
        size=max(size*2,needed.value+65536)
    count=c.c_size_t.from_buffer(buf).value;base=c.addressof(buf)+16
    names={p.pid:p.info['name'] for p in psutil.process_iter(['name'])}
    me=k.GetCurrentProcess();opened={};hits=[]
    needles=['a0ea405d-37c2-4475-b2fe-722b50efc1ac.tmp','unityhub\\sentry\\scope_v3.json','wrapplugin.dll.log.logdat']
    for i in range(count):
        e=Entry.from_address(base+i*c.sizeof(Entry));pid=int(e.PID)
        if not pid or pid==4:continue
        if pid not in opened:opened[pid]=k.OpenProcess(0x40,False,pid)
        proc=opened[pid]
        if not proc:continue
        handle=w.HANDLE()
        if not k.DuplicateHandle(proc,w.HANDLE(e.Handle),me,c.byref(handle),0,False,2):continue
        try:
            if k.GetFileType(handle)!=1:continue
            text=c.create_unicode_buffer(4096);n=k.GetFinalPathNameByHandleW(handle,text,4096,0)
            if n and any(q in text.value.lower() for q in needles):hits.append({'path':text.value,'pid':pid,'processName':names.get(pid),'created':psutil.Process(pid).create_time()})
        finally:k.CloseHandle(handle)
    for proc in opened.values():
        if proc:k.CloseHandle(proc)
    (out/'c-drive/open-handle-ownership.json').write_text(json.dumps({'matches':hits,'scope':'OS metadata only; no content of unrelated C temp files read'},ensure_ascii=False,indent=2)+'\n',encoding='utf-8');print(json.dumps(hits,ensure_ascii=False))
if __name__=='__main__':main(Path(sys.argv[1]))
