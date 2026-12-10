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
