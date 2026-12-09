using System.Security.Cryptography;
using System.Text;
using Lumine.Core.Tags;
using Lumine.Library;

internal static class TagDictionaryStoreSmoke
{
    internal static async Task RunAsync(string parent)
    {
        string root = Path.Combine(parent, "辞書-841");
        var store = new TagDictionaryStore(root);
        void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Dictionary #841: " + detail);
        }
        var absent = await store.LookupAsync("帽子", TagDictionaryMatch.Exact);
        Require(absent.Snapshot is null && absent.Hits.Count == 0 && !Directory.Exists(root),
            "lazy absent lookup");
        string input = Path.Combine(parent, "辞書入力.csv");
        const string csv = "white shirt,0,10,\"shirt white,blouse\",白いシャツ\r\n" +
            "hat,0,20,cap,帽子\r\n" +
            "cap,0,5,hat,帽子\r\n" +
            "\"100%_\"\"quoted\"\"\",0,1,,色見本\r\n" +
            "cat,0,2,,ｶﾀｶﾅ\r\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        File.WriteAllBytes(input, bytes);
        var source = new TagDictionarySource("test", "v1", "fixture only");
        var first = await store.ImportCsvAsync(input, source);
        Require(first.TagCount == 5 && first.TermCount == 14 &&
            first.Sha256 == Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            "snapshot counts/hash");
        Require(first.ReportedAliasConflictCount == 2, "reported contradictory alias keys");
        var hit = await store.LookupAsync("white_shirt", TagDictionaryMatch.Exact);
        Require(hit.Hits.Count == 1 && hit.Hits[0].CanonicalName == "white shirt" &&
            hit.Hits[0].Kind == TagDictionaryTermKind.Canonical, "literal canonical");
        var alias = await store.LookupAsync("cap", TagDictionaryMatch.Exact);
        Require(alias.Hits.Count == 2 && alias.Hits.Any(x => x.Kind == TagDictionaryTermKind.Alias) &&
            alias.Hits.Select(x => x.CanonicalKey).Distinct().Count() == 2, "alias conflict not auto-resolved");
        Require((await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Hits.Count == 2,
            "Japanese homonym");
        Require((await store.LookupAsync("白い", TagDictionaryMatch.Prefix)).Hits.Single().CanonicalKey == "white_shirt",
            "Japanese prefix");
        Require((await store.LookupAsync("カタカナ", TagDictionaryMatch.Exact)).Hits.Single().CanonicalKey == "cat",
            "width folding");
        Require((await store.LookupAsync("100%_\"quoted\"", TagDictionaryMatch.Exact)).Hits.Count == 1,
            "quoted literal");
        Require((await store.LookupAsync("100%", TagDictionaryMatch.Prefix)).Hits.Count == 1 &&
            (await store.LookupAsync("100", TagDictionaryMatch.Exact)).Hits.Count == 0,
            "prefix vs exact");
        Require(File.ReadAllBytes(input).SequenceEqual(bytes), "source unchanged");
        // Malformed input, duplicate canonical key, invalid UTF8 and cancel:
        // never replace the previous active snapshot.
        foreach (byte[] bad in new[]
        {
            Encoding.UTF8.GetBytes("broken,0,1,\"unterminated"),
            Encoding.UTF8.GetBytes("hat,0,1,,帽子\nHAT,0,2,,別名\n"),
            Encoding.UTF8.GetBytes("hat,2,1,,帽子\n"),
            new byte[] { 0xff, 0xfe, 0x00, 0xd8 },
            Encoding.UTF8.GetBytes("hat,0,1,,\"bad\nlabel\"\n"),
            Encoding.UTF8.GetBytes(new string('x', 65537))
        })
        {
            File.WriteAllBytes(input, bad);
            bool failed = false;
            try { await store.ImportCsvAsync(input, source); }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { failed = true; }
            Require(failed, "malformed import rejected");
            Require((await new TagDictionaryStore(root).LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
                "failed import preserves active");
        }
        File.WriteAllText(input, "sunset,0,5,,夕焼け\n", new UTF8Encoding(true));
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { await store.ImportCsvAsync(input, source, cancel.Token); throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException) { }
        }
        Require((await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
            "canceled import preserves active");
        var second = await store.ImportCsvAsync(input, source with { Revision = "v2" });
        Require((await new TagDictionaryStore(root).LookupAsync("夕焼け", TagDictionaryMatch.Exact)).Snapshot?.Id == second.Id,
            "restart reads new snapshot");
        Require((await store.RollbackAsync())?.Id == first.Id &&
            (await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Hits.Count == 2,
            "rollback restores previous");
        Require((await store.RollbackAsync())?.Id == second.Id, "rollback swap");
        File.WriteAllLines(input, Enumerable.Range(0, 100).Select(i => $"item_{i:D3},0,1,,共通"), new UTF8Encoding(false));
        var third = await store.ImportCsvAsync(input, source with { Revision = "v3" });
        var capped = await store.LookupAsync("共通", TagDictionaryMatch.Exact);
        Require(capped.Snapshot?.Id == third.Id && capped.Hits.Count == TagDictionaryStore.MaxHits &&
            capped.Truncated, "dense homonym cap with truncation");
        Require(Directory.GetFiles(root, "snapshot-*.db").Length == 2 &&
            Directory.GetFiles(root, "*.tmp").Length == 0 &&
            Directory.GetFiles(root, "*-journal").Length == 0, "bounded committed snapshots and no temp files");
        Console.WriteLine("[tag-841-store] PASS strict CSV, hash, reported aliases, literal exact/prefix, homonyms, failure/rollback/reopen and cap");
    }
}
