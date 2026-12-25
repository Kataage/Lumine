"""Deterministic large RGBA synthetic byte-size stress, no external images."""
import argparse,hashlib,json,random,io
from pathlib import Path
from PIL import Image
from similarity_illustration_fixture_843 import portable_png
p=argparse.ArgumentParser();p.add_argument("--out",type=Path,required=True);a=p.parse_args();a.out.mkdir()
w,h=2400,2200
im=Image.frombytes("RGBA",(w,h),random.Random(843).randbytes(w*h*4))
opaque=Image.alpha_composite(Image.new("RGBA",im.size,(0,0,0,255)),im)
rows={}
for name,expected in (("alpha",im),("black",opaque)):
    b=portable_png(expected)
    with Image.open(io.BytesIO(b)) as x:
        if x.format!="PNG" or x.size!=expected.size or x.mode!="RGBA" or x.tobytes()!=expected.tobytes():raise ValueError("encode mismatch")
    (a.out/(name+".png")).write_bytes(b)
    rows[name]={"sha256":hashlib.sha256(b).hexdigest(),"length":len(b)}
raw=(json.dumps(rows,sort_keys=True,indent=2)+"\n").encode()
(a.out/"large.json").write_bytes(raw)
print("large fixture",rows,hashlib.sha256(raw).hexdigest())
