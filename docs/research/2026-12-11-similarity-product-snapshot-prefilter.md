# #843: production catalog snapshot keyset reader

This is a Linux JIT/SQLite preflight of the product repository, not Windows
UI acceptance and not an image-accuracy test. Run from a checkout:

```sh
dotnet run --project tools/Lumine.Similarity.ProductQueryProbe -c Release -- 4000 10000 100000 400000
```

The tool creates its own disposable catalog, seeds canonical v1 signatures,
adds a second library with equal descriptors, and never accesses the user's
collection. It calls the real `LoadSimilaritySnapshotAsync`, `Search` and
`GetEvidence` APIs. An independently ranked Hamming oracle checks exact
hit counts and the top 64 IDs. Source decoder, thumbnail pipeline, file
guards and UI are deliberately not measured by this fixture. Each size is
run twice one after the other with resident OS caches; neither is a
verified cold-disk sample.

## Finding and change

The candidate scan itself took only milliseconds. The expensive part was
building its read snapshot with ordered SQLite pages: the planner could
search the scope via a secondary index and sort many eligible rows again
for each page. Keep the dataset and scope/eligibility predicates unchanged,
but make the reader walk the assets rowid greater than the last row with
primary-key lookups on metadata/signature. Counts and enabled-library scope
are still established in the same read transaction. Do not build another
index at startup or reuse stale snapshots. Very sparse libraries may
traverse intervening assets outside the scope; retrace parity and timings
on representative Windows catalogs before acceptance.

| Scoped ready rows | Baseline first load | Patched first load | Identical count/top 64 |
| ---: | ---: | ---: | :---: |
| 4,000 | 35.7 ms | 24.6 ms | yes |
| 10,000 | 92.1 ms | 86.8 ms | yes |
| 100,000 | 4.20 s | 0.48 s | yes |
| 400,000 | 62.10 s | 2.65 s | yes |

Single-run samples from one Linux environment while local processes were
active, not latency percentiles. The patched second 400,000-row load was
1.44 s; the matching scan itself took 7 ms in that sample, and the evidence
digest another 35 ms. Code still loads an explicit scoped snapshot and may
allocate proportional to eligible rows. Neither throughput nor peak working
set is yet certified; measure Windows cold/warm, sparse/dense scope,
cancellation, and actual UI interference separately. No threshold changed.

## Mixed catalogs: bounded small-scope read

Use `--sparse` in place of the dense size arguments to compare layouts in
a 400,000-row, two-library catalog. Foreign rows carry the closest possible
signature on purpose. The independent oracle checks scope counts, match
counts and top-64 IDs on each of two reads, including when row IDs from the
two libraries alternate.

| Scoped distribution | Original first read | Rowid pages only | Bounded small-scope path |
| --- | ---: | ---: | ---: |
| First 4,000 IDs | 31 ms | 43 ms | 38 ms |
| Last 4,000 IDs | 62 ms | 81 ms | 55 ms |
| Every 100th ID (4,000) | 78 ms | 66 ms | 76 ms |
| Every 40th ID (10,000) | 228 ms | 107 ms | 96 ms |
| Every 4th ID (100,000) | 9.11 s | 0.42 s | 0.51 s |

These single-run Linux figures do not prove a difference between values
within tens of milliseconds. The original and rowid-only builds use the
same benchmark with only the library implementation replaced. Dense
large-library queries keep exactly the rowid-paged path. For scopes up to
16,384 total entries (not just ready entries), the product uses the
existing library/folder index and sorts **at most that scope**, once.
That avoids traversing arbitrary unrelated row IDs without imposing an
uncapped sort or adding a schema migration. Rows are still checked for
cancellation, monotonic IDs, canonical payloads and exact ready count in
the same transaction. The first-small-scope case was not faster than
the original in this sample; the point is to bound work independently of
catalog size while keeping the wide-scope gain. A production Windows
budget, cold I/O and responsiveness under foreground load remain open.

The hybrid rerun's dense first reads at 4k/10k/100k/400k were 38 ms,
69 ms, 392 ms and 1.60 s; the second 400k read was 2.00 s. The repeated
read was not always faster. Every dense and mixed sample kept the
expected scope, matching count and top-64 order.

### Hosted Windows scale probe (one-shot, not a product UI test)

For the exact reviewed diagnostic transition on draft #844, a separate
Windows job publishes the probe as NativeAOT and asserts the executable
reports that runtime. Its Windows results do not claim a Windows speedup
without an unmodified Windows baseline. The program evaluates the real
repository's snapshot, near and geometry APIs against separately computed
counts and ordered top-64s. The geometry fixture uses 17 deterministic
query-side hypotheses and verifies distance and winning hypothesis as well
as asset ID; this tests ranking and load, not geometry extraction or
real-illustration accuracy. Dense and mixed catalogs retain aggregate
latency logs only. They do not exercise first-window paint, physical
scrolling, density changes, or native image contention on a user's device.
