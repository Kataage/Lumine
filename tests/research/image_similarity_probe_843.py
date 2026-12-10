"""Research-only #843 experiment; Python 3 + Pillow/NumPy/SciPy. No product dependency."""
import numpy as np
import time, io
from PIL import Image, ImageDraw, ImageEnhance, ImageOps
from scipy.fft import dctn

N = 64
def scene(i):
    r = np.random.default_rng(i+100)
    im = Image.new("RGB",(256,320),tuple(r.integers(30,215,3).tolist()))
    d = ImageDraw.Draw(im)
    for _ in range(10):
        x,y = r.integers(0,240),r.integers(0,300)
        w,h = r.integers(12,150,2)
        col = tuple(r.integers(0,256,3).tolist())
        d.ellipse((int(x),int(y),int(x+w),int(y+h)),fill=col,outline="black",width=2)
    d.polygon([(90,150),(128,60),(174,150),(155,240),(100,240)],fill=(220,180,145),outline="black",width=3)
    d.ellipse((110,100,146,132),fill=(45,45,60))
    return im

def jpeg(im):
    b = io.BytesIO()
    im.save(b,format="JPEG",quality=55)
    b.seek(0)
    with Image.open(b) as decoded:
        return decoded.convert("RGB")

def local_edit(im):
    im = im.copy()
    ImageDraw.Draw(im).rectangle((106,111,132,132),fill=(240,210,120))
    return im

def signatures(im):
    a = np.asarray(im.convert("L").resize((9,8),Image.Resampling.LANCZOS))
    dh = (a[:,1:]>a[:,:-1]).ravel()
    a = np.asarray(im.convert("L").resize((32,32),Image.Resampling.LANCZOS),dtype=float)
    p = dctn(a,norm="ortho")[:8,:8].ravel()[1:]
    ph = p>np.median(p)
    a = np.asarray(im.convert("RGB").resize((8,8),Image.Resampling.BOX),dtype=float)
    return dh,ph,a

def dist(a,b):
    return [np.count_nonzero(a[0]!=b[0]),np.count_nonzero(a[1]!=b[1]),np.mean(np.abs(a[2]-b[2]))]

def main():
    ops = {
        "resize":lambda x:x.resize((128,160),Image.Resampling.LANCZOS),
        "jpeg55":jpeg,
        "brightness":lambda x:ImageEnhance.Brightness(x).enhance(1.25),
        "crop10":lambda x:x.crop((25,32,231,288)),
        "flip":ImageOps.mirror,
        "local_edit":local_edit,
        "recolor":lambda x:ImageOps.colorize(x.convert("L"),"#08284f","#ffd0b0"),
    }
    base=[scene(i) for i in range(N)]
    t=time.perf_counter()
    sig=[signatures(x) for x in base]
    print("hash_base_ms_per_image",round((time.perf_counter()-t)*1000/N,3))
    for label,op in ops.items():
        v=np.array([dist(sig[i],signatures(op(x))) for i,x in enumerate(base)])
        print(label,"median",np.round(np.median(v,axis=0),2),"p95",np.round(np.percentile(v,95,axis=0),2),"within6 d/p",np.sum(v[:,:2]<=6,axis=0).tolist())
    v=np.array([dist(sig[i],sig[j]) for i in range(N) for j in range(i)])
    print("nonmatching",len(v),"min",np.round(v.min(axis=0),2),"median",np.round(np.median(v,axis=0),2),"within6 d/p",np.sum(v[:,:2]<=6,axis=0).tolist())
    r=np.random.default_rng(843)
    for n in (4000,10000,100000,400000):
        a=r.integers(0,2**64-1,n,dtype=np.uint64)
        a[1:21]=a[0]^np.left_shift(np.uint64(1),np.arange(20,dtype=np.uint64))
        ts=[]
        for _ in range(25):
            t=time.perf_counter()
            matches=np.flatnonzero(np.bitwise_count(a^a[0])<=6)
            ts.append((time.perf_counter()-t)*1000)
        assert np.array_equal(matches,np.arange(21))
        print(n,"bytes",a.nbytes,"median",round(np.median(ts),3),"p95",round(np.percentile(ts,95),3),"max",round(max(ts),3),"matches",len(matches))

if __name__=="__main__":
    main()
