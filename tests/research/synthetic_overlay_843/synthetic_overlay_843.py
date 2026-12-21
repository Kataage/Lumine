#!/usr/bin/env python3
"""Local-only, deterministic #843 SAMPLE/semantic-line diagnostic (not pilot v2)."""
import argparse
from binascii import crc32
from hashlib import sha256
import json
from pathlib import Path
from struct import pack, unpack
import zlib

W = H = 192
X, Y, BW, BH = 61, 82, 70, 14
BOX = (X, Y, X + BW - 1, Y + BH - 1)
FONT = {
    'S': ['11111','10000','10000','11111','00001','00001','11111'],
    'A': ['01110','10001','10001','11111','10001','10001','10001'],
    'M': ['10001','11011','10101','10101','10001','10001','10001'],
    'P': ['11110','10001','10001','11110','10000','10000','10000'],
    'L': ['10000','10000','10000','10000','10000','10000','11111'],
    'E': ['11111','10000','10000','11110','10000','10000','11111'],
}

def require(ok, note):
    if not ok:
        raise ValueError(note)

def sha(b):
    return sha256(b).hexdigest()

def geom(points):
    return (min(x for x,y in points), min(y for x,y in points),
            max(x for x,y in points), max(y for x,y in points))

def ellipse(x, y, a, b, rx, ry):
    return (x-a)**2 * ry**2 + (y-b)**2 * rx**2 <= rx**2 * ry**2

