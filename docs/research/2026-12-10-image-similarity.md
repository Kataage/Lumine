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

## Stage 1c — local difference versus benign compression (2026-12-10 JST)
Actual local Python 3 / Pillow 12.3.0 / NumPy 2.3.5 run of `tests/research/image_similarity_local_difference_843.py`: 64 self-generated 256x256 portrait-like graphics, 320 benign transformations (four JPEG qualities 25/55/80/95, downsample to 128 and back with Lanczos) and 256 meaningful edits (2x2/4x4/8x8 high-contrast eye detail, clothing patch recolor). Compare 16/32/64 square BOX RGB grids; cell mean absolute RGB difference, then global mean, maximum, top-four mean. All variants share the same central portrait; edits are deliberately aligned to fixed regions and high contrast. No real-world recall claim. Threshold is fitted **on the same benign set** at its 95th percentile, strictly greater flags; not a validated classifier or production default.

| grid / statistic | fitted threshold | benign flagged /320 | 2px /64 | 4px /64 | 8px /64 | recolor /64 |
|---|---:|---:|---:|---:|---:|---:|
|16 mean|1.696|16|0|0|0|64|
|16 max|3.667|10|0|64|64|64|
|16 top4|3.250|15|0|64|64|64|
|32 mean|2.275|16|0|0|0|0|
|32 max|10.333|14|64|64|64|64|
|32 top4|8.671|16|0|64|64|64|
|64 mean|3.200|16|0|0|0|0|
|64 max|31.333|14|0|64|64|64|
|64 top4|27.100|16|0|64|64|64|

32-grid max is the strongest candidate on this narrow fixture, not a universal optimum: JPEG25 median max rises from 3.333 (16) to 9.000 (32) to 25.833 (64), p95 4.333/13.000/40.950. A larger grid also amplifies compression edge noise; global mean misses tiny edits. 32-grid max flagged 64/64 fixed high-contrast 2x2 edits but 14/320 benign transformations, so cannot prove equivalence. Same-position and same-color edits across scenes are not 64 independent edit types; no holdout, arbitrary positions/low contrast, changed JPEG encodings of edited variants, registration, ICC, transparency, or realistic illustration diversity yet. Pillow rounded BOX grids differ from the C# double bin average. Use the result as evidence to continue 32-grid local metrics and multi-resolution comparison, never as a deletion or equality threshold. Prefer bounded candidate descriptor plus optional on-demand higher-resolution comparison instead of persisting every RGB grid until storage/evaluation trade-offs are measured.

## Stage 1d — source semantics / alpha / orientation (2026-12-10 JST)
Prepared additional research-only NativeAOT cases while d4f27bf CI is running. Raster SHA-256 includes explicit width/height prefix; separate encoded-byte identity. White/black composite RGB and alpha-grid max distinguish white-on-transparent from opaque white; hidden RGB can differ in bytes but visible descriptors agree (log whether production normalized pixels preserve it, do not assert). Synthetic JPEG APP1 EXIF6 inserted without recompression; independently rotate actual decoded untagged raster and compare all RGBA samples and dimensions; this tests orientation semantics rather than treating rotation as a proven derivative. Existing libvips sRGB→P3→sRGB color path measured without assuming exact equality. Actual FullResolutionDecoder low-budget rejection before first row, stale source size rejection, cancellation after first delivered stripe and successful retry. No product algorithm approved; these are synthetic fixed cases, no animation/first-frame policy or physical resource evidence. C# compile/run of this staged revision pending. Existing strict gates unchanged.

## Stage 1e — actual NativeAOT result and persistent candidate probe (2026-12-10 JST)
Exact prior head d4f27bf7c950c480a867b4586defc1e608c3d65d: Core 48460052629 job 148857850791 SUCCESS; metadata candidate 48460052708 SUCCESS; six actual [similarity-843-suite] PASS lines. First run, 8 fixtures: median d64/p63/p255/mean RGB/local max for aligned resize 0/0/0/0/0, JPEG55 2/0/2/2.907/13.167, eye edit 0/2/14/.178/104.333, recolor 9/6/18/38.134/86.667, crop 24/28/122/44.050/166, mirror 29/30/126/51.574/103.667; JPEG55 local max worst17.708. Same-composition other scene n28 median21/26/94/47.434/90.0. All cases remain synthetic; no classification threshold accepted. First run index/linear medians (ms) at n400k uniform .283/.494; dense 3.053/.685, candidate hits22 vs 22855, examined index candidates12417 vs109163. Raw keys3,200,000B + postings12,808,224B, excludes output/overhead. Both exact ordered oracle parity; first-run dense linear max8.696ms, not a UI latency bound. Prefer linear scan baseline for a single source query; do not adopt MIH default until persistent and multi-query evidence. Prior staged source/alpha/orientation tests promoted to PR head 00a88b2, new CI pending.
Prepared independent NativeAOT SQLite research project + workflow for 4k/10k/100k/400k uniform and dense keys, no production dependency/version change. Isolated two-table synthetic DB, composite scope, current revision, algorithm/status and missing-signature guards; 1024-row ordered keyset pages under one read snapshot versus once-loaded packed ID/hash arrays; 64 top results ranked by distance then ID with bounded heap and exact total count, independent expected oracle, foreign/stale/algorithm/status cases, deterministic mid-read cancellation/retry and changed revision on reopen. Seven timings, first read (not physical cold), load, DB and packed raw bytes, process-wide working set/peak including fixture/oracle. No real catalog APIs, disk-cold claim, production cache invalidation, pixel extraction, concurrent foreground workload, or all-pairs discovery. Actual Windows compile/run pending. No new product schema, no existing CI gates changed.
