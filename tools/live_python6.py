"""Unity 6 editor isolated subprocess host. Keep stdout exclusive to binary data."""
import os,runpy,sys
from pathlib import Path
root=Path(__file__).resolve().parent
script=Path(sys.argv[1]).resolve()
if Path(sys.executable).resolve()!=Path('D:/uma/audit/tools/python312/python.exe').resolve():
    raise RuntimeError('invalid GenericLive Python')
if script.parent!=root or script.name not in ('generic_stage.py','generic_actor_swing.py','generic_movie.py'):
    raise RuntimeError('unknown editor job')
sys.path.insert(0,str(root))
import build_stage_contract,UnityPy,imagecodecs
os.environ['GAKUMAS_PYTHON6_HOST']='1'
UnityPy.config.FALLBACK_UNITY_VERSION='6000.0.77f1'
print('[LivePython]',sys.executable,script.name,UnityPy.__version__,imagecodecs.__version__,UnityPy.config.FALLBACK_UNITY_VERSION,file=sys.stderr,flush=True)
sys.argv=sys.argv[1:]
runpy.run_path(str(script),run_name='__main__')
