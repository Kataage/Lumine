# #823 — generation metadata storage optimization

## Stage 1 — bounded codec candidate (not adopted)

Base develop 1366705c8e773ce0b31f340f71e410277af2aa4c; #821 merged, existing v11 catalog remains unchanged. Prior #821 three 100k synthetic ingest/readback wall seconds 83.523/31.272, 56.798/16.123, 91.336/42.376; DB growth 666357760 B in every trial. Payload sample Deflate Fastest ~74.83% savings, Brotli Fastest ~78.6%; Deflate lower encode/decode latency. Repeated templates and different runners limit conclusions. No full-path compression comparison yet. Preserve every trial.

Candidate: .NET ZLibStream Fastest (DEFLATE plus RFC1950 wrapper, not identical to previous raw DeflateStream microbenchmark); no new package. Internal Library codec, independent of Image. Frame LMZ1 magic (4 bytes), signed little-endian decoded length (4 bytes, valid 1..64MiB), SHA-256 of serialized metadata (32 bytes; corruption detection, not authentication or source image hashing), single zlib member. Header 40 bytes. Initial experimental admission: original >=1024 bytes and entire frame <= original minus max(128 bytes, floor(original/8)); otherwise retain original. Bound writes to admission limit, block-sized cancellation checks, exact output length and strict single-member input via last-byte reservation as in verified #818 .NET 10 inflater behavior. Check checksum and cancellation before returning. Strict boundary tests on NativeAOT after runtime changes required; frame integrity is not authenticity. SHA256 is synchronous and only pre/post cancellation, MemoryStream growth and ToArray still allocate and decoded byte[] allocated after validated header length; 64MiB is payload ceiling, not RSS guarantee. No external path, image decode or source file hash.

Smoke exercises byte-exact Japanese/English metadata, small/incompressible bypass, all truncation positions, bad magic/checksum/zlib trailer/declared lengths, trailing and concatenated members, pre-cancelled encode/decode. Called before timed setup in existing NativeAOT persistence benchmark, separate from timings. Tests not executed at authoring. Subsequent stages: broader boundary/large/diverse corpus tests and actual candidate format integration behind explicit benchmark option, v12 migration preserving v11 (older binaries reject newer schema via existing ValidateMigrationHistory), dual read and transactional CAS, controlled same-runner alternating fresh database/process trials and checkpoint evidence. Do not select default encoding or modify global checkpoint policy until evidence. No change to product storage/write/read behavior, no schema migration, no existing performance gate changes in this stage. Owner/real-library acceptance separate.

## Stage 2 — experimental repository integration, v12 compatibility and paired benchmark

Stage 1 head 6bccaf5f00ef84beb87296eeea15596cdca7aa53 Core 47543861006 and persistence 47543861010 success (3/3 jobs). Each NativeAOT codec smoke rejected all 283 truncation lengths; repeated fixture 16909 B -> 283 B including header, not representative compression ratio. Raw baseline ingest 3376.554/8284.558/79833.556 ms at 4k/10k/100k; all store/readback successful. No candidate DB performance was measured by Stage 1.

Migration 12 appends storage_encoding INTEGER NOT NULL DEFAULT 0 CHECK IN (0,1); existing v11 migration is unchanged. Existing rows remain raw without rewriting their payloads. Normal public LibraryRepository constructor continues raw writes; internal explicit bool experimentalGenerationCompression selects conditional LMZ1 encoding. Both repositories read both encodings and reject unknown ones. The encoding flag and payload are written within existing guarded UPSERT/CAS transaction, with current parser/contract and cache revision unchanged; no destructive migration or global WAL change. Older application binaries are expected to reject the newer migration history on initialization, not read v12 catalogs; simultaneous mixed-version access is not supported. Add managed integration smoke for retained v11 raw row upgrade (reconstructed v11 schema using DROP COLUMN), byte-exact legacy read, candidate refresh, stale CAS refusal, default dual read, checksum corruption rejection, raw refresh, small negative bypass, reopen and deletion. Updated known existing migration smoke assertions to v12, preserving prior v1/v8/v10 tests. New tests not yet run.

