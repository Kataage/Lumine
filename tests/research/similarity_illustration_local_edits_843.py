"""Exploratory decode/descriptor proxy, not an acceptance or product test."""
import argparse
import hashlib
import json
from io import BytesIO
from zipfile import ZipFile
from pathlib import Path
import numpy as np
from PIL import Image, features

ARCHIVE_SHA='df847f16d5ac45905023bfad0a12dccc71d614423d1505fde0d4d9e756dbfb11'
PAIRS=[
('expression','cha 1/image/pl1 serious.png','cha 1/image/pl1 happy.png'),
('new_overlaid_elements','cha 1/image/pl1 serious.png','cha 1/image/pl1 wserious.png'),
('expression','cha 2/image/pl2 angry.png','cha 2/image/pl2 surprise.png'),
('eye_state','cha 2/image/pl2 angry.png','cha 2/image/pl2 blink.png')]
COS=np.cos(np.pi*(np.arange(32)[None,:]+.5)*np.arange(16)[:,None]/32)*np.sqrt(np.array([1]+[2]*15)[:,None]/32)
def bytes_sha(b):return hashlib.sha256(b).hexdigest()
def cell(a,rows,cols):
 h,w=a.shape[:2]
 yi=(np.arange(rows+1)*h+rows-1)//rows
 xi=(np.arange(cols+1)*w+cols-1)//cols
 out=np.add.reduceat(np.add.reduceat(a,yi[:-1],axis=0),xi[:-1],axis=1)
 div=np.diff(yi)[:,None]*np.diff(xi)[None,:]
 return out/(div if a.ndim==2 else div[:,:,None])
def desc(im):
 a=np.asarray(im.convert('RGBA'))
 opacity=a[:,:,3:4]/255.0
 rgb=a[:,:,:3]*opacity+255*(1-opacity)
 grid=cell(rgb,32,32)
 d=cell(rgb@np.array([.2126,.7152,.0722]),8,9)
 fr=COS@(grid@np.array([.2126,.7152,.0722]))@COS.T
 def bits(n):
  x=fr[:n,:n].flatten()[1:]
  return x>np.median(x)+1e-8
 return d[:,1:]>d[:,:-1], bits(8),bits(16), grid, cell(opacity,32,32)[:,:,0]
def measures(a,b):
 diff=np.abs(a[3]-b[3]).mean(2).ravel()
 return {'d64':int(np.count_nonzero(a[0]!=b[0])),'p63':int(np.count_nonzero(a[1]!=b[1])),
         'p255':int(np.count_nonzero(a[2]!=b[2])),'local_rgb_max':round(float(diff.max()),4),
         'local_rgb_top_four':round(float(np.sort(diff)[-4:].mean()),4),
         'local_alpha_max':round(float(np.max(np.abs(a[4]-b[4]))*255),4)}
def read(z,n):
 with z.open(n) as f:b=f.read(10_000_001)
 if not b or len(b)>10_000_000:raise ValueError('archive member out of budget')
 im=Image.open(BytesIO(b))
 if im.format!='PNG' or im.width*im.height>12_000_000:raise ValueError('unexpected PNG header')
 im.load()
 return b,im
def main():
 parser=argparse.ArgumentParser(description=__doc__)
 parser.add_argument('archive',type=Path,help='Original character_5.zip from the creator page')
 archive=parser.parse_args().archive
 with archive.open('rb') as f:
  if hashlib.file_digest(f,'sha256').hexdigest()!=ARCHIVE_SHA:
   raise ValueError('source archive differs from the reviewed input')
 records=[]
 with ZipFile(archive) as z:
  for kind,n,m in PAIRS:
   a,x=read(z,n);b,y=read(z,m)
   if a==b or x.size!=y.size:raise ValueError('unexpected identical bytes or size difference')
   metrics=measures(desc(x),desc(y))
   records.append(dict(kind=kind,left=n,right=m,left_sha256=bytes_sha(a),right_sha256=bytes_sha(b),metrics=metrics))
  for n in sorted({n for _,n,_ in PAIRS}):
   _,im=read(z,n)
   flat=Image.new('RGBA',im.size,'white')
   flat.alpha_composite(im)
   flat=flat.convert('RGB')
   base=desc(flat)
   for quality in (45,85,95):
    b=BytesIO()
    flat.save(b,format='JPEG',quality=quality,subsampling=0,optimize=False)
    with Image.open(BytesIO(b.getvalue())) as rendition:
     records.append(dict(kind='JPEG same white rendering',quality=quality,source=n,
                         transformed_sha256=bytes_sha(b.getvalue()),metrics=measures(base,desc(rendition))))
 print(json.dumps({'scope':'Pillow+NumPy exploratory proxy; not production acceptance',
                   'jpeg_encoder':features.version_codec('jpg'),'archive_sha256':ARCHIVE_SHA,'rows':records},indent=2))
if __name__=='__main__':main()
