using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class GenerationMetadataPersistenceSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Generation metadata #821: " + message);
    }

    internal static async Task RunAsync(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "generation-821");
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "catalog.db");
        var db = new LibraryDatabase(dbPath);
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var library = await repo.RegisterLibraryAsync("Generation test", root);
        var modified = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        const string relative = "fixture.png";
        const string identity = "win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await repo.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, 128, modified)]);
        var asset = await repo.GetAssetAsync(library.Id, relative) ?? throw new InvalidOperationException();
        SourceStamp stamp = new(library.Id, asset.Id, asset.SourceRevision, asset.FileSize, asset.ModifiedAtUtc.UtcDateTime.Ticks, identity);
        var origin = new MetadataProvenance("png", "parameters", 33);
        var entry = new PngTextEntry("parameters", "日本語\nNegative prompt: blur", "tEXt", 33, false, "", "");
        var stage = new GenerationStage("flat", ProjectionScope.DeclaredFlat, "18446744073709551615", 28, 5.5,
            "Euler", null, 512, 768, [new PromptValue("positive", "日本語", origin), new PromptValue("negative", "blur", origin)],
            [new ModelValue("model", "checkpoint", null, origin)], [new LoraValue("style", "declared", 0.8, ["0.8"], origin)], []);
        MetadataDocument doc = new(1, 1, stamp, "png", MetadataFamily.A1111Compatible, MetadataStatus.Recognized,
            [entry, entry], [], [stage], [], [], null, null);
        Require(await repo.GetGenerationMetadataAsync(stamp) is null, "unprobed missing");
        Require(!await repo.StoreGenerationMetadataAsync(doc), "catalog identity missing");
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
            stamp.ModifiedUtcTicks, new AssetTechnicalMetadata(512, 768, 512, 768, true, "png", identity)), "catalog technical stamp");
        Require(!await repo.StoreGenerationMetadataAsync(doc with { Source = stamp with { Identity = "sha256:" + new string('b', 64) } }), "hash-only refused");
        Require(!await repo.StoreGenerationMetadataAsync(doc with { Source = stamp with { Identity = "win-fileid-v1:" + new string('b', 64) } }), "wrong identity refused");
        Require(!await repo.StoreGenerationMetadataAsync(doc with { Source = stamp with { Size = 129 } }), "wrong size refused");
        Require(!await repo.StoreGenerationMetadataAsync(doc with { Source = stamp with { ModifiedUtcTicks = stamp.ModifiedUtcTicks + 1 } }), "wrong mtime refused");
        Require(await repo.StoreGenerationMetadataAsync(doc), "atomic insert");
        Require(!await repo.StoreGenerationMetadataAsync(doc with { RawText = [] }), "same-version duplicate cannot overwrite");
        var read = await repo.GetGenerationMetadataAsync(stamp);
        Require(read is not null && read.RawText.SequenceEqual(doc.RawText) &&
            read.Stages.Single().SeedDecimal == "18446744073709551615" &&
            read.Stages.Single().Prompts[0].Text == "日本語" &&
            read.Stages.Single().Loras.Single().Name == "style", "ordered raw + typed roundtrip");
        // Two independent requests observe the same cache revision. Only one can replace it.
        var observed = await repo.GetGenerationMetadataEntryAsync(stamp) ?? throw new InvalidOperationException();
        Require(observed.CacheRevision == 1, "initial cache revision");
        var refreshed = doc with { Issues = ["refresh winner"] };
        Require(await repo.RefreshGenerationMetadataAsync(refreshed, observed.CacheRevision), "refresh commits");
        Require(!await repo.RefreshGenerationMetadataAsync(doc, observed.CacheRevision), "late refresh rejected");
        var winner = await repo.GetGenerationMetadataEntryAsync(stamp) ?? throw new InvalidOperationException();
        Require(winner.CacheRevision == 2 && winner.Document.Issues is ["refresh winner"], "winner preserved");
        // SQLite abort during update must leave the entire previous document and token intact.
        await using (var connection = await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_generation_refresh BEFORE UPDATE ON asset_generation_metadata
                BEGIN SELECT RAISE(ABORT, 'injected refresh failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }
        try
        {
            await repo.RefreshGenerationMetadataAsync(doc, winner.CacheRevision);
            throw new InvalidOperationException("injected SQL failure was not propagated");
        }
        catch (SqliteException) { }
        await using (var connection = await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER reject_generation_refresh;";
            await command.ExecuteNonQueryAsync();
        }
        var retained = await repo.GetGenerationMetadataEntryAsync(stamp);
        Require(retained?.CacheRevision == 2 && retained.Document.Issues is ["refresh winner"], "rollback retains prior row");
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try { await repo.RefreshGenerationMetadataAsync(doc, winner.CacheRevision, cts.Token); throw new InvalidOperationException("cancel lost"); }
            catch (OperationCanceledException) { }
        }
        Require((await repo.GetGenerationMetadataEntryAsync(stamp))?.CacheRevision == 2, "cancel retains prior row");
        // Simultaneous writers with identical observed token, independent connections.
        var concurrent = await Task.WhenAll(
            Task.Run(() => repo.RefreshGenerationMetadataAsync(doc with { Issues = ["A"] }, 2)),
            Task.Run(() => repo.RefreshGenerationMetadataAsync(doc with { Issues = ["B"] }, 2)));
        Require(concurrent.Count(x => x) == 1, "exactly one concurrent refresh");
        Require((await repo.GetGenerationMetadataEntryAsync(stamp))?.CacheRevision == 3, "concurrent cache revision increments once");
        try { await repo.StoreGenerationMetadataAsync(doc with { ParserVersion = 2 }); throw new InvalidOperationException("version accepted"); }
        catch (InvalidDataException) { }
        try { await repo.StoreGenerationMetadataAsync(doc with { Stages = [stage with { SeedDecimal = "018" }] }); throw new InvalidOperationException("noncanonical seed accepted"); }
        catch (InvalidDataException) { }
        // Reject malformed nested documents before any write, even on a valid cache token.
        var malformed = new MetadataDocument[]
        {
            doc with { RawText = null! },
            doc with { RawText = [null!] },
            doc with { RawExif = [new ExifRawField(1, 1, "IFD", 10, null!)] },
            doc with { Stages = [stage with { Prompts = [new PromptValue("positive", "x", null!)] }] },
            doc with { Stages = [stage with { Cfg = double.NaN }] },
            doc with { Stages = [stage with { Loras = [new LoraValue("x", "declared", double.PositiveInfinity, [], origin)] }] },
            doc with { Outputs = [new GraphOutput("x", null!, false)] },
            doc with { Issues = [new string('x', 4 * 1024 * 1024 + 1)] },
            doc with { Issues = ["\uD800"] },
            doc with { RawText = Enumerable.Repeat(entry, 10_001).ToArray() },
            doc with { Flat = new FlatMetadata("a1111", "recognized", null, null, null, null, null, null, null, null, null, null, null, [], [], [null!], [], []) }
        };
        foreach (var bad in malformed)
        {
            try { await repo.RefreshGenerationMetadataAsync(bad, 3); throw new InvalidOperationException("malformed nested DTO accepted"); }
            catch (InvalidDataException) { }
        }
        Require((await repo.GetGenerationMetadataEntryAsync(stamp))?.CacheRevision == 3, "invalid DTOs preserve cached row");
        Console.WriteLine("[metadata-821-validation] malformed nested documents rejected: " + malformed.Length);
        LibraryDatabase.ClearPools();
        var reopened = new LibraryDatabase(dbPath);
        await reopened.InitializeAsync();
        repo = new LibraryRepository(reopened);
        Require((await repo.GetGenerationMetadataAsync(stamp))?.RawText.Count == 2, "restart roundtrip");
        await repo.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, 129, modified.AddSeconds(1))]);
        var newer = await repo.GetAssetAsync(library.Id, relative) ?? throw new InvalidOperationException();
        Require(newer.SourceRevision > stamp.Revision, "source revision changed");
        Require(await repo.GetGenerationMetadataAsync(stamp) is null && !await repo.StoreGenerationMetadataAsync(doc) &&
            !await repo.RefreshGenerationMetadataAsync(doc, 3), "old revision hidden and rejected");
        var current = stamp with { Revision = newer.SourceRevision, Size = newer.FileSize, ModifiedUtcTicks = newer.ModifiedAtUtc.UtcDateTime.Ticks };
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id, newer.Id, newer.SourceRevision, newer.FileSize,
            current.ModifiedUtcTicks, new AssetTechnicalMetadata(512, 768, 512, 768, true, "png", identity)), "new catalog stamp");
        var missing = doc with { Source = current, Status = MetadataStatus.Missing, Family = MetadataFamily.Unknown, RawText = [], Stages = [] };
        Require(await repo.StoreGenerationMetadataAsync(missing), "new revision negative cache");
        Require((await repo.GetGenerationMetadataAsync(current))?.Status == MetadataStatus.Missing, "missing distinguished from unprobed");
        Require(await repo.RemoveAssetAsync(library.Id, relative), "delete");
        Require(await repo.GetGenerationMetadataAsync(current) is null && !await repo.StoreGenerationMetadataAsync(missing) &&
            !await repo.RefreshGenerationMetadataAsync(missing, 4), "deleted result rejected");
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM asset_generation_metadata";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0, "delete cascade");
        }
        // Exercise actual upgrade from v10 while preserving a real prior library record.
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature; DROP TABLE asset_similarity_signature; DROP TABLE saved_search_catalog_identity; DROP TABLE saved_search_override; DROP TABLE saved_search; DROP TABLE generation_search_value; DROP TABLE generation_search_stage; DROP TABLE generation_search_term; DROP TABLE generation_search_document; DROP TABLE asset_generation_metadata; DELETE FROM schema_migrations WHERE version>=11;";
            await command.ExecuteNonQueryAsync();
        }
        await reopened.InitializeAsync();
        Require((await repo.GetLibraryAsync(library.Id))?.Name == "Generation test", "v10 library preserved");
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM asset_generation_metadata";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0, "v10 migration adds empty cache");
        }
        await GenerationStorageIntegrationSmoke.RunAsync(tempRoot);
        Console.WriteLine("[metadata-821-persistence] guarded storage, refresh CAS, concurrent winner, rollback, negative cache, revision, restart and migration passed");
    }
}
