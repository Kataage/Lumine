"""Pinned source transformations for guarded registration component tests.
Creates only disposable optical controls; never uploads images.
"""
import argparse,hashlib,io,json,pathlib,random
from PIL import Image
from similarity_illustration_fixture_843 import portable_png,valid_png
PINS=['0e5d392bef0b77595f79a813ce68416b39e3363065ffea2b2399b7821944317a','dbcb0b362f399a6ed1766dec53bd15a92da16952c46b77ca240367f36d8b9b79']
REF='15e05da0692823cf42ba0823e6876188cf54b196cea4ea5d9c710b05a26d3cb2'
def sha(b):return hashlib.sha256(b).hexdigest()
def main():
 p=argparse.ArgumentParser()
 for k in ('doublefree','xcvg','reference','out'):p.add_argument('--'+k,type=pathlib.Path,required=True)
 a=p.parse_args()
 ref=a.reference.read_bytes()
 if sha(ref)!=REF:raise ValueError('reference pin')
 a.out.mkdir()
 rows={}
 def put(key,im):
  b=portable_png(im)
  # Keep the licensed-input validator's 4M pixel budget intact. Only these
  # fixed, locally generated controls intentionally exercise larger dimensions.
  large_shapes={'large':(2400,2200),'large-shift8':(2400,2200),'over-budget':(3000,2700)}
  if key in large_shapes:
   if im.size!=large_shapes[key] or not 0<len(b)<=33_000_000:raise ValueError('synthetic control budget')
   with Image.open(io.BytesIO(b)) as generated:
    if generated.format!='PNG' or getattr(generated,'n_frames',1)!=1 or generated.size!=large_shapes[key]:raise ValueError('synthetic control shape')
    decoded=generated.convert('RGBA')
  else:
   decoded=valid_png(b)
  if decoded.size!=im.size or decoded.tobytes()!=im.tobytes():raise ValueError('control image mismatch')
  name=key+'.png';(a.out/name).write_bytes(b)
  rows[key]={'file':name,'sha256':sha(b),'width':im.width,'height':im.height,'bytes':len(b)}
 for i,(dataset,root) in enumerate((('doublefree',a.doublefree),('xcvg',a.xcvg))):
  ob=(root/'oracle.json').read_bytes()
  if sha(ob)!=PINS[i]:raise ValueError('fixture pin')
  oracle=json.loads(ob)
  for row in json.loads(ref)[i]['rows']:
   id=row['base'];candidate=row['candidate']
   if not candidate.endswith(('-synthetic-shift8','-synthetic-shift16','-quantized')):continue
   source=oracle['images'][id];raw=(root/source['path']).read_bytes()
   if sha(raw)!=source['sha256']:raise ValueError('source bytes changed')
   im=valid_png(raw)
   if candidate.endswith('-quantized'):
    r,g,b,alpha=im.split();q=[min(255,((n+8)//16)*16) for n in range(256)]
    expected=Image.merge('RGBA',(r.point(q),g.point(q),b.point(q),alpha))
   else:
    dx=8 if candidate.endswith('shift8') else 16
    expected=Image.new('RGBA',im.size,(0,0,0,0));expected.paste(im,(dx,0))
   put(dataset+'-'+candidate,expected)
 w,h=2400,2200
 im=Image.frombytes('RGBA',(w,h),random.Random(843).randbytes(w*h*4))
 put('large',im)
 shifted=Image.new('RGBA',im.size,(0,0,0,0));shifted.paste(im,(8,0));put('large-shift8',shifted)
 put('over-budget',Image.new('RGBA',(3000,2700),(40,90,70,255)))
 put('flat',Image.new('RGBA',(128,128),(0,0,0,0)))
 (a.out/'extras.json').write_bytes((json.dumps(rows,sort_keys=True,indent=2)+'\n').encode())
 print('Generated',len(rows),'temporary controls, manifest',sha((a.out/'extras.json').read_bytes()))
if __name__=='__main__':main()
