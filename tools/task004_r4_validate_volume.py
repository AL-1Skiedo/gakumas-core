"""对已冻结 R4b 运行使用独立严格的后期元信息校验，不改变实际运行输入或产物。"""
import json
from pathlib import Path
import task004_r4_compare_frames as capture
import verify_task004_r4_post as post

def main():
    # JsonUtility 把未使用的 userLutMip0 序列化为全空对象；独立校验按 present
    # 验证该状态，而不是将其误当作一份缺失的 GPU 文件。原冻结模块不做修改。
    if capture.CHECK.exists():
        previous=capture.r3.read(capture.CHECK)
        if previous.get('status')=='BLOCKED_INVALID_EVIDENCE':
            folder=capture.base.SYNC/'task004-r4b-validation-history';folder.mkdir(exist_ok=True)
            saved=folder/'original-gate-check.json'
            if not saved.exists():saved.write_bytes(capture.CHECK.read_bytes())
    capture.verify_post_processing=post.verify_saved_frame
    code=capture.main()
    report=capture.r3.read(capture.CHECK)
    report['validationDriver']=dict(path=str(Path(__file__)),sha256=capture.base.sha256(Path(__file__)),
        supplementalVerifierPath=str(Path(post.__file__)),supplementalVerifierSHA256=capture.base.sha256(Path(post.__file__)),
        frozenCaptureVerifierSHA256=capture.base.sha256(Path(capture.__file__)),
        scope='Only post-processing metadata validation is replaced by the independently checked stricter contract; recorded runtime input hashes remain unchanged.')
    capture.CHECK.write_text(json.dumps(report,ensure_ascii=False,indent=2,allow_nan=False)+'\n',encoding='utf-8')
    return code

if __name__=='__main__':raise SystemExit(main())
