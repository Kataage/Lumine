"""Separate author-disjoint optical experiment: public-domain Anna web-sized
mirror derivatives. No generative processing, no art or catalog upload.
Labels are source names and deterministic transforms, not semantic ratings.
"""
import argparse, binascii, hashlib, itertools, json, pathlib, re, struct, urllib.request, urllib.error, zlib
from io import BytesIO
from PIL import Image
import PIL
from similarity_illustration_fixture_843 import portable_png, valid_png, transform
VERSION='843-anna-exploratory-v1'
BASES=('neutral','cecile-amused-smiling','cecile-smile')
# Predeclare all source-name groups before observing search results.
# Cecile's two canvas groups correspond to the source's two poses.
VARIANTS={
 'neutral':['betweter','grin','meh','scold','smile'],
 'cecile-amused-smiling':['cecile-crying','cecile-pleading','cecile-shock'],
 'cecile-smile':['cecile-eyes-closed','cecile-relieved-or-sighing','cecile-sad','cecile-shy-or-surprise-without-blush','cecile-shy-or-surprise','cecile-smile-blush']}
class NoRedirect(urllib.request.HTTPRedirectHandler):
 def redirect_request(self,req,fp,code,msg,headers,newurl):
  raise urllib.error.HTTPError(req.full_url,code,'unexpected fixture redirect',headers,fp)
def sha(b):return hashlib.sha256(b).hexdigest()
def alternate_png(image):
    # Same RGBA8 pixels as portable_png, different DEFLATE block size.
    width,height=image.size
    pixels=image.tobytes();stride=width*4
    rows=b''.join(b'\0'+pixels[i:i+stride] for i in range(0,len(pixels),stride))
    d=bytearray(b'\x78\x01')
    for offset in range(0,len(rows),32768):
        block=rows[offset:offset+32768]
        d+=bytes([offset+len(block)==len(rows)])
        d+=struct.pack('<HH',len(block),len(block)^65535)+block
    d+=struct.pack('>I',zlib.adler32(rows))
    def chunk(name,data):
        return struct.pack('>I',len(data))+name+data+struct.pack('>I',binascii.crc32(name+data))
    return b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',width,height,8,6,0,0,0))+chunk(b'IDAT',bytes(d))+chunk(b'IEND',b'')
def main():
 p=argparse.ArgumentParser()
 for k in ('manifest','raw','out'):p.add_argument('--'+k,type=pathlib.Path,required=True)
 p.add_argument('--fetch',action='store_true');a=p.parse_args()
 if PIL.__version__!='13.0.0':raise ValueError('pinned Pillow required')
 manifest=json.loads(a.manifest.read_text(encoding='utf-8'))
 wanted=set(BASES)|{x for v in VARIANTS.values() for x in v}
 if len(manifest['files'])!=17 or {x['id'] for x in manifest['files']}!=wanted:raise ValueError('source manifest mismatch')
 if a.fetch:a.raw.mkdir(exist_ok=False)
 originals={}
 for row in manifest['files']:
  ident=row['id'];url='https://handy.moe/assets/moe/sprites/lemma-anna-public-domain-sprites-boy-and-girl/'+ident+'.webp'
  if not re.fullmatch(r'[a-z0-9-]+',ident) or row['url']!=url:raise ValueError('unexpected mirror resource')
  if a.fetch:
   req=urllib.request.Request(url,headers={'User-Agent':'Lumine-public-illustration-benchmark'})
   with urllib.request.build_opener(NoRedirect()).open(req,timeout=30) as resp:raw=resp.read(row['bytes']+1)
   (a.raw/(ident+'.webp')).write_bytes(raw)
  else:raw=(a.raw/(ident+'.webp')).read_bytes()
  if len(raw)!=row['bytes'] or len(raw)>2_000_000 or sha(raw)!=row['sha256']:raise ValueError('pinned source mismatch')
  with Image.open(BytesIO(raw)) as x:
   if x.format!='WEBP' or x.mode!='RGBA' or x.n_frames!=1 or x.size!=(row['width'],row['height']) or x.width*x.height>1_500_000:raise ValueError('pinned image geometry/type')
   x.load();im=x.copy()
  if sha(im.tobytes())!=row['rgba_sha256']:raise ValueError('decoded image digest differs')
  originals[ident]=(im,row['url'])
 a.out.mkdir(exist_ok=False);(a.out/'calibration').mkdir()
 images={};pairs=[];seen=set()
 def put(ident,data,family,member):
  if ident in images or len(data)>6_000_000:raise ValueError('fixture path/size')
  path='calibration/'+ident+'.png'
  (a.out/path).write_bytes(data)
  images[ident]=dict(path=path,sha256=sha(data),split='calibration',source='anna',member=member,family=family,style='visual-novel-sprite-web-derivative')
 def pair(q,c,label):
  key=tuple(sorted((q,c)))
  if q==c or key in seen:raise ValueError('duplicate pair')
  seen.add(key)
  if (images[q]['sha256']==images[c]['sha256'])!=(label=='byte_exact'):raise ValueError('byte contradiction')
  pairs.append(dict(query=q,candidate=c,label=label))
 family={v:b for b,vs in VARIANTS.items() for v in [b]+vs}
 for ident,(im,url) in sorted(originals.items()):
  data=portable_png(im)
  if valid_png(data).tobytes()!=im.tobytes():raise ValueError('canonical PNG mismatch')
  put(ident,data,family[ident],url)
 for base in BASES:
  im,member=originals[base];raw=(a.out/images[base]['path']).read_bytes()
  put(base+'-copy',raw,base,member);pair(base,base+'-copy','byte_exact')
  for op in ('reencode','resize','quantized','crop','rotate','mirror','shift4','white','black'):
   if op=='shift4':
    expected=Image.new('RGBA',im.size,(0,0,0,0));expected.paste(im,(4,0))
   elif op in ('white','black'):
    v=255 if op=='white' else 0
    expected=Image.alpha_composite(Image.new('RGBA',im.size,(v,v,v,255)),im)
   else:expected=transform(im,op)
   data=alternate_png(expected) if op=='reencode' else portable_png(expected)
   decoded=valid_png(data)
   if decoded.size!=expected.size or decoded.tobytes()!=expected.tobytes():raise ValueError('encoded variant differs')
   ident=base+'-'+op;put(ident,data,base,member)
   pair(base,ident,'lossless_reencode' if op=='reencode' else 'rendition' if op in ('resize','quantized') else 'background_composite' if op in ('white','black') else 'geometry_derivative')
  for variant in VARIANTS[base]:
   pair(base,variant,'named_expression_variant')
 for a0,b0 in itertools.combinations(BASES,2):pair(a0,b0,'named_pose_variant' if a0.startswith('cecile-') and b0.startswith('cecile-') else 'cross_named_base')
 source={k:manifest[k] for k in ('author','title','license','author_page','license_source','mirror_page','mirror_note')}
 oracle=dict(version=VERSION,pillow=PIL.__version__,sources={'anna':source},images=images,pairs=pairs,experimental=True)
 data=(json.dumps(oracle,indent=2,sort_keys=True)+'\n').encode()
 (a.out/'oracle.json').write_bytes(data)
 from collections import Counter
 print('images',len(images),'queries',len(set(x['query'] for x in pairs)),'pairs',len(pairs),'labels',dict(Counter(x['label'] for x in pairs)),'oracle',sha(data))
if __name__=='__main__':main()