NativeAOT benchmark now accepts raw/compressed mode, uses actual repository and verifies full readback; SQL diagnostics report actual stored bytes, compressed row counts, small negative bypass, sample decoding before codec microcomparison. Existing workflow uses raw/compressed/compressed/raw order on the same runner, each fresh process/temp catalog; retains each trial log separately (4 trials per count, 3 counts). Neither schema nor codec default adoption decided yet. Both modes use v12, not an exact binary comparison with v11. Same runner does not reset OS caches; ABBA reduces order effects without eliminating them. Repeated original 8 synthetic profiles still not diverse or actual library inputs; follow-up corpus variation and checkpoint causal experiment remain. 50-minute job limit may need evidence-based adjustment for four 100k trials; no existing Core performance gate changes. No product compression enabled by default, no actual owner acceptance.

## Stage 3 — measured 4k ABBA and bounded diversity/checkpoint follow-up

Stage 2 head 1997b604bf2b5a8ff68b5575f628adf6db18571a, persistence run 47544912458 job 145751265546 (4k) all four trials passed. Same runner, order raw/compressed/compressed/raw, each fresh process/catalog:
| Trial | ingest ms | readback ms | DB growth B | stored B | compressed rows | COMMIT >=10ms / >=100ms | ingest sampled peak WS B |
|---|---:|---:|---:|---:|---:|---:|---:|
| raw1 |5045.049|1259.794|26652672|20923393|0|14/12|39968768|
| packed1 |2869.036|1294.732|6160384|5456874|3500|7/0|38629376|
| packed2 |3391.510|1314.747|6160384|5457075|3500|8/7|37998592|
| raw2 |4058.973|1254.202|26652672|20923393|0|14/13|39010304|

DB growth -76.89%, final DB 28184576 ->7692288B (-72.71%). Mean ingest 4552.011 ->3130.273ms (-31.23%), readback 1256.998 ->1304.7395ms (+3.80%), mean ingest CPU 2421.875 ->2375ms. Mean foreground page64 concurrent p95 raw .71610 vs packed .66270ms. Mean sampled ingest WS ~37.66 vs36.54 MiB (exact bytes above); no invariant RSS claim. Ingest managed allocation mean raw258486280 vs packed269833296B (+4.39%); readback raw136151600 vs packed142691816B (+4.80%). Tail counts sum raw28/25 vs packed15/7 at >=10/100ms, not proof of cause. COMMIT max raw 327.36090/190.98500 vs packed97.77260/228.79640ms. Negative 500 rows raw each time. This supports candidate but no default adoption before larger and varied evidence. Stage2 Core and larger jobs still active at preparation.

Prepared follow-up adds deterministic 32 variants for standard PNG, long-text PNG and APNG (other 5 profiles unchanged), with varied Japanese/English prompts, seeded base64 high-entropy content of several lengths and opaque workflow JSON. Same image pixels, existing profile names, CRC-valid metadata chunks, exact typed expectations; no actual generation execution or real-library representativeness claim. Fresh process/catalog per trial, 4k only extra raw/compressed/compressed/raw at 1000 pages plus compressed threshold intervention 256/4096/4096/256, default 1000 comparison from varied trial. Existing 3-scale original ABBA remains. Read actual configured auto-checkpoint threshold and post-ingest PASSIVE checkpoint counters and time outside timed ingest; PASSIVE modifies state, not per-COMMIT observation. Controlled threshold intervention can support inference, cannot prove cause for individual stalls. No global setting change, no gate relaxation. Increase diagnostic job timeout 50 to 75 minutes for additional runs (not acceptance threshold); per-process 40min unchanged. Still need larger input coverage and product NativeAOT compressed path and robust adoption decision. Prepared changes not compiled/run; avoid cancelling active Stage2 CI.

## Stage 4 — 10k measured ABBA and expanded NativeAOT fault coverage

