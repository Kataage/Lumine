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
        var emptyState = await store.GetStateAsync();
        Require(emptyState == new TagDictionaryState(null, null, null) && !Directory.Exists(root), "state remains lazy");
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
        var pendingFirst = await store.PrepareNewCsvAsync(input, source, emptyState);
        try { await store.PrepareNewCsvAsync(input, source, emptyState); throw new Exception("Expected stale state rejection."); }
        catch (InvalidOperationException) { }
        Require((await store.GetStateAsync()).Pending == pendingFirst, "stale review cannot replace pending");
        Require((await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot is null,
            "first preview does not activate");
        Require(await new TagDictionaryStore(root).GetPendingPreviewAsync() == pendingFirst,
            "preview survives restart");
        var first = await store.ActivateAsync(pendingFirst);
        Require(first.TagCount == 5 && first.TermCount == 14 &&
            first.Sha256 == Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            "snapshot counts/hash");
        Require(first.ReportedAliasConflictCount == 2, "reported contradictory alias keys");
        var hit = await store.LookupAsync("white_shirt", TagDictionaryMatch.Exact);
        Require(hit.Hits.Count == 1 && hit.Hits[0].CanonicalName == "white shirt" &&
            hit.Hits[0].Kind == TagDictionaryTermKind.Canonical, "literal canonical");
        Require(hit.Hits[0].JapaneseLabel == "白いシャツ" &&
            hit.Hits[0].ReportedAliases!.SequenceEqual(new[] { "shirt white", "blouse" }) &&
            hit.Hits[0].ReportedAliasCount == 2, "English exact lookup includes Japanese label and reported aliases");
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
        Require((await store.LookupAsync("シャツ", TagDictionaryMatch.Contains)).Hits.Single().CanonicalKey == "white_shirt",
            "Japanese trigram inside label");
        Require((await store.LookupAsync("いシ", TagDictionaryMatch.Contains)).Hits.Single().CanonicalKey == "white_shirt",
            "two-scalar interior substring");
        Require((await store.LookupAsync("子", TagDictionaryMatch.Contains)).Hits.Count == 2,
            "one-scalar homonym substring");
        Require((await store.LookupAsync("shirt", TagDictionaryMatch.Contains)).Hits.Count == 2 &&
            (await store.LookupAsync("shirt", TagDictionaryMatch.Exact)).Hits.Count == 0,
            "contains canonical and reported alias, not exact");
        Require((await store.LookupAsync("%_\"", TagDictionaryMatch.Contains)).Hits.Single().CanonicalKey == "100%_\"quoted\"",
            "FTS metacharacters are literal");
        Require((await store.LookupAsync("%_", TagDictionaryMatch.Contains)).Hits.Count == 1 &&
            (await store.LookupAsync("not present", TagDictionaryMatch.Contains)).Hits.Count == 0,
            "short punctuation and no-hit");
        Require(File.ReadAllBytes(input).SequenceEqual(bytes), "source unchanged");
        var duplicateStore = new TagDictionaryStore(Path.Combine(parent, "duplicates-841"));
        string duplicateInput = Path.Combine(parent, "duplicate.csv");
        File.WriteAllText(duplicateInput, csv + "white shirt,0,10,\"shirt white,blouse\",白いシャツ\r\n", new UTF8Encoding(false));
        var duplicate = await duplicateStore.PrepareCsvAsync(duplicateInput, source);
        Require(duplicate.Snapshot.TagCount == 5 && duplicate.Snapshot.TermCount == 14 &&
            duplicate.Snapshot.DuplicateRowCount == 1, "identical decoded source record deduplicated and counted");
        await duplicateStore.ActivateAsync(duplicate);
        Require((await duplicateStore.GetStateAsync()).Active?.DuplicateRowCount == 1, "duplicate count persists");
        File.WriteAllText(duplicateInput, csv + "white shirt,0,11,\"shirt white,blouse\",白いシャツ\r\n", new UTF8Encoding(false));
        try { await duplicateStore.PrepareCsvAsync(duplicateInput, source); throw new Exception("Expected conflicting duplicate rejection."); }
        catch (InvalidDataException) { }
        Require((await duplicateStore.GetStateAsync()).Active?.Id == duplicate.Snapshot.Id, "conflict preserves active");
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
            try { await store.PrepareCsvAsync(input, source); }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { failed = true; }
            Require(failed, "malformed import rejected");
            Require((await new TagDictionaryStore(root).LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
                "failed import preserves active");
        }
        File.WriteAllText(input, "sunset,0,5,,夕焼け\n", new UTF8Encoding(true));
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { await store.PrepareCsvAsync(input, source, cancel.Token); throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException) { }
        }
        Require((await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
            "canceled import preserves active");
        var pendingSecond = await store.PrepareCsvAsync(input, source with { Revision = "v2" });
        Require((await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
            "preview leaves previous active");
        using (var cancel = new CancellationTokenSource())
        {
            store.BeforeActivationForSmoke = cancel.Cancel;
            try
            {
                await store.ActivateAsync(pendingSecond, cancel.Token);
                throw new InvalidOperationException("Expected activation cancellation.");
            }
            catch (OperationCanceledException) { }
            finally { store.BeforeActivationForSmoke = null; }
        }
        Require(await store.GetPendingPreviewAsync() == pendingSecond &&
            (await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
            "cancel before activation preserves active and staged");
        var second = await store.ActivateAsync(pendingSecond);
        Require((await new TagDictionaryStore(root).LookupAsync("夕焼け", TagDictionaryMatch.Exact)).Snapshot?.Id == second.Id,
            "restart reads new snapshot");
        var rollbackState = await store.GetStateAsync();
        Require(rollbackState.Active == second && rollbackState.Previous == first && rollbackState.Pending is null, "coherent review state");
        Require((await store.RollbackReviewedAsync(rollbackState))?.Id == first.Id &&
            (await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Hits.Count == 2,
            "rollback restores previous");
        try { await store.RollbackReviewedAsync(rollbackState); throw new Exception("Expected stale rollback rejection."); }
        catch (InvalidOperationException) { }
        Require((await store.GetStateAsync()).Active == first, "stale rollback preserves active");
        Require((await store.RollbackAsync())?.Id == second.Id, "rollback swap");
        File.WriteAllLines(input, Enumerable.Range(0, 100).Select(i => $"item_{i:D3},0,1,,共通"), new UTF8Encoding(false));
        var staged = await store.PrepareCsvAsync(input, source with { Revision = "review-only" });
        Require((await store.RollbackAsync())?.Id == first.Id, "active changes after preview");
        bool stale = false;
        try { await store.ActivateAsync(staged); }
        catch (InvalidOperationException) { stale = true; }
        Require(stale && (await store.LookupAsync("帽子", TagDictionaryMatch.Exact)).Snapshot?.Id == first.Id,
            "stale review cannot activate");
        await store.DiscardAsync(staged);
        Require(await store.GetPendingPreviewAsync() is null, "discard pending");
        Require((await store.RollbackAsync())?.Id == second.Id, "restore second");

        var preserved = await store.PrepareCsvAsync(input, source with { Revision = "preserved" });
        using (var cancel = new CancellationTokenSource())
        {
            bool observedBusy = false;
            store.ImportProgressForSmoke = count =>
            {
                if (count != 20) return;
                // The worker is holding the cross-instance lease and has
                // inserted real rows into its candidate SQLite transaction.
                try
                {
                    _ = new TagDictionaryStore(root).LookupAsync("共通", TagDictionaryMatch.Exact)
                        .GetAwaiter().GetResult();
                }
                catch (IOException) { observedBusy = true; }
                cancel.Cancel();
            };
            try
            {
                await store.PrepareCsvAsync(input, source with { Revision = "mid-cancel" }, cancel.Token);
                throw new InvalidOperationException("Expected mid-import cancellation.");
            }
            catch (OperationCanceledException) { }
            finally { store.ImportProgressForSmoke = null; }
            Require(observedBusy, "concurrent lookup rejects while import owns lease");
        }
        Require(await store.GetPendingPreviewAsync() == preserved &&
            (await store.LookupAsync("夕焼け", TagDictionaryMatch.Exact)).Snapshot?.Id == second.Id,
            "mid-import cancel preserves pending and active");
        var replacement = await store.PrepareCsvAsync(input, source with { Revision = "v3" });
        stale = false;
        try { await store.ActivateAsync(preserved); }
        catch (InvalidOperationException) { stale = true; }
        Require(stale, "superseded preview rejected");
        var third = await store.ActivateAsync(replacement);
        var capped = await store.LookupAsync("共通", TagDictionaryMatch.Exact);
        Require(capped.Snapshot?.Id == third.Id && capped.Hits.Count == TagDictionaryStore.MaxHits &&
            capped.Truncated, "dense homonym cap with truncation");
        Require(Directory.GetFiles(root, "snapshot-*.db").Length == 2 &&
            Directory.GetFiles(root, "*.tmp").Length == 0 &&
            Directory.GetFiles(root, "*-journal").Length == 0, "bounded committed snapshots and no temp files");
        // Rebuild an isolated dictionary with grams that occur separately
        // and supplementary scalars; compare the actual product query with
        // an ordinal substring oracle in the original deterministic order.
        var containsStore = new TagDictionaryStore(Path.Combine(parent, "contains-841"));
        string[] names = ["abcd", "abc_x_bcd", "zzabcdzz", "x😀星雲y",
            "x😀星y", "x%_\"y", "repeat_aaaaaaa", "long_abcdefghijklm", "abc_abc"];
        static string CsvField(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        File.WriteAllLines(input, names.Select(name => CsvField(name) + ",0,1,,"), new UTF8Encoding(false));
        var literalPreview = await containsStore.PrepareCsvAsync(input, source);
        await containsStore.ActivateAsync(literalPreview);
        foreach (string query in new[] { "abcd", "abc", "😀星雲", "😀星", "😀", "%_\"", "%_", "aaaaa",
                     "abcdefghijklm", "not_found", "abc_abc", "星", "_" })
        {
            string[] expected = names.Where(name => name.Contains(query, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            // The chosen fixture keys are ASCII-ordered before the
            // supplementary characters; SQLite BINARY order is the same.
            var actual = await containsStore.LookupAsync(query, TagDictionaryMatch.Contains);
            Require(!actual.Truncated && actual.Hits.Select(x => x.CanonicalKey).SequenceEqual(expected),
                "literal substring oracle " + query);
        }
        var dense = await store.LookupAsync("通", TagDictionaryMatch.Contains);
        Require(dense.Hits.Count == TagDictionaryStore.MaxHits && dense.Truncated,
            "short contains preserves cap/truncation");
        var cappedAliasesStore = new TagDictionaryStore(Path.Combine(parent, "aliases-841"));
        File.WriteAllText(input, "item,0,1,\"" + string.Join(",", Enumerable.Range(0, 12).Select(i => "alias" + i)) + "\",見本\n", new UTF8Encoding(false));
        await cappedAliasesStore.ActivateAsync(await cappedAliasesStore.PrepareCsvAsync(input, source));
        var detail = (await cappedAliasesStore.LookupAsync("item", TagDictionaryMatch.Exact)).Hits.Single();
        Require(detail.ReportedAliasCount == 12 && detail.ReportedAliases?.Count == TagDictionaryStore.MaxDisplayedAliases &&
            detail.JapaneseLabel == "見本", "alias presentation bounded without altering source count");
        Require((await cappedAliasesStore.LookupAsync("alias11", TagDictionaryMatch.Exact)).Hits.Single().CanonicalKey == "item",
            "undisplayed aliases remain searchable");
        Console.WriteLine("[tag-841-details] PASS English label/aliases, duplicate accounting and conflict rejection");
        Console.WriteLine("[tag-841-contains] PASS literal substring parity, quoted grams, short Unicode, supplementary scalars and cap");
        Console.WriteLine("[tag-841-preview] PASS persisted review, explicit activation/discard, stale/superseded, mid-import/activation cancellation and lease");
        Console.WriteLine("[tag-841-store] PASS strict CSV, hash, reported aliases, literal exact/prefix, homonyms, failure/rollback/reopen and cap");
    }
}
