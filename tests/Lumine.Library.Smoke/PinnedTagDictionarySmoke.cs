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
    }
}
