# Explicit background-color similarity candidates (#843)

This candidate preserves the existing primary near/geometry ranking and exact-byte
verification. A separate search covers documented transparent-to-opaque background
hypotheses. It does not establish identity or derivation direction. Ordinary analysis
remains the default; the additional analysis is explicitly selected, including in
bounded or user-started continuous jobs. No startup extraction/backfill.

## Evidence and tradeoffs

- Independent optical fixture: [XCVG, See Who I Am](https://github.com/XCVG/apocalypse-and-chill_public/tree/66a88d8f7ffe4907a9697e4f39ca24ea722c2d6e). The author's
  release notes grant MIT terms for the source project art (excluding third-party
  resources), with separate CC-BY/OGA-BY graphics release. Only pinned still
  character PNGs were processed using non-generative optical hashing. Original
  images and catalogs were not published as artifacts. This is exploratory, not
  a blind final holdout.
- [NativeAOT optical measurement](https://github.com/Kataage/Lumine/actions/runs/51706255579):
  85 prepared images, 99 exact pair judgments, zero wrong/unknown exact judgments.
  All seven white-background exports appeared; none of seven black-background
  exports appeared even within 64 candidates. No threshold was tuned.
- [Separate-lane experiment](https://github.com/Kataage/Lumine/actions/runs/51709404196):
  14 primary ranked lists exactly preserved, all 7 forward and 7 reverse
  black-background counterparts at additional rank 1. The fixture is one style,
  not a general precision claim. Merging ranks was rejected because other candidates
  could be displaced. The actual additional shelf omits all primary-policy matches.
- [One-pass extraction](https://github.com/Kataage/Lumine/actions/runs/51711176453):
  85/85 primary fingerprints and normalized grid/digest matched; 71/71 optional
  descriptors matched separate black composites; 14 opaque inputs produced no
  alternate; cancellation did not publish. All six existing NativeAOT image
  smoke launches passed. One 21.12 MB synthetic alpha image, non-cold same-process
  trials: median 92.07 ms without optional detail and 101.25 ms with it. This
  is an extraction-specific cost, not a UI throughput promise.
- [Sidecar persistence and scale](https://github.com/Kataage/Lumine/actions/runs/51711944465):
  additive v17 migration, explicit opaque/transparent coverage, guarded atomic
  publication/rollback, stale update/delete/reopen, foreign catalog/library
  exclusion, primary evidence unchanged; 21 synthetic scope/count/rank checks.
  400,000 fully covered synthetic rows used about 55.9 MiB additional DB storage,
  loaded in roughly 1.5 s and searched in roughly 5 ms.
- [Full row-scan variant](https://github.com/Kataage/Lumine/actions/runs/51713183622)
  was rejected despite exact ranks; partial and empty coverage increased load/
  allocations. [Combined aggregate counts](https://github.com/Kataage/Lumine/actions/runs/51714168551)
  kept unknown rows out of managed materialization, exact allocation and ranks,
  and improved the synthetic full 400k median from 1,561 ms to 1,430 ms and
  partial coverage from 529 ms to 423 ms. Empty coverage was essentially unchanged.
  These are same-runner diagnostic measurements, and no physical-display or
  general storage performance claim follows.
- [Integrated application validation](https://github.com/Kataage/Lumine/actions/runs/51714337331):
  Library/App smoke and three actual NativeAOT lifecycle runs, explicit mode,
  cancellation/resume, primary parity, both directions, exact separation and
  stale observation guard. Original pinned calibration remained 64/64 ready
  with all 60 exact pair judgments correct. Calibration is not final acceptance.

The optional sidecar row is valid only with matching current primary descriptor
bytes/version, source revision, size, mtime and fast identity; deleting its parent
cascades. A separate background query snapshots current enabled-library
coverage, never merges results with normal near/geometry queries, and keeps the
source read guard and explicit review/byte comparison. The added schema version
requires a disposable copy for review; older executables cannot be assumed to
open the migrated catalog. Product release, physical Windows review, the final
accuracy evaluation, and the independent #397/#634/#819 gates remain separate.
