"""Generate .meta files for all new files under Assets/LiveRebuild (deterministic GUIDs, repo convention)."""
import hashlib
import os
from pathlib import Path

ROOT = Path(r'D:\uma\unity-live\project\Assets\LiveRebuild')

FOLDER_META = """fileFormatVersion: 2
guid: {guid}
folderAsset: yes
DefaultImporter:
  externalObjects: {{}}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""

FILE_META = """fileFormatVersion: 2
guid: {guid}
{importer}
  externalObjects: {{}}
  serializedVersion: 2
  defaultReferences: []
  executionOrder: 0
  icon: {{instanceID: 0}}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""

CS_IMPORTER = "MonoImporter:"
MD_IMPORTER = "DefaultImporter:"


def guid_for(path):
    # 相对 ROOT 的稳定路径 -> md5 -> GUID 格式
    rel = os.path.relpath(path, ROOT).replace('\\', '/')
    h = hashlib.md5(rel.encode('utf-8')).hexdigest()
    return h


def write_meta(path, kind):
    # kind: 'folder' | 'cs' | 'md'
    guid = guid_for(path)
    if kind == 'folder':
        meta = FOLDER_META.format(guid=guid)
    elif kind == 'cs':
        meta = FILE_META.format(guid=guid, importer=CS_IMPORTER)
    else:
        meta = FILE_META.format(guid=guid, importer=MD_IMPORTER)
    (path.parent / (path.name + '.meta')).write_text(meta, encoding='utf-8')


def main():
    # 根目录
    write_meta(ROOT, 'folder')
    created = 1
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dp = Path(dirpath)
        for d in dirnames:
            write_meta(dp / d, 'folder')
            created += 1
        for f in filenames:
            if f.endswith('.meta'):
                continue
            p = dp / f
            if p.name.endswith('.cs'):
                write_meta(p, 'cs')
            elif p.name.endswith('.md'):
                write_meta(p, 'md')
            else:
                write_meta(p, 'md')
            created += 1
    print('created', created, 'meta files under', ROOT)


if __name__ == '__main__':
    main()
