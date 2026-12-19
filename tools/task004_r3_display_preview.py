"""明确标记的显示编码诊断；读取正式后期浮点RT，不改变材质/光照/曝光或正式PNG。"""
import gzip,json,hashlib
from pathlib import Path
import numpy as np
from PIL import Image,ImageDraw,PngImagePlugin
import task004_r3_compare_frames as c

def srgb(linear):
    linear=np.clip(linear,0,1)
    return np.where(linear<=.0031308,12.92*linear,1.055*linear**(1/2.4)-.055)

def main():
    receipt=c.read(c.RECEIPT)
    root=Path(receipt['outputRoot'])
    assert root.parent==c.DEFAULT_OUTPUT and root.name.startswith('run-')
    output=root/'display-srgb-diagnostic'
    output.mkdir(exist_ok=False)
    rows={}
    meta=PngImagePlugin.PngInfo();meta.add(b'sRGB',b'\x00')
    for arm in ('legacy','fixed'):
        rows[arm]={}
        for frame in c.base.FRAMES:
            capture=root/arm/'diagnostics'/f'f{frame:04d}'/'capture.json'
            doc=c.read(capture)
            assert doc['arm']==arm and doc['frame']==frame
            entry=next(e for e in doc['files'] if e['file']=='post-rt.rgba32f.gz')
            raw=capture.parent/entry['file']
            c.base.verified_hash(raw,entry['sha256'])
            values=np.frombuffer(gzip.decompress(raw.read_bytes()),dtype='<f4').reshape(entry['height'],entry['width'],4)
            assert np.isfinite(values).all() and values.shape==(544,1280,4)
            png=root/arm/'frames'/f'frame-{frame:04d}.png'
            c.base.verified_hash(png,doc['productionPngSha256'])
            actual=np.asarray(Image.open(png).convert('RGB'),dtype=np.float32)
            rt=values[::-1,:,:3]
            assert float(np.abs(actual-np.clip(rt,0,1)*255).max())<=.501
            encoded=np.rint(srgb(rt)*255).astype('uint8')
            path=output/f'{arm}-f{frame:04d}-one-srgb-diagnostic.png'
            Image.fromarray(encoded).save(path,pnginfo=meta)
            rows[arm][str(frame)]=dict(captureSHA256=c.base.sha256(capture),postRtSHA256=entry['sha256'],
                productionPngSHA256=doc['productionPngSha256'],diagnosticPath=str(path),diagnosticSHA256=c.base.sha256(path),
                absoluteCodeDeltaMean=float(abs(encoded.astype(float)-actual).mean()))
    prior=c.base.OUTPUT
    try:
        c.base.OUTPUT=c.base.ROOT/'render-out/task004_actor_r1'
        reference,f02=c.base.f02_references()
    finally:c.base.OUTPUT=prior
    cell=(640,272); canvas=Image.new('RGB',(1960,4*314+50),(14,16,22));draw=ImageDraw.Draw(canvas)
    draw.text((12,10),'DISPLAY ENCODING DIAGNOSTIC ONLY - no re-render, no exposure/material/light change; visual signoff OPEN',fill='white')
    for row,frame in enumerate(c.base.FRAMES):
        y=50+row*314
        fixed=Image.open(root/'fixed/frames'/f'frame-{frame:04d}.png').convert('RGB')
        corrected=Image.open(rows['fixed'][str(frame)]['diagnosticPath']).convert('RGB')
        for col,(label,picture) in enumerate((('F02 verified reference',reference[frame]),('R3 fixed original PNG',fixed),('R3 fixed +1 sRGB DIAGNOSTIC',corrected))):
            x=12+col*650
            draw.text((x,y),f'f{frame:04d} | {label}',fill=(236,240,247))
            canvas.paste(picture.resize(cell,Image.Resampling.LANCZOS),(x,y+28))
    grid=output/'grid-f02-fixed-once-srgb-DIAGNOSTIC.png';canvas.save(grid,pnginfo=meta)
    report=dict(schema='task004-r3-display-encoding-diagnostic/1',status='DIAGNOSTIC_PREVIEWS_WRITTEN',
        scope='One standard sRGB encoding from actual post-tonemap float RT. Does not establish F02 exposure or whole-frame parity.',
        implementationSHA256=c.base.sha256(Path(__file__)),outputRoot=str(output),frames=rows,f02=f02,
        grid=dict(path=str(grid),sha256=c.base.sha256(grid)),visualSignoff=None)
    path=c.base.SYNC/'TASK004-R3C-DISPLAY-SRGB-DIAGNOSTIC.json'
    path.write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    print(report['status'],path)

if __name__=='__main__':main()
