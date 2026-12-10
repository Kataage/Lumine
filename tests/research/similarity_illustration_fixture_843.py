"""Materialize CC0-derived #843 pilot inputs from locally acquired, pinned bytes.

No networking, archives are never extracted wholesale, and output must be new.
Publish only the script and provenance, not the image corpus or score inputs.
"""
import argparse
import hashlib
import io
import itertools
import json
from pathlib import Path
from zipfile import ZipFile

import PIL
from PIL import Image, ImageOps

SOURCES = {
    "steven": ("calibration", "stevenburrow",
        "https://opengameart.org/content/anime-girl-and-boy-portraits",
        "allanime-11-28-2020.zip", "616438aaf0bb1f5925b164486f351ee4a612952054de7d3b6900bf121f3a5c05"),
    "tiny": ("holdout", "tiopalada",
        "https://opengameart.org/content/tiny-rpg-cc0-characters-and-portraits",
        "tinyrpgfacencharsdemocc0.zip", "ace2f4136234924ae2f602c029cbb3e3eb38ebdf65fe14508bbd0be8a664c2e7"),
    "face2": ("holdout", "marionline", "https://opengameart.org/content/face-4",
        "02_9.png", "43d1b69b6ef3d9c397699772d9f52dfadffccdbf774fb1cc9aaff1785c6514f1"),
    "face3": ("holdout", "marionline", "https://opengameart.org/content/face-4",
        "03_7.png", "95ef31c2fb141bc6ac4a5a02a7c374e55d208e3ea6b305e10697e457477c93cc"),
    "face4": ("holdout", "marionline", "https://opengameart.org/content/face-4",
        "04_7.png", "e4c7de39135d1cac91175701b6fd09b6c4de7c33ca79721b12769ae8b95a31a1"),
}
WORKS = {
    **{f"steven-{n}": ("steven", f"AllAnime/Sample{n}.png", "non-pixel-headshot") for n in range(1, 9)},
    **{f"tiny-{n}": ("tiny", f"tinyRPGfaceWorkshopIDemo/20250303demoFace0{n}.png", "pixel-headshot") for n in range(3)},
    **{f"face-{n}": (f"face{n}", None, "non-pixel-headshot") for n in range(2, 5)},
}
LICENSE = "https://creativecommons.org/publicdomain/zero/1.0/"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def valid_png(data):
    with Image.open(io.BytesIO(data)) as image:
        if image.format != "PNG" or getattr(image, "n_frames", 1) != 1:
            raise ValueError("expected a static PNG")
        if image.width * image.height > 4_000_000:
            raise ValueError("image exceeds fixture budget")
        return image.convert("RGBA")


