# #805 decoded-lookahead request provenance

Frozen product baseline: `7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc`.
This is a separate diagnostic overlay, not a scheduler change, release
qualification, compositor fence, or adjustment to any product threshold.

At each explicit source call, tag the immutable lookahead epoch and exact role:
nearest/farther preferred/opposite encoded warm-up, nearest/farther
preferred/opposite bitmap warm-up, idle bitmap warm-up, direct, or other
source. Epoch zero is direct or out-of-lookahead work. Each ViewerSession
trace records original request, coalesced caller, explicit Interactive
replacement, provider admission priority and result, plus cancellations
which never reach the provider. Request and session IDs identify actual
provider outcomes, not whichever waiter later joins. Asset ID/revision is
kept distinct, and encoded hit is not reported as bitmap reuse or native
generation. The canonical benchmark records neither paths nor images.

## Commands

1. In a disposable frozen checkout, install the existing exact
   `diagnostic/805-matched-residency` overlay under
   `tests/research/live_density_843/overlay`.
2. Apply `viewer-source-attribution.patch` to frozen Viewer paths and
   `benchmark-source-attribution.patch` to the overlay-enabled benchmark.
   Both are independent of the optional Image.Source/lease trace patch.
3. Build Release and invoke the benchmark on the existing immutable fixture:

       dotnet <benchmark.dll> --source-provenance-smoke 1 --output fake.json
       dotnet <benchmark.dll> --burst-density-root <fixture> --burst-density-mode fixed --burst-density-start immediate --burst-density-provenance 1 --output heavy.json
       python reduce_attribution.py heavy.json

The synthetic fake control overlaps waiters, splits current revision from
a sequentially changed revision, checks Interactive replacement, queued
Background-to-Foreground promotion, cancellation before admission, then
a cancelled admitted epoch followed by retry. It does not claim the frozen
in-flight implementation handles a real on-disk replacement while older
waiters still exist. The real workload uses the canonical 96 immutable
synthetic 20 MB PNGs with standard product GridSmall/MemoryOnly, immediate
28-notch wheel route and original 10-second idle checkpoint; no extra
gesture, warm-up, cache flush, or artificial delay is inserted.
The per-session trace is explicitly enabled before all requests,
fixed at 16,384 numeric events. Dropped records invalidate attribution.
Treat comparison with an uninstrumented arm as attribution-only, never
as evidence of a speed change.

## Observed isolated Linux run

- Exactly joined 199 provider admissions; 639 events, no drops, and clean
  10-second drain. Provider outcomes: 140 encoded cache hits, 44 native
  generations, 15 cancellations (plus 17 Viewer cancellations before
  any provider admission). Eight existing in-flight merges and four
  admitted as Foreground under a previously Background origin.
- 31 encoded cache-hit calls by bitmap warm-up had a successful preceding
  near-source request for the same ID, revision and epoch. This includes
  19 calls for exact IDs 31–36, all six in each epoch 7, 8 and 11 (plus
  ID31 in epoch 4). Attributing an encoded hit does not imply that a
  native decode/encode repeated or that a bitmap was already resident.
- Additional cross-epoch repeats and farther lookahead were intentionally
  recorded, not assumed waste; no idle bitmap admissions were observed
  in this one route.
- Next narrow experiment: within one qualified bounded near row and the
  same live session+epoch, feed each successful source result directly to
  that item's bitmap warm-up only when ID and revision still match. Keep
  per-item overlap, all existing queue priorities and cancellation, and
  normal source fallback if stale, missing, cancelled or failed. Do not
  retain source data across epochs or match ID alone. Validate revisions,
  actual invalidation/replacement, opposite/first raster, ordinary jumps,
  10-second drain, allocations, and duplicate counts independently. No
  such policy change is included in these files.
