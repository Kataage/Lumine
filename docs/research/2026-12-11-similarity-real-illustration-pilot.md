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
  Record the oracle SHA-256 and platform/codec versions. Version 2 uses
  PNGs with explicit RGBA8, fixed raw DEFLATE blocks, no filters and no
  ancillary chunks, plus UTF-8 JSON with LF. The PNG writer does not call
  a platform encoder. A quantized PNG supplies a controlled lossy case
  without relying on platform JPEG output. The independent
  `Lumine.Image.NativeAot.Smoke/ImageSimilarityComparison.cs` suite
  still covers JPEG transformations and orientation; the v2 public-art
  calibration does not establish real-illustration JPEG accuracy.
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
2. The optional product-smoke runner uses the actual coordinator to analyze
   each file, query in product order, and verify bytes for every judged pair.
   It records coverage, unavailable/conflicts and elapsed time without dropping
   failed files. The runner verifies the frozen oracle and copies only the
   chosen split's pinned public files into a new data directory; it does
   not open a user library, register anything in the existing catalog, or
   alter the source fixture. An interrupted write is not `pilot-result.json`.
   Collect the executable SHA-256, exact fixture hash and JSON policy file.
   Candidates, even with the same file size, never prove byte equality.
3. The evaluator input is a JSON object with `fixture_version`, `fixture_sha256`, `split`,
   `policy_sha256` and `queries`, where each query ID maps to
   `{"near":[candidate_ids], "geometry":[candidate_ids],
   "exact":{"candidate_id":"identical|different|unavailable|budget|changed|busy"}}`.
   Report pending cases explicitly. Missing queries, unknown IDs, cross-split
   candidates, duplicate IDs, and incomplete exact coverage are refused.
   Record per-query statuses and the file-level analysis/coverage as well.
   Fixture generation and scorer checks on their own do not exercise Windows.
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

### Opt-in NativeAOT runner (Windows, local fixed drive)

Run only against the frozen fixture. The exact assembled fixture has oracle
SHA-256 `1aad99a21cf242fa116fe44eed1188dbc22236fa6e8949afb0336602feb6a69c`.
Use the same fixture bytes and NativeAOT executable for both splits.
In the first Windows run, v1 failed before measurement: its manifest digest
matched neither the pinned Linux LF bytes nor a local CRLF-only translation.
V2 was prepared from the same reviewed, pinned source images using the
portable transform encoding described above. It is a new fixture revision,
not a repin of the unexpected Windows files. No v1 measurements were ranked.
If the bytes still differ, investigate; do not refresh the hash from CI.
Create a policy JSON with explicit radii and limit 1–64, for example a
**calibration-only starting point**, not recommended defaults:

```json
{"near_d64":8,"near_p63":8,"near_p255":24,"geometry_p63":8,"geometry_p255":24,"limit":64}
```

Use absolute paths; the separate data directory must not yet exist, and must
be outside the fixture. The sample paths have no spaces. The Windows GUI
executable is started with an explicit wait so a finished process is not
confused with a started process:

```powershell
$exe = 'C:\pilot\build\Lumine.App.exe'
$fixture = 'C:\pilot\fixture'
$policy = 'C:\pilot\policy.json'
$cal = 'C:\pilot\calibration-data'
$p = Start-Process $exe -Wait -PassThru -ArgumentList @(
  '--product-smoke', "--similarity-pilot=$fixture", '--similarity-split=calibration',
  "--similarity-policy=$policy", "--data-dir=$cal"
)
if ($p.ExitCode -ne 0 -or !(Test-Path "$cal\pilot-result.json")) { throw 'Calibration did not finish' }
```

Then run the same executable with `--similarity-split=holdout`,
`--similarity-calibration=<calibration-data>\pilot-result.json` and a
**different new** `--data-dir`. The runner checks the supplied calibration
result's fixture, descriptor, executable and exact policy before measuring
holdout. This does not retroactively legitimize tuning after examining
holdout, or replace logging which report froze the settings.

### Hosted Windows calibration, separate from holdout and release acceptance

