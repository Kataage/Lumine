"""Pinned non-generative public illustration experiment; no art uploaded.
Source: XCVG, See Who I Am; author released project art MIT, original graphic
pack CC-BY/OGA-BY. Only explicitly allowed Resources/Dialogue/char PNGs.
This is a separate exploratory catalog, never a final holdout or repin of the
canonical CC0 pilot. Names identify publisher-declared variants, not
human-reviewed semantics; only byte-exact cases have binary truth.
"""
import argparse, hashlib, itertools, json, pathlib, urllib.request, urllib.error
from io import BytesIO
from PIL import Image, ImageOps
import PIL
from similarity_illustration_fixture_843 import portable_png,valid_png,transform
COMMIT='66a88d8f7ffe4907a9697e4f39ca24ea722c2d6e'
VERSION='843-xcvg-exploratory-v1'
BASES=('gina','mitch','nguyen','sakura','steph','steve','tiff')
LICENSE_NOTE='https://github.com/XCVG/apocalypse-and-chill_public/blob/'+COMMIT+'/Open%20Source%20Release%20Notes.txt'
SOURCE='https://github.com/XCVG/apocalypse-and-chill_public/tree/'+COMMIT
class NoRedirect(urllib.request.HTTPRedirectHandler):
 def redirect_request(self, req, fp, code, msg, headers, newurl):
  raise urllib.error.HTTPError(req.full_url,code,"unexpected fixture redirect",headers,fp)
def sha(raw):return hashlib.sha256(raw).hexdigest()
def main():
 p=argparse.ArgumentParser();p.add_argument('--manifest',type=pathlib.Path,required=True)
 p.add_argument('--raw',type=pathlib.Path,required=True);p.add_argument('--out',type=pathlib.Path,required=True)
 p.add_argument('--fetch',action='store_true');a=p.parse_args()
 if PIL.__version__!='13.0.0':raise ValueError('requires pinned Pillow 13.0.0')
 manifest=json.loads(a.manifest.read_text(encoding='utf-8'))
 if manifest['commit']!=COMMIT or len(manifest['files'])!=29:raise ValueError('unexpected source manifest')
 if a.fetch:a.raw.mkdir(exist_ok=False)
 originals={}
 for row in manifest['files']:
  path=row['path']; name=pathlib.PurePosixPath(path).name
  if path!='Assets/Resources/Dialogue/char/'+name or not name.endswith('.png'):raise ValueError('unexpected image path')
  if a.fetch:
   url='https://raw.githubusercontent.com/XCVG/apocalypse-and-chill_public/'+COMMIT+'/'+path
   with urllib.request.build_opener(NoRedirect()).open(urllib.request.Request(url,headers={'User-Agent':'Lumine-public-illustration-benchmark'}),timeout=25) as r:raw=r.read(row['length']+1)
  else:raw=(a.raw/name).read_bytes()
  if len(raw)!=row['length'] or sha(raw)!=row['sha256'] or hashlib.sha1(b'blob '+str(len(raw)).encode()+b'\0'+raw).hexdigest()!=row['blob_sha']:raise ValueError('pinned image mismatch')
  image=valid_png(raw)
  if list(image.size)!=[row['width'],row['height']]:raise ValueError('pinned geometry mismatch')
  if a.fetch:(a.raw/name).write_bytes(raw)
  ident=pathlib.PurePosixPath(name).stem.replace('_','-')
  if ident in originals:raise ValueError('duplicate id')
  originals[ident]=(raw,image,path)
 a.out.mkdir(exist_ok=False);(a.out/'calibration').mkdir()
 images={};pairs=[];seen=set()
 def put(ident,data,family,member):
  if ident in images or len(data)>6_000_000:raise ValueError('invalid fixture member')
  path='calibration/'+ident+'.png';(a.out/path).write_bytes(data)
  images[ident]=dict(path=path,sha256=sha(data),split='calibration',source='xcvg',member=member,family=family,style='mouse-drawn-bust')
 def pair(q,c,label):
  key=tuple(sorted((q,c)))
  if q==c or key in seen:raise ValueError('duplicate pair')
  seen.add(key)
  if (images[q]['sha256']==images[c]['sha256'])!=(label=='byte_exact'):raise ValueError('byte contradiction')
  pairs.append(dict(query=q,candidate=c,label=label))
 for ident,(raw,img,path) in sorted(originals.items()):
  put(ident,raw,ident.split('-')[0],path)
 for base in BASES:
  raw,img,member=originals[base]
  put(base+'-copy',raw,base,member);pair(base,base+'-copy','byte_exact')
  for op in ('reencode','resize','crop','mirror','shift4','white','black'):
   if op=='shift4':
    expected=Image.new('RGBA',img.size,(0,0,0,0));expected.paste(img,(4,0))
   elif op in ('white','black'):
    val=255 if op=='white' else 0
    expected=Image.alpha_composite(Image.new('RGBA',img.size,(val,val,val,255)),img)
   else:expected=transform(img,op)
   data=portable_png(expected);decoded=valid_png(data)
   if decoded.size!=expected.size or decoded.tobytes()!=expected.tobytes():raise ValueError('canonical encoder mismatch')
   ident=base+'-'+op;put(ident,data,base,member)
   pair(base,ident,'lossless_reencode' if op=='reencode' else 'rendition' if op=='resize' else 'background_composite' if op in ('white','black') else 'geometry_derivative')
  for variant in sorted(x for x in originals if x.startswith(base+'-')):
   variant_img=originals[variant][1]
   if variant_img.size!=img.size:raise ValueError('variant dimensions differ')
   a_bytes=img.tobytes();b_bytes=variant_img.tobytes()
   changed=sum(a_bytes[i:i+4]!=b_bytes[i:i+4] for i in range(0,len(a_bytes),4))
   alpha_same=a_bytes[3::4]==b_bytes[3::4]
   local=alpha_same and 0<changed*100 <img.width*img.height
   pair(base,variant,'named_local_variant' if local else 'named_other_variant')
 for x,y in itertools.combinations(BASES,2):pair(x,y,'cross_named_base')
 oracle=dict(version=VERSION,pillow=PIL.__version__,sources={'xcvg':dict(author='XCVG',title='See Who I Am',page=SOURCE,license_note=LICENSE_NOTE,license='MIT (project art, release notes); separately released art CC-BY/OGA-BY',commit=COMMIT)},images=images,pairs=pairs,experimental=True)
 output=(json.dumps(oracle,indent=2,sort_keys=True)+'\n').encode('utf-8');(a.out/'oracle.json').write_bytes(output)
 from collections import Counter
 print('images',len(images),'queries',len(set(x['query'] for x in pairs)),'pairs',len(pairs),'labels',dict(Counter(x['label'] for x in pairs)),'oracle',sha(output))
if __name__=='__main__':main()