Stage 2 head 1997b604bf2b5a8ff68b5575f628adf6db18571a, persistence run 47544912458 job 145751265338 (10k) all four trials passed:
| Trial | ingest ms | readback ms | DB growth B | stored B | compressed rows | COMMIT >=10ms / >=100ms | ingest sampled peak WS B |
|---|---:|---:|---:|---:|---:|---:|---:|
| raw1 |8558.315|2995.642|66625536|52310144|0|36/5|40435712|
| packed1 |7797.258|3116.696|15392768|13644030|8750|17/5|38985728|
| packed2 |7211.677|3104.710|15392768|13645393|8750|18/7|38559744|
| raw2 |8735.038|3012.076|66625536|52310144|0|40/8|39591936|

Mean ingest 8646.6765 ->7504.4675ms (-13.21%), readback 3003.859 ->3110.703ms (+3.56%), DB growth -76.90%, final DB 70152192 ->18919424B. Mean ingest CPU5671.875 ->5656.25ms; sampled peak WS40013824 ->38772736B (-3.10%); managed allocation 641264576 ->672978724B (+4.95%) ingest, 340254056 ->356638836B (+4.82%) readback. Foreground concurrent page64 mean of p95s .64585 ->.53005ms; not actual frame latency. COMMIT >=10ms 76 ->35, >=100ms 13 ->12; worst raw261.01460ms, packed464.07200ms, so tail frequency improves but worst stall does not reliably improve. 100k and full Core still running at preparation (Core Library and native lifecycle steps passed).

Prepared follow-up builds on Stage3 unpushed commit. Shared managed/NativeAOT Image+Library test links existing integration test source and runs only after timed phases in original 4k raw trials, distinct catalog. Verify exact original serialized bytes from persisted compressed frame, SQL-trigger abort preserves frame/flag/revision, pre-cancelled refresh, mixed raw/compressed concurrent CAS with one winner, atomic winner encoding, compressed stale-source and deletion rejection. Codec byte boundary checks exactly 64MiB, declared above-limit and excess decoded output; this is not a 64MiB DTO acceptance claim. Large allocations outside all recorded timings, not production memory evidence. No new product code or default encoding change. Full App coordinator compressed product smoke still pending adoption; original Core product smoke currently raw by default. New tests not compiled/executed; keep current CI intact until completion. 

## Stage 7 — measured adoption decision (2026-12-06 JST)

Head 8e57ea8d3b7e56765f8638d779503cdc77226377: Core 47547972704 (75 passed, 3 conditional skipped) and persistence 47547972547 (all 3 jobs) success. All 20 trials passed; 488000 stores/readbacks, including 8 additional 4k trials. Managed and actual standalone NativeAOT integration markers confirmed exact persisted JSON, mixed CAS, rollback, cancellation, checksum rejection, negative bypass, v11 preservation, reopen, source change and deletion. Two 64MiB codec boundary trials exact 67108864 B ->671130 B, oversized header and excess decoded output rejected. Not a 64MiB DTO acceptance or process RSS claim.

### Original 8-profile repeat, ABBA, 1000 pages

Each cell lists raw1/packed1/packed2/raw2, all exact count/readback:
| Count | Ingest wall ms | Readback wall ms | DB growth raw/packed B | COMMIT >=100ms raw1/packed1/packed2/raw2 |
|---|---|---|---|---|
|4000|4403.743/3803.250/3596.215/4194.266|1656.625/1675.241/1673.837/1643.589|26652672/6160384|6/5/1/4|
|10000|9214.048/6256.510/6014.292/8208.746|1703.150/1770.913/1727.573/1575.849|66625536/15392768|29/16/13/34|
|100000|80900.474/73428.229/72832.898/92139.583|30739.100/31909.714/31624.386/30510.149|666357760/153985024|51/42/41/89|