def transform(original, operator):
    width, height = original.size
    match operator:
        case "reencode":
            return original, "png", {"compress_level": 0}
        case "resize":
            return original.resize((width // 2, height // 2), Image.Resampling.LANCZOS), "png", {}
        case "jpeg":
            matte = Image.new("RGBA", original.size, "white")
            matte.alpha_composite(original)
            return matte.convert("RGB"), "jpeg", {"quality": 65, "subsampling": 2}
        case "crop":
            return original.crop((width//8, height//8, width-width//8, height-height//8)), "png", {}
        case "rotate":
            return original.transpose(Image.Transpose.ROTATE_90), "png", {}
        case "mirror":
            return ImageOps.mirror(original), "png", {}
        case _:
            raise ValueError(operator)


def build(raw, out):
    archives = {}
    artists = {}
    for source, (split, author, page, name, digest) in SOURCES.items():
        if artists.setdefault(author, split) != split:
            raise ValueError("publisher leaked across evaluation splits")
        p = raw / name
        if not 0 < p.stat().st_size <= 24_000_000:
            raise ValueError(f"file size outside fixture budget: {name}")
        data = p.read_bytes()
        if sha(data) != digest:
            raise ValueError(f"pinned source differs: {name}")
        archives[source] = data

    out.mkdir(exist_ok=False)
    images, pairs = {}, {}
    for split in ("calibration", "holdout"):
        (out / split).mkdir()

    def put(image_id, split, data, kind, source, member, family, style):
        path = f"{split}/{image_id}.{kind}"
        (out / path).write_bytes(data)
        images[image_id] = dict(path=path, sha256=sha(data), split=split, source=source, member=member,
                                family=family, style=style)

    def pair(a, b, label):
        if images[a]["split"] != images[b]["split"] or a == b:
            raise ValueError("invalid oracle pair")
        key = tuple(sorted((a, b)))
        if key in pairs:
            raise ValueError(f"duplicate pair: {key}")
        if (images[a]["sha256"] == images[b]["sha256"]) != (label == "byte_exact"):
            raise ValueError(f"label contradicts bytes: {key}")
        pairs[key] = label

    for base, (source, member, style) in WORKS.items():
        split = SOURCES[source][0]
        data = archives[source]
        if member:
            with ZipFile(io.BytesIO(data)) as archive:
                if sum(x.filename == member for x in archive.infolist()) != 1:
                    raise ValueError(f"ambiguous archive member: {member}")
                info = archive.getinfo(member)
                if not 0 < info.file_size <= 6_000_000:
                    raise ValueError("archive member exceeds fixture budget")
                data = archive.read(info)
        original = valid_png(data)
        put(base, split, data, "png", source, member, base, style)
        copy = f"{base}-copy"
        put(copy, split, data, "png", source, member, base, style)
        pair(base, copy, "byte_exact")
        for op in ("reencode", "resize", "jpeg", "crop", "rotate", "mirror"):
            im, kind, opts = transform(original, op)
            buf = io.BytesIO()
            im.save(buf, format=kind.upper(), **opts)
            # For these sources, same bytes are expected only of the explicit copy.
            changed = buf.getvalue()
            if op == "reencode" and valid_png(changed).tobytes() != original.tobytes():
                raise ValueError("lossless re-encoding changed decoded pixels")
            target = f"{base}-{op}"
            put(target, split, changed, "jpg" if kind == "jpeg" else kind, source, member, base, style)
            pair(base, target, "geometry_derivative" if op in ("crop", "rotate", "mirror") else
                 "lossless_reencode" if op == "reencode" else "rendition")

    # These are hand-reviewed pair labels, not bulk “different hashes = negative”.
    for a, b in [("steven-1", "steven-2"), ("steven-4", "steven-8"), ("tiny-1", "tiny-2"),
                 *itertools.combinations(("face-2", "face-3", "face-4"), 2)]:
        pair(a, b, "meaningful_variant")
    for a, b in [("steven-1", "steven-6"), ("steven-3", "steven-7"),
                 ("tiny-0", "tiny-1"), ("face-2", "tiny-0")]:
        pair(a, b, "different_subject")

    manifest = {
        "version": "843-cc0-pilot-v1",
        "pillow": PIL.__version__,
        "sources": {sid: dict(split=split, author=author, page=page, file=name,
                              archive_sha256=digest, license=LICENSE)
                    for sid, (split, author, page, name, digest) in SOURCES.items()},
        "images": images,
        "pairs": [dict(query=a if a in WORKS else b, candidate=b if a in WORKS else a, label=label)
                  for (a, b), label in sorted(pairs.items())],
    }
    # The SHA is a product input: never let Windows text-mode CRLF alter it.
    (out / "oracle.json").write_bytes((json.dumps(manifest, indent=2, sort_keys=True) + "\n").encode("utf-8"))
    print(f"{len(images)} files, {len(pairs)} judged pairs; two publisher-disjoint splits")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("raw", type=Path)
    cli.add_argument("output", type=Path)
    args = cli.parse_args()
    if PIL.__version__ != "13.0.0":
        cli.error("fixture uses Pillow==13.0.0")
    build(args.raw, args.output)


if __name__ == "__main__":
    main()
