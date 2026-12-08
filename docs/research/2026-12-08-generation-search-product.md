# Generation metadata product search — #831 / PR #832

2026-12-08 JST. Implementation handoff, not release or acceptance sign-off.
Research predecessor: [#829 contract and measured alternatives](2026-12-07-generation-search-contract.md).
Product persistence: [#821](2026-12-06-generation-metadata-product-integration.md).
The product changes remain on a draft PR. Evidence below identifies the tested
head separately from the prepared changes. No UI, AI, parser-version or
durability changes are implied by this document.

## Repository contract for the next UI issue

Use the existing AssetQuery with its optional Generation and GenerationCoverage
properties. Do not fetch/decode all authoritative metadata documents to search.

- GenerationSearchQuery: OR of AND groups (at most eight groups / sixteen terms).
  Field Positive, Negative, Model, Lora or Seed; Exact/Contains; optional Role
  for Model/Lora; Exclude for NOT. Literal NFC case-sensitive values, up to 1024
  UTF-16 code units, nonblank/no NUL; role up to 128, nonblank/no NUL.
  Seed is exact canonical uint64 decimal (including 18446744073709551615).
- SameStage defaults true. Asset-wide mode explicitly permits different stages.
  IncludeUnassociated defaults false. Multiple outputs remain candidates,
  not proof of which image was executed. Do not label a model as an executed
  checkpoint or interpret a declared hash as a verified file hash.
- Missing observations are unknown, not false. A recorded value, including
  an empty value, is an observation. A nonmatch can be false only within a
  recognized, issue-free associated stage with a recorded field. Matching
  observed values can be true in partial documents. NOT never promotes unknown
  to true. Positive/negative fields exclude character-specific prompts.
- Family/Status filters are independent of typed terms. An empty set of
  alternatives is valid only when explicitly browsing family/status.
  A status-only Missing query is NOT a query for assets still awaiting analysis.
- GenerationCoverage is independently selectable: AwaitingMetadata,
  AwaitingProjection, ConflictingVersionOrIdentity, DisabledLibrary,
  UnsupportedFormat, Current. Current includes confirmed Missing and other
  parser outcomes. This is catalog-envelope freshness, not physical file
  revalidation, payload integrity certification or completeness of the corpus.
- Keep existing SearchText/tags/rating/favorite/folder/status/color and all
  twelve sort orders. CountAssetsAsync, GetAssetPageAsync (keyset cursor),
  GetOrderedAssetIdsAsync and GetAssetIndicesAsync share the predicate.
  Page/count are separate snapshots, not a single atomic UI result.
  The UI should cancel superseded requests, discard stale generations,
  and avoid running unrestricted count/rank repeatedly on interaction.
  There is no user-visible search result cap.

## Storage and ownership

Schema v13 adds derived document, stage, term and value tables, not new raw
workflow copies. Migration does not synchronously rebuild. The authoritative
cache remains unchanged, with source/cache/contract/parser versions and raw
provenance. Search excludes stale/future/disabled envelopes. Atomic replace,
cascade deletion and guarded dictionary collection; no new all-value FTS.
One runtime-owned acquisition/projection/collection loop, bounded pages,
foreground yield and joined teardown. Projection can trail acquisition;
new work behind a cursor is discovered in a later sweep. Preserve MemoryOnly,
WAL/NORMAL/1000, source guards and technical-write acceptance thresholds.

## Measured evidence (not final head)

- Head 42040cb: all three workflows green, including product 4k/10k/100k
  (run 47844994055, jobs 146718308361 / 146718308588 / 146718308831).
  100k synthetic source files, half unique prompt and seed: build 722.432 s
  including yield and overlapping ordinary-page probes, DB growth 96,280,576 B,
  100,070 dictionary entries, 387,500 observations. Restart zero attempts,
  scan 988.2 ms. Ordinary first64 p95 idle/build 0.550/0.747 ms; 7,132 overlapping
  starts. Max slice 231.863 ms, 1,136 over soft 100 ms. 256 replacements,
  128 no-op, 98 orphan terms collected. Not physical UI performance.
- Head ccc542a: 4k/10k product jobs 147136562181 / 147136561781 pass
  eight actual PNG parser/cache fixtures, twenty typed ID/count/keyset cases,
  twelve route cases x two routes x three alternating trials. Library smoke
  sixty combined cases passes. At 10k unfiltered ID-only first64/count median
  correlated versus candidates: dense 1.027/62.994 vs 8.090/46.487 ms;
  rare 66.321/60.842 vs 7.383/7.078; absent 67.443/60.508 vs 6.947/6.696.
  Selective ordinary rare 1.980/1.537 vs 6.931/6.861. Do not extrapolate as
  final 100k or full AssetInfo latency.
- Core 47965000978 failed the existing 100k two-row Viewer gate: zero warm
  hits out of 21 and six predecoded during the 200 ms dwell (min eight).
  The earlier tested head 42040cb passed (five warm hits, twelve predecoded).
  Failing mounted scroll uses FixtureAssetProvider and delayed fixture
  thumbnail provider, not the typed query API. Causality remains unestablished;
  no threshold relaxation, no Viewer modification. Related #805/#634.

## Prepared optimization and final acceptance

Prepared changes after ccc542a (not yet CI-verified): native read-only
sqlite3_interrupt registration after dirty FTS writes, before probes and
SELECTs, joined/disposed before pooled connection release; isolate concurrent
WAL readers/writer and late cancellation. No hard interrupt deadline: races
before VM start, busy/IO/commit latency can remain. First-page modified-order
prefix probe uses at most 128 asset rows as a hint only; no hit favors complete
candidate enumeration, not an empty result. Unrestricted positive counts favor
candidate enumeration; filters/later pages/other sorts/NOT remain conservative.
No new persisted index. This policy may regress on skew or costly global
dictionary scans and requires measured confirmation. Dictionary collection
checks foreground before/during each bounded page and commit; pause rolls back
the page and retains the cursor. No instant write interruption promise.

Final acceptance: exact prepared head Core and all 4k/10k/100k jobs;
actual parser/coverage/keyset/rank parity, late-prefix parity, cancellation
isolation and GC rollback; compare full product page/count latencies with
the baseline, inspect any regression and Viewer gate failure before merge.
Physical acceptance #819/#397/#714 remains independent. Do not mark the UI
complete from repository tests. No local .NET compile or NativeAOT evidence
for prepared changes at this handoff.