def base(n, face):
    data = bytearray()
    for y in range(H):
        for x in range(W):
            c = (48+((x*11+y*3+n*40)//27)%64,65+(x+y*2+n*19)%34,101+n*15)
            e = lambda a,b,rx,ry: ellipse(x,y,a,b,rx,ry)
            if e(95,168,78,45):
                c = (89+n*14,52+n*11,91-n*9)
            if e(96,96,70,72):
                c = (29+n*13,30+n*8,33+n*17)
            if e(96,98,57,59):
                c = (face,face,face)
            if 101 <= y <= 116 and (e(72,109,15,8) or e(120,109,15,8)):
                c = (218,223,224)
                if e(72+n,109,6,7) or e(120+n,109,6,7):
                    c = (38+n*9,59+n*13,66+n*17)
            if e(96,136,15-n,3+n):
                c = (75,54,70)
            data.extend(c)
    return bytes(data)

def masks():
    mark = {(X + (i*6+col)*2+a,Y + row*2+b)
            for i,letter in enumerate('SAMPLE') for row,pattern in enumerate(FONT[letter])
            for col,flag in enumerate(pattern) if flag=='1' for a in [0,1] for b in [0,1]}
    # The original expression has no raised brows. Add two clearly legible
    # eyebrows angled up toward the nose, changing its expression to worried.
    def line(a,b):
        xa,ya=a
        xb,yb=b
        return {(x,ya+((yb-ya)*(x-xa))//(xb-xa)) for x in range(xa,xb+1)}
    spine = line((0,13),(14,5)) | line((14,5),(29,0)) | line((40,0),(55,5)) | line((55,5),(69,13))
    # Closest-to-stroke growth keeps contiguous contours while exactly
    # matching the number of changed pixels (not only the enclosing box).
    def priority(p):
        x,y=p
        return (min(abs(x-a)+abs(y-b) for a,b in spine),(x*73+y*19)%251,y,x)
    stroke = sorted(((x,y) for x in range(BW) for y in range(BH)), key=priority)[:len(mark)]
    edit = {(X+x,Y+y) for x,y in stroke}
    require(len(mark)==len(edit) and geom(mark)==geom(edit)==BOX and mark!=edit, 'matched support')
    return mark,edit

def apply(src, mask, face, delta):
    b=bytearray(src)
    for x,y in mask:
        i=(y*W+x)*3
        require(bytes(b[i:i+3])==bytes([face])*3, 'fixture edit must start on the same face fill')
        # Half-alpha compositing (overlay fill face+2*delta) or its
        # matched contrast paint; all channels stay in range without clipping.
        fill=face+2*delta
        require(0<=fill<=255, 'clipped contrast')
        b[i:i+3]=bytes([(face+fill)//2])*3
    return bytes(b)

def verify_delta(src,dst,mask,delta):
    altered=set()
    for i in range(W*H):
        j=i*3
        if src[j:j+3]!=dst[j:j+3]:
            require(all(dst[j+c]-src[j+c]==delta for c in range(3)), 'contrast mismatch')
            altered.add((i%W,i//W))
    require(geom(altered)==BOX and altered==mask, 'changed pixels differ from oracle mask')

def png(rgb):
    body = b''.join(b'\0'+rgb[y*W*3:(y+1)*W*3] for y in range(H))
    blocks = []
    for at in range(0,len(body),65535):
        b=body[at:at+65535]
        blocks.append(bytes([at+len(b)==len(body)])+pack('<HH',len(b),len(b)^65535)+b)
    fixed = b'\x78\x01'+b''.join(blocks)+pack('>I',zlib.adler32(body))
    def chunk(tag,b):
        return pack('>I',len(b))+tag+b+pack('>I',crc32(tag+b))
    data=b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',pack('>IIBBBBB',W,H,8,2,0,0,0))+chunk(b'IDAT',fixed)+chunk(b'IEND',b'')
    require(zlib.decompress(fixed)==body,'PNG stream mismatch')
    return data

def generate():
    mark,edit=masks()
    files,expected,pairs={},{},[]
    def put(name,img):
        filename=name+'.png'
        files[filename]=png(img)
        expected[filename]=sha(files[filename])
        return filename
    for n,face in enumerate([116,124,132,140]):
        raw=base(n,face)
        name=f'p{n}'
        q,copy=put(name,raw),put(name+'-copy',raw)
        pairs.append(dict(query=q,candidate=copy,label='byte_exact',changed_pixels=0))
        for contrast in (12,56):
            for label,sub,mask,d in [('overlay_derivative','sample-dark',mark,-contrast),
                                     ('overlay_derivative','sample-light',mark,contrast),
                                     ('meaningful_local_edit','brow-edit',edit,-contrast)]:
                v=apply(raw,mask,face,d)
                verify_delta(raw,v,mask,d)
                c=put(f'{name}-{sub}-{contrast}',v)
                pairs.append(dict(query=q,candidate=c,label=label,box_inclusive=BOX,
                                  changed_pixels=len(mask),abs_delta_per_channel=contrast,
                                  sum_absolute_rgb_delta=len(mask)*3*contrast))
    require(len(files)==len(pairs)+4 and len(pairs)==28, 'fixture roster')
    for expected_count,label in [(4,'byte_exact'),(16,'overlay_derivative'),(8,'meaningful_local_edit')]:
        require(sum(p['label']==label for p in pairs)==expected_count,'label count')
    for p in pairs:
        equal=expected[p['query']]==expected[p['candidate']]
        require(equal==(p['label']=='byte_exact'), 'label/bytes mismatch')
    oracle = dict(version='843-overlay-synthetic-v1', use='diagnostic_only',width=W,height=H,
                  files=expected,pairs=pairs)
    return files, (json.dumps(oracle,sort_keys=True,indent=2)+'\n').encode('ascii'), len(mark)

def main():
    p=argparse.ArgumentParser(description=__doc__)
    g=p.add_mutually_exclusive_group(required=True)
    g.add_argument('--verify-only',action='store_true')
    g.add_argument('--out',type=Path,help='new local directory; never use a product or pilot directory')
    a=p.parse_args()
    files,oracle,area=generate()
    files2,oracle2,area2=generate()
    require(files==files2 and oracle==oracle2 and area==area2,'regeneration differs')
    if a.out:
        a.out.mkdir(exist_ok=False)
        images=a.out/'images'
        images.mkdir()
        for name,data in files.items():
            (images/name).write_bytes(data)
        (a.out/'synthetic-oracle.json').write_bytes(oracle)
    print(f'{len(files)} PNGs, 28 labeled pairs (4 exact, 16 SAMPLE, 8 line edit), '
          f'{area} changed pixels / {BW}x{BH} matched boxes, oracle_sha256={sha(oracle)}')

if __name__=='__main__':
    main()