100k prior ABBA run 47544912458: raw1/packed1/packed2/raw2 ingest 88982.060/83930.618/85972.209/90626.780ms; readback 40696.586/42984.002/41723.105/40945.171ms; same DB sizes; all passed. Mean ingest -5.40%, readback +3.75%; repeat mean ingest -15.48%, readback +3.73%. Worst COMMIT prior raw82.1838 vs packed186.2189ms, repeat raw1292.0846 vs packed949.7221ms, >=1s repeat raw2 vs packed0. Do not select only favorable trials. Mean raw versus packed peak WS varies by runner and process baseline; cumulative allocated bytes increased by ~5% in both phases in prior 100k trial. Actual UI frames not measured.

### Varied 4k ABBA (job 145760848115)
| Trial | ingest ms | readback ms | DB growth B | stored B | COMMIT >=10ms / >=100ms | max COMMIT ms | page64 p95 ms |
|---|---:|---:|---:|---:|---|---:|---:|
|raw1|5259.157|1700.369|35360768|31107317|17/14|160.76580|.77730|
|packed1|4594.695|1781.216|12820480|9872274|9/8|185.10980|.82910|
|packed2|4616.630|1798.137|12820480|9872357|9/9|173.38220|.81610|
|raw2|5613.914|1702.285|35360768|31107317|16/15|178.07650|.82930|

DB growth -63.7438%, ingest -15.2831%, readback +5.1930%; packed3500/4000 each. Both modes 100% complete. CPU mean raw3406.25 -> packed3343.75ms; managed alloc ingest316857232 ->343112996B, readback163988624 ->174948540B. Sampled WS raw47640576/47194112, packed46964736/46931968B. Foreground mean of p95s .80330 ->.82260ms (+2.4%). Synthetic varied text/workflow data still not a representative library; only 3 of 8 profiles varied, 32 variants, small images.

### Controlled checkpoint intervention, packed varied 4k
| Configured pages | Ingest ms (two trials) | >=10ms count | >=100ms count | Max ms (two trials) | Peak WAL B | PASSIVE post-ingest log/checkpointed frames | PASSIVE duration ms |
|---|---|---:|---:|---|---:|---|---|
|256|5381.214/4983.131|75|0|87.26800/79.00340|1079472|69/69 both|22.05470/21.89750|
|1000|4594.695/4616.630|18|17|185.10980/173.38220|4132392|566/566 both|109.21950/98.62410|
|4096|3494.427/4933.006|7|3|134.36820/634.07020|16887912|1381/1381 both|167.58250/258.52670|

All busy=0, same DB growth12820480B, final WAL0. 256 more frequent stalls and slower ingestion; 4096 fewer but possible larger stall, ~4x WAL and foreground p95 .83150/1.46900ms versus 1000 .82910/.81610. Intervention supports checkpoint-related tradeoff; no per-COMMIT causal proof (PASSIVE actively runs after ingest). Retain product 1000-page default, synchronous and durability unchanged, no global writer policy change. Further scheduling/foreground priority belongs to later ingestion scope.

### Decision and final validation
Select existing LMZ1 ZLibStream Fastest framing and selective admission policy unchanged (>=1024 B input and whole frame saves >=max(128 B,12.5%)). Evidence: repeated original DB growth -76.89~76.90%, varied -63.74%, all trials exact count and checked typed values, exact serialized bytes in integration smoke, mean ingest faster across paired comparisons, mean readback increases modestly (varied +5.19%), cumulative allocations and tail risk openly retained. This is a retrospective engineering adoption judgment, not a new strict performance gate or predeclared SLA. No blanket worst-case improvement claim; no actual owner/library acceptance. Preserve v12 additive migration and dual read. Do not rewrite existing raw rows, force recompression, change parser versions or alter checkpoints. Normal repository constructor selects compressed writes, internal raw option retained for ABBA only. Expose read-only snapshot IsCompressed flag on cache entry (init property populated by repository from persisted encoding) so App smoke checks real storage after initial load, refresh and reopen without crossing SQLite architecture boundary. No new packages. Default-path final revision is not yet compiled or run; must pass final Core and NativeAOT persistence CI before merge. App product smoke uses original standard PNG, checks flag and original bytes; standalone tests inspect frame and checksum. Real-library/owner release gates remain separate.
