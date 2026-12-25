"""Make deterministic black composites only in a disposable diagnostic fixture."""
import argparse,hashlib,json
from pathlib import Path
from PIL import Image
from similarity_illustration_fixture_843 import portable_png,valid_png
PIN='dbcb0b362f399a6ed1766dec53bd15a92da16952c46b77ca240367f36d8b9b79'
def digest(raw):return hashlib.sha256(raw).hexdigest()
p=argparse.ArgumentParser();p.add_argument('--fixture',type=Path,required=True);p.add_argument('--out',type=Path,required=True)
a=p.parse_args(); oracle_raw=(a.fixture/'oracle.json').read_bytes()
if digest(oracle_raw)!=PIN:raise ValueError('unexpected source oracle')
o=json.loads(oracle_raw);a.out.mkdir();out={}
for k,row in sorted(o['images'].items()):
 raw=(a.fixture/row['path']).read_bytes()
 if digest(raw)!=row['sha256']:raise ValueError('source digest mismatch')
 im=valid_png(raw)
 if im.getchannel('A').getextrema()[0]==255:continue
 black=Image.alpha_composite(Image.new('RGBA',im.size,(0,0,0,255)),im)
 b=portable_png(black);decoded=valid_png(b)
 if decoded.size!=black.size or decoded.tobytes()!=black.tobytes():raise ValueError('composite encoder mismatch')
 (a.out/(k+'.png')).write_bytes(b)
 out[k]={'sha256':digest(b),'length':len(b)}
if len(out)!=71:raise ValueError('unexpected transparent roster')
raw=(json.dumps(dict(oracle_sha256=PIN,alternatives=out),sort_keys=True,indent=2)+'\n').encode('utf-8')
(a.out/'alternatives.json').write_bytes(raw)
print('alternate manifest',len(out),digest(raw))
