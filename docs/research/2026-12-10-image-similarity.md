# #843 — image duplicate / derivative candidate research (2026-12-10 JST)

Fixed develop `09353b6a3c6402aa58ff28623e1937697e8a619b`, #841 complete. Parent #816, audit §12.3 order7. Stage 1 candidate investigation only; no product schema, dependency, UI, decoder or worker change.

## Existing contracts audited
- `FileSourceIdentityProbe.cs`: fast NTFS USN / Windows file ID are change/identity evidence, not byte content. The fallback SHA-256 hashes source bytes; even though some stored identities are SHA-256, never assume all source identities compare content.
- `ImageSourceSnapshot.cs`: read-only held FileShare.Read guard, expected size/mtime/identity checks, source metadata, orientation, embedded ICC; existing decoder/cache resource policies. Do not route a background perceptual job through visible thumbnail requests or blindly reuse encoded display cache (profile, alpha and resizing may differ). Reuse verified bounded decoding primitives after actual NativeAOT comparison.
- `LibraryDatabase.cs`: source_revision already exists. asset_relations is directed and manually owned; use existing explicit relation confirmation only, not inferred derivation from time, seed or metadata. Keep derived evidence separate from user-owned metadata. No file mutation.
- `CoreResourcePolicy.cs`: existing bounded thumbnail queue/worker and native libvips tracked memory; do not make discovery a startup/browse dependency. No new GPU or AI service. Scope only explicitly requested libraries/assets, cancellable; distinguish unavailable/partial/stale results.

