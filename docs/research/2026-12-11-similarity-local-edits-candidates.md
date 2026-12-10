# #843: artist-drawn edits for a separate follow-on diagnostic

These sources remain **outside both frozen v2 splits**. Do not tune using
v2 holdout results. The staged Windows holdout uses its own fixed policy and
same original binary; these inputs neither replace it nor establish a release
threshold.

## Source and observed cases

[FALLiNG_AiR's visual-novel sprites](https://opengameart.org/content/visual-novel-character-sprite)
are offered by the artist under CC0. The publisher's exact archive
`character_5.zip` is SHA-256
`df847f16d5ac45905023bfad0a12dccc71d614423d1505fde0d4d9e756dbfb11`.
The made-by-the-artist expression and eye-state changes are meaningful
variants despite the same underlying pose. Confirmed by visual review of
the listed PNGs and data-level changes after white compositing. They are
hard negatives for a workflow that claims these are interchangeable
renditions, **not** negatives for a general visual-similarity candidate
list. Never call them byte-identical, hide them, or infer comparison direction.

| Same-canvas check, 2000×3000 | White-composited pixels changed | D64/P63/P255 distance in exploratory proxy | Local 32×32 max RGB in proxy |
| --- | ---: | ---: | ---: |
| cha 1 serious vs happy | 0.161% | 0 / 0 / 2 | 15.35 |
| cha 1 serious vs wserious (added effects) | 13.250% | 27 / 24 / 102 | 136.91 |
| cha 2 angry vs surprise | 0.196% | 0 / 0 / 2 | 20.52 |
| cha 2 angry vs blink | 0.153% | 0 / 0 / 0 | 17.18 |

The independent NumPy/Pillow proxy uses white RGBA compositing and the
descriptor's luma-cell and DCT recipe. In this small sample, the same
white-rendered originals saved at JPEG qualities 45, 85 and 95 gave
local RGB maxima from 0.38 to 4.21. The visually verified blink can yield
zero Hamming distance without identical bytes or pixels. A scalar hash
cutoff that promises exactness would be unsafe. This is a **hypothesis for
Windows product measurement**, not an assertion that libvips or Windows
NativeAOT emits the same distances, and not evidence for a cutoff.
Local difference already exists in the comparison UI; test what the
owner can infer from it rather than automatically labeling a new relation.

Reproduce with Python/Pillow/NumPy (research-only dependencies):

```sh
python tests/research/similarity_illustration_local_edits_843.py RAW/character_5.zip
```

No source art or generated JPEG is committed. The CLI guards the upstream
archive hash before reading the reviewed members, reports the JPEG encoder
version and hashes, and never opens a Lumine catalog. JPEG encoding can vary
by platform; do not quietly re-pin another platform's bytes for product
acceptance. Add deliberate text/accessory edits and difficult unrelated
examples before any representative precision claim.

## Candidates for diversity, not yet labeled

- [3DPyramid's Characters Pack](https://opengameart.org/content/characters-pack),
  CC0, `characters_pack.zip` SHA-256
  `b5409babdb844d74dfbf343d3cc955cd1cb7cd00cc6e8806c29f6605a7c2e9d9`.
  The archive offers independently authored character designs and exported
  sizes; inspect per-file relationships before treating sizes as renditions.
- [MadameBerry's Visual Novel Style Characters](https://opengameart.org/content/visual-novel-style-characters),
  CC0, `VisualNovel_Set1_MadameBerry.zip` SHA-256
  `8c28e86f0bb34e1e865fe864b95340561dd8c390c35caec70305c552ff088289`.
  Variation across templates, skin tones and hair makes a plausible source
  of low-contrast hard cases. Review by artwork family, not by archive order.

A future v3 measurement should split by artist and artwork family, include
different backgrounds and JPEG as well as alpha-preserving formats, retain
the pre-blind exact pair manifest, and report denominators jointly with
unjudged returns. Both additional archives are candidates, not part of a
measured holdout.
