import json
d=json.load(open(r'D:\uma\unity-live\bundle-inputs.d-drive.json',encoding='utf-8'))
for b in d['bundles']:
    print(b['key'], '| prefix' if b.get('prefix') else '| no-prefix', '| decodedSha' if b.get('decodedSha256') else '')
