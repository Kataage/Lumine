# #843: real-illustration pilot fixture and evaluation contract

This fixture complements synthetic unit tests. It does not represent a
contemporary illustration collection, does not approve default radii, and is
not enough for a release precision claim. No image is committed. The evaluator
counts evidence; it does not tune a threshold, decide which art is equivalent,
or create any relation.

## Provenance and reconstruction

- Calibration: [Anime Girl and Boy Portraits](https://opengameart.org/content/anime-girl-and-boy-portraits)
  by stevenburrow, eight individually selected PNGs from the creator's CC0
  release. Do not import the whole sheet or layered sources.
- Holdout: three pixel portraits from [Tiny RPG CC0 Characters and Portraits](https://opengameart.org/content/tiny-rpg-cc0-characters-and-portraits)
  by tiopalada, and three color variants from [Face](https://opengameart.org/content/face-4)
  by marionline. Both are creator-published CC0 releases. The latter three
  share a single underlying work: do not count them as statistically
  independent examples. The file table in the generator records hashes,
  authors, exact archive members, the publisher-page license and operators supply the pinned originals locally.
- The first two pinned originals are
  [allanime-11-28-2020.zip](https://opengameart.org/sites/default/files/allanime-11-28-2020.zip)
  and [tinyrpgfacencharsdemocc0.zip](https://opengameart.org/sites/default/files/tinyrpgfacencharsdemocc0.zip).
  The Face page's 02, 03 and 04 downloads must be saved as
  `02_9.png`, `03_7.png` and `04_7.png`. If bytes differ, stop and audit
  the replacement; do not just update the checksum. Prefer the exact pinned
  archive/file over a derived web preview. Source license:
  [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/).
- Install Pillow 13.0.0 in an isolated research environment (no new product
  dependency). Run `python tests/research/similarity_illustration_fixture_843.py RAW NEW_OUTPUT`.
  This generates two folders and an oracle JSON. Import the folders as
  distinct libraries; the raw files and oracle must not be inside an imported
  folder. Preserve the originals and transforms without normalizing
  them beforehand; tests need the original alpha channel and encoded bytes.
  Record the oracle SHA-256 and platform/codec versions. Pillow is pinned but
  JPEG bytes can vary with a different codec build; compare the emitted hashes.
- Verified pilot: **112 files, 108 judged pairs**, stored only in the test
  workspace. Calibration: 64 files, 60 judged pairs. Holdout: 48 files,
  48 judged pairs. Split by author, not by random files or transformations.
  The holdout is limited to two authors and six reference pictures,
  with two styles (pixel and non-pixel character heads). Expand with more
  independent artists, compositions, negative cases, full-body/scene art
  and several backgrounds before making a production precision claim.

## Windows product measurement

1. Capture app/package SHA, exact descriptor version, query modes/radii, max
   candidates and fixture hash. Keep settings in a JSON policy file. Test the
   calibration images first; freeze that policy file and its hash before
   evaluating the holdout. Do not iterate radii on these same holdout scores.
2. Analyze all sources in the selected split with the product. Record coverage,
   unavailable/conflicts and elapsed time; do not drop failed files to make the
   numbers look better. For each original in `oracle.json`, capture **product**
   near and geometry top-candidate lists in order (up to 64).
   Byte verification is a separate step. For each judged pair, call actual
   exact verification when size matches, and for a size mismatch record
   `different` only when the product established differing byte lengths;
   size candidates alone never prove identical bytes.
3. The evaluator input is a JSON object with `fixture_version`, `fixture_sha256`, `split`,
   `policy_sha256` and `queries`, where each query ID maps to
   `{"near":[candidate_ids], "geometry":[candidate_ids],
   "exact":{"candidate_id":"identical|different|unavailable|budget|changed|busy"}}`.
   Report pending cases explicitly. Missing queries, unknown IDs, cross-split
   candidates, duplicate IDs, and incomplete exact coverage are refused.
   A UI/CLI export adapter for product measurements is separate pending work;
   fixture generation and scorer checks do not exercise Windows.
4. Run `python tests/research/similarity_illustration_score_843.py ORACLE RUN POLICY --split holdout -k 10`.
   Repeat once at K=1 and K=5 from the same rankings. Report per-label hits,
   known-positive denominators, judged and unjudged counts. Unjudged entries
   are not presumed false; inspect them and retain an independent final set.
   Important differences in expression or recoloring may be relevant as
   near results and must never be treated as byte-identical. A byte
   false-identical, known-copy miss or unavailable exact matrix prevents
   an exact-verification pass. Do not infer parent/child direction from scores.
5. Keep this benchmark separate from overall scale/latency and #634/#819
   manual Windows UI acceptance. The small gallery only measures quality on
   known comparisons, not indexing cost, search latency for real libraries,
   or scroll/density performance.
