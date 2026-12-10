using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core.Tags;
using Lumine.Library;

// Explicit developer-only probe. The supplied CSV is never copied to the
// repository or product package; scratch snapshots are always cleaned up.
internal static class PinnedTagDictionarySmoke
{
    internal static async Task RunAsync(string input)
    {
        static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Pinned dictionary #841: " + detail);
        }
        static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        string full = Path.GetFullPath(input);
        string hash = Hash(full);
        string root = Path.Combine(Path.GetTempPath(), "lumine-pinned-dictionary-" + Guid.NewGuid().ToString("N"));
        var store = new TagDictionaryStore(root);
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long before = process.WorkingSet64;
        try
        {
            var empty = await store.GetStateAsync();
            Require(empty.Active is null && empty.Pending is null && !Directory.Exists(root), "lazy absent state");
            var watch = Stopwatch.StartNew();
            var preview = await store.PrepareNewCsvAsync(full, new TagDictionarySource(
                "PYU224/tagdb-updater", "b846ac3f403e7d8d8bab220b6c129e79886b197e",
                "Developer probe only; source redistribution rights not established."), empty);
            double prepareMs = watch.Elapsed.TotalMilliseconds;
            Require(preview.Snapshot.TagCount == 188848 && preview.Snapshot.TermCount == 331739 &&
                preview.Snapshot.DuplicateRowCount == 1 && preview.Snapshot.Sha256 == hash,
                "pinned source unique counts and original byte hash");
            Require((await store.GetStateAsync()).Active is null, "preview never implicitly activated");
            watch.Restart();
            var active = await store.ActivateAsync(preview);
            double activateMs = watch.Elapsed.TotalMilliseconds;
            long dbBytes = Directory.EnumerateFiles(root, "snapshot-*.db").Sum(path => new FileInfo(path).Length);
            var reopened = new TagDictionaryStore(root);
            Require((await reopened.GetStateAsync()).Active == active, "fresh store reads reviewed version");

            watch.Restart();
            var english = await reopened.LookupAsync("white_shirt", TagDictionaryMatch.Exact);
            double firstLookupMs = watch.Elapsed.TotalMilliseconds;
            Require(english.Hits.Any(x => x.CanonicalKey == "white_shirt" && x.JapaneseLabel == "白いシャツ"),
                "English canonical label");
            Require((await reopened.LookupAsync("バックパック", TagDictionaryMatch.Exact)).Hits.Any(
                x => x.CanonicalKey == "backpack"), "Japanese label");
            Require((await reopened.LookupAsync("rucksack", TagDictionaryMatch.Exact)).Hits.Any(
                x => x.CanonicalKey == "backpack" && x.Kind == TagDictionaryTermKind.Alias &&
                    x.ReportedAliases is { } aliases && aliases.Contains("rucksack")), "reported alias");
            Require((await reopened.LookupAsync("white_shir", TagDictionaryMatch.Prefix)).Hits.Any(
                x => x.CanonicalKey == "white_shirt"), "prefix");
            Require((await reopened.LookupAsync("シャツ", TagDictionaryMatch.Contains)).Hits.Count > 0,
                "Japanese trigram contains");
            Require((await reopened.LookupAsync("髪", TagDictionaryMatch.Contains)).Hits.Count > 0,
                "short contains");
            Require((await reopened.LookupAsync("lumine_841_nonexistent_qzx09282", TagDictionaryMatch.Exact)).Hits.Count == 0,
                "literal no match");
            Require(Hash(full) == hash, "source bytes unchanged");

            Console.WriteLine(FormattableString.Invariant(
                $"[tag-841-pinned] PASS rows=188849 unique={active.TagCount} terms={active.TermCount} duplicates={active.DuplicateRowCount} source_sha256={hash} prepare_ms={prepareMs:F2} activate_ms={activateMs:F2} first_measured_lookup_ms={firstLookupMs:F2} db_bytes={dbBytes}"));
            // Each sample includes opening/closing an unpooled SQLite connection.
            // Warm OS file cache, not a cold disk benchmark.
            foreach (var (label, query, mode) in new (string, string, TagDictionaryMatch)[]
            {
                ("exact_en", "white_shirt", TagDictionaryMatch.Exact),
                ("exact_ja", "白いシャツ", TagDictionaryMatch.Exact),
                ("exact_alias", "rucksack", TagDictionaryMatch.Exact),
                ("prefix", "white_shir", TagDictionaryMatch.Prefix),
                ("contains_trigram", "シャツ", TagDictionaryMatch.Contains),
                ("contains_short", "髪", TagDictionaryMatch.Contains),
                ("miss", "lumine_841_nonexistent_qzx09282", TagDictionaryMatch.Exact)
            })
            {
                var samples = new List<double>(15);
                for (int i = 0; i < 15; i++)
                {
                    watch.Restart();
                    var result = await reopened.LookupAsync(query, mode);
                    samples.Add(watch.Elapsed.TotalMilliseconds);
                    Require(result.Snapshot?.Id == active.Id && result.Hits.Count <= TagDictionaryStore.MaxHits,
                        "lookup bounded and same revision");
                }
                samples.Sort();
                Console.WriteLine(FormattableString.Invariant(
                    $"[tag-841-pinned] {label} warm_median_ms={samples[7]:F3} warm_p95_ms={samples[14]:F3} n=15"));
            }
            process.Refresh();
            Console.WriteLine(FormattableString.Invariant(
                $"[tag-841-pinned] process_working_set_before={before} after={process.WorkingSet64} lifetime_peak={process.PeakWorkingSet64}"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        await MeasureForegroundAsync(full, hash);
    }

    // Repository latency proxy, not a rendered frame or real owner-library
    // benchmark. The real dictionary and catalog use separate DB files on
    // the same runner disk. No dictionary fixture is retained or uploaded.
    private static async Task MeasureForegroundAsync(string csv, string hash)
    {
        static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Dictionary foreground #841: " + detail);
        }
        const int count = 100000;
        string root = Path.Combine(Path.GetTempPath(), "lumine-dictionary-foreground-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        try
        {
            string images = Path.Combine(root, "images"), dictionaryRoot = Path.Combine(root, "dictionary");
            Directory.CreateDirectory(images);
            var db = new LibraryDatabase(Path.Combine(root, "catalog.db"));
            await db.InitializeAsync(token);
            var repo = new LibraryRepository(db);
            var library = await repo.RegisterLibraryAsync("Synthetic foreground catalog", images, token);
            var epoch = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < count; i += 128)
            {
                token.ThrowIfCancellationRequested();
                await repo.UpsertAssetsAsync(library.Id, Enumerable.Range(i, Math.Min(128, count-i))
                    .Select(j => new AssetUpsert($"{j:D6}.png", 128+j, epoch.AddSeconds(j))).ToArray(), token);
            }
            await db.CheckpointAsync(token);
            Require(await repo.CountAssetsAsync(library.Id, token) == count, "catalog fixture count");
            var query = new AssetQuery(SortOrder: AssetSortOrder.ModifiedNewest);
            string[] expected = Enumerable.Range(count-64, 64).Reverse().Select(i=>$"{i:D6}.png").ToArray();
            var store = new TagDictionaryStore(dictionaryRoot);
            Require(!Directory.Exists(dictionaryRoot), "store construction is lazy");

            // One ordinary 64-item page approximately every 20ms (delay
            // after completion, same cadence in every phase). No per-page
            // extra DB work, no forced GC or artificial import delay.
            async Task<double> PageAsync()
            {
                long t = Stopwatch.GetTimestamp();
                var page = await repo.GetAssetPageAsync(library.Id, query, 64, cancellationToken:token);
                double elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                Require(page.Items.Select(x=>x.RelativePath).SequenceEqual(expected), "ordinary foreground page changed");
                return elapsed;
            }
            void Report(string phase, List<double> samples, double wallMs)
            {
                Require(samples.Count > 0, phase+" empty sample");
                samples.Sort();
                double P(double p) => samples[Math.Clamp((int)Math.Ceiling(p*samples.Count)-1,0,samples.Count-1)];
                Console.WriteLine(FormattableString.Invariant(
                    $"[tag-841-foreground] phase={phase} n={samples.Count} wall_ms={wallMs:F3} median_ms={P(.5):F3} p95_ms={P(.95):F3} max_ms={samples[^1]:F3} over_16_7ms={samples.Count(x=>x>16.7)} over_50ms={samples.Count(x=>x>50)}"));
            }
            async Task BaselineAsync(string label)
            {
                var samples = new List<double>(80);
                var sw = Stopwatch.StartNew();
                for(int i=0;i<80;i++)
                {
                    samples.Add(await PageAsync());
                    await Task.Delay(20,token);
                }
                Report(label,samples,sw.Elapsed.TotalMilliseconds);
            }
            async Task<T> ConcurrentAsync<T>(string phase, Func<Task<T>> start)
            {
                var samples = new List<double>();
                var sw = Stopwatch.StartNew();
                Task<T> work = start();
                int partial=0;
                try
                {
                    while(!work.IsCompleted)
                    {
                        double ms = await PageAsync();
                        // Exclude the last possibly straddling sample from
                        // the fully overlapped interval, count it separately.
                        if(work.IsCompleted) { partial++; break; }
                        samples.Add(ms);
                        await Task.Delay(20,token);
                    }
                }
                finally
                {
                    // Always observe completion before deleting scratch DBs.
                    // Product APIs receive the common bounded timeout token.
                    await work;
                }
                T result = await work;
                Require(samples.Count >= 5, phase+" insufficient overlapping samples");
                Report(phase,samples,sw.Elapsed.TotalMilliseconds);
                Console.WriteLine($"[tag-841-foreground-overlap] phase={phase} full_samples={samples.Count} straddling_samples={partial}");
                return result;
            }

            // Warm repository SQL/path and verify no implicit dictionary IO.
            for(int i=0;i<10;i++) await PageAsync();
            await BaselineAsync("absent_baseline");
            Require(!Directory.Exists(dictionaryRoot), "normal browsing never opens dictionary");

            string initialCsv = Path.Combine(root,"fixture.csv");
            await File.WriteAllTextAsync(initialCsv,"white_shirt,0,10,shirt,白いシャツ\n",token);
            var initial = await store.PrepareNewCsvAsync(initialCsv,
                new TagDictionarySource("test fixture","initial","test only"),await store.GetStateAsync(token),token);
            var active = await store.ActivateAsync(initial,token);
            await BaselineAsync("active_idle_before");
            var state = await store.GetStateAsync(token);
            var preview = await ConcurrentAsync("pinned_prepare", () => store.PrepareNewCsvAsync(csv,
                new TagDictionarySource("PYU224/tagdb-updater","b846ac3f403e7d8d8bab220b6c129e79886b197e",
                    "Developer probe only; redistribution rights not established."),state,token));
            var pending = await store.GetStateAsync(token);
            Require(pending.Active?.Id == active.Id && pending.Pending?.Snapshot.Id == preview.Snapshot.Id &&
                preview.Snapshot.TagCount == 188848 && preview.Snapshot.Sha256 == hash,
                "import preview preserves old active and exact pinned source");
            Require((await store.LookupAsync("white_shirt",TagDictionaryMatch.Exact,token)).Snapshot?.Id == active.Id,
                "before activation old lookup revision");
            var updated = await store.ActivateAsync(preview,token);
            await BaselineAsync("full_dictionary_idle");

            // Sequential real lookups, no artificial sleep. The short CJK
            // scan is deliberately the expensive representative path.
            var timings = new List<double>();
            int lookupCount = await ConcurrentAsync("mixed_lookup", async () =>
            {
                for(int i=0;i<90;i++)
                {
                    token.ThrowIfCancellationRequested();
                    var (value,mode) = (i%3) switch
                    {
                        0 => ("white_shirt",TagDictionaryMatch.Exact),
                        1 => ("シャツ",TagDictionaryMatch.Contains),
                        _ => ("髪",TagDictionaryMatch.Contains)
                    };
                    long t=Stopwatch.GetTimestamp();
                    var hits=await store.LookupAsync(value,mode,token);
                    timings.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                    Require(hits.Snapshot?.Id==updated.Id && hits.Hits.Count>0 &&
                        hits.Hits.Count<=TagDictionaryStore.MaxHits,"concurrent lookup revision/results");
                }
                return timings.Count;
            });
            Require(lookupCount==90,"lookup count");
            Report("lookup_operation_mixed",timings,timings.Sum());
            await BaselineAsync("after_lookup");
            Require(await repo.CountAssetsAsync(library.Id,token)==count &&
                (await store.GetStateAsync(token)).Active?.Id==updated.Id,
                "catalog count and active revision preserved");
            using var process=Process.GetCurrentProcess();
            process.Refresh();
            Console.WriteLine($"[tag-841-foreground-resource] working_set_after={process.WorkingSet64} lifetime_peak={process.PeakWorkingSet64}");
            Console.WriteLine("[tag-841-foreground-suite] PASS count=100000 pinned_prepare and mixed_lookup with ordinary page64 parity");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root,recursive:true);
        }
    }
}
