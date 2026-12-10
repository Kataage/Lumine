"""Research-only #843 local difference experiment; no product dependencies."""
import io
import numpy as np
from PIL import Image, ImageDraw

N=64

def scene(i):
    rng=np.random.default_rng(843+i)
    im=Image.new('RGB',(256,256),tuple(rng.integers(40,210,3).tolist()))
    d=ImageDraw.Draw(im)
    for _ in range(12):
        x,y=rng.integers(0,240,2); w,h=rng.integers(10,95,2)
        d.rectangle((int(x),int(y),int(x+w),int(y+h)),fill=tuple(rng.integers(0,256,3).tolist()))
    d.ellipse((57,20,199,160),fill=(43,31,57),outline=(18,18,24),width=3)
    d.ellipse((72,39,184,158),fill=(234,187,154),outline=(32,26,38),width=2)
    d.polygon([(49,256),(76,151),(180,151),(211,256)],fill=(65,104,161),outline=(22,26,36),width=3)
    d.ellipse((92,85,110,101),fill=(20,28,45));d.ellipse((145,85,163,101),fill=(20,28,45))
    d.line((119,130,137,130),fill=(155,62,81),width=2)
    return im

def jpeg(im,q):
    buf=io.BytesIO();im.save(buf,format='JPEG',quality=q);buf.seek(0)
    with Image.open(buf) as x:return x.convert('RGB')

def edit(im,box,color):
    im=im.copy();ImageDraw.Draw(im).rectangle(box,fill=color);return im

def grid(im,n):return np.asarray(im.resize((n,n),Image.Resampling.BOX),dtype=np.float64)

def metrics(a,b,n):
    v=np.abs(grid(a,n)-grid(b,n)).mean(axis=2).ravel()
    return [v.mean(),v.max(),np.mean(np.sort(v)[-4:])]

def main():
    rows={n:{} for n in (16,32,64)}
    for i in range(N):
        im=scene(i)
        variants={f'jpeg{q}':jpeg(im,q) for q in (25,55,80,95)}
        variants['resize_half']=im.resize((128,128),Image.Resampling.LANCZOS).resize(im.size,Image.Resampling.LANCZOS)
        variants['edit_2px']=edit(im,(99,90,100,91),(243,245,251))
        variants['edit_4px']=edit(im,(98,89,101,92),(243,245,251))
        variants['edit_8px']=edit(im,(96,87,103,94),(243,245,251))
        variants['edit_color']=edit(im,(108,183,148,220),(160,59,86))
        for n in rows:
            for k,v in variants.items():rows[n].setdefault(k,[]).append(metrics(im,v,n))
    for n,results in rows.items():
        print('grid',n)
        for k,v in results.items():
            a=np.array(v);print(k,'median',np.round(np.median(a,axis=0),3),'p95',np.round(np.percentile(a,95,axis=0),3))
        negatives=np.array(results['jpeg25']+results['jpeg55']+results['jpeg80']+results['jpeg95']+results['resize_half'])
        for j,label in enumerate(('mean','max','top4')):
            threshold=np.percentile(negatives[:,j],95)
            print('illustrative threshold',label,round(threshold,3),'benign flagged',np.sum(negatives[:,j]>threshold),'/',len(negatives),'edits flagged',[(k,int(np.sum(np.array(results[k])[:,j]>threshold))) for k in ('edit_2px','edit_4px','edit_8px','edit_color')])

if __name__=='__main__':main()