## Primary sources checked 2026-12-10
- [Hydrus duplicate documentation](https://hydrusnetwork.github.io/hydrus/help/duplicates.html): reports 64-bit perceptual hash with VP-tree search and warns cumulative CPU cost rises for large libraries/high distance. Potential pairs are review candidates, not truth. No independent product comparison.
- [Meta ThreatExchange PDQ](https://github.com/meta/ThreatExchange/blob/main/pdq/README.md): 256-bit perceptual signature, DCT-based transformations, decoder-dependent results, rotation/flip variants and quality signal. Candidate comparison, not adopted package; exact revision/licensing and illustration-specific evaluation still needed before borrowing code.
- [Norouzi et al., Fast Exact Search in Hamming Space With Multi-Index Hashing](https://arxiv.org/abs/1307.2982): exact binary neighbor search via substring indices. Candidate for persistent large-scale indexing, not proven best for skewed illustration hashes. A bounded linear scan with popcount is simpler for explicit single-query baseline; all-pairs is quadratic and must not be used by default.
- [libvips thumbnail documentation](https://www.libvips.org/API/current/using-vipsthumbnail.html): color management and linear-light resize choices matter; pin deterministic preprocessing (orientation, alpha treatment, color space, downsampling, first/static frame policy). Existing source must be preserved. Crops/local edits cannot be proven duplicates by global hash alone.

## Reproducible exploratory probe
`python tests/research/image_similarity_probe_843.py` (Python/Pillow 12.3.0, NumPy 2.3.5, SciPy 1.17.0; research-only dependencies, no production or CI dependency). 64 generated 256x320 graphical scenes with random geometric backgrounds and repeated central shapes; fixed seeds. No downloaded or third-party art. dHash 64 bits from 9x8 gray comparisons; experimental pHash 63 bits from 32x32 DCT low frequencies excluding DC, median; mean absolute RGB difference on 8x8 BOX color grid (0..255, lower closer). Not bit-compatible with PDQ or other pHash implementations. Same source variant is a transform label, NOT a proven duplicate category. Local edits and recolor deliberately represent meaningful changes.

| transform (64 per type) | dHash median / p95 | pHash median / p95 | color MAD median / p95 | within distance 6 d/p |
|---|---:|---:|---:|---:|
| resize 50% | 0 / 1.85 | 0 / 2 | .15 / .19 | 64/64 |
| JPEG quality55 | 1 / 3 | 0 / 2 | .99 / 1.45 | 64/64 |
| brightness x1.25 | 2 / 6 | 2 / 6 | 27.63 / 34.41 | 62/61 |
| central crop10% each side | 20 / 25.85 | 18 / 23.70 | 17.92 / 23.26 | 0/0 |
| horizontal flip | 26 / 35.85 | 32 / 34 | 31.02 / 41.69 | 0/0 |
| local edit | 3 / 6.85 | 6 / 10 | .81 / .82 | 60/46 |
| recolor | 1 / 4 | 0 / 2 | 33.88 / 50.34 | 63/64 |

2016 different-scene pairs: min dHash14/pHash12, median27/26; no pair within6. This is a weak negative set, not a population false-positive estimate. Local edit and recolor results show why global similarity is insufficient to identify exact duplicate or assert interchangeability. Color grid discriminates recolor but not small local changes. Crop and flip fail baseline. NativeAOT decoder, hard negatives from real illustrations, PDQ comparison, alpha/ICC/orientation, larger corpus and actual precision/recall still pending. Python baseline combined feature compute average1.287ms/image (already decoded, excludes disk IO); no production threshold selected.

## Single-query scaling probe
Fixed seed uniformly random uint64 keys, inject 20 one-bit neighbors and exact source, NumPy XOR + bitwise_count, 25 trials, no DB/decoder/asset mapping. Assert exactly 21 candidates; not a realistic distribution and not proof of Windows speed.
| keys | raw bytes | warm-ish median/p95/max ms |
|---:|---:|---:|
| 4000 | 32000 | .006/.011/.132 |
| 10000 | 80000 | .009/.012/.212 |
| 100000 | 800000 | .066/.086/1.917 |
| 400000 | 3200000 | .246/.590/8.474 |
64-bit raw hash storage alone is 3.2MB at 400k; 256-bit alone 12.8MB; excludes IDs, status, color, indexes, caches, allocation. A scan per query is O(N); total pair counts N(N-1)/2 (~80 billion for 400k). Do not extrapolate random-key scan to exhaustive discovery. Next compare actual C# BitOperations.PopCount / persistent pages / MIH or VP-tree with skewed and dense clusters, recall oracle and cancellation.

## Provisional architecture and explicit semantics
1. Exact file duplicates: size grouping only as candidate filter, streaming SHA-256 on held stable source, final byte compare when claiming equality, source revision compare-and-publish; hash is not source identity. Hardlinks distinct paths, no automatic consolidation. Bounded work and cancellation, errors are unknown.
2. Near candidates: separately versioned CPU descriptor(s); exact byte and visual evidence separate. Full source/normalized pipeline plus dimensions/quality/color/local differences; thresholds not approved from exploratory data. Never claim equality from perceptual score; show candidates with explainable distances and source/currentness.
3. Derivative candidates: consider crop/rotation-aware independent matching after comparison; no automatic direction/relationship, no transitive similarity grouping as identity. Explicit confirmation via existing relationship workflow. No automatic deletion, metadata rewrite, file moves or merging. Candidate ranking deterministic; scope/count/paging and incomplete index visible.
4. Explicit bounded extraction first, no automatic startup scanning; foreground priority and budget using existing lifecycle; no new dependencies until actual comparative evidence. Stage1 remains open: test C# candidates and fixture semantics, then decide extraction/index/storage contract before production migration.

## Stage 1b — Windows NativeAOT comparative candidate (2026-12-10)
Added research-only `ImageSimilarityComparison` in the existing NativeAOT Image smoke entrypoint. Uses actual production FullResolutionDecoder stable snapshot / RGBA stripe path for generated CRC-valid PNG, BMP and libvips JPEG. Small 32x32 RGB/luma and 9x8 gray accumulators; dHash64, orthonormal DCT p63 and p255 (DC excluded; not PDQ), mean RGB and maximum local cell difference; white alpha composite is experimental. Eight same-silhouette fixtures with exact copy, distinct encoding/identical normalized pixels, aligned nearest resize, eye edit, recolor, crop, mirror and JPEG55. Explicit assertions distinguish bytes/pixels and retain local change evidence. Per-transform metrics logged, no arbitrary similarity threshold gate. No production changes. NativeAOT results pending; not a licensed real illustration corpus, alpha/ICC/orientation/animated/corrupt coverage incomplete. Separate in-memory 8-slice 64-bit candidate index (exact for radius 0..7 by pigeonhole) vs full popcount scan at 4k/10k/100k/400k; uniform and low-entropy dense distribution, injected radius 6/7 boundary, five repeated queries, exact ordered parity, postings/keys bytes and timings. Does not benchmark persistent SQLite, real hash distributions or whole-library discovery; no selection yet. Pre-cancel check, no real mid-decode cancellation or budget-stress evidence claimed.