PR #844's same-repository Windows Core job can run one predetermined
calibration policy through the published NativeAOT executable. Its dormant
step does not run on other PRs, forks, `develop` pushes, or the release
workflow. The workflow uses the SHA-256-pinned Pillow Windows wheel,
downloads only the five pinned public source files, rejects redirected
downloads or different bytes, and checks the generated oracle against the
frozen hash before starting the executable. A codec/build mismatch must be
investigated, not hidden by accepting a new hash. Reports upload only policy,
result and score JSON; the artwork, catalog and logs containing machine data
remain temporary. The calibration CI checks completeness and exact-byte
correctness; near and geometry numbers at K=1, 5, and 10 are diagnostic.
The holdout is **not** run here and the CI result does not qualify a release.

### First valid hosted calibration: v2, Windows NativeAOT

[Windows Core run 48609112160](https://github.com/Kataage/Lumine/actions/runs/48609112160/job/149376244472)
published and executed the NativeAOT product, then measured just the
calibration split at revision `7643c557b643758cd84502103f1c9c69bb52c98a`.
[Verified JSON artifact](https://github.com/Kataage/Lumine/actions/runs/48609112160/artifacts/16435909548):
archive SHA-256 `7759db1bf96a7a1f05f5ad9c2c57275fe6d8eb8aac949cd04e4a2551c4d9a01f`;
product executable SHA-256 `430ed7fb8d1b1100ef4ff790dd1201bb4065138cb5f3c87b106c4cbad93e769e`,
descriptor v1, policy bytes SHA-256
`131f34555f6db6ce595b085acd79286a32e8076c75e64fbc065dce6cdd185273`.

All 64 images were ready, all eight queries completed in both modes,
and all 60 judged byte comparisons were determinate and correct (8
byte copies and 52 nonidentical pairs). Ranking is a separate result:

| Cutoff | Near known positives | Near unjudged returned | Geometry known derivatives | Geometry unjudged returned |
| --- | ---: | ---: | ---: | ---: |
| 1 | 8/32 | 0 | 0/24 | 0 |
| 5 | 32/32 | 7 | 16/24 | 0 |
| 10 | 32/32 | 46 | 24/24 | 19 |

All eight geometry crops were ranked sixth or seventh; the 16 mirrors
and rotations were in the top five. Exact and re-encoded pairs can
legitimately rank ahead of crops in the geometry query, but the crop
ranking is relevant to what a person actually sees without scrolling.
Two labeled meaningful variants entered the near top 10; neither was
called byte-identical. Unjudged results are **not** treated as
negatives, and neither table nor the exact matrix establishes product
precision. All eight calibration queries came from one public-art
author. Keep the held-out images and their ranking results unseen
during further tuning; the first policy is a fixed diagnostic
baseline, not a release threshold or a reason to exclude real JPEGs.

For a one-shot measurement of this frozen baseline only, retrieve the
calibration ZIP and extract the [NativeAOT product package](https://github.com/Kataage/Lumine/actions/runs/48609112160/artifacts/16436986999)
from the **same** Windows run. Package ZIP SHA-256:
`66204edea3cc9bd94b7a04cda9bc1279d07413751fb03cb6c7970f68bef08f81`;
the executable inside was verified against the calibration report. Use the
pinned public originals described above:

```powershell
python tests/research/run_similarity_holdout_843.py `
  --exe C:\pilot\build\Lumine.App.exe `
  --calibration-zip C:\pilot\calibration.zip `
  --raw C:\pilot\raw --work C:\pilot\new-work --evidence C:\pilot\new-evidence
```

The wrapper refuses a different artifact or executable, checks the prior
calibration's coverage and exact-byte matrix, and writes reports in a separate
new folder. It does not select radii, publish the fixture, or start an existing
catalog. This does not reserve the current holdout for evaluating a later
threshold *after* the held-out scores have been examined; keep this run for
the independently frozen diagnostic baseline, and collect a fresh set if
the ranking algorithm or threshold is later tuned on it.

A separate hosted Windows diagnostic job can run the pinned baseline once,
on the reviewed same-repository draft #844 transition. It takes read-only
access to the two immutable GitHub artifacts, verifies both archive hashes
before unpacking or running code, and fetches only the five pinned upstream
art files. It uploads the same three JSON outputs as the local wrapper and
runs neither on forks nor on develop, release, or unrelated PRs. It uses
the **older calibrated binary** for this diagnostic; it does not certify
whichever newer binary happens to be built by the normal Windows Core job.
