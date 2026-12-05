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
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try { await repo.StoreGenerationMetadataAsync(doc, cts.Token); throw new InvalidOperationException("cancel lost"); }
            catch (OperationCanceledException) { }
        }
        try { await repo.StoreGenerationMetadataAsync(doc with { ParserVersion = 2 }); throw new InvalidOperationException("version accepted"); }
        catch (InvalidDataException) { }
        try { await repo.StoreGenerationMetadataAsync(doc with { Stages = [stage with { SeedDecimal = "018" }] }); throw new InvalidOperationException("noncanonical seed accepted"); }
        catch (InvalidDataException) { }
        LibraryDatabase.ClearPools();
        var reopened = new LibraryDatabase(dbPath);
        await reopened.InitializeAsync();
        repo = new LibraryRepository(reopened);
        Require((await repo.GetGenerationMetadataAsync(stamp))?.RawText.Count == 2, "restart roundtrip");
        await repo.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, 129, modified.AddSeconds(1))]);
        var newer = await repo.GetAssetAsync(library.Id, relative) ?? throw new InvalidOperationException();
        Require(newer.SourceRevision > stamp.Revision, "source revision changed");
        Require(await repo.GetGenerationMetadataAsync(stamp) is null && !await repo.StoreGenerationMetadataAsync(doc), "old revision hidden and rejected");
        var current = stamp with { Revision = newer.SourceRevision, Size = newer.FileSize, ModifiedUtcTicks = newer.ModifiedAtUtc.UtcDateTime.Ticks };
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id, newer.Id, newer.SourceRevision, newer.FileSize,
            current.ModifiedUtcTicks, new AssetTechnicalMetadata(512, 768, 512, 768, true, "png", identity)), "new catalog stamp");
        var missing = doc with { Source = current, Status = MetadataStatus.Missing, Family = MetadataFamily.Unknown, RawText = [], Stages = [] };
        Require(await repo.StoreGenerationMetadataAsync(missing), "new revision negative cache");
        Require((await repo.GetGenerationMetadataAsync(current))?.Status == MetadataStatus.Missing, "missing distinguished from unprobed");
        Require(await repo.RemoveAssetAsync(library.Id, relative), "delete");
        Require(await repo.GetGenerationMetadataAsync(current) is null && !await repo.StoreGenerationMetadataAsync(missing), "deleted result rejected");
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM asset_generation_metadata";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0, "delete cascade");
        }
        // Exercise actual upgrade from v10 while preserving a real prior library record.
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE asset_generation_metadata; DELETE FROM schema_migrations WHERE version=11;";
            await command.ExecuteNonQueryAsync();
        }
        await reopened.InitializeAsync();
        Require((await repo.GetLibraryAsync(library.Id))?.Name == "Generation test", "v10 library preserved");
        await using (var connection = await reopened.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM asset_generation_metadata";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0, "v10 migration adds empty cache");
        }
        Console.WriteLine("[metadata-821-persistence] guarded storage, negative cache, revision, restart and migration passed");
    }
}
